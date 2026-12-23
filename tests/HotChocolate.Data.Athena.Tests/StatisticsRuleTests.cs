using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Language;
using HotChocolate.PersistedOperations;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// OBS-12: the statistics of a response on demand. The client asks with @athena(statistics: true), the rule of the server decides
// for every request whether they are shown.
public class StatisticsRuleTests
{
    public class Log
    {
        public string Id { get; set; } = string.Empty;
    }

    public class Order
    {
        public int Id { get; set; }
    }

    public class Query
    {
        public async Task<IEnumerable<Log>> GetLogs(IResolverContext context, CancellationToken cancellationToken)
            => await context.AthenaQuery<Log>("logs").ToListAsync(cancellationToken);

        [UsePaging(IncludeTotalCount = true)]
        public Task<Connection<Order>> GetOrders(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Order>("orders").ToConnectionAsync(context, cancellationToken);

        public async Task<int> FactoryCount([Service] IAthenaQueryFactory factory, CancellationToken cancellationToken)
            => await factory.Query<Log>("logs").CountAsync(cancellationToken);

        public int Plain => 1;
    }

    public class Mutation
    {
        public async Task<int> Touch(IResolverContext context, CancellationToken cancellationToken)
            => (await context.AthenaQuery<Log>("logs").ToListAsync(cancellationToken)).Count();
    }

    private static readonly ClaimsPrincipal s_admin = User("admin");
    private static readonly ClaimsPrincipal s_reader = User("reader");

    private static ClaimsPrincipal User(string role) => new(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test"));

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
            ? new AthenaResultSet(["_col0"], [["5"]], new AthenaQueryStatistics("q-count", 10, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false))
            : new AthenaResultSet(["id"], [["1"]], new AthenaQueryStatistics("q-1", 1024, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false))
    };

    private Task<IRequestExecutor> BuildAsync(
        Func<AthenaStatisticsRequest, bool>? rule = null,
        bool flag = false,
        Action<AthenaDirectiveOptions>? directive = null,
        bool withDirective = true,
        Action<IServiceCollection>? services = null,
        Action<IRequestExecutorBuilder>? schema = null)
    {
        var collection = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.IncludeStatisticsInExtensions = flag);
        services?.Invoke(collection);

        var builder = collection
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddMutationType<Mutation>()
            .AddAthenaFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false);

        if (withDirective)
        {
            builder.AddAthenaDirective(o =>
            {
                o.Statistics = true;
                directive?.Invoke(o);
            });
        }

        if (rule is not null)
        {
            builder.AddAthenaStatistics(rule);
        }
        else if (!withDirective)
        {
            builder.AddAthenaStatistics();
        }

        schema?.Invoke(builder);

        return TestGateway.BuildAsync(builder);
    }

    private static async Task<JsonElement> SendAsync(
        IRequestExecutor executor,
        string query,
        ClaimsPrincipal? user = null,
        IReadOnlyDictionary<string, object?>? variables = null,
        string? operationName = null)
    {
        var request = OperationRequestBuilder.New().SetDocument(query);

        if (variables is not null)
        {
            request.SetVariableValues(variables);
        }

        if (operationName is not null)
        {
            request.SetOperationName(operationName);
        }

        if (user is not null)
        {
            request.SetGlobalState("ClaimsPrincipal", user);
        }

        return JsonDocument.Parse((await executor.ExecuteAsync(request.Build())).ToJson()).RootElement.Clone();
    }

    private static JsonElement? Athena(JsonElement response)
        => response.TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty("athena", out var athena) ? athena : null;

    private static void AssertShown(JsonElement response, int queries = 1)
    {
        Assert.False(response.TryGetProperty("errors", out var errors), errors.ToString());
        var athena = Athena(response);

        Assert.NotNull(athena);
        Assert.Equal(queries, athena.Value.GetProperty("queries").GetInt32());
    }

    private static void AssertNotShown(JsonElement response)
    {
        Assert.False(response.TryGetProperty("errors", out var errors), errors.ToString());
        Assert.Null(Athena(response));
        Assert.False(response.TryGetProperty("extensions", out _), response.ToString());
    }

    // ---- the decision: what the client asked x the rule of the server x the old flag

    private static Func<AthenaStatisticsRequest, bool>? Rule(string kind)
        => kind switch
        {
            "none" => null,
            "always" => _ => true,
            "never" => _ => false,
            "asked" => request => request.ClientAsked,
            "throws" => _ => throw new InvalidOperationException("the rule broke"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    [Theory]
    // No rule: the flag, as before. The client cannot switch on what the flag keeps off.
    [InlineData("none", false, false, false)]
    [InlineData("none", false, true, false)]
    [InlineData("none", true, false, true)]
    [InlineData("none", true, true, true)]
    // A rule replaces the flag, in both directions.
    [InlineData("always", false, false, true)]
    [InlineData("always", false, true, true)]
    [InlineData("always", true, false, true)]
    [InlineData("never", false, true, false)]
    [InlineData("never", true, false, false)]
    [InlineData("never", true, true, false)]
    [InlineData("asked", false, false, false)]
    [InlineData("asked", false, true, true)]
    [InlineData("asked", true, false, false)]
    [InlineData("asked", true, true, true)]
    // A rule that fails shows nothing, whatever the flag says.
    [InlineData("throws", false, true, false)]
    [InlineData("throws", true, true, false)]
    [InlineData("throws", true, false, false)]
    public async Task The_statistics_are_shown_as_the_rule_or_else_the_flag_says(string rule, bool flag, bool clientAsked, bool shown)
    {
        var executor = await BuildAsync(Rule(rule), flag);

        var response = await SendAsync(executor, clientAsked ? "query @athena(statistics: true) { logs { id } }" : "{ logs { id } }");

        Assert.Equal(1, response.GetProperty("data").GetProperty("logs").GetArrayLength());

        if (shown)
        {
            AssertShown(response);
        }
        else
        {
            AssertNotShown(response);
        }
    }

    [Fact]
    public async Task The_flag_alone_works_as_it_did_without_the_directive_and_the_rule()
    {
        var executor = await BuildAsync(flag: true, withDirective: false);

        var response = await SendAsync(executor, "{ logs { id } }");

        AssertShown(response);
        Assert.Equal("q-1", Athena(response)!.Value.GetProperty("queryExecutionIds")[0].GetString());
        Assert.Equal("logs", Athena(response)!.Value.GetProperty("queryDetails")[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task Without_the_flag_and_the_rule_nothing_is_shown_to_a_client_that_asks_for_nothing()
    {
        var executor = await BuildAsync(withDirective: false);

        AssertNotShown(await SendAsync(executor, "{ logs { id } }"));
    }

    [Fact]
    public async Task A_request_that_ran_no_query_has_no_statistics_even_where_they_are_shown()
    {
        var executor = await BuildAsync(_ => true);

        AssertNotShown(await SendAsync(executor, "{ plain }"));
    }

    [Fact]
    public async Task A_client_that_does_not_ask_still_gets_them_where_the_rule_shows_them_to_everybody()
    {
        var executor = await BuildAsync(_ => true);

        AssertShown(await SendAsync(executor, "query @athena(statistics: false) { logs { id } }"));
    }

    [Fact]
    public async Task A_client_that_says_no_does_not_ask()
    {
        var executor = await BuildAsync(request => request.ClientAsked);

        AssertNotShown(await SendAsync(executor, "query @athena(statistics: false) { logs { id } }"));
        AssertShown(await SendAsync(executor, "query @athena(statistics: true) { logs { id } }"));
    }

    [Fact]
    public async Task A_mutation_asks_with_the_directive_too()
    {
        var executor = await BuildAsync(request => request.ClientAsked);

        AssertShown(await SendAsync(executor, "mutation @athena(statistics: true) { touch }"));
        AssertNotShown(await SendAsync(executor, "mutation { touch }"));
    }

    [Fact]
    public async Task The_queries_of_the_factory_are_counted_too()
    {
        var executor = await BuildAsync(request => request.ClientAsked);

        AssertShown(await SendAsync(executor, "query @athena(statistics: true) { factoryCount a: logs { id } }"), queries: 2);
    }

    // ---- the argument in the schema

    [Fact]
    public async Task The_argument_is_not_in_the_schema_unless_the_server_asks_for_it()
    {
        var executor = await BuildAsync(_ => true, directive: o => o.Statistics = false);

        var response = await SendAsync(executor, "query @athena(statistics: true) { logs { id } }");

        Assert.True(response.TryGetProperty("errors", out _));
        Assert.Empty(_runner.Statements);
        Assert.DoesNotContain("statistics: Boolean", executor.Schema.ToString());
    }

    [Fact]
    public async Task The_argument_is_in_the_schema_when_the_server_adds_it_and_other_arguments_stay()
    {
        var executor = await BuildAsync(directive: o => o.MaxAge = false);

        var athena = executor.Schema.ToString();

        Assert.Contains("statistics: Boolean", athena);
        Assert.DoesNotContain("maxAge", athena);
        Assert.Contains("timeout: Int", athena);
    }

    [Fact]
    public async Task The_argument_is_off_by_default_so_the_schema_of_an_existing_server_does_not_change()
    {
        Assert.False(new AthenaDirectiveOptions().Statistics);

        var executor = await BuildAsync(_ => true, withDirective: false, schema: b => b.AddAthenaDirective());

        Assert.DoesNotContain("statistics: Boolean", executor.Schema.ToString());
        Assert.True((await SendAsync(executor, "query @athena(statistics: true) { logs { id } }")).TryGetProperty("errors", out _));
        AssertShown(await SendAsync(executor, "query @athena(maxQueries: 3) { logs { id } }"));
    }

    [Fact]
    public async Task A_server_that_set_a_rule_without_the_argument_decides_without_the_client()
    {
        var asked = new List<bool>();
        var executor = await BuildAsync(
            request =>
            {
                asked.Add(request.ClientAsked);
                return true;
            },
            directive: o => o.Statistics = false);

        AssertShown(await SendAsync(executor, "query @athena(maxQueries: 5) { logs { id } }"));
        Assert.Equal([false], asked);
    }

    // ---- what the rule is told

    [Fact]
    public async Task The_rule_is_told_the_user_the_operation_and_what_the_client_asked()
    {
        AthenaStatisticsRequest? seen = null;
        var executor = await BuildAsync(request =>
        {
            seen = request;
            return true;
        });

        await SendAsync(executor, "query Daily @athena(statistics: true) { logs { id } }", s_admin);

        Assert.NotNull(seen);
        Assert.Same(s_admin, seen.User);
        Assert.Equal("Daily", seen.Operation);
        Assert.True(seen.ClientAsked);
        Assert.NotNull(seen.Services);
    }

    [Fact]
    public async Task An_anonymous_operation_and_a_missing_user_are_null()
    {
        var seen = new List<object?>();
        var executor = await BuildAsync(request =>
        {
            seen.AddRange([request.User, request.Operation, request.ClientAsked, request.Principal]);
            return false;
        });

        await SendAsync(executor, "{ logs { id } }");

        Assert.Equal([null, null, false, null], seen);
    }

    [Fact]
    public async Task The_rule_can_show_the_statistics_to_administrators_only()
    {
        var executor = await BuildAsync(request => request.User?.IsInRole("admin") == true);

        AssertShown(await SendAsync(executor, "{ logs { id } }", s_admin));
        AssertNotShown(await SendAsync(executor, "{ logs { id } }", s_reader));
        AssertNotShown(await SendAsync(executor, "{ logs { id } }"));
        // An administrator who did not ask gets them too: the rule does not look at what the client asked.
        AssertShown(await SendAsync(executor, "query @athena(statistics: false) { logs { id } }", s_admin));
    }

    [Fact]
    public async Task The_rule_can_combine_the_user_and_what_the_client_asked()
    {
        var executor = await BuildAsync(request => request.ClientAsked && request.User?.IsInRole("admin") == true);

        AssertShown(await SendAsync(executor, "query @athena(statistics: true) { logs { id } }", s_admin));
        AssertNotShown(await SendAsync(executor, "{ logs { id } }", s_admin));
        // The client asks, and the server refuses: the response is the same as for one that did not ask.
        AssertNotShown(await SendAsync(executor, "query @athena(statistics: true) { logs { id } }", s_reader));
        AssertNotShown(await SendAsync(executor, "query @athena(statistics: true) { logs { id } }"));
    }

    [Theory]
    [InlineData("Development", true)]
    [InlineData("Staging", false)]
    [InlineData("Production", false)]
    public async Task The_rule_can_show_the_statistics_in_development_only(string environment, bool shown)
    {
        var host = Substitute.For<IHostEnvironment>();
        host.EnvironmentName.Returns(environment);
        var executor = await BuildAsync(
            request => request.Environment?.IsDevelopment() == true,
            services: s => s.AddSingleton(host));

        var response = await SendAsync(executor, "{ logs { id } }");

        Assert.Equal(shown, Athena(response) is not null);
    }

    [Fact]
    public async Task Without_an_environment_in_the_services_it_is_null()
    {
        IHostEnvironment? environment = null;
        var executor = await BuildAsync(request =>
        {
            environment = request.Environment;
            return false;
        });

        await SendAsync(executor, "{ logs { id } }");

        Assert.Null(environment);
    }

    [Fact]
    public async Task The_rule_reads_the_principal_of_the_request_when_it_needs_it()
    {
        var provider = Substitute.For<IAthenaPrincipalProvider>();
        provider.GetPrincipal().Returns("tenant-7");
        var executor = await BuildAsync(
            request => request.Principal == "tenant-7",
            services: s => s.AddSingleton(provider));

        AssertShown(await SendAsync(executor, "{ logs { id } }"));

        provider.GetPrincipal().Returns("tenant-8");
        var other = await BuildAsync(
            request => request.Principal == "tenant-7",
            services: s => s.AddSingleton(provider));

        AssertNotShown(await SendAsync(other, "{ logs { id } }"));
    }

    [Fact]
    public async Task The_principal_is_not_asked_for_a_rule_that_does_not_read_it()
    {
        var provider = Substitute.For<IAthenaPrincipalProvider>();
        var executor = await BuildAsync(_ => true, services: s => s.AddSingleton(provider));

        await SendAsync(executor, "{ plain }");

        provider.DidNotReceive().GetPrincipal();
    }

    // ---- once per request

    [Fact]
    public async Task The_rule_is_called_once_per_request_however_many_queries_and_listeners_there_are()
    {
        var calls = 0;
        var executor = await BuildAsync(
            _ =>
            {
                Interlocked.Increment(ref calls);
                return true;
            },
            directive: o => o.Explain = true,
            schema: b => b.AddAthenaStatistics());

        AssertShown(await SendAsync(executor, "{ a: logs { id } b: logs { id } c: logs { id } }"), queries: 3);

        Assert.Equal(1, calls);

        await SendAsync(executor, "{ logs { id } }");

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task The_rule_is_not_called_for_a_request_that_has_no_operation_to_run()
    {
        var calls = 0;
        var executor = await BuildAsync(_ =>
        {
            calls++;
            return true;
        });

        var response = await SendAsync(executor, "{ missing }");

        Assert.True(response.TryGetProperty("errors", out _));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task The_rule_is_not_called_for_a_request_of_the_cache_warmer_and_its_response_has_no_statistics()
    {
        var calls = 0;
        var executor = await BuildAsync(_ =>
        {
            calls++;
            return true;
        });

        var result = await executor.ExecuteAsync(OperationRequestBuilder.New()
            .SetDocument("{ logs { id } }")
            .SetGlobalState(AthenaCacheWarmup.StateKey, AthenaWarmupMode.Fill)
            .Build());

        Assert.Equal(0, calls);
        Assert.Single(_runner.Statements);
        Assert.Null(Athena(JsonDocument.Parse(result.ToJson()).RootElement));
    }

    // ---- a rule that fails

    [Fact]
    public async Task A_rule_that_throws_shows_nothing_and_leaves_the_response_and_is_logged()
    {
        var log = new LogCapture();
        var executor = await BuildAsync(
            _ => throw new InvalidOperationException("the rule broke"),
            flag: true,
            services: s => s.AddLogging(b => b.AddProvider(log)));

        var response = await SendAsync(executor, "query @athena(statistics: true) { logs { id } }");

        AssertNotShown(response);
        Assert.Equal("1", response.GetProperty("data").GetProperty("logs")[0].GetProperty("id").GetString());

        var line = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning);
        Assert.Contains("rule that shows the statistics", line.Message);
        Assert.Equal("HotChocolate.Data.Athena.Statistics", line.Category);
        Assert.IsType<InvalidOperationException>(line.Exception);
    }

    [Fact]
    public async Task A_failure_of_the_rule_for_one_request_does_not_decide_the_next_one()
    {
        var executor = await BuildAsync(request => request.User is null ? throw new InvalidOperationException("no user") : true);

        AssertNotShown(await SendAsync(executor, "{ logs { id } }"));
        AssertShown(await SendAsync(executor, "{ logs { id } }", s_admin));
        AssertNotShown(await SendAsync(executor, "{ logs { id } }"));
    }

    [Fact]
    public async Task A_rule_that_fails_inside_a_property_it_reads_shows_nothing_too()
    {
        var provider = Substitute.For<IAthenaPrincipalProvider>();
        provider.GetPrincipal().Returns(_ => throw new InvalidOperationException("the provider broke"));
        var executor = await BuildAsync(request => request.Principal is not null, services: s => s.AddSingleton(provider));

        var response = await SendAsync(executor, "{ plain }");

        Assert.False(response.TryGetProperty("errors", out _));
        Assert.Null(Athena(response));
    }

    [Fact]
    public async Task The_last_rule_that_is_set_is_the_one_that_decides()
    {
        var executor = await BuildAsync(_ => false, schema: b => b.AddAthenaStatistics(_ => true));

        AssertShown(await SendAsync(executor, "{ logs { id } }"));

        var reversed = await BuildAsync(_ => true, schema: b => b.AddAthenaStatistics(_ => false));

        AssertNotShown(await SendAsync(reversed, "{ logs { id } }"));
    }

    [Fact]
    public void A_rule_must_be_given()
    {
        var builder = new ServiceCollection().AddGraphQLServer();

        Assert.Throws<ArgumentNullException>(() => builder.AddAthenaStatistics(null!));
    }

    // ---- the variable of the directive, the operation that runs

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task The_argument_can_be_a_variable(bool value, bool shown)
    {
        var executor = await BuildAsync(request => request.ClientAsked);

        var response = await SendAsync(
            executor,
            "query ($stats: Boolean) @athena(statistics: $stats) { logs { id } }",
            variables: new Dictionary<string, object?> { ["stats"] = value });

        Assert.Equal(shown, Athena(response) is not null);
    }

    [Fact]
    public async Task A_variable_that_is_not_given_or_is_null_asks_for_nothing()
    {
        var executor = await BuildAsync(request => request.ClientAsked);

        AssertNotShown(await SendAsync(executor, "query ($stats: Boolean) @athena(statistics: $stats) { logs { id } }"));
        AssertNotShown(await SendAsync(
            executor,
            "query ($stats: Boolean) @athena(statistics: $stats) { logs { id } }",
            variables: new Dictionary<string, object?> { ["stats"] = null }));
    }

    [Fact]
    public async Task The_default_of_the_variable_asks()
    {
        var executor = await BuildAsync(request => request.ClientAsked);

        AssertShown(await SendAsync(executor, "query ($stats: Boolean = true) @athena(statistics: $stats) { logs { id } }"));
    }

    [Fact]
    public async Task Only_the_operation_that_runs_asks()
    {
        var executor = await BuildAsync(request => request.ClientAsked);
        const string document = "query Asks @athena(statistics: true) { logs { id } } query Silent { logs { id } }";

        AssertShown(await SendAsync(executor, document, operationName: "Asks"));
        AssertNotShown(await SendAsync(executor, document, operationName: "Silent"));
    }

    [Fact]
    public async Task Another_directive_or_argument_does_not_ask()
    {
        var executor = await BuildAsync(request => request.ClientAsked);

        AssertNotShown(await SendAsync(executor, "query @athena(maxQueries: 5) { logs { id } }"));
        AssertNotShown(await SendAsync(executor, "query @athena(strict: true) { logs { id } }"));
    }

    [Fact]
    public async Task Asking_for_the_statements_does_not_ask_for_the_statistics()
    {
        var executor = await BuildAsync(
            request => request.ClientAsked,
            directive: o => o.Explain = true,
            services: s => s.AddAthenaExplain(_ => AthenaExplainAccess.Statements));

        var athena = Athena(await SendAsync(executor, "query @athena(explain: true) { logs { id } }"));

        Assert.NotNull(athena);
        Assert.True(athena.Value.TryGetProperty("explain", out _));
        Assert.False(athena.Value.TryGetProperty("queries", out _));
    }

    // ---- where the path of a query comes from

    [Fact]
    public async Task The_statistics_that_the_rule_shows_name_the_field_of_every_query_though_the_flag_is_off()
    {
        var executor = await BuildAsync(_ => true);

        var athena = Athena(await SendAsync(executor, "{ logs { id } }"));

        Assert.Equal("logs", athena!.Value.GetProperty("queryDetails")[0].GetProperty("path").GetString());
    }

    // ---- explain does not depend on the rule

    [Fact]
    public async Task The_statements_of_explain_come_with_the_response_whatever_the_rule_says()
    {
        var executor = await BuildAsync(
            _ => false,
            directive: o => o.Explain = true,
            services: s => s.AddAthenaExplain(_ => AthenaExplainAccess.Statements));

        var athena = Athena(await SendAsync(executor, "query @athena(explain: true, statistics: true) { logs { id } }"));

        Assert.NotNull(athena);
        Assert.True(athena.Value.TryGetProperty("explain", out _));
        Assert.False(athena.Value.TryGetProperty("queries", out _));
    }

    [Fact]
    public async Task The_statistics_and_the_statements_come_together_where_both_are_allowed()
    {
        var executor = await BuildAsync(
            request => request.ClientAsked,
            directive: o => o.Explain = true,
            services: s => s.AddAthenaExplain(_ => AthenaExplainAccess.Statements));

        var athena = Athena(await SendAsync(executor, "query @athena(explain: true, statistics: true) { logs { id } }"));

        Assert.True(athena!.Value.TryGetProperty("explain", out _));
        Assert.Equal(1, athena.Value.GetProperty("queries").GetInt32());
    }

    // ---- a response in parts (GQL-11)

    private sealed class GatedRunner : IAthenaQueryRunner
    {
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            if (statement.Sql.StartsWith("SELECT count(*)", StringComparison.Ordinal))
            {
                await Gate.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);

                return new AthenaResultSet(["_col0"], [["5"]], new AthenaQueryStatistics("q-count", 10, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false));
            }

            return new AthenaResultSet(["id"], [["1"], ["2"]], new AthenaQueryStatistics("q-page", 1024, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false));
        }
    }

    private static async Task<(string Opening, string Later)> PartsAsync(IRequestExecutor executor, string query, GatedRunner runner, ClaimsPrincipal? user = null)
    {
        var request = OperationRequestBuilder.New().SetDocument(query);

        if (user is not null)
        {
            request.SetGlobalState("ClaimsPrincipal", user);
        }

        await using var result = await executor.ExecuteAsync(request.Build()).WaitAsync(TimeSpan.FromSeconds(30));
        var stream = Assert.IsAssignableFrom<IResponseStream>(result);
        await using var parts = stream.ReadResultsAsync().GetAsyncEnumerator();

        Assert.True(await parts.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)));
        var first = parts.Current.ToJson();

        runner.Gate.TrySetResult();
        var rest = new StringBuilder();

        while (await parts.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)))
        {
            rest.AppendLine(parts.Current.ToJson());
        }

        return (first, rest.ToString());
    }

    private static async Task<IRequestExecutor> DeferredAsync(GatedRunner runner, Func<AthenaStatisticsRequest, bool>? rule, bool flag = false)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddAthenaGateway(o => o.IncludeStatisticsInExtensions = flag)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaDefer()
            .AddAthenaDirective(o => o.Statistics = true);

        if (rule is not null)
        {
            builder.AddAthenaStatistics(rule);
        }

        return await TestGateway.BuildAsync(builder);
    }

    private const string Deferred = "{ orders { nodes { id } ... @defer { totalCount } } }";

    [Fact]
    public async Task Where_the_rule_shows_them_the_statistics_of_a_response_in_parts_come_with_the_last_part()
    {
        var runner = new GatedRunner();
        var executor = await DeferredAsync(runner, request => request.ClientAsked);

        var (first, rest) = await PartsAsync(executor, "query @athena(statistics: true) " + Deferred, runner);

        Assert.DoesNotContain("\"athena\"", first);
        Assert.Matches("(?s)\"athena\".*\"queries\": 2", rest);
        Assert.Equal(1, Regex_Count(rest, "\"athena\": {"));
    }

    [Fact]
    public async Task Where_the_rule_refuses_no_part_of_a_response_in_parts_has_them_though_the_client_asked_and_the_flag_is_on()
    {
        var runner = new GatedRunner();
        var executor = await DeferredAsync(runner, request => request.User?.IsInRole("admin") == true, flag: true);

        var (first, rest) = await PartsAsync(executor, "query @athena(statistics: true) " + Deferred, runner, s_reader);

        Assert.Contains("\"nodes\"", first);
        Assert.Contains("\"totalCount\": 5", rest);
        Assert.DoesNotContain("\"athena\"", first + rest);
    }

    [Fact]
    public async Task A_rule_decides_for_a_response_in_parts_by_the_user_of_the_request()
    {
        var runner = new GatedRunner();
        var executor = await DeferredAsync(runner, request => request.User?.IsInRole("admin") == true);

        var (_, rest) = await PartsAsync(executor, Deferred, runner, s_admin);

        Assert.Matches("(?s)\"athena\".*\"queries\": 2", rest);
    }

    private static int Regex_Count(string text, string value)
        => System.Text.RegularExpressions.Regex.Matches(text, System.Text.RegularExpressions.Regex.Escape(value)).Count;

    // ---- batches of operations and of variables

    [Fact]
    public async Task Each_operation_of_a_batch_is_decided_for_itself()
    {
        var asked = new List<bool>();
        var executor = await BuildAsync(request =>
        {
            asked.Add(request.ClientAsked);
            return request.ClientAsked;
        });
        using var batch = new OperationRequestBatch(
            [
                OperationRequestBuilder.New().SetDocument("query A @athena(statistics: true) { logs { id } }").Build(),
                OperationRequestBuilder.New().SetDocument("query B { logs { id } }").Build(),
                OperationRequestBuilder.New().SetDocument("query C @athena(statistics: true) { logs { id } }").Build()
            ],
            null,
            null,
            null);

        var parts = new List<JsonElement>();

        await foreach (var part in Assert.IsAssignableFrom<IResponseStream>(await executor.ExecuteBatchAsync(batch)).ReadResultsAsync())
        {
            parts.Add(JsonDocument.Parse(part.ToJson()).RootElement.Clone());
        }

        Assert.Equal([true, false, true], asked);
        Assert.Equal([0, 1, 2], parts.Select(p => p.GetProperty("requestIndex").GetInt32()));
        Assert.NotNull(Athena(parts[0]));
        Assert.Null(Athena(parts[1]));
        // The operations of an HTTP request share its scope, and so its budget: the numbers are those of the request so far.
        Assert.Equal(1, Athena(parts[0])!.Value.GetProperty("queries").GetInt32());
        Assert.Equal(3, Athena(parts[2])!.Value.GetProperty("queries").GetInt32());
    }

    [Theory]
    [InlineData(new[] { true, true }, true)]
    [InlineData(new[] { true, false }, false)]
    [InlineData(new[] { false, false }, false)]
    [InlineData(new[] { true }, true)]
    public async Task A_batch_of_variables_asks_when_every_set_of_values_asks(bool[] sets, bool asked)
    {
        var seen = new List<bool>();
        var executor = await BuildAsync(request =>
        {
            seen.Add(request.ClientAsked);
            return true;
        });
        var request = OperationRequestBuilder.New()
            .SetDocument("query ($stats: Boolean) @athena(statistics: $stats) { logs { id } }")
            .SetVariableValues([.. sets.Select(value => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["stats"] = value })])
            .Build();

        var result = await executor.ExecuteAsync(request);

        Assert.Equal([asked], seen);

        // The results of a batch of variables carry no statistics, with a rule as without one; a single set is an ordinary result.
        if (result is OperationResultBatch batch)
        {
            Assert.Equal(sets.Length, batch.Results.Count);
            Assert.All(batch.Results.OfType<OperationResult>(), r => Assert.DoesNotContain("athena", r.ToJson()));
        }
        else
        {
            Assert.Single(sets);
            AssertShown(JsonDocument.Parse(result.ToJson()).RootElement);
        }
    }

    [Fact]
    public async Task A_variable_that_a_set_of_values_leaves_out_does_not_ask()
    {
        var seen = new List<bool>();
        var executor = await BuildAsync(request =>
        {
            seen.Add(request.ClientAsked);
            return true;
        });
        var request = OperationRequestBuilder.New()
            .SetDocument("query ($stats: Boolean) @athena(statistics: $stats) { logs { id } }")
            .SetVariableValues(
            [
                new Dictionary<string, object?> { ["stats"] = true },
                new Dictionary<string, object?>()
            ])
            .Build();

        await executor.ExecuteAsync(request);

        Assert.Equal([false], seen);
    }

    // ---- persisted operations: the stored document asks, the client sends its id

    private sealed class Storage(string id, string text) : IOperationDocumentStorage
    {
        public ValueTask<IOperationDocument?> TryReadAsync(OperationDocumentId documentId, CancellationToken cancellationToken)
            => ValueTask.FromResult<IOperationDocument?>(documentId.Value == id ? new OperationDocumentSourceText(text) : null);

        public ValueTask SaveAsync(OperationDocumentId documentId, IOperationDocument document, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    private async Task<JsonElement> PersistedAsync(IRequestExecutor executor, string id, ClaimsPrincipal? user = null)
    {
        var request = OperationRequestBuilder.New().SetDocumentId(new OperationDocumentId(id));

        if (user is not null)
        {
            request.SetGlobalState("ClaimsPrincipal", user);
        }

        return JsonDocument.Parse((await executor.ExecuteAsync(request.Build())).ToJson()).RootElement.Clone();
    }

    [Fact]
    public async Task A_persisted_operation_asks_with_its_stored_document_and_the_rule_still_decides()
    {
        var executor = await BuildAsync(
            request => request.ClientAsked && request.User?.IsInRole("admin") == true,
            schema: b =>
            {
                b.UsePersistedOperationPipeline();
                b.ConfigureSchemaServices(s =>
                {
                    s.AddSingleton<IOperationDocumentStorage>(new CompositeStorage(
                        new Storage("asks", "query Stored @athena(statistics: true) { logs { id } }"),
                        new Storage("silent", "query Quiet { logs { id } }")));
                });
            });

        AssertShown(await PersistedAsync(executor, "asks", s_admin));
        AssertNotShown(await PersistedAsync(executor, "asks", s_reader));
        AssertNotShown(await PersistedAsync(executor, "silent", s_admin));
    }

    private sealed class CompositeStorage(params IOperationDocumentStorage[] storages) : IOperationDocumentStorage
    {
        public async ValueTask<IOperationDocument?> TryReadAsync(OperationDocumentId documentId, CancellationToken cancellationToken)
        {
            foreach (var storage in storages)
            {
                if (await storage.TryReadAsync(documentId, cancellationToken) is { } document)
                {
                    return document;
                }
            }

            return null;
        }

        public ValueTask SaveAsync(OperationDocumentId documentId, IOperationDocument document, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    // ---- over HTTP: the user and the environment of a real host

    private async Task<JsonElement> PostAsync(string environment, Func<AthenaStatisticsRequest, bool> rule, string query, string? role)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });

        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IAthenaQueryRunner>(_runner);
        builder.Services.AddAthenaGateway();
        builder.Services
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaDirective(o => o.Statistics = true)
            .AddAthenaStatistics(rule);

        await using var app = builder.Build();

        // The application has some authentication; this one reads the role from a header.
        app.Use((context, next) =>
        {
            if (context.Request.Headers.TryGetValue("X-Role", out var value))
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, value.ToString())], "test"));
            }

            return next();
        });
        app.MapGraphQL();
        await app.StartAsync();

        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql") { Content = JsonContent.Create(new { query }) };

            if (role is not null)
            {
                request.Headers.Add("X-Role", role);
            }

            using var response = await http.SendAsync(request);

            return JsonDocument.Parse(await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(30))).RootElement.Clone();
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData("Development", null, true)]
    [InlineData("Production", null, false)]
    [InlineData("Production", "admin", true)]
    [InlineData("Production", "reader", false)]
    public async Task Over_http_the_rule_sees_the_environment_of_the_host_and_the_user_of_the_request(string environment, string? role, bool shown)
    {
        var response = await PostAsync(
            environment,
            request => request.Environment?.IsDevelopment() == true || request.User?.IsInRole("admin") == true,
            "query @athena(statistics: true) { logs { id } }",
            role);

        Assert.False(response.TryGetProperty("errors", out var errors), errors.ToString());
        Assert.Equal(shown, Athena(response) is not null);
    }

    private sealed class LogCapture : ILoggerProvider
    {
        private readonly List<Line> _lines = [];

        public IReadOnlyList<Line> Lines
        {
            get
            {
                lock (_lines)
                {
                    return [.. _lines];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        public sealed record Line(string Category, LogLevel Level, string Message, Exception? Exception);

        private sealed class Logger(LogCapture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner._lines)
                {
                    owner._lines.Add(new Line(category, logLevel, formatter(state, exception), exception));
                }
            }
        }
    }
}

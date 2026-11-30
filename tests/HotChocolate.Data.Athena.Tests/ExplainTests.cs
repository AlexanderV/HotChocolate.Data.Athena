using System.Security.Claims;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// GQL-14: the statements and plans of a request, and a run that sends nothing.
public class ExplainTests
{
    public class Order
    {
        public int Id { get; set; }

        public string? Customer { get; set; }
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UsePaging(IncludeTotalCount = true)]
        public Task<Connection<Order>> GetPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Order>("orders").ToConnectionAsync(context, cancellationToken);

        [UseAthenaAggregation<Order>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetStats(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(cancellationToken);

        public async Task<int> FactoryCount([Service] IAthenaQueryFactory factory, CancellationToken cancellationToken)
            => await factory.Query<Order>("orders").CountAsync(cancellationToken);

        public async Task<string> Job(IResolverContext context, CancellationToken cancellationToken)
            => await context.AthenaQuery<Order>("orders").StartJobAsync(cancellationToken);
    }

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("EXPLAIN", StringComparison.Ordinal)
            ? new AthenaResultSet(["Query Plan"], [["Query Plan"], ["Fragment 0"], ["  TableScan[orders]"]])
            : sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
                ? new AthenaResultSet(["_col0"], [["3"]])
                : new AthenaResultSet(["id"], [["1"]], new AthenaQueryStatistics("q-1", 100, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false))
    };

    private async Task<JsonElement> RunAsync(
        string query,
        AthenaExplainAccess access = AthenaExplainAccess.Plan,
        Action<IServiceCollection>? services = null,
        Action<AthenaOptions>? configure = null,
        IReadOnlyDictionary<string, object?>? variables = null,
        string? role = "developer")
    {
        var collection = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(configure)
            .AddAthenaExplain(request => request.User?.IsInRole("developer") == true ? access : AthenaExplainAccess.None);
        services?.Invoke(collection);

        var executor = await TestGateway.BuildAsync(collection
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaDirective(o =>
            {
                o.Explain = true;
                o.DryRun = true;
            }));

        var request = OperationRequestBuilder.New().SetDocument(query);

        if (variables is not null)
        {
            request.SetVariableValues(variables);
        }

        if (role is not null)
        {
            request.SetGlobalState(
                "ClaimsPrincipal",
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test")));
        }

        var text = (await executor.ExecuteAsync(request.Build())).ToJson();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static JsonElement[] Explained(JsonElement response)
        => [.. response.GetProperty("extensions").GetProperty("athena").GetProperty("explain").EnumerateArray()];

    private static string Sql(JsonElement statement) => statement.GetProperty("sql").GetString()!;

    [Fact]
    public async Task The_statements_and_their_plans_come_with_the_response()
    {
        var response = await RunAsync("query @athena(explain: true) { orders(where: { customer: { eq: \"acme\" } }) { id } }");

        var statement = Assert.Single(Explained(response));

        Assert.Equal("SELECT \"id\" FROM \"orders\" WHERE \"customer\" = 'acme' LIMIT 100", Sql(statement));
        Assert.Equal("orders", statement.GetProperty("field").GetString());
        Assert.True(statement.GetProperty("executed").GetBoolean());
        Assert.Equal("q-1", statement.GetProperty("queryExecutionId").GetString());
        Assert.Equal("Fragment 0\n  TableScan[orders]", statement.GetProperty("plan").GetString());
        Assert.Equal(1, response.GetProperty("data").GetProperty("orders")[0].GetProperty("id").GetInt32());
        Assert.Contains("EXPLAIN SELECT \"id\" FROM \"orders\" WHERE \"customer\" = 'acme' LIMIT 100", _runner.Statements);
        // The statistics were not asked for.
        Assert.False(response.GetProperty("extensions").GetProperty("athena").TryGetProperty("queries", out _));
    }

    // The engine binds no parameters inside of EXPLAIN.
    [Fact]
    public async Task The_plan_of_a_statement_with_parameters_is_asked_for_with_the_values()
    {
        var response = await RunAsync(
            "query @athena(explain: true) { orders(where: { customer: { eq: \"acme\" } }) { id } }",
            configure: o => o.UseExecutionParameters = true);

        var statement = Assert.Single(Explained(response));

        Assert.Contains("\"customer\" = ?", Sql(statement));
        Assert.Equal("'acme'", statement.GetProperty("parameters")[0].GetString());
        Assert.Equal("EXPLAIN SELECT \"id\" FROM \"orders\" WHERE \"customer\" = 'acme' LIMIT 100", _runner.Statements[0]);
        Assert.Equal(["'acme'"], _runner.Parameters);
    }

    [Fact]
    public async Task Without_the_directive_there_is_nothing_of_it()
    {
        var response = await RunAsync("{ orders { id } }");

        Assert.False(response.TryGetProperty("extensions", out _));
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task A_dry_run_sends_nothing_and_returns_no_rows()
    {
        var response = await RunAsync(
            "query @athena(dryRun: true) { orders { id } pages(first: 2) { totalCount nodes { id } } stats { count } factoryCount }");

        Assert.False(response.TryGetProperty("errors", out var errors), errors.ToString());
        Assert.Empty(_runner.Statements);

        var data = response.GetProperty("data");
        Assert.Equal(0, data.GetProperty("orders").GetArrayLength());
        Assert.Equal(0, data.GetProperty("pages").GetProperty("totalCount").GetInt32());
        Assert.Equal(0, data.GetProperty("factoryCount").GetInt32());

        var statements = Explained(response);
        Assert.Equal(5, statements.Length);
        Assert.All(statements, s => Assert.False(s.GetProperty("executed").GetBoolean()));
        Assert.All(statements, s => Assert.False(s.TryGetProperty("plan", out _)));
    }

    // The queries of the factory know about the directive although they have no field to read it from.
    [Fact]
    public async Task A_dry_run_of_a_request_with_the_factory_only_sends_nothing_either()
    {
        var response = await RunAsync(
            "query($dry: Boolean!) @athena(dryRun: $dry) { factoryCount }",
            variables: new Dictionary<string, object?> { ["dry"] = true });

        Assert.Empty(_runner.Statements);
        Assert.Equal("SELECT count(*) FROM \"orders\"", Sql(Assert.Single(Explained(response))));
    }

    [Fact]
    public async Task A_dry_run_can_ask_for_the_plans()
    {
        var response = await RunAsync("query @athena(dryRun: true, explain: true) { orders { id } }");

        Assert.True(Assert.Single(Explained(response)).TryGetProperty("plan", out _));
        Assert.StartsWith("EXPLAIN SELECT", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task With_statements_only_the_values_are_hidden_and_there_is_no_plan()
    {
        var response = await RunAsync(
            "query @athena(explain: true) { orders(where: { customer: { eq: \"acme\" } }) { id } }",
            AthenaExplainAccess.Statements);

        var statement = Assert.Single(Explained(response));

        Assert.DoesNotContain("acme", Sql(statement));
        Assert.Contains("\"customer\" = ?", Sql(statement));
        Assert.False(statement.TryGetProperty("plan", out _));
        Assert.Single(_runner.Statements);
    }

    [Theory]
    [InlineData("query @athena(explain: true) { orders { id } }", "customer")]
    [InlineData("query @athena(dryRun: true) { orders { id } }", "customer")]
    [InlineData("query @athena(dryRun: true) { factoryCount }", "customer")]
    [InlineData("query @athena(dryRun: true) { orders { id } }", null)]
    public async Task A_request_that_may_not_see_them_is_refused_and_sends_nothing(string query, string? role)
    {
        var response = await RunAsync(query, role: role);

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, response.GetProperty("errors").ToString());
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_server_can_ask_for_a_dry_run_itself()
    {
        var response = await RunAsync("{ orders { id } }", services: s => s.AddSingleton<IAthenaRequestLimitsProvider>(new DryRun()));

        Assert.Empty(_runner.Statements);
        Assert.Single(Explained(response));
    }

    private sealed class DryRun : IAthenaRequestLimitsProvider
    {
        public AthenaRequestLimits? GetLimits(IResolverContext context) => new() { DryRun = true };
    }

    [Fact]
    public async Task A_query_that_is_started_for_later_has_no_dry_run()
    {
        var response = await RunAsync(
            "query @athena(dryRun: true) { job }",
            configure: o => o.CursorSigningKey = new byte[32]);

        Assert.Contains("A dry run is not available", response.GetProperty("errors").ToString());
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_statements_come_with_the_statistics_when_both_are_on()
    {
        var response = await RunAsync("query @athena(explain: true) { orders { id } }", configure: o => o.IncludeStatisticsInExtensions = true);
        var athena = response.GetProperty("extensions").GetProperty("athena");

        // The plan is a query of Athena too.
        Assert.Equal(2, athena.GetProperty("queries").GetInt32());
        Assert.Single(athena.GetProperty("explain").EnumerateArray());
    }
}

using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-26
public class ClientArgumentPolicyTests
{
    private const string Moment = "\"2024-01-15T12:30:00Z\"";

    private static readonly DateTimeOffset s_now = new(2024, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeRunner _runner = new();

    // ---- the arguments that exist

    [Theory]
    [InlineData("skipOnly(skip: 5) { id }", """SELECT "id" FROM "orders" ORDER BY "id" ASC OFFSET 5 LIMIT 100""")]
    [InlineData("takeOnly(take: 5) { id }", """SELECT "id" FROM "orders" LIMIT 5""")]
    [InlineData($"momentOnly(asOf: {Moment}) {{ id }}", """SELECT "id" FROM "orders" FOR TIMESTAMP AS OF TIMESTAMP '2024-01-15 12:30:00.000 UTC' LIMIT 100""")]
    [InlineData("versionOnly(asOfVersion: 7) { id }", """SELECT "id" FROM "orders" FOR VERSION AS OF 7 LIMIT 100""")]
    public async Task Every_argument_can_be_enabled_on_its_own(string field, string expected)
    {
        var json = await ExecuteAsync($"{{ {field} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal(expected, _runner.Sql);
    }

    [Theory]
    [InlineData("skipOnly(take: 5) { id }")]
    [InlineData("takeOnly(skip: 5) { id }")]
    [InlineData($"momentOnly(asOfVersion: 7) {{ id }}")]
    [InlineData($"versionOnly(asOf: {Moment}) {{ id }}")]
    public async Task An_argument_that_was_not_enabled_does_not_exist(string field)
    {
        var json = await ExecuteAsync($"{{ {field} }}");

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- permission

    [Theory]
    [InlineData("skip: 1", "skip")]
    [InlineData("take: 1", "take")]
    [InlineData("distinct: true", "distinct")]
    // Even the value that changes nothing: the argument itself is what is not allowed.
    [InlineData("distinct: false", "distinct")]
    [InlineData($"asOf: {Moment}", "asOf")]
    [InlineData("asOfVersion: 7", "asOfVersion")]
    [InlineData("sample: 5", "sample")]
    public async Task An_argument_the_server_switched_off_is_refused(string argument, string name)
    {
        var json = await ExecuteAsync($"{{ closed({argument}) {{ id }} }}");

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Contains($"The argument `{name}` is not allowed here.", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task An_explicit_null_is_the_same_as_no_argument()
    {
        var json = await ExecuteAsync("{ closed(skip: null, take: null, distinct: null, asOf: null, asOfVersion: null, sample: null) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_field_without_the_argument_in_the_query_runs()
    {
        var json = await ExecuteAsync("{ closed { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_layers_decide_in_the_order_of_API_20()
    {
        // global: off
        var json = await ExecuteAsync("{ history(sample: 5) { id } }", o => o.Arguments.AllowSample = false);
        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);

        // the entity allows it again
        json = await ExecuteAsync("{ history(sample: 5) { id } }", o =>
        {
            o.Arguments.AllowSample = false;
            o.Entities["Order"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowSample = true } };
        });
        Assert.DoesNotContain("errors", json);

        // the field takes it away once more
        json = await ExecuteAsync("{ history(sample: 5) { id } }", o =>
        {
            o.Entities["Order"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowSample = true } };
            o.Fields["Query.history"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowSample = false } };
        });
        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);

        // the attribute of the field allows what the global options switched off
        json = await ExecuteAsync("{ reopened(sample: 5) { id } }", o => o.Arguments.AllowSample = false);
        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task What_the_server_sets_itself_is_not_checked_against_the_policy()
    {
        var json = await ExecuteAsync("{ sampledByServer(sample: 5) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" TABLESAMPLE BERNOULLI (50) LIMIT 100""", _runner.Sql);
    }

    // ---- defaults

    [Theory]
    [InlineData("deduped { id }", """SELECT DISTINCT "id" FROM "orders" LIMIT 100""")]
    [InlineData("deduped(distinct: true) { id }", """SELECT DISTINCT "id" FROM "orders" LIMIT 100""")]
    [InlineData("deduped(distinct: false) { id }", """SELECT "id" FROM "orders" LIMIT 100""")]
    public async Task Distinct_can_be_the_default(string field, string expected)
    {
        await ExecuteAsync($"{{ {field} }}");

        Assert.Equal(expected, _runner.Sql);
    }

    [Fact]
    public async Task The_default_is_for_the_fields_that_have_the_argument()
    {
        await ExecuteAsync("{ history { id } }", o => o.Arguments.DefaultDistinct = true);
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 100""", _runner.Sql);

        await ExecuteAsync("{ orders { id } }", o => o.Arguments.DefaultDistinct = true);
        Assert.Equal("""SELECT DISTINCT "id" FROM "orders" LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData("sampled { id }", """SELECT "id" FROM "orders" TABLESAMPLE BERNOULLI (5) LIMIT 100""")]
    [InlineData("sampled(sample: 8) { id }", """SELECT "id" FROM "orders" TABLESAMPLE BERNOULLI (8) LIMIT 100""")]
    public async Task A_sample_can_be_the_default_and_the_client_replaces_it(string field, string expected)
    {
        await ExecuteAsync($"{{ {field} }}");

        Assert.Equal(expected, _runner.Sql);
    }

    [Fact]
    public async Task A_default_is_lifted_by_a_narrower_layer()
    {
        await ExecuteAsync("{ sampled { id } }", o => o.Fields["Query.sampled"] = new AthenaSettings
        {
            Arguments = new AthenaArgumentPolicy { DefaultSample = 0 }
        });

        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_default_of_take_is_the_default_limit_of_the_layers()
    {
        await ExecuteAsync("{ takeOnly { id } }", o => o.Fields["Query.takeOnly"] = new AthenaSettings { DefaultLimit = 7 });

        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 7""", _runner.Sql);
    }

    // ---- bounds of the sample

    [Theory]
    [InlineData("sample: 0.5", "`sample` has to be at least 1 percent.")]
    [InlineData("sample: 10.5", "`sample` has to be at most 10 percent.")]
    public async Task A_sample_out_of_the_bounds_is_refused(string argument, string message)
    {
        var json = await ExecuteAsync($"{{ sampled({argument}) {{ id }} }}");

        Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, json);
        Assert.Contains(message, json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("1", "(1)")]
    [InlineData("10", "(10)")]
    public async Task The_bounds_themselves_are_allowed(string sample, string expected)
    {
        await ExecuteAsync($"{{ sampled(sample: {sample}) {{ id }} }}");

        Assert.Contains($"TABLESAMPLE BERNOULLI {expected}", _runner.Sql);
    }

    [Fact]
    public async Task A_bound_is_lifted_by_a_narrower_layer()
    {
        var json = await ExecuteAsync("{ sampled(sample: 50) { id } }", o => o.Fields["Query.sampled"] = new AthenaSettings
        {
            Arguments = new AthenaArgumentPolicy { MaxSample = AthenaArgumentPolicy.WholeTable, MinSample = 0 }
        });

        Assert.DoesNotContain("errors", json);
        Assert.Contains("TABLESAMPLE BERNOULLI (50)", _runner.Sql);
    }

    [Fact]
    public async Task The_limits_of_the_value_itself_stay()
    {
        var json = await ExecuteAsync("{ history(sample: 0) { id } }", o => o.Arguments.MaxSample = 10);

        Assert.Contains("`sample` has to be within (0, 100] percent.", json);
    }

    // ---- bounds of time travel

    [Theory]
    [InlineData("\"2024-06-01T00:00:00Z\"", true)]
    // exactly as far back as allowed
    [InlineData("\"2024-05-16T12:00:00Z\"", true)]
    [InlineData("\"2024-05-16T11:59:59Z\"", false)]
    [InlineData("\"2024-01-01T00:00:00Z\"", false)]
    public async Task asOf_cannot_reach_further_back_than_the_age_limit(string moment, bool allowed)
    {
        var json = await ExecuteAsync($"{{ recent(asOf: {moment}) {{ id }} }}");

        if (allowed)
        {
            Assert.DoesNotContain("errors", json);
        }
        else
        {
            Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, json);
            Assert.Contains("`asOf` cannot be more than 30 day(s) in the past.", json);
            Assert.Empty(_runner.Statements);
        }
    }

    [Theory]
    [InlineData("\"2024-01-01T00:00:00Z\"", true)]
    [InlineData("\"2023-12-31T23:59:59Z\"", false)]
    public async Task asOf_cannot_be_earlier_than_the_earliest_moment(string moment, bool allowed)
    {
        var json = await ExecuteAsync($"{{ since(asOf: {moment}) {{ id }} }}");

        if (allowed)
        {
            Assert.DoesNotContain("errors", json);
        }
        else
        {
            Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, json);
            Assert.Contains("`asOf` cannot be earlier than 2024-01-01 00:00:00 UTC.", json);
        }
    }

    [Theory]
    [InlineData("recent")]
    [InlineData("since")]
    public async Task A_snapshot_has_no_time_so_it_is_refused_while_the_time_is_limited(string field)
    {
        var json = await ExecuteAsync($"{{ {field}(asOfVersion: 7) {{ id }} }}");

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Contains("a snapshot has no known time", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_time_limit_is_lifted_by_a_narrower_layer()
    {
        var json = await ExecuteAsync(
            "{ recent(asOfVersion: 7) { id } }",
            o => o.Fields["Query.recent"] = new AthenaSettings
            {
                Arguments = new AthenaArgumentPolicy { MaxAsOfAge = Timeout.InfiniteTimeSpan }
            });

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" FOR VERSION AS OF 7 LIMIT 100""", _runner.Sql);

        json = await ExecuteAsync(
            "{ since(asOf: \"2020-01-01T00:00:00Z\") { id } }",
            o => o.Fields["Query.since"] = new AthenaSettings
            {
                Arguments = new AthenaArgumentPolicy { MinAsOf = DateTimeOffset.MinValue }
            });

        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task A_snapshot_stays_available_without_a_time_limit()
    {
        var json = await ExecuteAsync("{ versions(asOfVersion: 7) { id } }");

        Assert.DoesNotContain("errors", json);
    }

    // ---- where the policy comes from

    [Fact]
    public async Task The_policy_is_read_from_the_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Athena:Arguments:AllowSkip"] = "false",
                ["Athena:Entities:Order:Arguments:MaxAsOfAge"] = "30.00:00:00",
                ["Athena:Fields:Query.since:Arguments:MinAsOf"] = "2024-03-01T00:00:00Z",
                ["Athena:Fields:Query.sampled:Arguments:MaxSample"] = "20",
                ["Athena:Fields:Query.sampled:Arguments:DefaultSample"] = "2"
            })
            .Build();

        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner).AddSingleton<TimeProvider>(new Clock());
        services.Configure<AthenaOptions>(configuration.GetSection("Athena"));

        var executor = await TestGateway.BuildAsync(services.AddAthenaGateway().AddGraphQLServer().AddQueryType<Query>().AddAthenaFiltering());

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, (await executor.ExecuteAsync("{ skipOnly(skip: 1) { id } }")).ToJson());
        Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, (await executor.ExecuteAsync("{ versions(asOf: \"2024-01-01T00:00:00Z\") { id } }")).ToJson());
        Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, (await executor.ExecuteAsync("{ since(asOf: \"2024-02-01T00:00:00Z\") { id } }")).ToJson());

        // The attribute of the field gave 1 … 10, the configuration of the field comes after it.
        await executor.ExecuteAsync("{ sampled { id } }");
        Assert.Contains("TABLESAMPLE BERNOULLI (2)", _runner.Sql);
        Assert.DoesNotContain("errors", (await executor.ExecuteAsync("{ sampled(sample: 20) { id } }")).ToJson());
    }

    [Fact]
    public async Task The_policy_can_be_set_in_code_at_startup()
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .ConfigureAthenaField("Query.skipOnly", s => s.Arguments.AllowSkip = false)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering());

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, (await executor.ExecuteAsync("{ skipOnly(skip: 1) { id } }")).ToJson());
    }

    [Fact]
    public void The_attribute_reads_the_time_in_iso_form()
    {
        var attribute = new AthenaSettingsAttribute { MinAsOf = "2024-01-01", MaxAsOfAgeDays = 1.5 };

        Assert.Equal(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), attribute.Settings.Arguments.MinAsOf);
        Assert.Equal(TimeSpan.FromHours(36), attribute.Settings.Arguments.MaxAsOfAge);

        attribute.MaxAsOfAgeDays = -1;

        Assert.Equal(Timeout.InfiniteTimeSpan, attribute.Settings.Arguments.MaxAsOfAge);
    }

    [Fact]
    public async Task A_layer_does_not_leak_into_the_other_fields()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            o => o.Fields["Query.skipOnly"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowSkip = false } });

        // The layers are written into a copy of the options for every query.
        for (var i = 0; i < 2; i++)
        {
            Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, (await executor.ExecuteAsync("{ skipOnly(skip: 1) { id } }")).ToJson());
            Assert.DoesNotContain("errors", (await executor.ExecuteAsync("{ orders(skip: 1) { id } }")).ToJson());
        }
    }

    // ---- mistakes of the server

    [Theory]
    [InlineData(20, 10, "MinSample (20) is bigger than MaxSample (10)")]
    [InlineData(-1, 10, "MinSample is a percentage between 0 and 100, not -1")]
    [InlineData(1, 101, "MaxSample is a percentage between 0 and 100, not 101")]
    public async Task A_policy_no_client_could_satisfy_is_a_mistake_of_the_server(double min, double max, string message)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            o => o.Fields["Query.history"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { MinSample = min, MaxSample = max } });

        var result = await executor.ExecuteAsync("{ history(sample: 5) { id } }");
        // DX-01: the options are checked when they are first read, the start of a host fails on them.
        var exception = Assert.IsType<Microsoft.Extensions.Options.OptionsValidationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains(message, exception.Message);
        Assert.Contains("Fields[\"Query.history\"].Arguments", exception.Message);
        Assert.Empty(_runner.Statements);
    }

    // An attribute is not seen at the start: its policy is checked by the query.
    [Fact]
    public async Task A_policy_of_an_attribute_no_client_could_satisfy_fails_the_query()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        var result = await executor.ExecuteAsync("{ impossible(sample: 5) { id } }");
        var exception = Assert.IsType<InvalidOperationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains("MinSample (20) is bigger than MaxSample (10)", exception.Message);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_negative_age_limit_is_a_mistake_of_the_server()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            o => o.Arguments.MaxAsOfAge = TimeSpan.FromDays(-1));

        var result = await executor.ExecuteAsync("{ orders { id } }");
        var exception = Assert.IsType<Microsoft.Extensions.Options.OptionsValidationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains("MaxAsOfAge has to be positive", exception.Message);
    }

    [Fact]
    public async Task The_policy_cannot_be_changed_after_the_arguments_were_read()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        var result = await executor.ExecuteAsync("{ late(sample: 5) { id } }");
        var exception = Assert.IsType<InvalidOperationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains("Set it in [AthenaSettings]", exception.Message);
        Assert.Empty(_runner.Statements);

        // A field without those arguments has nothing that was read.
        Assert.DoesNotContain("errors", (await executor.ExecuteAsync("{ lateWithoutArguments { id } }")).ToJson());

        // Other settings are not affected.
        Assert.DoesNotContain("errors", (await executor.ExecuteAsync("{ lateLimit(sample: 5) { id } }")).ToJson());
        Assert.EndsWith("LIMIT 3", _runner.Sql);
    }

    // ---- relations

    [Fact]
    public async Task A_relation_field_has_its_policy_too()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"")
                ? new AthenaResultSet(["id"], [["A"]])
                : new AthenaResultSet(["id", "zone", "athena_rn"], [["l-1", "A", "1"]])
        };

        var json = await TestGateway.ExecuteAsync<Query>("{ zones { logs(take: 1) { id } } }", runner);

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Contains("The argument `take` is not allowed here.", json);
        Assert.DoesNotContain(runner.Statements, sql => sql.Contains("\"logs\""));

        // skip is allowed on that field, take is not asked for.
        json = await TestGateway.ExecuteAsync<Query>("{ zones { logs(skip: 1) { id } } }", runner);

        Assert.DoesNotContain("errors", json);
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        _runner.Statements.Clear();

        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configure,
            builder => builder.Services.AddSingleton<TimeProvider>(new Clock()));

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => s_now;
    }

    public class Query
    {
        [UseAthenaArguments]
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.TimeTravel | AthenaArguments.Sample)]
        public IExecutable<Order> GetHistory(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Skip)]
        public IExecutable<Order> GetSkipOnly(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Take)]
        public IExecutable<Order> GetTakeOnly(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.AsOf)]
        public IExecutable<Order> GetMomentOnly(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.AsOfVersion)]
        public IExecutable<Order> GetVersionOnly(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Distinct | AthenaArguments.TimeTravel | AthenaArguments.Sample)]
        [AthenaSettings(AllowSkip = false, AllowTake = false, AllowDistinct = false, AllowAsOf = false, AllowAsOfVersion = false, AllowSample = false)]
        public IExecutable<Order> GetClosed(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sample)]
        [AthenaSettings(AllowSample = true)]
        public IExecutable<Order> GetReopened(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Distinct)]
        [AthenaSettings(DefaultDistinct = true)]
        public IExecutable<Order> GetDeduped(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sample)]
        [AthenaSettings(MinSample = 20, MaxSample = 10)]
        public IExecutable<Order> GetImpossible(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sample)]
        [AthenaSettings(MinSample = 1, MaxSample = 10, DefaultSample = 5)]
        public IExecutable<Order> GetSampled(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sample)]
        [AthenaSettings(MaxSample = 10)]
        public IExecutable<Order> GetSampledByServer(IResolverContext context) => context.AthenaQuery<Order>("orders").Sample(50);

        [UseAthenaArguments(AthenaArguments.TimeTravel)]
        [AthenaSettings(MaxAsOfAgeDays = 30)]
        public IExecutable<Order> GetRecent(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.TimeTravel)]
        [AthenaSettings(MinAsOf = "2024-01-01")]
        public IExecutable<Order> GetSince(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.TimeTravel)]
        public IExecutable<Order> GetVersions(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sample)]
        public IExecutable<Order> GetLate(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithSettings(s => s.Arguments.AllowSample = false);

        public IExecutable<Order> GetLateWithoutArguments(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithSettings(s => s.Arguments.AllowSample = false);

        [UseAthenaArguments(AthenaArguments.Sample)]
        public IExecutable<Order> GetLateLimit(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithSettings(s => s.DefaultLimit = 3);

        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public string? Customer { get; set; }
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), AllowFullScan = true)]
        [UseAthenaArguments(AthenaArguments.Paging)]
        [AthenaSettings(AllowTake = false)]
        public List<Log> Logs { get; set; } = [];
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }
    }
}

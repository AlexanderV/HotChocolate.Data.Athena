using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-20
public class SettingsLayerTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("\"zones\"")
            ? new AthenaResultSet(["id"], [["z-1"]])
            : new AthenaResultSet(["id"], [["e-1"]])
    };

    // ---- the order of the layers

    [Theory]
    // global
    [InlineData("{ plain { id } }", """SELECT "id" FROM "plain" LIMIT 100""")]
    // the attribute of the entity
    [InlineData("{ orders { id } }", """SELECT "id" FROM "orders" LIMIT 20""")]
    // the attribute of the field wins over the entity
    [InlineData("{ ordersForExport { id } }", """SELECT "id" FROM "orders" LIMIT 5000""")]
    // the code of the resolver wins over the attribute of the field
    [InlineData("{ ordersInCode { id } }", """SELECT "id" FROM "orders" LIMIT 7""")]
    public async Task The_narrower_layer_wins(string query, string expected)
    {
        var json = await ExecuteAsync(query);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(expected, _runner.Sql);
    }

    [Fact]
    public async Task A_layer_may_raise_a_limit_above_the_global_one()
    {
        await ExecuteAsync("{ ordersForExport(take: 4000) { id } }");
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 4000""", _runner.Sql);

        // The entity lowers it for its other fields.
        await ExecuteAsync("{ orders(take: 4000) { id } }");
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 50""", _runner.Sql);
    }

    [Fact]
    public async Task The_configuration_comes_after_the_attribute_of_the_same_level()
    {
        await ExecuteAsync("{ orders { id } }", o => o.Entities["Order"] = new AthenaSettings { DefaultLimit = 30 });
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 30""", _runner.Sql);

        // The field attribute is narrower than the configuration of the entity.
        await ExecuteAsync("{ ordersForExport { id } }", o => o.Entities["Order"] = new AthenaSettings { DefaultLimit = 30 });
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 5000""", _runner.Sql);

        await ExecuteAsync("{ ordersForExport { id } }", o => o.Fields["Query.ordersForExport"] = new AthenaSettings { DefaultLimit = 60 });
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 60""", _runner.Sql);

        // The code of the resolver is the last word.
        await ExecuteAsync("{ ordersInCode { id } }", o => o.Fields["Query.ordersInCode"] = new AthenaSettings { DefaultLimit = 60 });
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 7""", _runner.Sql);
    }

    [Fact]
    public async Task An_entity_is_found_by_its_full_name_too()
    {
        await ExecuteAsync("{ plain { id } }", o => o.Entities[typeof(Plain).FullName!] = new AthenaSettings { DefaultLimit = 3 });

        Assert.Equal("""SELECT "id" FROM "plain" LIMIT 3""", _runner.Sql);
    }

    [Fact]
    public async Task What_a_layer_does_not_set_comes_from_the_layer_before()
    {
        // The field sets the limits only; the offset limit comes from the entity.
        var json = await ExecuteAsync("{ ordersForExport(skip: 600) { id } }");
        Assert.Contains(AthenaErrorCodes.OffsetTooLarge, json);
        Assert.Contains("must not exceed 500", json);

        json = await ExecuteAsync("{ plain(skip: 600) { id } }");
        Assert.False(json.Contains("\"errors\""), json);
    }

    [Fact]
    public async Task The_global_options_are_not_changed_by_a_layer()
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner).AddAthenaGateway().BuildServiceProvider();
        var factory = services.GetRequiredService<IAthenaQueryFactory>();

        await factory.Query<Order>("orders").ToListAsync();
        await factory.Query<Plain>("plain").ToListAsync();

        Assert.Equal("""SELECT "id" FROM "plain" LIMIT 100""", _runner.Sql);
        Assert.Equal(100, services.GetRequiredService<IOptions<AthenaOptions>>().Value.DefaultLimit);
    }

    // ---- every setting

    [Fact]
    public async Task The_partition_check_can_be_lifted_for_an_entity()
    {
        var json = await ExecuteAsync("{ logs { id } }");
        Assert.False(json.Contains("\"errors\""), json);

        json = await ExecuteAsync("{ strictLogs { id } }");
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
    }

    [Fact]
    public async Task The_offset_limit_can_be_lifted()
    {
        var json = await ExecuteAsync("{ logs(skip: 1000000) { id } }");

        Assert.False(json.Contains("\"errors\""), json);
        Assert.EndsWith("OFFSET 1000000 LIMIT 100", _runner.Sql);
    }

    [Fact]
    public async Task The_statement_carries_the_settings_of_its_layers()
    {
        await ExecuteAsync("{ reports { id } }", o =>
        {
            o.WorkGroup = "primary";
            o.TotalTimeout = TimeSpan.FromSeconds(30);
            o.CacheDuration = TimeSpan.FromMinutes(1);
        });

        var statement = _runner.LastStatement!;

        Assert.Equal("reports", statement.WorkGroup);
        Assert.Equal(TimeSpan.FromMinutes(10), statement.Timeout);
        Assert.Equal(TimeSpan.FromMinutes(8), statement.QueryTimeout);
        Assert.Equal(0, statement.MaxRetries);
        Assert.Equal(TimeSpan.Zero, statement.CacheDuration);
        Assert.Equal(TimeSpan.FromMinutes(60), statement.ResultReuseMaxAge);
        Assert.Equal(["?"], [statement.Sql[statement.Sql.IndexOf('?')..][..1]]);
        Assert.Equal(["'x'"], statement.Parameters);
    }

    [Fact]
    public async Task Without_layers_the_statement_carries_the_global_settings()
    {
        await ExecuteAsync("{ plain { id } }", o =>
        {
            o.WorkGroup = "primary";
            o.TotalTimeout = TimeSpan.FromSeconds(30);
        });

        var statement = _runner.LastStatement!;

        Assert.Equal("primary", statement.WorkGroup);
        Assert.Equal(TimeSpan.FromSeconds(30), statement.Timeout);
        Assert.Equal(TimeSpan.FromMinutes(2), statement.QueryTimeout);
        Assert.Null(statement.CacheDuration);
    }

    [Theory]
    // WithTimeout narrows the timeout of the layers ...
    [InlineData("{ reportsFast { id } }", 5)]
    // ... and does not raise it.
    [InlineData("{ reportsSlow { id } }", 600)]
    public async Task WithTimeout_is_the_shorter_of_the_two(string query, int seconds)
    {
        await ExecuteAsync(query);

        Assert.Equal(TimeSpan.FromSeconds(seconds), _runner.LastStatement!.Timeout);
    }

    [Fact]
    public async Task The_total_timeout_can_be_lifted()
    {
        await ExecuteAsync("{ logs { id } }", o => o.TotalTimeout = TimeSpan.FromSeconds(30));

        Assert.Equal(Timeout.InfiniteTimeSpan, _runner.LastStatement!.Timeout);
    }

    [Fact]
    public async Task The_filter_limits_of_an_entity_apply_and_the_field_attribute_narrows_them()
    {
        const string twoValues = """(where: { id: { in: ["a", "b"] } }) { id } }""";

        // Order allows one value in a list.
        Assert.Contains(AthenaErrorCodes.FilterTooComplex, await ExecuteAsync("{ orders" + twoValues));
        Assert.DoesNotContain("\"errors\"", await ExecuteAsync("{ plain" + twoValues));

        // [AthenaFilterLimits] on the field is still the last word for the filter.
        Assert.DoesNotContain("\"errors\"", await ExecuteAsync("{ ordersWithLists" + twoValues));
    }

    [Fact]
    public async Task Factory_queries_use_the_settings_of_the_entity()
    {
        var factory = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.Entities["Plain"] = new AthenaSettings { WorkGroup = "adhoc", MaxLimit = 5 })
            .BuildServiceProvider()
            .GetRequiredService<IAthenaQueryFactory>();

        await factory.Query<Order>("orders").ToListAsync();
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 20""", _runner.Sql);

        await factory.Query<Plain>("plain").Take(50).ToListAsync();
        Assert.Equal("""SELECT "id" FROM "plain" LIMIT 5""", _runner.Sql);
        Assert.Equal("adhoc", _runner.LastStatement!.WorkGroup);
    }

    [Fact]
    public async Task Aggregations_and_relations_use_the_layers()
    {
        await ExecuteAsync("{ ordersAggregate(groupBy: [ID]) { count } }");
        Assert.EndsWith("LIMIT 20", _runner.Sql);

        await ExecuteAsync("{ ordersAggregateInCode(groupBy: [ID]) { count } }");
        Assert.EndsWith("LIMIT 9", _runner.Sql);

        // The batch of a relation is limited by MaxLimit of the child entity: 50 for Order.
        await ExecuteAsync("{ zones { orders { id } } }");
        Assert.Contains(_runner.Statements, sql => sql.Contains("\"orders\"") && sql.EndsWith("LIMIT 51"));

        // The relation field has a layer of its own.
        await ExecuteAsync("{ zones { manyOrders { id } } }");
        Assert.Contains(_runner.Statements, sql => sql.Contains("\"orders\"") && sql.EndsWith("LIMIT 301"));
    }

    [Fact]
    public async Task Layers_can_be_set_in_code_at_startup()
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .ConfigureAthenaEntity<Plain>(s => s.DefaultLimit = 4)
            .ConfigureAthenaEntity<Plain>(s => s.WorkGroup = "adhoc")
            .ConfigureAthenaField("Query.orders", s => s.DefaultLimit = 6)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering());

        await executor.ExecuteAsync("{ plain { id } }");
        Assert.Equal("""SELECT "id" FROM "plain" LIMIT 4""", _runner.Sql);
        Assert.Equal("adhoc", _runner.LastStatement!.WorkGroup);

        await executor.ExecuteAsync("{ orders { id } }");
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 6""", _runner.Sql);
    }

    [Fact]
    public async Task The_handling_of_values_can_differ_per_entity()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "amount"], [["m-1", null]]) };
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(runner).AddAthenaGateway().BuildServiceProvider();
        var factory = services.GetRequiredService<IAthenaQueryFactory>();

        Assert.Equal(0, Assert.Single(await factory.Query<Lenient>("m").ToListAsync()).Amount);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(async () => await factory.Query<Strict>("m").ToListAsync());
        Assert.Equal(AthenaErrorCodes.NullValue, exception.Errors[0].Code);
    }

    [Fact]
    public async Task The_layers_are_read_from_the_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Athena:DefaultLimit"] = "10",
                ["Athena:Entities:Plain:DefaultLimit"] = "11",
                ["Athena:Entities:Plain:TotalTimeout"] = "00:05:00",
                ["Athena:Entities:Plain:RequirePartitionFilter"] = "false",
                ["Athena:Fields:Query.ordersForExport:MaxLimit"] = "12"
            })
            .Build();

        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        services.Configure<AthenaOptions>(configuration.GetSection("Athena"));

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering());

        await executor.ExecuteAsync("{ plain { id } }");
        Assert.Equal("""SELECT "id" FROM "plain" LIMIT 11""", _runner.Sql);
        Assert.Equal(TimeSpan.FromMinutes(5), _runner.LastStatement!.Timeout);

        await executor.ExecuteAsync("{ ordersForExport { id } }");
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 12""", _runner.Sql);

        await executor.ExecuteAsync("{ zones { id } }");
        Assert.Equal("""SELECT "id" FROM "zones" LIMIT 10""", _runner.Sql);
    }

    // ---- the runners honor what the statement carries

    [Fact]
    public async Task The_runner_uses_the_result_reuse_of_the_statement()
    {
        var athena = Athena();
        var runner = new AthenaQueryRunner(athena, Options.Create(new AthenaOptions { ResultReuseMaxAge = TimeSpan.FromMinutes(5) }));

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { ResultReuseMaxAge = TimeSpan.FromMinutes(60) });
        await runner.ExecuteAsync(new AthenaStatement("SELECT 2", []) { ResultReuseMaxAge = TimeSpan.Zero });
        await runner.ExecuteAsync("SELECT 3");

        await athena.Received(1).StartQueryExecutionAsync(
            Arg.Is<StartQueryExecutionRequest>(r =>
                r.QueryString == "SELECT 1" && r.ResultReuseConfiguration.ResultReuseByAgeConfiguration.MaxAgeInMinutes == 60),
            Arg.Any<CancellationToken>());
        await athena.Received(1).StartQueryExecutionAsync(
            Arg.Is<StartQueryExecutionRequest>(r => r.QueryString == "SELECT 2" && r.ResultReuseConfiguration == null),
            Arg.Any<CancellationToken>());
        await athena.Received(1).StartQueryExecutionAsync(
            Arg.Is<StartQueryExecutionRequest>(r =>
                r.QueryString == "SELECT 3" && r.ResultReuseConfiguration.ResultReuseByAgeConfiguration.MaxAgeInMinutes == 5),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_runner_uses_the_query_timeout_and_the_retries_of_the_statement()
    {
        var athena = Athena(QueryExecutionState.RUNNING);
        var runner = new AthenaQueryRunner(athena, Options.Create(new AthenaOptions { PollInterval = TimeSpan.FromMilliseconds(1) }));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { QueryTimeout = TimeSpan.FromMilliseconds(20) }));

        Assert.Equal(AthenaErrorCodes.QueryTimeout, exception.Errors[0].Code);
        Assert.Contains("00:00:00.02", exception.Errors[0].Message);

        athena = Athena(QueryExecutionState.FAILED, retryable: true);
        runner = new AthenaQueryRunner(athena, Options.Create(new AthenaOptions { RetryDelay = TimeSpan.FromMilliseconds(1) }));

        await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { MaxRetries = 1 }));
        await athena.Received(2).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_cache_keeps_a_result_as_long_as_the_statement_says()
    {
        var caching = new CachingAthenaQueryRunner(_runner, Options.Create(new AthenaOptions()));
        var cached = new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromMinutes(1) };

        await caching.ExecuteAsync(cached);
        Assert.True((await caching.ExecuteAsync(cached)).FromCache);

        // The same statement from a field that turned the cache off runs again.
        Assert.False((await caching.ExecuteAsync(cached with { CacheDuration = TimeSpan.Zero })).FromCache);
        Assert.False((await caching.ExecuteAsync("SELECT 1")).FromCache);
        Assert.Equal(3, _runner.Statements.Count);
    }

    [Fact]
    public async Task A_statement_can_turn_the_global_cache_off()
    {
        var caching = new CachingAthenaQueryRunner(_runner, Options.Create(new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) }));

        await caching.ExecuteAsync("SELECT 1");
        Assert.True((await caching.ExecuteAsync("SELECT 1")).FromCache);

        var fresh = new AthenaStatement("SELECT 2", []) { CacheDuration = TimeSpan.Zero };

        await caching.ExecuteAsync(fresh);
        Assert.False((await caching.ExecuteAsync(fresh)).FromCache);
    }

    private static IAmazonAthena Athena(QueryExecutionState? state = null, bool retryable = false)
    {
        var athena = Substitute.For<IAmazonAthena>();

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus
                    {
                        State = state ?? QueryExecutionState.SUCCEEDED,
                        AthenaError = retryable ? new AthenaError { Retryable = true } : null
                    }
                }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());

        return athena;
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseAthenaArguments]
        [UseFiltering]
        public IExecutable<Plain> GetPlain(IResolverContext context) => context.AthenaQuery<Plain>("plain");

        [UseAthenaArguments]
        [UseFiltering]
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments]
        [AthenaSettings(DefaultLimit = 5000, MaxLimit = 5000)]
        public IExecutable<Order> GetOrdersForExport(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [AthenaSettings(DefaultLimit = 5000, MaxLimit = 5000)]
        public IExecutable<Order> GetOrdersInCode(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithSettings(s => s.DefaultLimit = 7);

        [UseFiltering]
        [AthenaFilterLimits(MaxListSize = 10)]
        public IExecutable<Order> GetOrdersWithLists(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments]
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");

        [AthenaSettings(RequirePartitionFilter = true)]
        public IExecutable<Log> GetStrictLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");

        public IExecutable<Report> GetReports(IResolverContext context)
            => context.AthenaQuery<Report>("reports").Where(r => r.Id, "x");

        public IExecutable<Report> GetReportsFast(IResolverContext context)
            => context.AthenaQuery<Report>("reports").WithTimeout(TimeSpan.FromSeconds(5));

        public IExecutable<Report> GetReportsSlow(IResolverContext context)
            => context.AthenaQuery<Report>("reports").WithTimeout(TimeSpan.FromHours(1));

        [UseAthenaAggregation<Order>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetOrdersAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);

        [UseAthenaAggregation<Order>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetOrdersAggregateInCode(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").WithSettings(s => s.DefaultLimit = 9).ExecuteAsync(ct);

        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class Plain
    {
        public string Id { get; set; } = string.Empty;
    }

    [AthenaSettings(DefaultLimit = 20, MaxLimit = 50, MaxOffset = 500, MaxFilterListSize = 1)]
    public class Order
    {
        public string Id { get; set; } = string.Empty;
    }

    [AthenaSettings(
        RequirePartitionFilter = false,
        MaxOffset = AthenaSettingsAttribute.Unlimited,
        TotalTimeoutSeconds = -1)]
    public class Log
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }
    }

    [AthenaSettings(
        WorkGroup = "reports",
        TotalTimeoutSeconds = 600,
        QueryTimeoutSeconds = 480,
        MaxRetries = 0,
        CacheSeconds = 0,
        ResultReuseMinutes = 60,
        UseExecutionParameters = true)]
    public class Report
    {
        public string Id { get; set; } = string.Empty;
    }

    [AthenaSettings(NullHandling = AthenaNullHandling.UseDefault)]
    public class Lenient
    {
        public string Id { get; set; } = string.Empty;

        public int Amount { get; set; }
    }

    public class Strict
    {
        public string Id { get; set; } = string.Empty;

        public int Amount { get; set; }
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("orders", nameof(Id), nameof(Order.Id))]
        public List<Order> Orders { get; set; } = [];

        [AthenaRelation("orders", nameof(Id), nameof(Order.Id))]
        [AthenaSettings(MaxLimit = 300)]
        public List<Order> ManyOrders { get; set; } = [];
    }
}

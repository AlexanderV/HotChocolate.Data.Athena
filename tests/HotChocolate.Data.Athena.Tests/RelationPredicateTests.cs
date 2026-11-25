using System.Diagnostics;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-29
public class RelationPredicateTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("FROM \"logs\"") && !sql.Contains("EXISTS")
            ? new AthenaResultSet(["id", "zone"], [["l-1", "A"]])
            : sql.Contains("FROM \"zones\"")
                ? new AthenaResultSet(["id", "keeperid"], [["A", "k-1"], ["B", null]])
                : new AthenaResultSet(["id", "name"], [["k-1", "Olena"]])
    };

    [Fact]
    public async Task The_condition_of_the_server_holds_for_the_batch_of_the_relation()
    {
        await ExecuteAsync("{ zones { id logs { id } } }");

        Assert.Contains(
            """SELECT "id", "zone" FROM "logs" WHERE ("deleted" = false) AND "zone" IN ('A', 'B') LIMIT 1001""",
            _runner.Statements);
    }

    [Fact]
    public async Task It_holds_for_the_rows_that_are_counted_by_parent()
    {
        await ExecuteAsync("{ zones { id limitedLogs(take: 1) { id } } }");

        Assert.Contains(
            "WHERE (\"deleted\" = false) AND \"zone\" IN ('A', 'B')",
            _runner.Statements.Single(sql => sql.Contains("athena_rn")));
    }

    [Fact]
    public async Task It_holds_inside_of_the_subquery_of_a_filter_by_the_relation()
    {
        await ExecuteAsync("{ zones(where: { logs: { any: true } }) { id } }");

        Assert.Contains(
            """EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND ("deleted" = false))""",
            _runner.Sql);
    }

    [Fact]
    public async Task It_holds_inside_of_a_join()
    {
        await ExecuteAsync("{ zones { id keeper { name } } }");

        Assert.Contains("""FROM "keepers" WHERE ("retired" = false)""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_condition_that_is_no_expression_fails_the_schema()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<WrongQuery>(_runner));

        Assert.Contains("is not a single SQL expression", ex.ToString());
    }

    // ---- the window of the batch

    [Fact]
    public async Task The_window_of_the_batch_is_a_setting_of_the_relation()
    {
        // The global window is three seconds, the relation starts its query at once.
        var watch = Stopwatch.StartNew();

        await ExecuteAsync("{ zones { id fastLogs { id } } }", o => o.RelationBatchWindow = TimeSpan.FromSeconds(3));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"The relation waited for the global window: {watch.Elapsed}.");
    }

    [Fact]
    public void The_window_is_in_every_layer_and_is_not_negative()
    {
        var options = new AthenaOptions();

        new AthenaSettings { RelationBatchWindow = TimeSpan.FromMilliseconds(5) }.ApplyTo(options);

        Assert.Equal(TimeSpan.FromMilliseconds(5), options.RelationBatchWindow);

        var attribute = new AthenaSettingsAttribute { RelationBatchWindowMilliseconds = 7 };

        Assert.Equal(7, attribute.RelationBatchWindowMilliseconds);

        var invalid = new AthenaOptions();
        invalid.Entities["Zone"] = new AthenaSettings { RelationBatchWindow = TimeSpan.FromMilliseconds(-1) };

        Assert.True(new AthenaOptionsValidator().Validate(null, invalid).Failed);
    }

    // ---- support

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o =>
            {
                o.RelationBatchWindow = TimeSpan.FromMilliseconds(100);
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());

        var json = (await executor.ExecuteAsync(query)).ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class WrongQuery
    {
        public IExecutable<Wrong> GetWrong(IResolverContext context) => context.AthenaQuery<Wrong>("wrong");
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        public string? KeeperId { get; set; }

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), Predicate = "\"deleted\" = false")]
        public List<Log> Logs { get; set; } = [];

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), Predicate = "\"deleted\" = false")]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public List<Log> LimitedLogs { get; set; } = [];

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id), Join = true, Predicate = "\"retired\" = false")]
        public Keeper? Keeper { get; set; }

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        [AthenaSettings(RelationBatchWindowMilliseconds = 0)]
        public List<Log> FastLogs { get; set; } = [];
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;
    }

    public class Keeper
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }
    }

    public class Wrong
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), Predicate = "\"deleted\" = = false")]
        public List<Log> Logs { get; set; } = [];
    }
}

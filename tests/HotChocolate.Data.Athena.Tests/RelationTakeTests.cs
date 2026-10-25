using HotChocolate.Resolvers;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena.Tests;

// SRC-03
public class RelationTakeTests
{
    private const string Zones = """WHERE "zone" IN ('A', 'B')""";

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("\"zones\"")
            ? new AthenaResultSet(["id", "day"], [["A", "2024-01-15"], ["B", "2024-01-15"]])
            : new AthenaResultSet(
                ["id", "species", "zone", "day", "athena_rn"],
                [["l-1", "lion", "A", "2024-01-15", "1"], ["l-7", "owl", "B", "2024-01-15", "1"], ["l-2", "puma", "A", "2024-01-15", "2"]])
    };

    [Fact]
    public async Task Take_limits_the_rows_of_each_parent_in_one_query()
    {
        var json = await ExecuteAsync("{ zones { id logs(order: [{ id: DESC }], take: 3) { species } } }");

        Assert.Equal(
            $"""SELECT * FROM (SELECT "species", "zone", row_number() OVER (PARTITION BY "zone" ORDER BY "id" DESC) AS "athena_rn" FROM "logs" {Zones}) WHERE "athena_rn" <= 3 ORDER BY "athena_rn" LIMIT 1001""",
            Assert.Single(_runner.Statements, sql => sql.Contains("\"logs\"")));

        // The rows come back numbered within their parents; each parent gets its own in their order.
        Assert.Contains("""{"id":"A","logs":[{"species":"lion"},{"species":"puma"}]}""", Compact(json));
        Assert.Contains("""{"id":"B","logs":[{"species":"owl"}]}""", Compact(json));
    }

    [Fact]
    public async Task Skip_skips_the_first_rows_of_each_parent()
    {
        await ExecuteAsync("{ zones { logs(order: [{ species: ASC }], skip: 2, take: 3) { id } } }");

        Assert.Contains("""WHERE "athena_rn" > 2 AND "athena_rn" <= 5 ORDER BY "athena_rn" LIMIT 1001""", LogsSql());

        await ExecuteAsync("{ zones { logs(order: [{ species: ASC }], skip: 2) { id } } }");

        Assert.Contains("""WHERE "athena_rn" > 2 ORDER BY "athena_rn" LIMIT 1001""", LogsSql());
    }

    [Fact]
    public async Task Without_an_order_the_rows_are_counted_by_the_id()
    {
        await ExecuteAsync("{ zones { logs(take: 1) { species } } }");

        Assert.Contains("""row_number() OVER (PARTITION BY "zone" ORDER BY "id" ASC) AS "athena_rn" """.TrimEnd(), LogsSql());

        // An entity without an Id leaves the choice of the rows to the engine.
        await ExecuteAsync("{ zones { notes(take: 1) { text } } }");

        Assert.Contains("""row_number() OVER (PARTITION BY "zone") AS "athena_rn" """.TrimEnd(), _runner.Statements.Last(sql => sql.Contains("\"notes\"")));
    }

    [Fact]
    public async Task Without_skip_and_take_the_query_is_the_batch_as_before()
    {
        await ExecuteAsync("{ zones { logs { species } } }");

        Assert.Equal($"""SELECT "species", "zone" FROM "logs" {Zones} LIMIT 1001""", LogsSql());
    }

    [Theory]
    [InlineData("", "<= 2")]
    [InlineData("(take: 10)", "<= 2")]
    [InlineData("(take: 1)", "<= 1")]
    [InlineData("(skip: 1, take: 10)", "> 1 AND \"athena_rn\" <= 3")]
    public async Task The_server_limit_per_parent_is_never_exceeded(string arguments, string bound)
    {
        await ExecuteAsync($"{{ zones {{ topLogs{arguments} {{ species }} }} }}");

        Assert.Contains($"WHERE \"athena_rn\" {bound} ORDER BY \"athena_rn\"", LogsSql());
    }

    [Fact]
    public async Task Take_is_not_more_than_the_largest_limit()
    {
        await ExecuteAsync("{ zones { logs(take: 5000) { species } } }");

        Assert.Contains("""WHERE "athena_rn" <= 1000 ORDER BY "athena_rn" LIMIT 1001""", LogsSql());
    }

    [Fact]
    public async Task Distinct_rows_are_numbered_after_they_are_made_distinct()
    {
        await ExecuteAsync("{ zones { logs(distinct: true, order: [{ species: ASC }], take: 2) { species } } }");

        Assert.Equal(
            $"""SELECT * FROM (SELECT *, row_number() OVER (PARTITION BY "zone" ORDER BY "species" ASC) AS "athena_rn" FROM (SELECT DISTINCT "species", "zone" FROM "logs" {Zones})) WHERE "athena_rn" <= 2 ORDER BY "athena_rn" LIMIT 1001""",
            LogsSql());
    }

    [Fact]
    public async Task A_relation_loaded_from_partitions_counts_the_rows_of_each_key_and_partition()
    {
        await ExecuteAsync("{ zones { dailyLogs(take: 2) { species } } }");

        Assert.Contains("""row_number() OVER (PARTITION BY "zone", "day" ORDER BY "id" ASC)""", LogsSql());
    }

    [Fact]
    public async Task A_negative_take_is_refused()
    {
        var json = await ExecuteAsync("{ zones { logs(take: -1) { species } } }");

        Assert.Contains("`take` must not be negative", json);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("\"logs\""));
    }

    [Theory]
    [InlineData(typeof(PagedToOneQuery), "reads one row: it cannot have the arguments `skip` and `take`")]
    [InlineData(typeof(LimitedToOneQuery), "reads one row: MaxPerParent has no meaning there")]
    [InlineData(typeof(NegativeLimitQuery), "MaxPerParent of the relation `NegativeZone.Logs` must not be negative")]
    public async Task A_limit_that_cannot_apply_fails_the_schema(Type query, string message)
    {
        var create = typeof(TestGateway).GetMethod(nameof(TestGateway.CreateExecutorAsync))!.MakeGenericMethod(query);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => (Task)create.Invoke(null, [new FakeRunner(), null, null])!);

        Assert.Contains(message, exception.Message);
    }

    private string LogsSql() => _runner.Statements.Last(sql => sql.Contains("\"logs\""));

    private static string Compact(string json) => json.Replace(" ", "").Replace("\n", "");

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        if (!query.Contains("-1"))
        {
            Assert.DoesNotContain("errors", json);
        }

        return json;
    }

    public class Query
    {
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        public string? Day { get; set; }

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), AllowFullScan = true)]
        [UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Distinct)]
        [UseSorting]
        public List<Log> Logs { get; set; } = [];

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), MaxPerParent = 2)]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public List<Log> TopLogs { get; set; } = [];

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), ParentPartition = nameof(Day), ChildPartition = nameof(Log.Day))]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public List<Log> DailyLogs { get; set; } = [];

        [AthenaRelation("notes", nameof(Id), nameof(Note.Zone))]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public List<Note> Notes { get; set; } = [];
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string? Species { get; set; }

        public string? Zone { get; set; }

        public string? Day { get; set; }
    }

    public class Note
    {
        public string? Text { get; set; }

        public string? Zone { get; set; }
    }

    public class PagedToOneQuery
    {
        public IExecutable<PagedZone> GetZones(IResolverContext context) => context.AthenaQuery<PagedZone>("zones");
    }

    [GraphQLName("Zone")]
    public class PagedZone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public Log? FirstLog { get; set; }
    }

    public class LimitedToOneQuery
    {
        public IExecutable<LimitedZone> GetZones(IResolverContext context) => context.AthenaQuery<LimitedZone>("zones");
    }

    [GraphQLName("Zone")]
    public class LimitedZone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), MaxPerParent = 1)]
        public Log? FirstLog { get; set; }
    }

    public class NegativeLimitQuery
    {
        public IExecutable<NegativeZone> GetZones(IResolverContext context) => context.AthenaQuery<NegativeZone>("zones");
    }

    public class NegativeZone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), MaxPerParent = -1)]
        public List<Log> Logs { get; set; } = [];
    }
}

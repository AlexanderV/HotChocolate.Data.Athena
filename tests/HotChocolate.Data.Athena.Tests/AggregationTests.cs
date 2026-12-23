using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena.Tests;

public class AggregationTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*) FROM (")
            ? new AthenaResultSet(["_col0"], [["2"]])
            : new AthenaResultSet(["species", "count", "avgage"], [["lion", "3", "4.5"], ["zebra", "1", null]])
    };

    [Fact]
    public async Task Groups_filters_and_sorts()
    {
        var json = await ExecuteAsync(
            """{ speciesStats(where: { zone: { eq: "A" } }, order: [{ count: DESC }]) { species count avgAge } }""");

        Assert.Equal(
            """
            SELECT "species" AS "species", count(*) AS "count", avg("age") AS "avgage" FROM "logs" WHERE "zone" = 'A' GROUP BY "species" ORDER BY "count" DESC LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"species\": \"lion\"", json);
        Assert.Contains("\"count\": 3", json);
        Assert.Contains("\"avgAge\": 4.5", json);
        Assert.Contains("\"avgAge\": null", json);
    }

    [Fact]
    public async Task Computes_an_aggregate_that_is_only_sorted_by()
    {
        await ExecuteAsync("{ speciesStats(order: [{ maxAge: DESC }]) { species zones } }");

        Assert.Equal(
            """
            SELECT "species" AS "species", max("age") AS "maxage", count(DISTINCT "zone") AS "zones" FROM "logs" GROUP BY "species" ORDER BY "maxage" DESC LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Totals_have_no_group_by()
    {
        await ExecuteAsync("{ totals { count sumAge minAge } }");

        Assert.Equal(
            """SELECT count(*) AS "count", sum("age") AS "sumage", min("age") AS "minage" FROM "logs" LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Groups_can_be_paged_and_counted()
    {
        var json = await ExecuteAsync("{ pagedStats(skip: 1, take: 1) { items { species count } totalCount } }");

        Assert.Equal(
            [
                """SELECT "species" AS "species", count(*) AS "count" FROM "logs" GROUP BY "species" ORDER BY "species" ASC OFFSET 1 LIMIT 2""",
                """SELECT count(*) FROM (SELECT 1 FROM "logs" GROUP BY "species")"""
            ],
            _runner.Statements.Order());
        Assert.Contains("\"totalCount\": 2", json);
    }

    [Fact]
    public async Task Partition_check_uses_the_source_table()
    {
        var json = await TestGateway.ExecuteAsync<Query>("{ dailyStats { count } }", _runner);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);

        await ExecuteAsync("""{ dailyStats(where: { day: { eq: "2024-01-15" } }) { day count } }""");

        Assert.Equal(
            """SELECT "day" AS "day", count(*) AS "count" FROM "events" WHERE "day" = '2024-01-15' GROUP BY "day" LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Server_predicates_restrict_the_source_rows()
    {
        await ExecuteAsync("""{ tenantStats(where: { zone: { eq: "A" } }) { count } }""");

        Assert.Equal(
            """
            SELECT count(*) AS "count" FROM "logs" WHERE "species" = 'lion' AND "zone" IN ('A', 'B') AND "zone" = 'A' LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Distinct_rows_are_selected_and_counted()
    {
        await ExecuteAsync("{ distinctLogs(take: 5) { items { species zone } totalCount } }");

        Assert.Equal(
            [
                """SELECT DISTINCT "species", "zone" FROM "logs" ORDER BY "species" ASC, "zone" ASC LIMIT 6""",
                """SELECT count(*) FROM (SELECT DISTINCT "species", "zone" FROM "logs")"""
            ],
            _runner.Statements.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Having_approximate_aggregates_and_rollup()
    {
        await ExecuteAsync("{ advancedStats(minCount: 2) { zone species count visitors medianAge } }");

        Assert.Equal(
            """
            SELECT "zone" AS "zone", "species" AS "species", count(*) AS "count", approx_distinct("id") AS "visitors", approx_percentile("age", 0.5) AS "medianage" FROM "logs" GROUP BY ROLLUP ("zone", "species") HAVING count(*) > 2 AND max("age") <= 30 LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Having_applies_to_aggregates_that_are_not_selected_and_to_the_count()
    {
        await ExecuteAsync("{ advancedPages(minCount: 5) { items { zone } totalCount } }");

        Assert.Equal(
            [
                """SELECT "zone" AS "zone", "species" AS "species" FROM "logs" GROUP BY CUBE ("zone", "species") HAVING count(*) > 5 ORDER BY "zone" ASC, "species" ASC LIMIT 11""",
                """SELECT count(*) FROM (SELECT 1 FROM "logs" GROUP BY CUBE ("zone", "species") HAVING count(*) > 5)"""
            ],
            _runner.Statements.Order(StringComparer.Ordinal));
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    public class Query
    {
        [UseFiltering(typeof(AnimalLog))]
        [UseSorting]
        public IExecutable<SpeciesStats> GetSpeciesStats(IResolverContext context)
            => context.AthenaAggregate<AnimalLog, SpeciesStats>("logs", Configure);

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<SpeciesStats>> GetPagedStats(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregate<AnimalLog, SpeciesStats>("logs", Configure).ToCollectionSegmentAsync(context, ct);

        [UseFiltering(typeof(AnimalLog))]
        public IExecutable<Totals> GetTenantStats(IResolverContext context)
            => context.AthenaAggregate<AnimalLog, Totals>("logs", g => g
                .Where(l => l.Species, "lion")
                .WhereIn(l => l.Zone, ["A", "B"])
                .Count(t => t.Count));

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<AnimalLog>> GetDistinctLogs(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<AnimalLog>("logs").Distinct().ToCollectionSegmentAsync(context, ct);

        public IExecutable<AdvancedStats> GetAdvancedStats(IResolverContext context, int minCount)
            => context.AthenaAggregate<AnimalLog, AdvancedStats>("logs", g => g
                .Key(s => s.Zone, l => l.Zone)
                .Key(s => s.Species, l => l.Species)
                .Count(s => s.Count)
                .ApproxDistinct(s => s.Visitors, l => l.Id)
                .ApproxPercentile(s => s.MedianAge, l => l.Age, 0.5)
                .Max(s => s.MaxAge, l => l.Age)
                .Having(s => s.Count, AthenaComparison.GreaterThan, minCount)
                .Having(s => s.MaxAge, AthenaComparison.LessThanOrEqual, 30)
                .Rollup());

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<AdvancedStats>> GetAdvancedPages(IResolverContext context, int minCount, CancellationToken ct)
            => context.AthenaAggregate<AnimalLog, AdvancedStats>("logs", g => g
                .Key(s => s.Zone, l => l.Zone)
                .Key(s => s.Species, l => l.Species)
                .Count(s => s.Count)
                .Having(s => s.Count, AthenaComparison.GreaterThan, minCount)
                .Cube()).ToCollectionSegmentAsync(context, ct);

        public IExecutable<Totals> GetTotals(IResolverContext context)
            => context.AthenaAggregate<AnimalLog, Totals>("logs", g => g
                .Count(t => t.Count)
                .Sum(t => t.SumAge, l => l.Age)
                .Min(t => t.MinAge, l => l.Age));

        [UseFiltering(typeof(Event))]
        public IExecutable<DayStats> GetDailyStats(IResolverContext context)
            => context.AthenaAggregate<Event, DayStats>("events", g => g
                .Key(s => s.Day, e => e.Day)
                .Count(s => s.Count));

        private static void Configure(AthenaAggregateBuilder<AnimalLog, SpeciesStats> g)
            => g.Key(s => s.Species, l => l.Species)
                .Count(s => s.Count)
                .Avg(s => s.AvgAge, l => l.Age)
                .Max(s => s.MaxAge, l => l.Age)
                .CountDistinct(s => s.Zones, l => l.Zone);
    }

    public class AnimalLog
    {
        public string Id { get; set; } = string.Empty;

        public string? Species { get; set; }

        public string? Zone { get; set; }

        public int Age { get; set; }
    }

    public class SpeciesStats
    {
        public string? Species { get; set; }

        public long Count { get; set; }

        public double? AvgAge { get; set; }

        public int? MaxAge { get; set; }

        public long Zones { get; set; }
    }

    public class AdvancedStats
    {
        public string? Zone { get; set; }

        public string? Species { get; set; }

        public long Count { get; set; }

        public long Visitors { get; set; }

        public double? MedianAge { get; set; }

        public int? MaxAge { get; set; }
    }

    public class Totals
    {
        public long Count { get; set; }

        public long? SumAge { get; set; }

        public int? MinAge { get; set; }
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }
    }

    public class DayStats
    {
        public string? Day { get; set; }

        public long Count { get; set; }
    }
}

using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// AGG-10
public class LatestRowsTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*) FROM (")
            ? new AthenaResultSet(["_col0"], [["2"]])
            : new AthenaResultSet(["region", "count", "total"], [["eu", "2", "32"], ["us", "1", "40"]])
    };

    [Fact]
    public async Task Only_the_newest_row_of_every_key_is_aggregated()
    {
        await ExecuteAsync("{ currentStats { region count total } }");

        Assert.Equal(
            """
            SELECT "region" AS "region", count(*) AS "count", sum("amount") AS "total" FROM (SELECT * FROM (SELECT *, row_number() OVER (PARTITION BY "id" ORDER BY "version" DESC) AS "athena_latest" FROM "changes" WHERE "tenant" = 'a') WHERE "athena_latest" = 1 AND "op" <> 'delete') GROUP BY "region" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task The_filter_of_the_client_chooses_the_rows_to_pick_from()
    {
        await ExecuteAsync("""{ currentStats(where: { status: { eq: "open" } }) { region count } }""");

        Assert.Contains(
            """FROM "changes" WHERE "tenant" = 'a' AND "status" = 'open') WHERE "athena_latest" = 1 AND "op" <> 'delete')""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_composite_key_and_a_tie_break_are_part_of_the_window()
    {
        await ExecuteAsync("{ compositeStats { count } }");

        Assert.Equal(
            """
            SELECT count(*) AS "count" FROM (SELECT * FROM (SELECT *, row_number() OVER (PARTITION BY "id", "tenant" ORDER BY "version" ASC, "amount" DESC) AS "athena_latest" FROM "changes") WHERE "athena_latest" = 1) LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task The_groups_are_counted_over_the_same_rows()
    {
        await ExecuteAsync("{ pagedStats { items { region } totalCount } }");

        Assert.Equal(
            "SELECT count(*) FROM (SELECT 1 FROM (SELECT * FROM (SELECT *, row_number() OVER (PARTITION BY \"id\" ORDER BY \"version\" DESC) AS \"athena_latest\" FROM \"changes\") WHERE \"athena_latest\" = 1) GROUP BY \"region\")",
            _runner.Statements.Single(s => s.StartsWith("SELECT count(*) FROM (")));
    }

    [Fact]
    public async Task A_rollup_by_an_expression_wraps_the_picked_rows()
    {
        await ExecuteAsync("{ rolledUpStats { upper count } }");

        Assert.Equal(
            """
            SELECT "athena_g1" AS "upper", count(*) AS "count" FROM (SELECT *, (upper("region")) AS "athena_g1" FROM (SELECT * FROM (SELECT *, row_number() OVER (PARTITION BY "id" ORDER BY "version" DESC) AS "athena_latest" FROM "changes") WHERE "athena_latest" = 1)) GROUP BY ROLLUP ("athena_g1") LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task An_aggregation_shaped_by_the_client_can_read_the_newest_rows()
    {
        await ExecuteAsync(
            """{ changesAggregate(where: { region: { eq: "eu" } }, groupBy: [REGION]) { keys { region } count } }""");

        Assert.Equal(
            """
            SELECT "region" AS "k_region", count(*) AS "count" FROM (SELECT * FROM (SELECT *, row_number() OVER (PARTITION BY "id" ORDER BY "version" DESC) AS "athena_latest" FROM "changes" WHERE "region" = 'eu') WHERE "athena_latest" = 1 AND "op" <> 'delete') GROUP BY "region" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task The_partition_check_looks_at_the_rows_to_pick_from()
    {
        var json = await TestGateway.ExecuteAsync<Query>("{ dailyStats { count } }", _runner);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);

        await ExecuteAsync("""{ dailyStats(where: { day: { eq: "2024-01-15" } }) { count } }""");

        Assert.Contains(
            """FROM "events" WHERE "day" = '2024-01-15') WHERE "athena_latest" = 1""",
            _runner.Sql);
    }

    [Fact]
    public void The_description_follows_an_order()
    {
        Assert.Contains("follows `LatestBy`", Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Change, RegionStats>().LatestKey(c => c.Tenant)).Message);
        Assert.Contains("follows `LatestBy`", Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Change, RegionStats>().LatestThenBy(c => c.Amount)).Message);
        Assert.Contains("follows `LatestBy`", Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Change, RegionStats>().WhereLatest(c => c.Op != "delete")).Message);
        Assert.Contains("already", Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Change, RegionStats>()
                .LatestBy(c => c.Id, c => c.Version)
                .LatestBy(c => c.Id, c => c.Amount)).Message);
        Assert.Throws<NotSupportedException>(
            () => new AthenaAggregateBuilder<Change, RegionStats>()
                .LatestBy(c => c.Id, c => c.Version)
                .WhereLatest(c => c.Op!.GetHashCode() > 1));
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    public class Query
    {
        [UseFiltering(typeof(Change))]
        public IExecutable<RegionStats> GetCurrentStats(IResolverContext context)
            => context.AthenaAggregate<Change, RegionStats>("changes", g => g
                .Where(c => c.Tenant, "a")
                .LatestBy(c => c.Id, c => c.Version)
                .WhereLatest(c => c.Op != "delete")
                .Key(r => r.Region, c => c.Region)
                .Count(r => r.Count)
                .Sum(r => r.Total, c => c.Amount));

        public IExecutable<RegionStats> GetCompositeStats(IResolverContext context)
            => context.AthenaAggregate<Change, RegionStats>("changes", g => g
                .LatestBy(c => c.Id, c => c.Version, descending: false)
                .LatestKey(c => c.Tenant)
                .LatestThenBy(c => c.Amount)
                .Count(r => r.Count));

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<RegionStats>> GetPagedStats(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregate<Change, RegionStats>("changes", g => g
                .LatestBy(c => c.Id, c => c.Version)
                .Key(r => r.Region, c => c.Region)
                .Count(r => r.Count)).ToCollectionSegmentAsync(context, ct);

        public IExecutable<UpperStats> GetRolledUpStats(IResolverContext context)
            => context.AthenaAggregate<Change, UpperStats>("changes", g => g
                .LatestBy(c => c.Id, c => c.Version)
                .Key(r => r.Upper, c => c.RegionUpper)
                .Count(r => r.Count)
                .Rollup());

        [UseAthenaAggregation<Change>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetChangesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Change>("changes")
                .LatestBy(c => c.Id, c => c.Version)
                .WhereLatest(c => c.Op != "delete")
                .ExecuteAsync(ct);

        [UseFiltering(typeof(Visit))]
        public IExecutable<DayCount> GetDailyStats(IResolverContext context)
            => context.AthenaAggregate<Visit, DayCount>("events", g => g
                .LatestBy(v => v.Id, v => v.Seen)
                .Count(r => r.Count));
    }

    public class Change
    {
        public string Id { get; set; } = string.Empty;

        public string? Tenant { get; set; }

        public string? Region { get; set; }

        public string? Status { get; set; }

        public long Amount { get; set; }

        public int Version { get; set; }

        public string? Op { get; set; }

        [AthenaExpression("upper(\"region\")")]
        public string? RegionUpper { get; set; }
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }

        public DateTimeOffset Seen { get; set; }
    }

    public class RegionStats
    {
        public string? Region { get; set; }

        public long Count { get; set; }

        public long? Total { get; set; }
    }

    public class UpperStats
    {
        public string? Upper { get; set; }

        public long Count { get; set; }
    }

    public class DayCount
    {
        public long Count { get; set; }
    }
}

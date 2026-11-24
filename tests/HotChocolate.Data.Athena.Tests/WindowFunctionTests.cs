using HotChocolate.Resolvers;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena.Tests;

// AGG-05
public class WindowFunctionTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = _ => new AthenaResultSet(
            ["zone", "day", "total", "position", "running", "previous", "moving", "half"],
            [["a", "2024-01-01", "10", "2", "10", null, "10", "1"], ["a", "2024-01-02", "30", "1", "40", "10", "20", "2"]])
    };

    [Fact]
    public async Task Windows_rank_total_and_look_back_over_the_groups()
    {
        var json = await ExecuteAsync("{ zoneDays { zone day total position running previous moving half } }");

        Assert.Equal(
            """
            SELECT "zone" AS "zone", "day" AS "day", sum("amount") AS "total", rank() OVER (PARTITION BY "zone" ORDER BY sum("amount") DESC) AS "position", sum(sum("amount")) OVER (PARTITION BY "zone" ORDER BY "day" ASC ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS "running", lag(sum("amount"), 1) OVER (PARTITION BY "zone" ORDER BY "day" ASC) AS "previous", avg(sum("amount")) OVER (PARTITION BY "zone" ORDER BY "day" ASC ROWS BETWEEN 2 PRECEDING AND CURRENT ROW) AS "moving", ntile(2) OVER (ORDER BY sum("amount") ASC) AS "half" FROM "sales" GROUP BY "zone", "day" LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"position\": 1", json);
        Assert.Contains("\"running\": 40", json);
        Assert.Contains("\"previous\": null", json);
    }

    [Fact]
    public async Task A_window_nobody_asked_for_is_not_computed()
    {
        await ExecuteAsync("{ zoneDays { zone total position } }");

        Assert.Equal(
            """
            SELECT "zone" AS "zone", "day" AS "day", sum("amount") AS "total", rank() OVER (PARTITION BY "zone" ORDER BY sum("amount") DESC) AS "position" FROM "sales" GROUP BY "zone", "day" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task The_client_can_sort_by_a_window()
    {
        await ExecuteAsync("{ zoneDays(order: [{ position: ASC }]) { zone } }");

        Assert.EndsWith("""ORDER BY "position" ASC LIMIT 100""", _runner.Sql);
        Assert.Contains("rank() OVER", _runner.Sql);
    }

    [Fact]
    public async Task A_window_over_the_whole_result_has_no_clauses()
    {
        await ExecuteAsync("{ grandTotals { total all } }");

        Assert.Equal(
            """SELECT "zone" AS "zone", sum("amount") AS "total", sum(sum("amount")) OVER () AS "all" FROM "sales" GROUP BY "zone" LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Windows_follow_the_keys_into_the_derived_table_of_a_rollup()
    {
        await ExecuteAsync("{ rolledUp { upper total running } }");

        Assert.Equal(
            """
            SELECT "athena_g1" AS "upper", sum("amount") AS "total", sum(sum("amount")) OVER (ORDER BY "athena_g1" ASC ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS "running" FROM (SELECT *, (upper("zone")) AS "athena_g1" FROM "sales") GROUP BY ROLLUP ("athena_g1") LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public void Rank_functions_cover_the_ranking_family()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneDay>()
            .Key(r => r.Zone, s => s.Zone)
            .Count(r => r.Count)
            .RowNumber(r => r.Position, w => w.OrderBy(r => r.Count))
            .DenseRank(r => r.Dense, w => w.OrderBy(r => r.Count, AthenaNullOrder.First))
            .PercentRank(r => r.Share, w => w.OrderByDescending(r => r.Count, AthenaNullOrder.Last))
            .CumeDist(r => r.Cumulative, w => w.PartitionBy(r => r.Zone).OrderBy(r => r.Count));

        Assert.Equal(
            [
                "row_number() OVER (ORDER BY count(*) ASC)",
                "dense_rank() OVER (ORDER BY count(*) ASC NULLS FIRST)",
                "percent_rank() OVER (ORDER BY count(*) DESC NULLS LAST)",
                "cume_dist() OVER (PARTITION BY \"zone\" ORDER BY count(*) ASC)"
            ],
            builder.Items.Where(i => i.IsWindow).Select(i => i.Sql));
    }

    [Fact]
    public void Minimum_maximum_count_and_lead_are_windows_too()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneDay>()
            .Key(r => r.Day, s => s.Day)
            .Sum(r => r.Total, s => s.Amount)
            .WindowMin(r => r.Smallest, r => r.Total, w => w.OrderBy(r => r.Day).Rows(1, 1))
            .WindowMax(r => r.Largest, r => r.Total)
            .WindowCount(r => r.Seen, r => r.Total, w => w.OrderBy(r => r.Day))
            .Lead(r => r.Next, r => r.Total, w => w.OrderBy(r => r.Day), offset: 2);

        Assert.Equal(
            [
                "min(sum(\"amount\")) OVER (ORDER BY \"day\" ASC ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING)",
                "max(sum(\"amount\")) OVER ()",
                "count(sum(\"amount\")) OVER (ORDER BY \"day\" ASC ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW)",
                "lead(sum(\"amount\"), 2) OVER (ORDER BY \"day\" ASC)"
            ],
            builder.Items.Where(i => i.IsWindow).Select(i => i.Sql));
    }

    [Fact]
    public void A_window_cannot_be_filtered_with_having()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneDay>()
            .Key(r => r.Zone, s => s.Zone)
            .Count(r => r.Count)
            .Rank(r => r.Position, w => w.OrderBy(r => r.Count));

        var ex = Assert.Throws<InvalidOperationException>(
            () => builder.Having(r => r.Position, AthenaComparison.LessThanOrEqual, 3));

        Assert.Contains("window function", ex.Message);
    }

    [Fact]
    public void A_window_reads_what_was_declared_before_it()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneDay>()
            .Key(r => r.Zone, s => s.Zone);

        var ex = Assert.Throws<InvalidOperationException>(
            () => builder.Rank(r => r.Position, w => w.OrderBy(r => r.Count)));

        Assert.Contains("declared before", ex.Message);

        builder.Count(r => r.Count).Rank(r => r.Position, w => w.OrderBy(r => r.Count));

        Assert.Contains(
            "another window",
            Assert.Throws<InvalidOperationException>(
                () => builder.WindowSum(r => r.Running, r => r.Position)).Message);
    }

    [Fact]
    public void Lag_needs_an_order_and_no_frame_fits_a_rank()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneDay>()
            .Key(r => r.Zone, s => s.Zone)
            .Count(r => r.Count);

        Assert.Contains("needs an order", Assert.Throws<InvalidOperationException>(
            () => builder.Lag(r => r.Previous, r => r.Count, w => w.PartitionBy(r => r.Zone))).Message);
        Assert.Contains("no frame", Assert.Throws<InvalidOperationException>(
            () => builder.Rank(r => r.Position, w => w.OrderBy(r => r.Count).Rows(2))).Message);
        Assert.Contains("no frame", Assert.Throws<InvalidOperationException>(
            () => builder.Lag(r => r.Previous, r => r.Count, w => w.OrderBy(r => r.Count).Rows(1))).Message);
        Assert.Contains("needs an order", Assert.Throws<InvalidOperationException>(
            () => builder.WindowSum(r => r.Running, r => r.Count, w => w.Rows(1))).Message);
    }

    [Fact]
    public void The_arguments_are_checked()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneDay>().Count(r => r.Count);

        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Ntile(r => r.Half, 0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => builder.Lag(r => r.Previous, r => r.Count, w => w.OrderBy(r => r.Count), offset: -1));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => builder.WindowSum(r => r.Running, r => r.Count, w => w.OrderBy(r => r.Count).Rows(-1)));
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    public class Query
    {
        [UseSorting]
        public IExecutable<ZoneDay> GetZoneDays(IResolverContext context)
            => context.AthenaAggregate<Sale, ZoneDay>("sales", g => g
                .Key(r => r.Zone, s => s.Zone)
                .Key(r => r.Day, s => s.Day)
                .Sum(r => r.Total, s => s.Amount)
                .Rank(r => r.Position, w => w.PartitionBy(r => r.Zone).OrderByDescending(r => r.Total))
                .WindowSum(r => r.Running, r => r.Total, w => w.PartitionBy(r => r.Zone).OrderBy(r => r.Day))
                .Lag(r => r.Previous, r => r.Total, w => w.PartitionBy(r => r.Zone).OrderBy(r => r.Day))
                .WindowAvg(r => r.Moving, r => r.Total, w => w.PartitionBy(r => r.Zone).OrderBy(r => r.Day).Rows(2))
                .Ntile(r => r.Half, 2, w => w.OrderBy(r => r.Total)));

        public IExecutable<ZoneDay> GetGrandTotals(IResolverContext context)
            => context.AthenaAggregate<Sale, ZoneDay>("sales", g => g
                .Key(r => r.Zone, s => s.Zone)
                .Sum(r => r.Total, s => s.Amount)
                .WindowSum(r => r.All, r => r.Total));

        public IExecutable<UpperDay> GetRolledUp(IResolverContext context)
            => context.AthenaAggregate<Sale, UpperDay>("sales", g => g
                .Key(r => r.Upper, s => s.ZoneUpper)
                .Sum(r => r.Total, s => s.Amount)
                .WindowSum(r => r.Running, r => r.Total, w => w.OrderBy(r => r.Upper))
                .Rollup());
    }

    public class Sale
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }

        public string? Day { get; set; }

        public decimal Amount { get; set; }

        [AthenaExpression("upper(\"zone\")")]
        public string? ZoneUpper { get; set; }
    }

    public class ZoneDay
    {
        public string? Zone { get; set; }

        public string? Day { get; set; }

        public long Count { get; set; }

        public decimal? Total { get; set; }

        public long Position { get; set; }

        public long Dense { get; set; }

        public double Share { get; set; }

        public double Cumulative { get; set; }

        public decimal? Running { get; set; }

        public decimal? Previous { get; set; }

        public decimal? Next { get; set; }

        public decimal? Smallest { get; set; }

        public decimal? Largest { get; set; }

        public long Seen { get; set; }

        public double? Moving { get; set; }

        public long Half { get; set; }

        public decimal? All { get; set; }
    }

    public class UpperDay
    {
        public string? Upper { get; set; }

        public decimal? Total { get; set; }

        public decimal? Running { get; set; }
    }
}

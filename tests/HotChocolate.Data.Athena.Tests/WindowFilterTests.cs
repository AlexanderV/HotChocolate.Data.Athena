using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena.Tests;

// AGG-22
public class WindowFilterTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*) FROM (")
            ? new AthenaResultSet(["_col0"], [["2"]])
            : new AthenaResultSet(["zone", "day", "total", "position"], [["a", "2024-01-02", "30", "1"], ["a", "2024-01-01", "10", "2"]])
    };

    [Fact]
    public async Task The_groups_are_chosen_by_a_window_in_an_outer_query()
    {
        var json = await ExecuteAsync("{ topDays { zone day total position } }");

        Assert.Equal(
            """
            SELECT * FROM (SELECT "zone" AS "zone", "day" AS "day", sum("amount") AS "total", rank() OVER (PARTITION BY "zone" ORDER BY sum("amount") DESC) AS "position" FROM "sales" GROUP BY "zone", "day") WHERE "position" <= 2 LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"position\": 1", json);
    }

    [Fact]
    public async Task A_window_the_condition_reads_is_computed_when_nobody_selected_it()
    {
        await ExecuteAsync("{ topDays { zone total } }");

        Assert.Contains("rank() OVER", _runner.Sql);
        Assert.EndsWith("""WHERE "position" <= 2 LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_sort_and_the_page_follow_the_condition()
    {
        await ExecuteAsync("{ topDaysPage(order: [{ total: DESC }], skip: 1, take: 5) { items { zone total } } }");

        Assert.EndsWith("""WHERE "position" <= 2 ORDER BY "total" DESC, "zone" ASC, "day" ASC OFFSET 1 LIMIT 6""", _runner.Statements.First(s => !s.StartsWith("SELECT count(*)")));
    }

    [Fact]
    public async Task A_page_after_the_condition_is_ordered_by_the_names_the_keys_are_selected_as()
    {
        await ExecuteAsync("{ areasPage(order: [{ total: DESC }], take: 5) { items { area day total } } }");

        var sql = _runner.Statements.First(s => !s.StartsWith("SELECT count(*)"));

        Assert.Contains("""SELECT "zone" AS "area", "day" AS "day",""", sql);
        Assert.EndsWith("""WHERE "position" <= 2 ORDER BY "total" DESC, "area" ASC, "day" ASC LIMIT 6""", sql);
    }

    [Fact]
    public async Task A_derived_key_of_a_rollup_is_sorted_by_its_name_after_the_condition()
    {
        await ExecuteAsync("{ rolledUpPage(take: 5) { items { upper running } } }");

        var sql = _runner.Statements.First(s => !s.StartsWith("SELECT count(*)"));

        Assert.EndsWith("""WHERE "running" >= 10 ORDER BY "upper" ASC LIMIT 6""", sql);
    }

    [Fact]
    public async Task The_condition_may_read_keys_and_aggregates_too()
    {
        await ExecuteAsync("{ mixed { zone position } }");

        Assert.EndsWith("""WHERE "position" <= 3 AND "zone" <> 'x' AND "total" > 5 LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_groups_are_counted_after_the_condition()
    {
        await ExecuteAsync("{ topDaysPage { items { zone } totalCount } }");

        Assert.Contains(
            _runner.Statements,
            sql => sql.StartsWith("SELECT count(*) FROM (SELECT * FROM (SELECT", StringComparison.Ordinal)
                && sql.EndsWith("""WHERE "position" <= 2)""", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_window_condition_goes_with_the_derived_keys_of_a_rollup()
    {
        await ExecuteAsync("{ rolledUpTop { upper total running } }");

        Assert.Equal(
            """
            SELECT * FROM (SELECT "athena_g1" AS "upper", sum("amount") AS "total", sum(sum("amount")) OVER (ORDER BY "athena_g1" ASC ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS "running" FROM (SELECT *, (upper("zone")) AS "athena_g1" FROM "sales") GROUP BY ROLLUP ("athena_g1")) WHERE "running" >= 10 LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public void Having_stays_inside_and_the_condition_is_applied_to_the_groups_it_leaves()
    {
        var query = Describe(g => g
            .Key(r => r.Zone, s => s.Zone)
            .Count(r => r.Count)
            .Rank(r => r.Position, w => w.OrderByDescending(r => r.Count))
            .Having(r => r.Count, AthenaComparison.GreaterThan, 1)
            .WhereResult(r => r.Position <= 2));

        Assert.Equal(
            """SELECT * FROM (SELECT "zone" AS "zone", count(*) AS "count", rank() OVER (ORDER BY count(*) DESC) AS "position" FROM "sales" GROUP BY "zone" HAVING count(*) > 1) WHERE "position" <= 2""",
            query);
    }

    [Fact]
    public void Several_conditions_are_joined_with_and()
    {
        var query = Describe(g => g
            .Key(r => r.Zone, s => s.Zone)
            .Count(r => r.Count)
            .Rank(r => r.Position, w => w.OrderByDescending(r => r.Count))
            .WhereResult(r => r.Position <= 2)
            .WhereResult(r => r.Count >= 2));

        Assert.EndsWith("""WHERE "position" <= 2 AND "count" >= 2""", query);
    }

    [Fact]
    public void The_condition_reads_what_was_declared_before_it()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneDay>().Key(r => r.Zone, s => s.Zone);

        var ex = Assert.Throws<InvalidOperationException>(() => builder.WhereResult(r => r.Position <= 2));

        Assert.Contains("declared before", ex.Message);
        Assert.Contains("Position", ex.Message);
    }

    [Fact]
    public void A_condition_that_has_no_translation_is_refused()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneDay>()
            .Key(r => r.Zone, s => s.Zone)
            .Count(r => r.Count);

        Assert.Throws<NotSupportedException>(() => builder.WhereResult(r => Local(r.Count)));
    }

    private static bool Local(long value) => value > 0;

    private static string Describe(Action<AthenaAggregateBuilder<Sale, ZoneDay>> configure)
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneDay>();
        configure(builder);

        var query = builder.Apply(AthenaQueryDefinition.Create(new AthenaTable("sales"), AthenaEntityMap.For<Sale>()));

        return (query with
        {
            Columns = builder.Items.Select(i => $"{i.Sql} AS {i.Target.Alias}").ToArray(),
            GroupBy = builder.Items.Where(i => i.IsKey).Select(i => i.Sql).ToArray(),
            IsAggregate = true
        }).ToSql();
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
        public IExecutable<ZoneDay> GetTopDays(IResolverContext context)
            => context.AthenaAggregate<Sale, ZoneDay>("sales", g => g
                .Key(r => r.Zone, s => s.Zone)
                .Key(r => r.Day, s => s.Day)
                .Sum(r => r.Total, s => s.Amount)
                .Rank(r => r.Position, w => w.PartitionBy(r => r.Zone).OrderByDescending(r => r.Total))
                .WhereResult(r => r.Position <= 2));

        [UseOffsetPaging(IncludeTotalCount = true)]
        [UseSorting]
        public Task<CollectionSegment<ZoneDay>> GetTopDaysPage(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregate<Sale, ZoneDay>("sales", g => g
                .Key(r => r.Zone, s => s.Zone)
                .Key(r => r.Day, s => s.Day)
                .Sum(r => r.Total, s => s.Amount)
                .Rank(r => r.Position, w => w.PartitionBy(r => r.Zone).OrderByDescending(r => r.Total))
                .WhereResult(r => r.Position <= 2)).ToCollectionSegmentAsync(context, ct);

        [UseOffsetPaging]
        [UseSorting]
        public Task<CollectionSegment<AreaDay>> GetAreasPage(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregate<Sale, AreaDay>("sales", g => g
                .Key(r => r.Area, s => s.Zone)
                .Key(r => r.Day, s => s.Day)
                .Sum(r => r.Total, s => s.Amount)
                .Rank(r => r.Position, w => w.PartitionBy(r => r.Area).OrderByDescending(r => r.Total))
                .WhereResult(r => r.Position <= 2)).ToCollectionSegmentAsync(context, ct);

        [UseOffsetPaging]
        public Task<CollectionSegment<UpperDay>> GetRolledUpPage(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregate<Sale, UpperDay>("sales", g => g
                .Key(r => r.Upper, s => s.ZoneUpper)
                .Sum(r => r.Total, s => s.Amount)
                .WindowSum(r => r.Running, r => r.Total, w => w.OrderBy(r => r.Upper))
                .WhereResult(r => r.Running >= 10)
                .Rollup()).ToCollectionSegmentAsync(context, ct);

        public IExecutable<ZoneDay> GetMixed(IResolverContext context)
            => context.AthenaAggregate<Sale, ZoneDay>("sales", g => g
                .Key(r => r.Zone, s => s.Zone)
                .Sum(r => r.Total, s => s.Amount)
                .Rank(r => r.Position, w => w.OrderByDescending(r => r.Total))
                .WhereResult(r => r.Position <= 3 && r.Zone != "x" && r.Total > 5));

        public IExecutable<UpperDay> GetRolledUpTop(IResolverContext context)
            => context.AthenaAggregate<Sale, UpperDay>("sales", g => g
                .Key(r => r.Upper, s => s.ZoneUpper)
                .Sum(r => r.Total, s => s.Amount)
                .WindowSum(r => r.Running, r => r.Total, w => w.OrderBy(r => r.Upper))
                .WhereResult(r => r.Running >= 10)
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
    }

    public class AreaDay
    {
        public string? Area { get; set; }

        public string? Day { get; set; }

        public decimal? Total { get; set; }

        public long Position { get; set; }
    }

    public class UpperDay
    {
        public string? Upper { get; set; }

        public decimal? Total { get; set; }

        public decimal? Running { get; set; }
    }
}

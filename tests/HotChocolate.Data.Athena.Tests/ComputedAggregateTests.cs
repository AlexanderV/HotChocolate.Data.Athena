using HotChocolate.Resolvers;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena.Tests;

// AGG-09
public class ComputedAggregateTests
{
    private readonly FakeRunner _runner = new()
    {
        ResultSet = new AthenaResultSet(
            ["zone", "total", "count", "average", "share", "percent", "level"],
            [["a", "55.00", "4", "13.75", "0.35", "35.5", "high"], ["b", "100.00", "2", "50.0", "0.65", "64.5", "high"]])
    };

    [Fact]
    public async Task A_property_is_computed_from_the_aggregates_declared_before_it()
    {
        var json = await ExecuteAsync("{ zoneRatios { zone total count average share percent level } }");

        Assert.Equal(
            """
            SELECT "zone" AS "zone", sum("amount") AS "total", count(*) AS "count", (CAST((sum("amount")) AS double) / NULLIF((count(*)), 0)) AS "average", (CAST((sum("amount")) AS double) / NULLIF((sum(sum("amount")) OVER ()), 0)) AS "share", round((((CAST((sum("amount")) AS double) / NULLIF((sum(sum("amount")) OVER ()), 0))) * 100), 1) AS "percent", IF(((count(*)) > 3), 'high', 'low') AS "level" FROM "sales" GROUP BY "zone" LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"average\": 13.75", json);
        Assert.Contains("\"level\": \"high\"", json);
    }

    [Fact]
    public async Task Only_what_is_asked_for_or_sorted_by_is_computed()
    {
        await ExecuteAsync("{ zoneRatios(order: [{ share: DESC }]) { zone } }");

        Assert.Contains("AS \"share\"", _runner.Sql);
        Assert.DoesNotContain("AS \"average\"", _runner.Sql);
        Assert.EndsWith("ORDER BY \"share\" DESC LIMIT 100", _runner.Sql);
    }

    [Fact]
    public void Operators_conditions_and_nulls_are_translated()
    {
        var rate = 2m;
        var builder = new AthenaAggregateBuilder<Sale, ZoneRatio>()
            .Sum(r => r.Total, s => s.Amount)
            .Count(r => r.Count)
            .Compute(r => r.Level, r => r.Total * rate - 1)
            .Compute(r => r.Average, r => r.Total == null ? 0 : (double)r.Total.Value / r.Count)
            .Compute(r => r.Percent, r => r.Total ?? 0m)
            .Compute(r => r.Share, r => r.Total.GetValueOrDefault() > 10 && r.Count != 1 || r.Count % 2 == 0 ? Math.Abs(r.Count) : -r.Count)
            .Compute(r => r.Zone, r => Math.Max(r.Count, 5) + Math.Pow(r.Count, 2) + Math.Floor((double)r.Count));

        Assert.Equal(
            [
                "(((sum(\"amount\")) * 2) - 1)",
                "IF(((sum(\"amount\")) IS NULL), 0, (CAST(CAST((sum(\"amount\")) AS double) AS double) / NULLIF(CAST((count(*)) AS double), 0)))",
                "coalesce((sum(\"amount\")), 0)",
                "IF((((coalesce((sum(\"amount\")), 0) > 10) AND ((count(*)) <> 1)) OR (((count(*)) % 2) = 0)), abs((count(*))), (-(count(*))))",
                "((CAST(greatest((count(*)), 5) AS double) + power(CAST((count(*)) AS double), 2)) + floor(CAST((count(*)) AS double)))"
            ],
            builder.Items.Skip(2).Select(i => i.Sql));
    }

    [Fact]
    public void An_expression_may_read_a_key()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneRatio>()
            .Key(r => r.Zone, s => s.Zone)
            .Compute(r => r.Level, r => r.Zone + "!");

        Assert.Equal("((\"zone\") || '!')", builder.Items[1].Sql);
    }

    [Fact]
    public void A_property_that_is_not_declared_cannot_be_read()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneRatio>().Count(r => r.Count);

        Assert.Contains("declared before", Assert.Throws<InvalidOperationException>(
            () => builder.Compute(r => r.Average, r => r.Total / r.Count)).Message);
    }

    [Fact]
    public void What_has_no_translation_is_refused()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneRatio>().Count(r => r.Count).Key(r => r.Zone, s => s.Zone);

        Assert.Contains("no translation", Assert.Throws<NotSupportedException>(
            () => builder.Compute(r => r.Level, r => r.Zone!.ToUpper())).Message);
        Assert.Contains("no translation", Assert.Throws<NotSupportedException>(
            () => builder.Compute(r => r.Average, r => Math.Sin(r.Count))).Message);
    }

    [Fact]
    public void An_expression_over_a_window_is_a_window_that_having_cannot_filter()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneRatio>()
            .Key(r => r.Zone, s => s.Zone)
            .Sum(r => r.Total, s => s.Amount)
            .WindowSum(r => r.Grand, r => r.Total)
            .Compute(r => r.Share, r => r.Total / r.Grand);

        Assert.True(builder.Items[^1].IsWindow);
        Assert.Contains("window function", Assert.Throws<InvalidOperationException>(
            () => builder.Having(r => r.Share, AthenaComparison.GreaterThan, 0.5)).Message);
    }

    [Fact]
    public void A_computed_property_may_be_filtered_by_having_when_it_reads_only_aggregates()
    {
        var builder = new AthenaAggregateBuilder<Sale, ZoneRatio>()
            .Key(r => r.Zone, s => s.Zone)
            .Sum(r => r.Total, s => s.Amount)
            .Count(r => r.Count)
            .Compute(r => r.Average, r => r.Total / r.Count)
            .Having(r => r.Average, AthenaComparison.GreaterThan, 10);

        Assert.False(builder.Items[^1].IsWindow);
    }

    [Fact]
    public async Task A_rollup_by_an_expression_reaches_the_expression_that_reads_the_key()
    {
        await ExecuteAsync("{ rolledUpRatios { upper level } }");

        Assert.Equal(
            """
            SELECT "athena_g1" AS "upper", (("athena_g1") || '!') AS "level" FROM (SELECT *, (upper("zone")) AS "athena_g1" FROM "sales") GROUP BY ROLLUP ("athena_g1") LIMIT 100
            """.Trim(),
            _runner.Sql);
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
        public IExecutable<ZoneRatio> GetZoneRatios(IResolverContext context)
            => context.AthenaAggregate<Sale, ZoneRatio>("sales", g => g
                .Key(r => r.Zone, s => s.Zone)
                .Sum(r => r.Total, s => s.Amount)
                .Count(r => r.Count)
                .Compute(r => r.Average, r => r.Total / r.Count)
                .WindowSum(r => r.Grand, r => r.Total)
                .Compute(r => r.Share, r => r.Total / r.Grand)
                .Compute(r => r.Percent, r => Math.Round(r.Share!.Value * 100, 1))
                .Compute(r => r.Level, r => r.Count > 3 ? "high" : "low"));

        public IExecutable<UpperLevel> GetRolledUpRatios(IResolverContext context)
            => context.AthenaAggregate<Sale, UpperLevel>("sales", g => g
                .Key(r => r.Upper, s => s.ZoneUpper)
                .Compute(r => r.Level, r => r.Upper + "!")
                .Rollup());
    }

    public class Sale
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }

        public decimal Amount { get; set; }

        [AthenaExpression("upper(\"zone\")")]
        public string? ZoneUpper { get; set; }
    }

    public class ZoneRatio
    {
        public string? Zone { get; set; }

        public decimal? Total { get; set; }

        public long Count { get; set; }

        public double? Average { get; set; }

        public decimal? Grand { get; set; }

        public double? Share { get; set; }

        public double? Percent { get; set; }

        public string? Level { get; set; }
    }

    public class UpperLevel
    {
        public string? Upper { get; set; }

        public string? Level { get; set; }
    }
}

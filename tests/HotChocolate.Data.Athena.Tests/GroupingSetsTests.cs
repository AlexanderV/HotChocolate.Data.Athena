using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena.Tests;

// AGG-12
public class GroupingSetsTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*) FROM (")
            ? new AthenaResultSet(["_col0"], [["3"]])
            : new AthenaResultSet(["zone", "species", "count"], [["A", "lion", "2"], ["A", null, "3"], [null, null, "5"]])
    };

    [Fact]
    public async Task Several_sets_of_keys_are_grouped_in_one_pass()
    {
        var json = await ExecuteAsync("{ zoneStats { zone species count } }");

        Assert.Equal(
            """
            SELECT "zone" AS "zone", "species" AS "species", count(*) AS "count" FROM "logs" GROUP BY GROUPING SETS (("zone", "species"), ("zone"), ()) LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"count\": 5", json);
    }

    [Fact]
    public async Task The_groups_are_counted_over_the_sets()
    {
        await ExecuteAsync("{ pagedZoneStats { items { zone } totalCount } }");

        Assert.Contains(
            """SELECT count(*) FROM (SELECT 1 FROM "logs" GROUP BY GROUPING SETS (("zone", "species"), ("zone")))""",
            _runner.Statements);
    }

    [Fact]
    public async Task Keys_that_are_expressions_come_from_a_derived_table()
    {
        await ExecuteAsync("{ upperStats { upper count } }");

        Assert.Equal(
            """
            SELECT "athena_g1" AS "upper", count(*) AS "count" FROM (SELECT *, (upper("zone")) AS "athena_g1" FROM "logs") GROUP BY GROUPING SETS (("athena_g1"), ()) LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public void Equal_sets_count_once_and_a_key_in_a_set_twice_is_one_key()
    {
        var builder = new AthenaAggregateBuilder<Log, ZoneStats>()
            .Key(s => s.Zone, l => l.Zone)
            .Key(s => s.Species, l => l.Species)
            .GroupingSets([[s => s.Zone, s => s.Zone, s => s.Species], [s => s.Species, s => s.Zone], [s => s.Zone], []]);

        var query = builder.Apply(AthenaQueryDefinition.Create(new AthenaTable("logs"), AthenaEntityMap.For<Log>()));

        Assert.Equal(
            ["\"zone\", \"species\"", "\"zone\"", string.Empty],
            query.GroupingSets!.Select(set => string.Join(", ", set)));
    }

    [Fact]
    public void Subtotals_are_set_once()
    {
        Assert.Contains("set already", Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Log, ZoneStats>().Rollup().GroupingSets([[s => s.Zone]])).Message);
        Assert.Contains("set already", Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Log, ZoneStats>().GroupingSets([[s => s.Zone]]).Cube()).Message);
        Assert.Contains("set already", Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Log, ZoneStats>().GroupingSets([[s => s.Zone]]).GroupingSets([[s => s.Zone]])).Message);
        Assert.Throws<ArgumentException>(() => new AthenaAggregateBuilder<Log, ZoneStats>().GroupingSets([]));
    }

    [Fact]
    public void A_set_names_the_keys_of_the_description()
    {
        var table = AthenaQueryDefinition.Create(new AthenaTable("logs"), AthenaEntityMap.For<Log>());

        var notKey = new AthenaAggregateBuilder<Log, ZoneStats>()
            .Key(s => s.Zone, l => l.Zone)
            .Count(s => s.Count)
            .GroupingSets([[s => s.Zone], [s => s.Count]]);

        Assert.Contains("not a key", Assert.Throws<InvalidOperationException>(() => notKey.Apply(table)).Message);

        var unused = new AthenaAggregateBuilder<Log, ZoneStats>()
            .Key(s => s.Zone, l => l.Zone)
            .Key(s => s.Species, l => l.Species)
            .GroupingSets([[s => s.Zone]]);

        Assert.Contains("none of the sets", Assert.Throws<InvalidOperationException>(() => unused.Apply(table)).Message);
    }

    // ---- the client shapes them

    [Fact]
    public async Task The_schema_offers_sets_of_keys()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        Assert.Contains("groupingSets: [[LogField!]!]", Flatten(Block(schema, "logsAggregate(", ')')));
        Assert.Contains("groupingSets: [[PlainField!]!]", Flatten(Block(schema, "plainAggregate(", ')')));
        Assert.Contains("grouping: AthenaGroupingMode", Flatten(Block(schema, "logsAggregate(", ')')));
    }

    [Fact]
    public async Task The_client_names_the_sets()
    {
        var json = await ExecuteAsync(
            """{ logsAggregate(groupingSets: [[ZONE, SPECIES], [ZONE], []]) { keys { zone species } count } }""");

        Assert.Equal(
            """
            SELECT "zone" AS "k_zone", "species" AS "k_species", count(*) AS "count" FROM "logs" GROUP BY GROUPING SETS (("zone", "species"), ("zone"), ()) LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"count\": 5", json);
    }

    [Fact]
    public async Task A_bucket_is_a_key_of_the_sets_by_its_column()
    {
        await ExecuteAsync(
            """{ logsAggregate(timeBuckets: [{ field: SEEN, unit: DAY }], groupingSets: [[SEEN, ZONE], [SEEN]]) { keys { seen zone } count } }""");

        Assert.Equal(
            """
            SELECT "athena_g1" AS "k_seen", "zone" AS "k_zone", count(*) AS "count" FROM (SELECT *, date_trunc('day', "seen") AS "athena_g1" FROM "logs") GROUP BY GROUPING SETS (("athena_g1", "zone"), ("athena_g1")) LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task The_sets_and_the_order_work_together()
    {
        await ExecuteAsync(
            """{ logsAggregate(groupingSets: [[ZONE], []], having: [{ function: COUNT, gte: 2 }], order: [{ key: ZONE, nulls: FIRST }]) { keys { zone } count } }""");

        Assert.Equal(
            """
            SELECT "zone" AS "k_zone", count(*) AS "count" FROM "logs" GROUP BY GROUPING SETS (("zone"), ()) HAVING count(*) >= 2 ORDER BY "zone" ASC NULLS FIRST LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Theory]
    [InlineData("""{ logsAggregate(grouping: ROLLUP, groupingSets: [[ZONE]]) { count } }""", "both set subtotals")]
    [InlineData("""{ logsAggregate(groupByElement: LABELS, groupingSets: [[ZONE]]) { count } }""", "cannot be combined with `groupByElement`")]
    [InlineData("""{ logsAggregate(groupBy: [SPECIES], groupingSets: [[ZONE]]) { count } }""", "`SPECIES` is a key of the groups but is in none")]
    [InlineData("""{ limitedAggregate(groupingSets: [[ZONE], [SPECIES], []]) { count } }""", "allows 2")]
    public async Task Wrong_sets_are_refused_before_the_query(string query, string expected)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.Contains(expected, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_server_can_leave_the_sets_out()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        Assert.DoesNotContain("groupingSets", Flatten(Block(schema, "classicAggregate(", ')')));
        Assert.Contains("grouping: AthenaGroupingMode", Flatten(Block(schema, "classicAggregate(", ')')));
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    private static string Flatten(string text) => string.Join(" ", text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    private static string Block(string schema, string start, char end = '}')
    {
        var index = schema.IndexOf(start, StringComparison.Ordinal);
        Assert.True(index >= 0, $"`{start}` is not in the schema.");

        var block = schema[(index + start.Length)..];
        return block[..block.IndexOf(end)].TrimStart(' ', '{').Trim();
    }

    public class Query
    {
        public IExecutable<ZoneStats> GetZoneStats(IResolverContext context)
            => context.AthenaAggregate<Log, ZoneStats>("logs", g => g
                .Key(s => s.Zone, l => l.Zone)
                .Key(s => s.Species, l => l.Species)
                .Count(s => s.Count)
                .GroupingSets([[s => s.Zone, s => s.Species], [s => s.Zone], []]));

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<ZoneStats>> GetPagedZoneStats(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregate<Log, ZoneStats>("logs", g => g
                .Key(s => s.Zone, l => l.Zone)
                .Key(s => s.Species, l => l.Species)
                .Count(s => s.Count)
                .GroupingSets([[s => s.Zone, s => s.Species], [s => s.Zone]])).ToCollectionSegmentAsync(context, ct);

        public IExecutable<UpperStats> GetUpperStats(IResolverContext context)
            => context.AthenaAggregate<Log, UpperStats>("logs", g => g
                .Key(s => s.Upper, l => l.ZoneUpper)
                .Count(s => s.Count)
                .GroupingSets([[s => s.Upper], []]));

        [UseAthenaAggregation<Log>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetLogsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Log>("logs").ExecuteAsync(ct);

        [UseAthenaAggregation<Log>(Name = "Limited", MaxGroupingSets = 2)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetLimitedAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Log>("logs").ExecuteAsync(ct);

        [UseAthenaAggregation<Log>(Name = "Classic", Groupings = AthenaGroupings.Rollup | AthenaGroupings.Cube)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetClassicAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Log>("logs").ExecuteAsync(ct);

        [UseAthenaAggregation<Plain>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPlainAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Plain>("plain").ExecuteAsync(ct);
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }

        public string? Species { get; set; }

        public DateTimeOffset Seen { get; set; }

        public List<string>? Labels { get; set; }

        [AthenaExpression("upper(\"zone\")")]
        public string? ZoneUpper { get; set; }
    }

    public class Plain
    {
        public string Id { get; set; } = string.Empty;

        public int Qty { get; set; }
    }

    public class ZoneStats
    {
        public string? Zone { get; set; }

        public string? Species { get; set; }

        public long Count { get; set; }
    }

    public class UpperStats
    {
        public string? Upper { get; set; }

        public long Count { get; set; }
    }
}

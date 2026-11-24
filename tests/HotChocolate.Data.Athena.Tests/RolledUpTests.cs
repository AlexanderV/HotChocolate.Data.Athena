using System.Text.RegularExpressions;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// AGG-25
public partial class RolledUpTests
{
    // The answer has the columns the statement selects: the marks of the keys come as the engine prints a boolean.
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*) FROM (")
            ? new AthenaResultSet(["_col0"], [["2"]])
            : Result(sql)
    };

    [GeneratedRegex("AS \"([^\"]+)\"")]
    private static partial Regex Alias();

    private static AthenaResultSet Result(string sql)
    {
        var columns = Alias().Matches(sql).Select(m => m.Groups[1].Value).ToArray();

        // Two rows: a group whose zone is null, and the total.
        return new AthenaResultSet(
            columns,
            [
                [.. columns.Select(c => c.StartsWith("k_") ? null : c.StartsWith("g_") ? "false" : "3")],
                [.. columns.Select(c => c.StartsWith("k_") ? null : c.StartsWith("g_") ? "true" : "5")]
            ]);
    }

    [Fact]
    public async Task A_subtotal_is_told_from_a_group_with_a_null_key()
    {
        var json = await ExecuteAsync(
            "{ logsAggregate(groupBy: [ZONE, SPECIES], grouping: ROLLUP) { keys { zone } rolledUp { zone species } count } }");

        Assert.Equal(
            """
            SELECT "zone" AS "k_zone", "species" AS "k_species", grouping ("zone") = 1 AS "g_zone", grouping ("species") = 1 AS "g_species", count(*) AS "count" FROM "logs" GROUP BY ROLLUP ("zone", "species") LIMIT 100
            """.Trim(),
            _runner.Sql);

        // Both rows have `zone: null`; the marks say which of them is the total.
        Assert.Matches("""(?s)"rolledUp": \{\s*"zone": false,\s*"species": false\s*\}.*"rolledUp": \{\s*"zone": true,\s*"species": true\s*\}""", json);
    }

    [Fact]
    public async Task The_marks_follow_the_sets()
    {
        await ExecuteAsync(
            "{ logsAggregate(groupingSets: [[ZONE, SPECIES], [ZONE], []]) { rolledUp { species } } }");

        Assert.Contains("grouping (\"species\") = 1 AS \"g_species\"", _runner.Sql);
        Assert.Contains("GROUP BY GROUPING SETS", _runner.Sql);
    }

    [Fact]
    public async Task Without_subtotals_no_key_is_rolled_up()
    {
        await ExecuteAsync("{ logsAggregate(groupBy: [ZONE]) { rolledUp { zone } } }");

        Assert.Contains("false AS \"g_zone\"", _runner.Sql);
        Assert.DoesNotContain("grouping", _runner.Sql);
    }

    [Fact]
    public async Task A_column_the_rows_are_not_grouped_by_is_null()
    {
        var json = await ExecuteAsync("{ logsAggregate(groupBy: [ZONE], grouping: ROLLUP) { rolledUp { zone species } } }");

        Assert.DoesNotContain("g_species", _runner.Sql);
        Assert.Contains("\"species\": null", json);
    }

    [Fact]
    public async Task The_mark_of_a_bucket_is_the_mark_of_its_column()
    {
        await ExecuteAsync(
            "{ logsAggregate(timeBuckets: [{ field: SEEN, unit: DAY }], groupBy: [ZONE], grouping: ROLLUP) { rolledUp { seen zone } } }");

        // The bucket is an expression: the derived table computes it and the mark reads its name there.
        Assert.Contains("grouping (\"athena_g1\") = 1 AS \"g_seen\"", _runner.Sql);
    }

    [Fact]
    public async Task The_field_is_there_only_when_the_server_allows_subtotals()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        Assert.Contains("rolledUp: LogAggregateRolledUp", Block(schema, "type LogAggregate "));
        Assert.DoesNotContain("rolledUp", Block(schema, "type FlatAggregate "));
        Assert.Contains("zone: Boolean", Block(schema, "type LogAggregateRolledUp"));
    }

    [Fact]
    public void The_description_marks_its_subtotals()
    {
        var builder = new AthenaAggregateBuilder<Log, ZoneStats>()
            .Key(s => s.Zone, l => l.Zone)
            .Count(s => s.Count)
            .RolledUp(s => s.IsTotal, s => s.Zone)
            .Rollup();

        Assert.Equal("""grouping("zone") = 1""", builder.Items.Single(i => !i.IsKey && i.Sql.StartsWith("grouping")).Sql);

        // It is a part of the query, which the engine needs the subtotals for.
        builder.Apply(AthenaQueryDefinition.Create(new AthenaTable("logs"), AthenaEntityMap.For<Log>()));
    }

    [Fact]
    public void A_mark_needs_subtotals_and_a_key()
    {
        var table = AthenaQueryDefinition.Create(new AthenaTable("logs"), AthenaEntityMap.For<Log>());

        var plain = new AthenaAggregateBuilder<Log, ZoneStats>()
            .Key(s => s.Zone, l => l.Zone)
            .RolledUp(s => s.IsTotal, s => s.Zone);

        Assert.Contains("needs `Rollup`", Assert.Throws<InvalidOperationException>(() => plain.Apply(table)).Message);

        var notKey = new AthenaAggregateBuilder<Log, ZoneStats>().Count(s => s.Count);

        Assert.Contains("not a key", Assert.Throws<InvalidOperationException>(
            () => notKey.RolledUp(s => s.IsTotal, s => s.Count)).Message);
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    private static string Block(string schema, string start)
    {
        var index = schema.IndexOf(start, StringComparison.Ordinal);
        Assert.True(index >= 0, $"`{start}` is not in the schema.");

        var block = schema[(index + start.Length)..];
        return block[..block.IndexOf("\n}", StringComparison.Ordinal)].TrimStart(' ', '{').Trim();
    }

    public class Query
    {
        [UseAthenaAggregation<Log>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetLogsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Log>("logs").ExecuteAsync(ct);

        [UseAthenaAggregation<Log>(Name = "Flat", Groupings = AthenaGroupings.None)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetFlatAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Log>("logs").ExecuteAsync(ct);
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }

        public string? Species { get; set; }

        public DateTimeOffset Seen { get; set; }
    }

    public class ZoneStats
    {
        public string? Zone { get; set; }

        public long Count { get; set; }

        public bool IsTotal { get; set; }
    }
}

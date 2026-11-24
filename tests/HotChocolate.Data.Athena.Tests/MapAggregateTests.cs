using System.Reflection;
using System.Text.RegularExpressions;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// AGG-24
public partial class MapAggregateTests
{
    // Every item of the statement is a column of the answer; the maps come as JSON, the other values as numbers.
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*) FROM (")
            ? new AthenaResultSet(["_col0"], [["1"]])
            : Result(sql)
    };

    [GeneratedRegex("AS \"([^\"]+)\"")]
    private static partial Regex Alias();

    private static AthenaResultSet Result(string sql)
    {
        var columns = Alias().Matches(sql).Select(m => m.Groups[1].Value).ToArray();

        return new AthenaResultSet(
            columns,
            [[.. columns.Select(c => c.StartsWith("k_") ? "ann" : c.StartsWith("mapagg_") ? """{"b":20.5,"a":10,"c":null}""" : "1")]]);
    }

    [Fact]
    public async Task The_values_of_a_group_are_a_dictionary_by_another_column()
    {
        var json = await ExecuteAsync(
            "{ salesAggregate(groupBy: [OWNER]) { keys { owner } mapAgg { amount(key: DAY) { key value } } } }");

        Assert.Equal(
            """
            SELECT "owner" AS "k_owner", CAST(map_from_entries(slice(array_sort(map_entries(map_agg(CAST("day" AS varchar), "amount"))), 1, 100)) AS JSON) AS "mapagg_amount_day_100" FROM "sales" GROUP BY "owner" LIMIT 100
            """.Trim(),
            _runner.Sql);

        // The entries come in the order of the keys, whatever the engine printed.
        Assert.Matches("""(?s)"mapAgg": \{\s*"amount": \[\s*\{\s*"key": "a",\s*"value": 10\s*\},\s*\{\s*"key": "b",\s*"value": 20.5\s*\},\s*\{\s*"key": "c",\s*"value": null""", json);
    }

    [Fact]
    public async Task The_number_of_entries_is_the_limit_of_the_field()
    {
        await ExecuteAsync("{ salesAggregate { mapAgg { amount(key: OWNER, limit: 3) { key } } } }");

        Assert.Contains("1, 3)) AS JSON)", _runner.Sql);
        Assert.Contains("AS \"mapagg_amount_owner_3\"", _runner.Sql);
    }

    [Fact]
    public async Task The_limit_is_bounded_by_the_server()
    {
        var json = await TestGateway.ExecuteAsync<Query>("{ salesAggregate { mapAgg { amount(key: OWNER, limit: 500) { key } } } }", _runner);

        Assert.Contains("`limit` of `amount` has to be within [1, 100]", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_same_column_by_two_keys_is_two_values()
    {
        await ExecuteAsync(
            """
            {
              salesAggregate {
                mapAgg {
                  byDay: amount(key: DAY) { key value }
                  byOwner: amount(key: OWNER) { key value }
                }
              }
            }
            """);

        Assert.Contains("AS \"mapagg_amount_day_100\"", _runner.Sql);
        Assert.Contains("AS \"mapagg_amount_owner_100\"", _runner.Sql);
    }

    [Fact]
    public async Task A_condition_on_the_field_narrows_the_rows_of_the_dictionary()
    {
        await ExecuteAsync(
            """{ salesAggregate { mapAgg { amount(key: DAY, where: { owner: { eq: "ann" } }) { key value } } } }""");

        Assert.Contains("""map_agg(CAST("day" AS varchar), "amount") FILTER (WHERE "owner" = 'ann')""", _runner.Sql);
        Assert.Matches("""AS "mapagg_amount_day_100_f[0-9a-f]{12}" FROM""", _runner.Sql);
    }

    [Fact]
    public async Task A_binary_column_cannot_be_the_key()
    {
        // Binary columns are not among the columns of an aggregation: the engine cannot turn them into text keys.
        var json = await TestGateway.ExecuteAsync<Query>("{ salesAggregate { mapAgg { amount(key: BLOB) { key } } } }", _runner);

        Assert.Contains("BLOB", json);
        Assert.Contains("\"errors\"", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_key_is_required()
    {
        var json = await TestGateway.ExecuteAsync<Query>("{ salesAggregate { mapAgg { amount { key } } } }", _runner);

        Assert.Contains("key", json);
        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_schema_has_the_field_and_a_pair_per_column()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        Assert.Contains("mapAgg: SaleMapAggFields!", schema);
        Assert.Matches(@"(?s)amount\(.*?key: SaleField!.*?\): \[SaleAmountMapEntry!\]", Block(schema, "type SaleMapAggFields"));

        var entry = Block(schema, "type SaleAmountMapEntry");

        Assert.Contains("key: String!", entry);
        Assert.Contains("value: Decimal", entry);

        // A dictionary has no single number to compare with or to sort by.
        Assert.DoesNotContain("MAP_AGG", Block(schema, "enum AthenaAggregateFunction "));
    }

    [Fact]
    public async Task The_server_may_remove_the_function()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        Assert.DoesNotContain("mapAgg", Block(schema, "type PlainAggregate "));
    }

    [Fact]
    public async Task The_column_of_the_keys_needs_the_right_to_read_it()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddScoped<IAthenaColumnAuthorizer, DenyOwner>());

        var json = (await executor.ExecuteAsync(
            "{ salesAggregate { mapAgg { amount(key: OWNER) { key } } } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public void The_description_has_a_map_for_the_server()
    {
        var builder = new AthenaAggregateBuilder<Sale, OwnerMap>()
            .Key(r => r.Owner, s => s.Owner)
            .MapAgg(r => r.Amounts, s => s.Day, s => s.Amount);

        Assert.Equal(
            """map_agg("day", "amount")""",
            builder.Items.Single(i => !i.IsKey).Sql);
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

    private sealed class DenyOwner : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(Sale.Owner);
    }

    public class Query
    {
        [UseAthenaAggregation<Sale>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetSalesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sale>("sales").ExecuteAsync(ct);

        [UseAthenaAggregation<Sale>(Name = "Plain", Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Sum)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPlainAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sale>("sales").ExecuteAsync(ct);
    }

    public class Sale
    {
        public string Id { get; set; } = string.Empty;

        public string? Owner { get; set; }

        public DateOnly Day { get; set; }

        public decimal Amount { get; set; }

        public byte[]? Blob { get; set; }
    }

    public class OwnerMap
    {
        public string? Owner { get; set; }

        public Dictionary<DateOnly, decimal>? Amounts { get; set; }
    }
}

using System.Reflection;
using System.Text.RegularExpressions;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// AGG-23
public partial class FieldFilterTests
{
    // The columns of a statement are the aliases of its select items: the condition on a field puts a suffix on its own.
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

        return new AthenaResultSet(columns, [[.. columns.Select((c, i) => c.StartsWith("k_") ? "acme" : c.StartsWith("arrayagg_") ? "[\"sale\"]" : (i + 10).ToString())]]);
    }

    [Fact]
    public async Task A_function_sees_only_the_rows_that_satisfy_the_condition_of_its_field()
    {
        var json = await ExecuteAsync(
            """{ entriesAggregate(groupBy: [ACCOUNT]) { keys { account } sum { amount(where: { kind: { eq: "sale" } }) } } }""");

        Assert.Matches(
            """^SELECT "account" AS "k_account", sum\("amount"\) FILTER \(WHERE "kind" = 'sale'\) AS "sum_amount_f[0-9a-f]{12}" FROM "entries" GROUP BY "account" LIMIT 100$""",
            _runner.Sql);
        Assert.Contains("\"amount\": 11", json);
    }

    [Fact]
    public async Task The_same_function_with_and_without_a_condition_is_two_values()
    {
        var json = await ExecuteAsync(
            """
            {
              entriesAggregate(groupBy: [ACCOUNT]) {
                sum {
                  all: amount
                  sales: amount(where: { kind: { eq: "sale" } })
                  refunds: amount(where: { kind: { eq: "refund" } })
                }
              }
            }
            """);

        var aliases = Alias().Matches(_runner.Sql!).Select(m => m.Groups[1].Value).Where(a => !a.StartsWith("k_")).ToArray();

        Assert.Equal(3, aliases.Distinct().Count());
        Assert.Contains("sum_amount", aliases);
        Assert.Contains("FILTER (WHERE \"kind\" = 'sale')", _runner.Sql);
        Assert.Contains("FILTER (WHERE \"kind\" = 'refund')", _runner.Sql);
        Assert.Contains("\"all\": ", json);
        Assert.Contains("\"sales\": ", json);
        Assert.Contains("\"refunds\": ", json);
    }

    [Fact]
    public async Task The_count_of_the_group_takes_a_condition_too()
    {
        var json = await ExecuteAsync(
            """{ entriesAggregate(groupBy: [ACCOUNT]) { count refunds: count(where: { kind: { eq: "refund" } }) } }""");

        Assert.Matches(
            """^SELECT "account" AS "k_account", count\(\*\) AS "count", count\(\*\) FILTER \(WHERE "kind" = 'refund'\) AS "count_f[0-9a-f]{12}" FROM""",
            _runner.Sql);
        Assert.Contains("\"refunds\": ", json);
    }

    [Fact]
    public async Task A_condition_may_combine_columns_and_come_from_a_variable()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);
        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("query($w: EntryFilterInput) { entriesAggregate(groupBy: [ACCOUNT]) { avg { amount(where: $w) } } }")
                .SetVariableValues(new Dictionary<string, object?>
                {
                    ["w"] = new Dictionary<string, object?>
                    {
                        ["and"] = new object[]
                        {
                            new Dictionary<string, object?> { ["kind"] = new Dictionary<string, object?> { ["eq"] = "sale" } },
                            new Dictionary<string, object?> { ["qty"] = new Dictionary<string, object?> { ["gte"] = 2 } }
                        }
                    }
                })
                .Build());

        Assert.DoesNotContain("\"errors\"", result.ToJson());
        Assert.Contains("avg(\"amount\") FILTER (WHERE (\"kind\" = 'sale' AND \"qty\" >= 2)) AS", _runner.Sql);
    }

    [Fact]
    public async Task An_empty_condition_filters_nothing()
    {
        var json = await ExecuteAsync("{ entriesAggregate { sum { amount(where: {}) } } }");

        Assert.DoesNotContain("FILTER", _runner.Sql);
        Assert.Contains("\"amount\": ", json);
    }

    [Fact]
    public async Task The_condition_goes_into_the_functions_of_two_columns_and_the_collecting_ones()
    {
        await ExecuteAsync(
            """
            {
              entriesAggregate(groupBy: [ACCOUNT]) {
                maxBy { kind(by: QTY, where: { amount: { gt: 0 } }) }
                arrayAgg { kind(limit: 3, where: { amount: { gt: 0 } }) }
                listAgg { kind(where: { amount: { gt: 0 } }) }
                approxPercentile(percentile: 0.9) { amount(where: { amount: { gt: 0 } }) }
              }
            }
            """);

        var sql = _runner.Sql!;

        Assert.Contains("max_by(\"kind\", \"qty\") FILTER (WHERE \"amount\" > 0) AS \"maxby_kind_qty_f", sql);
        Assert.Contains("FILTER (WHERE \"kind\" IS NOT NULL AND (\"amount\" > 0)), 1, 3)", sql);
        Assert.Contains("WITHIN GROUP (ORDER BY \"kind\" ASC) FILTER (WHERE \"amount\" > 0) AS \"listagg_kind_none_", sql);
        Assert.Contains("FILTER (WHERE \"amount\" > 0) AS \"approxpercentile_0_9_amount_f", sql);
    }

    [Fact]
    public async Task The_columns_of_the_condition_need_the_right_to_filter_by_them()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddScoped<IAthenaColumnAuthorizer, DenyKind>());

        var json = (await executor.ExecuteAsync(
            """{ entriesAggregate { sum { amount(where: { kind: { eq: "sale" } }) } } }""")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_condition_of_a_field_is_not_a_predicate_of_the_query()
    {
        // The rows of the other functions are not narrowed, and no partition column counts as restricted by it.
        var json = await ExecuteAsync(
            """{ entriesAggregate { count sum { amount(where: { day: { eq: "2024-01-02" } }) } } }""");

        Assert.Contains("FROM \"entries\" LIMIT 100", _runner.Sql);
        Assert.DoesNotContain(" WHERE ", _runner.Sql!.Replace("FILTER (WHERE ", ""));
        Assert.DoesNotContain("\"errors\"", json);
    }

    [Fact]
    public async Task The_server_may_allow_no_conditions_on_the_fields()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        Assert.Contains("where: EntryFilterInput", Block(schema, "type EntrySumFields"));
        Assert.Contains("where: EntryFilterInput", Block(schema, "type EntryAggregate "));

        var strict = Block(schema, "type PlainAggregate ");

        Assert.DoesNotContain("where", strict);
        Assert.DoesNotContain("where", Block(schema, "type PlainSumFields"));
    }

    [Fact]
    public async Task The_server_limits_the_fields_with_a_condition()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            """
            {
              fewAggregate {
                sum { a: amount(where: { qty: { eq: 1 } }) b: amount(where: { qty: { eq: 2 } }) c: amount(where: { qty: { eq: 3 } }) }
              }
            }
            """,
            _runner);

        Assert.Contains("More than 2 fields have a `where`", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public void A_negative_limit_is_a_mistake()
    {
        var ex = Assert.Throws<ArgumentException>(() => AthenaAggregationModel.Create(
            typeof(Entry),
            new AthenaAggregationSettings { MaxFieldFilters = -1 }));

        Assert.Contains("MaxFieldFilters", ex.Message);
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

    private sealed class DenyKind : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => !(property.Name == nameof(Entry.Kind) && usage == AthenaColumnUsage.Filter);
    }

    public class Query
    {
        [UseAthenaAggregation<Entry>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEntriesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Entry>("entries").ExecuteAsync(ct);

        [UseAthenaAggregation<Entry>(Name = "Plain", FieldFilters = false)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPlainAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Entry>("entries").ExecuteAsync(ct);

        [UseAthenaAggregation<Entry>(Name = "Few", MaxFieldFilters = 2)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetFewAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Entry>("entries").ExecuteAsync(ct);
    }

    public class Entry
    {
        public string Id { get; set; } = string.Empty;

        public string? Account { get; set; }

        public string? Kind { get; set; }

        public decimal Amount { get; set; }

        public int Qty { get; set; }

        public DateOnly Day { get; set; }
    }
}

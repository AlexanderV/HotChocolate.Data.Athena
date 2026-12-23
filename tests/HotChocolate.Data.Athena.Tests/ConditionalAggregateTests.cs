using HotChocolate.Resolvers;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena.Tests;

// AGG-06
public class ConditionalAggregateTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("k_kind")
            ? new AthenaResultSet(
                ["k_kind", "countif_paid", "countif_refunded", "booland_paid", "boolor_refunded"],
                [["sale", "2", "1", "false", "true"], ["refund", "0", null, null, null]])
            : new AthenaResultSet(
                ["kind", "count", "paidcount", "refunds", "allpaid", "anybig", "paidtotal", "many"],
                [["sale", "3", "2", "0", "false", "true", "30.00", "2"]])
    };

    [Fact]
    public async Task Conditions_count_and_restrict_aggregates_in_the_description()
    {
        var json = await ExecuteAsync("{ paymentStats { kind count paidCount refunds allPaid anyBig paidTotal many } }");

        Assert.Equal(
            """
            SELECT "kind" AS "kind", count(*) AS "count", count_if("paid") AS "paidcount", count_if("kind" = 'refund') AS "refunds", bool_and("paid") AS "allpaid", bool_or("amount" > 100) AS "anybig", sum("amount") FILTER (WHERE "paid") AS "paidtotal", count(*) FILTER (WHERE "amount" >= 10 AND "kind" <> 'x') AS "many" FROM "payments" GROUP BY "kind" LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"paidCount\": 2", json);
        Assert.Contains("\"allPaid\": false", json);
        Assert.Contains("\"anyBig\": true", json);
        Assert.Contains("\"paidTotal\": 30.00", json);
    }

    [Fact]
    public async Task A_filtered_aggregate_can_be_filtered_by_having()
    {
        await ExecuteAsync("{ filteredGroups { kind } }");

        Assert.Equal(
            """
            SELECT "kind" AS "kind" FROM "payments" GROUP BY "kind" HAVING sum("amount") FILTER (WHERE "paid") > 5 LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public void Filter_belongs_to_the_aggregate_declared_before_it()
    {
        Assert.Contains("declared just before", Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Payment, PaymentStats>().Filter(p => p.Paid)).Message);

        Assert.Contains("declared just before", Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Payment, PaymentStats>()
                .Key(s => s.Kind, p => p.Kind)
                .Filter(p => p.Paid)).Message);

        Assert.Contains("declared just before", Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Payment, PaymentStats>()
                .Count(s => s.Count)
                .Rank(s => s.Many, w => w.OrderBy(s => s.Count))
                .Filter(p => p.Paid)).Message);

        Assert.Contains("filter already", Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Payment, PaymentStats>()
                .Count(s => s.Count)
                .Filter(p => p.Paid)
                .Filter(p => p.Amount > 1)).Message);
    }

    [Fact]
    public void A_condition_without_a_translation_is_refused()
        => Assert.Throws<NotSupportedException>(
            () => new AthenaAggregateBuilder<Payment, PaymentStats>().CountIf(s => s.Count, p => p.Kind!.GetHashCode() > 1));

    // ---- the client shapes them

    [Fact]
    public async Task Boolean_columns_get_conditional_functions_in_the_schema()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        Assert.Contains("countIf: PaymentCountIfFields!", schema);
        Assert.Contains("boolAnd: PaymentBoolAndFields!", schema);
        Assert.Contains("boolOr: PaymentBoolOrFields!", schema);
        Assert.Matches(@"(?s)paid\(.*?\): Long", Block(schema, "type PaymentCountIfFields"));
        Assert.Matches(@"(?s)refunded\(.*?\): Long", Block(schema, "type PaymentCountIfFields"));
        Assert.Matches(@"(?s)paid\(.*?\): Boolean", Block(schema, "type PaymentBoolAndFields"));
        Assert.DoesNotContain("amount", Block(schema, "type PaymentBoolAndFields"));
        Assert.Equal(
            "COUNT, COUNT_DISTINCT, APPROX_DISTINCT, SUM, AVG, MIN, MAX, APPROX_PERCENTILE, COUNT_IF, BOOL_AND, BOOL_OR, STDDEV_SAMP, STDDEV_POP, VAR_SAMP, VAR_POP, SKEWNESS, KURTOSIS, GEOMETRIC_MEAN",
            string.Join(", ", Block(schema, "enum PaymentAggregateFunction ").Split('\n', StringSplitOptions.TrimEntries)));

        // An entity without a boolean column keeps the enum it always had.
        Assert.Contains("enum AthenaAggregateFunction", schema);
        Assert.DoesNotContain("countIf: PlainCountIf", schema);
        Assert.DoesNotContain("COUNT_IF", Block(schema, "enum AthenaAggregateFunction "));
    }

    [Fact]
    public async Task The_client_counts_and_reduces_by_a_boolean_column()
    {
        var json = await ExecuteAsync(
            """
            {
              paymentsAggregate(groupBy: [KIND], order: [{ function: COUNT_IF, field: PAID, direction: DESC }]) {
                keys { kind }
                countIf { paid refunded }
                boolAnd { paid }
                boolOr { refunded }
              }
            }
            """);

        Assert.Equal(
            """
            SELECT "kind" AS "k_kind", count_if("paid") AS "countif_paid", count_if("refunded") AS "countif_refunded", bool_and("paid") AS "booland_paid", bool_or("refunded") AS "boolor_refunded" FROM "payments" GROUP BY "kind" ORDER BY count_if("paid") DESC LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"countIf\": {", json);
        Assert.Contains("\"paid\": 2", json);
        Assert.Contains("\"boolAnd\": {", json);
        Assert.Contains("\"paid\": false", json);
        Assert.Contains("\"refunded\": true", json);
    }

    [Fact]
    public async Task A_group_can_be_kept_by_the_number_of_rows_that_satisfy_a_column()
    {
        await ExecuteAsync("{ paymentsAggregate(groupBy: [KIND], having: [{ function: COUNT_IF, field: PAID, gte: 2 }]) { keys { kind } } }");

        Assert.Contains("HAVING count_if(\"paid\") >= 2", _runner.Sql);
    }

    [Fact]
    public async Task A_truth_value_has_no_number_to_be_compared_with()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            "{ paymentsAggregate(having: [{ function: BOOL_AND, field: PAID, gt: 0 }]) { count } }",
            _runner);

        Assert.Contains("no number to compare with", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_server_allows_the_conditional_functions_one_by_one()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");
        var group = Block(schema, "type FlagsAggregate ");

        Assert.Contains("countIf", group);
        Assert.Contains("boolOr", group);
        Assert.DoesNotContain("boolAnd", group);
        Assert.Equal("COUNT_IF, BOOL_OR", string.Join(", ", Block(schema, "enum FlagsAggregateFunction ").Split('\n', StringSplitOptions.TrimEntries)));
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
        return block[..block.IndexOf('}')].TrimStart(' ', '{').Trim();
    }

    public class Query
    {
        public IExecutable<PaymentStats> GetPaymentStats(IResolverContext context)
            => context.AthenaAggregate<Payment, PaymentStats>("payments", g => g
                .Key(s => s.Kind, p => p.Kind)
                .Count(s => s.Count)
                .CountIf(s => s.PaidCount, p => p.Paid)
                .CountIf(s => s.Refunds, p => p.Kind == "refund")
                .BoolAnd(s => s.AllPaid, p => p.Paid)
                .BoolOr(s => s.AnyBig, p => p.Amount > 100)
                .Sum(s => s.PaidTotal, p => p.Amount).Filter(p => p.Paid)
                .Count(s => s.Many).Filter(p => p.Amount >= 10 && p.Kind != "x"));

        public IExecutable<PaymentStats> GetFilteredGroups(IResolverContext context)
            => context.AthenaAggregate<Payment, PaymentStats>("payments", g => g
                .Key(s => s.Kind, p => p.Kind)
                .Sum(s => s.PaidTotal, p => p.Amount).Filter(p => p.Paid)
                .Having(s => s.PaidTotal, AthenaComparison.GreaterThan, 5));

        [UseAthenaAggregation<Payment>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPaymentsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Payment>("payments").ExecuteAsync(ct);

        [UseAthenaAggregation<Plain>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPlainAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Plain>("plain").ExecuteAsync(ct);

        [UseAthenaAggregation<Payment>(
            Name = "Flags",
            Functions = AthenaAggregateFunctions.CountIf | AthenaAggregateFunctions.BoolOr)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetFlagsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Payment>("payments").ExecuteAsync(ct);
    }

    public class Payment
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        public bool Paid { get; set; }

        public bool? Refunded { get; set; }

        public decimal Amount { get; set; }
    }

    public class Plain
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public int Qty { get; set; }
    }

    public class PaymentStats
    {
        public string? Kind { get; set; }

        public long Count { get; set; }

        public long PaidCount { get; set; }

        public long Refunds { get; set; }

        public bool? AllPaid { get; set; }

        public bool? AnyBig { get; set; }

        public decimal? PaidTotal { get; set; }

        public long Many { get; set; }
    }
}

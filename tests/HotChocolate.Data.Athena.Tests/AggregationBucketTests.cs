using System.Reflection;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

/// <summary>AGG-03: percentiles, time buckets and the place of NULL in an aggregation shaped by the client.</summary>
public class AggregationBucketTests
{
    private readonly FakeRunner _runner = new()
    {
        ResultSet = new AthenaResultSet(
            [
                "k_customer", "k_created", "k_day", "count",
                "approxpercentile_0_5_qty", "approxpercentile_0_9_qty", "approxpercentile_0_9_amount", "approxpercentile_0_9_weight"
            ],
            [["acme", "2024-01-15 00:00:00.000 Europe/Kyiv", "2024-01-15", "2", "3", "5", "19.05", "1.5"]])
    };

    [Fact]
    public async Task Percentiles_of_one_query_differ_by_the_argument()
    {
        var json = await ExecuteAsync(
            """
            {
              ordersAggregate(groupBy: [CUSTOMER]) {
                keys { customer }
                median: approxPercentile { qty }
                p90: approxPercentile(percentile: 0.9) { qty amount weight }
              }
            }
            """);

        Assert.Equal(
            """
            SELECT "customer" AS "k_customer", approx_percentile("qty", 0.5) AS "approxpercentile_0_5_qty", approx_percentile("qty", 0.9) AS "approxpercentile_0_9_qty", approx_percentile(CAST("amount" AS double), 0.9) AS "approxpercentile_0_9_amount", approx_percentile("weight", 0.9) AS "approxpercentile_0_9_weight" FROM "orders" GROUP BY "customer" LIMIT 100
            """.Trim(),
            _runner.Sql);

        Assert.Contains("\"median\": {\n          \"qty\": 3\n        }", json.ReplaceLineEndings("\n"));
        Assert.Contains("\"qty\": 5", json);
        Assert.Contains("\"amount\": 19.05", json);
        Assert.Contains("\"weight\": 1.5", json);
    }

    [Fact]
    public async Task The_percentile_can_be_a_variable()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("query($p: Float!) { ordersAggregate { approxPercentile(percentile: $p) { qty } } }")
                .SetVariableValues(new Dictionary<string, object?> { ["p"] = 0.9 })
                .Build());

        var json = result.ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            """SELECT approx_percentile("qty", 0.9) AS "approxpercentile_0_9_qty" FROM "orders" LIMIT 100""",
            _runner.Sql);
        Assert.Contains("\"qty\": 5", json);
    }

    [Fact]
    public async Task Having_and_order_take_a_percentile()
    {
        await ExecuteAsync(
            """
            {
              ordersAggregate(
                groupBy: [CUSTOMER]
                having: [{ function: APPROX_PERCENTILE, field: QTY, percentile: 0.99, gt: 5 }]
                order: [{ function: APPROX_PERCENTILE, field: AMOUNT, direction: DESC }]
              ) { keys { customer } }
            }
            """);

        Assert.Equal(
            """
            SELECT "customer" AS "k_customer" FROM "orders" GROUP BY "customer" HAVING approx_percentile("qty", 0.99) > 5 ORDER BY approx_percentile(CAST("amount" AS double), 0.5) DESC LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Rows_are_grouped_by_the_start_of_a_time_bucket()
    {
        var json = await ExecuteAsync(
            """
            {
              ordersAggregate(
                timeBuckets: [{ field: CREATED, unit: DAY }]
                order: [{ key: CREATED, direction: DESC, nulls: LAST }]
              ) { keys { created } count }
            }
            """);

        Assert.Equal(
            """
            SELECT date_trunc('day', "created") AS "k_created", count(*) AS "count" FROM "orders" GROUP BY date_trunc('day', "created") ORDER BY date_trunc('day', "created") DESC NULLS LAST LIMIT 100
            """.Trim(),
            _runner.Sql);

        // 2024-01-15 00:00 in Kyiv.
        Assert.Contains("2024-01-15T00:00:00+02:00", json);
    }

    [Fact]
    public async Task A_time_zone_moves_the_borders_of_the_buckets()
    {
        await ExecuteAsync(
            """
            {
              ordersAggregate(
                timeBuckets: [{ field: CREATED, unit: MONTH, timeZone: "Europe/Kyiv" }, { field: SHIPPED, unit: HOUR, timeZone: "-05:30" }]
                groupBy: [CUSTOMER]
              ) { keys { created shipped customer } count }
            }
            """);

        Assert.Equal(
            """
            SELECT date_trunc('month', "created" AT TIME ZONE 'Europe/Kyiv') AS "k_created", date_trunc('hour', "shipped" AT TIME ZONE '-05:30') AS "k_shipped", "customer" AS "k_customer", count(*) AS "count" FROM "orders" GROUP BY date_trunc('month', "created" AT TIME ZONE 'Europe/Kyiv'), date_trunc('hour', "shipped" AT TIME ZONE '-05:30'), "customer" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Subtotals_by_an_expression_are_grouped_in_a_derived_table()
    {
        // ROLLUP and CUBE take column references only.
        await ExecuteAsync(
            """
            {
              ordersAggregate(
                where: { qty: { gt: 0 } }
                timeBuckets: [{ field: CREATED, unit: MONTH }]
                groupBy: [CUSTOMER, CUSTOMER_UPPER]
                grouping: ROLLUP
                having: [{ function: COUNT, gt: 1 }]
                order: [{ key: CREATED, direction: DESC, nulls: FIRST }, { key: CUSTOMER_UPPER }, { function: SUM, field: QTY }]
              ) { keys { created customer customerUpper } count sum { qty } }
            }
            """);

        Assert.Equal(
            """
            SELECT "athena_g1" AS "k_created", "customer" AS "k_customer", "athena_g2" AS "k_customerupper", count(*) AS "count", sum("qty") AS "sum_qty" FROM (SELECT *, date_trunc('month', "created") AS "athena_g1", (upper("customer")) AS "athena_g2" FROM "orders" WHERE "qty" > 0) GROUP BY ROLLUP ("athena_g1", "customer", "athena_g2") HAVING count(*) > 1 ORDER BY "athena_g1" DESC NULLS FIRST, "athena_g2" ASC, sum("qty") ASC LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Subtotals_of_a_server_side_aggregate_by_an_expression()
    {
        await ExecuteAsync("{ shouting { customer qty } }");

        Assert.Equal(
            """
            SELECT "athena_g1" AS "customer", count(*) AS "qty" FROM (SELECT *, (upper("customer")) AS "athena_g1" FROM "orders") GROUP BY CUBE ("athena_g1") LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Theory]
    [InlineData("MINUTE", "minute")]
    [InlineData("HOUR", "hour")]
    [InlineData("DAY", "day")]
    [InlineData("WEEK", "week")]
    [InlineData("MONTH", "month")]
    [InlineData("QUARTER", "quarter")]
    [InlineData("YEAR", "year")]
    public async Task Every_unit_has_its_bucket(string unit, string expected)
    {
        await ExecuteAsync($"{{ ordersAggregate(timeBuckets: [{{ field: SHIPPED, unit: {unit} }}]) {{ count }} }}");

        Assert.Equal(
            $"""SELECT date_trunc('{expected}', "shipped") AS "k_shipped", count(*) AS "count" FROM "orders" GROUP BY date_trunc('{expected}', "shipped") LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_date_is_grouped_by_days_and_longer()
    {
        var json = await ExecuteAsync(
            "{ ordersAggregate(timeBuckets: [{ field: DAY, unit: WEEK }], order: [{ key: DAY }]) { keys { day } } }");

        Assert.Equal(
            """SELECT date_trunc('week', "day") AS "k_day" FROM "orders" GROUP BY date_trunc('week', "day") ORDER BY date_trunc('week', "day") ASC LIMIT 100""",
            _runner.Sql);
        Assert.Contains("\"day\": \"2024-01-15\"", json);
    }

    [Fact]
    public async Task Nulls_are_placed_where_the_client_says()
    {
        await ExecuteAsync(
            """
            {
              ordersAggregate(
                groupBy: [CUSTOMER]
                order: [{ key: CUSTOMER, nulls: FIRST }, { function: COUNT, direction: DESC, nulls: LAST }, { function: SUM, field: QTY }]
              ) { count }
            }
            """);

        Assert.Equal(
            """
            SELECT "customer" AS "k_customer", count(*) AS "count" FROM "orders" GROUP BY "customer" ORDER BY "customer" ASC NULLS FIRST, count(*) DESC NULLS LAST, sum("qty") ASC LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Theory]
    [InlineData("{ ordersAggregate { approxPercentile(percentile: 1.5) { qty } } }", "within [0, 1]")]
    [InlineData("{ ordersAggregate { approxPercentile(percentile: -0.1) { qty } } }", "within [0, 1]")]
    [InlineData("{ ordersAggregate(having: [{ function: APPROX_PERCENTILE, field: QTY, percentile: 2, gt: 1 }]) { count } }", "within [0, 1]")]
    [InlineData("{ ordersAggregate(having: [{ function: SUM, field: QTY, percentile: 0.5, gt: 1 }]) { count } }", "only for `APPROX_PERCENTILE`")]
    [InlineData("{ ordersAggregate(order: [{ function: AVG, field: QTY, percentile: 0.5 }]) { count } }", "only for `APPROX_PERCENTILE`")]
    [InlineData("{ ordersAggregate(having: [{ function: APPROX_PERCENTILE, field: CUSTOMER, gt: 1 }]) { count } }", "numeric")]
    [InlineData("{ ordersAggregate(timeBuckets: [{ field: DAY, unit: HOUR }]) { count } }", "a date cannot be grouped by `HOUR`")]
    [InlineData("""{ ordersAggregate(timeBuckets: [{ field: DAY, unit: MONTH, timeZone: "UTC" }]) { count } }""", "a date has no time zone")]
    [InlineData("{ ordersAggregate(groupBy: [CREATED], timeBuckets: [{ field: CREATED, unit: DAY }]) { count } }", "both in `groupBy` and in `timeBuckets`")]
    [InlineData("{ ordersAggregate(timeBuckets: [{ field: CREATED, unit: DAY }, { field: CREATED, unit: MONTH }]) { count } }", "more than once")]
    [InlineData("""{ ordersAggregate(timeBuckets: [{ field: CREATED, unit: DAY, timeZone: "Nowhere/City" }]) { count } }""", "time zone")]
    [InlineData("""{ ordersAggregate(timeBuckets: [{ field: CREATED, unit: DAY, timeZone: "UTC' OR '1'='1" }]) { count } }""", "time zone")]
    [InlineData("""{ ordersAggregate(timeBuckets: [{ field: CREATED, unit: DAY, timeZone: "+25:00" }]) { count } }""", "time zone")]
    [InlineData("{ ordersAggregate(order: [{ key: CREATED }]) { count } }", "not part of `groupBy`")]
    public async Task Invalid_arguments_are_reported(string query, string expected)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.Contains(expected, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_schema_offers_buckets_for_time_columns_and_percentiles_for_numbers()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);
        var schema = executor.Schema.ToString().ReplaceLineEndings("\n");

        Assert.Contains("enum OrderTimeField {\n  DAY\n  CREATED\n  SHIPPED\n}", schema);
        Assert.Contains("percentile: Float! = 0.5): OrderApproxPercentileFields!", schema);

        // A whole number stays whole, a decimal is computed as a double; text has no percentile.
        var percentiles = schema[schema.IndexOf("type OrderApproxPercentileFields", StringComparison.Ordinal)..];
        percentiles = percentiles[..percentiles.IndexOf('}')];
        Assert.Matches(@"(?s)amount\(.*?\): Float", percentiles);
        Assert.Matches(@"(?s)qty\(.*?\): Long", percentiles);
        Assert.Matches(@"(?s)weight\(.*?\): Float", percentiles);
        Assert.DoesNotContain("customer", percentiles);

        Assert.Contains("timeBuckets: [OrderTimeBucketInput!]", schema);
        Assert.Contains("enum AthenaTimeUnit {\n  MINUTE\n  HOUR\n  DAY\n  WEEK\n  MONTH\n  QUARTER\n  YEAR\n}", schema);
        Assert.Contains("enum AthenaNullOrder {\n  FIRST\n  LAST\n}", schema);

        // An entity without a date or a time has nothing to put into buckets, one without numbers has no percentile.
        var notes = schema[schema.IndexOf("notesAggregate(", StringComparison.Ordinal)..];
        notes = notes[..notes.IndexOf(')')];
        Assert.DoesNotContain("timeBuckets", notes);
        Assert.DoesNotContain("NoteTimeField", schema);
        Assert.DoesNotContain("NoteApproxPercentileFields", schema);
    }

    [Fact]
    public async Task A_bucket_needs_the_permission_to_group_by_the_column()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddScoped<IAthenaColumnAuthorizer, NoCreated>());

        var json = (await executor.ExecuteAsync(
            "{ ordersAggregate(timeBuckets: [{ field: CREATED, unit: DAY }]) { count } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_server_side_percentile_of_a_decimal_is_computed_as_a_double()
    {
        await ExecuteAsync("{ medians { customer amount qty } }");

        // approx_percentile has no decimal form: the engine would take the decimal as real and keep seven digits.
        Assert.Equal(
            """
            SELECT "customer" AS "customer", approx_percentile(CAST("amount" AS double), 0.5) AS "amount", approx_percentile("qty", 0.5) AS "qty" FROM "orders" GROUP BY "customer" LIMIT 100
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
        [UseAthenaAggregation<Order>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetOrdersAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);

        [UseAthenaAggregation<Note>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetNotesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Note>("notes").ExecuteAsync(ct);

        public IExecutable<Median> GetMedians(IResolverContext context)
            => context.AthenaAggregate<Order, Median>("orders", g => g
                .Key(m => m.Customer, o => o.Customer)
                .ApproxPercentile(m => m.Amount, o => o.Amount, 0.5)
                .ApproxPercentile(m => m.Qty, o => o.Qty, 0.5));

        public IExecutable<Median> GetShouting(IResolverContext context)
            => context.AthenaAggregate<Order, Median>("orders", g => g
                .Key(m => m.Customer, o => o.CustomerUpper)
                .Count(m => m.Qty)
                .Cube());
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public DateOnly? Day { get; set; }

        public string? Customer { get; set; }

        public decimal Amount { get; set; }

        public int Qty { get; set; }

        public double Weight { get; set; }

        public DateTimeOffset Created { get; set; }

        public DateTime? Shipped { get; set; }

        [AthenaExpression("upper(\"customer\")")]
        public string? CustomerUpper { get; set; }
    }

    public class Note
    {
        public string Id { get; set; } = string.Empty;

        public string? Text { get; set; }
    }

    public class Median
    {
        public string? Customer { get; set; }

        public double Amount { get; set; }

        public long Qty { get; set; }
    }

    private sealed class NoCreated : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(Order.Created) || usage != AthenaColumnUsage.Group;
    }
}

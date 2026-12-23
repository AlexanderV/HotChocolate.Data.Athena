using HotChocolate.Execution;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

public class GraphQLAggregationTests
{
    private readonly FakeRunner _runner = new()
    {
        ResultSet = new AthenaResultSet(
            ["k_customer", "count", "sum_amount", "sum_qty", "avg_qty", "max_created", "countdistinct_day", "approxdistinct_day"],
            [
                ["acme", "2", "30.50", "6", "3.0", "2024-01-15 11:00:00.000", "1", "1"],
                [null, "5", "138.74", "20", "4.0", "2024-01-17 00:00:00.000", "3", "3"]
            ])
    };

    [Fact]
    public async Task The_client_chooses_keys_functions_having_and_order()
    {
        var json = await ExecuteAsync(
            """
            {
              ordersAggregate(
                where: { day: { eq: "2024-01-15" } }
                groupBy: [CUSTOMER]
                having: [{ function: COUNT, gte: 2 }]
                order: [{ function: SUM, field: AMOUNT, direction: DESC }]
                grouping: ROLLUP
                take: 10
              ) {
                keys { customer day }
                count
                sum { amount qty }
                avg { qty }
                max { created }
                countDistinct { day }
                approxDistinct { day }
              }
            }
            """);

        Assert.Equal(
            """
            SELECT "customer" AS "k_customer", count(*) AS "count", sum("amount") AS "sum_amount", sum("qty") AS "sum_qty", avg("qty") AS "avg_qty", max("created") AS "max_created", count(DISTINCT "day") AS "countdistinct_day", approx_distinct("day") AS "approxdistinct_day" FROM "orders" WHERE "day" = '2024-01-15' GROUP BY ROLLUP ("customer") HAVING count(*) >= 2 ORDER BY sum("amount") DESC LIMIT 10
            """.Trim(),
            _runner.Sql);

        Assert.Contains("\"customer\": \"acme\"", json);
        Assert.Contains("\"day\": null", json);
        Assert.Contains("\"count\": 2", json);
        Assert.Contains("\"amount\": 30.50", json);
        Assert.Contains("\"qty\": 6", json);
        Assert.Contains("\"qty\": 3", json);
        Assert.Contains("2024-01-15T11:00:00", json);
        Assert.Contains("\"customer\": null", json);
    }

    [Fact]
    public async Task Without_group_by_the_totals_are_returned()
    {
        await ExecuteAsync("{ ordersAggregate { count min { amount } } }");

        Assert.Equal(
            """SELECT count(*) AS "count", min("amount") AS "min_amount" FROM "orders" LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Keys_alone_list_the_groups()
    {
        await ExecuteAsync(
            "{ ordersAggregate(groupBy: [DAY, CUSTOMER], order: [{ key: DAY, direction: DESC }, { key: CUSTOMER }], skip: 5) { keys { day customer } } }");

        Assert.Equal(
            """
            SELECT "day" AS "k_day", "customer" AS "k_customer" FROM "orders" GROUP BY "day", "customer" ORDER BY "day" DESC, "customer" ASC OFFSET 5 LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    // Pages of groups read by `skip` follow one another only in a fixed order: the keys complete what the client orders by, as the key
    // does for the rows of an entity, where the engine would otherwise pick a different order for every page.
    [Theory]
    // No order: the keys. A `skip` of 0 makes the list a page, as it does for the rows.
    [InlineData(
        "{ ordersAggregate(groupBy: [DAY, CUSTOMER], skip: 5) { count } }",
        """SELECT "day" AS "k_day", "customer" AS "k_customer", count(*) AS "count" FROM "orders" GROUP BY "day", "customer" ORDER BY "day" ASC, "customer" ASC OFFSET 5 LIMIT 100""")]
    [InlineData(
        "{ ordersAggregate(groupBy: [CUSTOMER], skip: 0) { count } }",
        """SELECT "customer" AS "k_customer", count(*) AS "count" FROM "orders" GROUP BY "customer" ORDER BY "customer" ASC LIMIT 100""")]
    // The order of the client comes first, the keys break its ties.
    [InlineData(
        "{ ordersAggregate(groupBy: [CUSTOMER], order: [{ function: COUNT, direction: DESC }], skip: 5) { count } }",
        """SELECT "customer" AS "k_customer", count(*) AS "count" FROM "orders" GROUP BY "customer" ORDER BY count(*) DESC, "customer" ASC OFFSET 5 LIMIT 100""")]
    // A key that the client orders by is not added a second time, in its own direction and with its own nulls.
    [InlineData(
        "{ ordersAggregate(groupBy: [DAY, CUSTOMER], order: [{ key: CUSTOMER, direction: DESC, nulls: FIRST }], skip: 5) { count } }",
        """SELECT "day" AS "k_day", "customer" AS "k_customer", count(*) AS "count" FROM "orders" GROUP BY "day", "customer" ORDER BY "customer" DESC NULLS FIRST, "day" ASC OFFSET 5 LIMIT 100""")]
    // Subtotals are groups too.
    [InlineData(
        "{ ordersAggregate(groupBy: [DAY, CUSTOMER], grouping: ROLLUP, skip: 1) { count } }",
        """SELECT "day" AS "k_day", "customer" AS "k_customer", count(*) AS "count" FROM "orders" GROUP BY ROLLUP ("day", "customer") ORDER BY "day" ASC, "customer" ASC OFFSET 1 LIMIT 100""")]
    // Without a `skip` the list is not a page: a sort costs, and most lists are read whole.
    [InlineData(
        "{ ordersAggregate(groupBy: [CUSTOMER]) { count } }",
        """SELECT "customer" AS "k_customer", count(*) AS "count" FROM "orders" GROUP BY "customer" LIMIT 100""")]
    [InlineData(
        "{ ordersAggregate(groupBy: [CUSTOMER], take: 3) { count } }",
        """SELECT "customer" AS "k_customer", count(*) AS "count" FROM "orders" GROUP BY "customer" LIMIT 3""")]
    // The totals are one row, there is nothing to order.
    [InlineData(
        "{ ordersAggregate(skip: 0) { count } }",
        """SELECT count(*) AS "count" FROM "orders" LIMIT 100""")]
    public async Task A_page_of_groups_is_ordered_by_the_keys_after_the_order_of_the_client(string query, string expected)
    {
        var json = await ExecuteAsync(query);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(expected, _runner.Sql);
    }

    [Fact]
    public async Task Having_and_order_can_use_aggregates_that_are_not_selected()
    {
        await ExecuteAsync(
            """
            {
              ordersAggregate(
                groupBy: [CUSTOMER]
                having: [{ function: AVG, field: QTY, gt: 1.5, lte: 10 }, { function: COUNT_DISTINCT, field: DAY, neq: 0 }]
                order: [{ function: COUNT, direction: DESC }]
                grouping: CUBE
              ) { keys { customer } }
            }
            """);

        Assert.Equal(
            """
            SELECT "customer" AS "k_customer" FROM "orders" GROUP BY CUBE ("customer") HAVING avg("qty") > 1.5 AND avg("qty") <= 10 AND count(DISTINCT "day") <> 0 ORDER BY count(*) DESC LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Server_predicates_and_the_partition_check_apply()
    {
        var json = await TestGateway.ExecuteAsync<Query>("{ tenantAggregate { count } }", _runner);
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);

        await ExecuteAsync("""{ tenantAggregate(where: { day: { in: ["2024-01-15"] } }, groupBy: [KIND]) { keys { kind } count } }""");

        Assert.Equal(
            """
            SELECT "kind" AS "k_kind", count(*) AS "count" FROM "events" WHERE "day" IN ('2024-01-15') AND "tenant" = 'acme' GROUP BY "kind" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Theory]
    [InlineData("{ ordersAggregate(having: [{ function: SUM, gt: 1 }]) { count } }", "requires `field`")]
    [InlineData("{ ordersAggregate(having: [{ function: SUM, field: CUSTOMER, gt: 1 }]) { count } }", "numeric")]
    [InlineData("{ ordersAggregate(order: [{ direction: ASC }]) { count } }", "`key` or `function`")]
    [InlineData("{ ordersAggregate(order: [{ key: DAY }]) { count } }", "not part of `groupBy`")]
    public async Task Invalid_arguments_are_reported(string query, string expected)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.Contains(expected, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_schema_exposes_only_what_makes_sense()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);
        var schema = executor.Schema.ToString();

        Assert.Contains("enum OrderField", schema);
        Assert.Contains("type OrderAggregate", schema);
        Assert.Contains("type OrderAggregateKeys", schema);

        // Text has no sum, complex columns have no aggregates at all.
        var sum = schema[schema.IndexOf("type OrderSumFields", StringComparison.Ordinal)..];
        sum = sum[..sum.IndexOf('}')];
        Assert.Contains("amount", sum);
        Assert.Contains("qty", sum);
        Assert.DoesNotContain("customer", sum);
        Assert.DoesNotContain("TAGS", schema[schema.IndexOf("enum OrderField", StringComparison.Ordinal)..][..200]);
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

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetTenantAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("events").Where(e => e.Tenant, "acme").ExecuteAsync(ct);
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public string? Day { get; set; }

        public string? Customer { get; set; }

        public decimal Amount { get; set; }

        public int Qty { get; set; }

        public DateTimeOffset Created { get; set; }

        public List<string>? Tags { get; set; }
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }

        public string? Tenant { get; set; }

        public string? Kind { get; set; }
    }
}

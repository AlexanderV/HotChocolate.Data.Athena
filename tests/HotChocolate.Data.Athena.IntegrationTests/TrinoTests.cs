using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

[Collection(TrinoCollection.Name)]
public class TrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Filters_sorts_and_pages()
    {
        var data = await trino.ExecuteAsync(
            """{ orders(where: { qty: { gte: 2 }, customer: { neq: null } }, order: [{ amount: DESC }], skip: 1, take: 2) { id amount } }""");

        Assert.Equal(["o-3", "o-5"], Ids(data.GetProperty("orders")));
        Assert.Equal(7.25m, data.GetProperty("orders")[0].GetProperty("amount").GetDecimal());
    }

    [Theory]
    [InlineData("""customer: { eq: "it's" }""", "o-5")]
    [InlineData("""customer: { in: ["globex", "none"] }""", "o-3")]
    [InlineData("""customer: { eq: null }""", "o-4")]
    [InlineData("""customer: { in: ["globex", null] }""", "o-3,o-4")]
    [InlineData("""customer: { in: [null] }""", "o-4")]
    [InlineData("""customer: { nin: ["acme", null] }""", "o-3,o-5")]
    [InlineData("""customer: { nin: [null] }""", "o-1,o-2,o-3,o-5")]
    [InlineData("""customer: { startsWith: "glo" }""", "o-3")]
    [InlineData("""customer: { ncontains: "c" }""", "o-3,o-5")]
    [InlineData("""or: [{ qty: { lt: 2 } }, { and: [{ day: { eq: "2024-01-16" } }, { qty: { gt: 5 } }] }]""", "o-1,o-4")]
    [InlineData("""created: { gte: "2024-01-16T23:59:59Z" }""", "o-4,o-5")]
    [InlineData("""amount: { ngt: 7.25 }""", "o-3,o-5")]
    [InlineData("""customerUpper: { eq: "ACME" }""", "o-1,o-2")]
    public async Task Scalar_filters_return_the_right_rows(string where, string expected)
        => Assert.Equal(expected, string.Join(",", await FilterAsync(where)));

    [Theory]
    [InlineData("""address: { city: { eq: "Kyiv" } }""", "o-1,o-3")]
    [InlineData("""address: { zip: { gt: 60000 } }""", "o-2,o-5")]
    [InlineData("""tags: { some: { eq: "vip" } }""", "o-1")]
    [InlineData("""tags: { all: { eq: "new" } }""", "o-2,o-3")]
    [InlineData("""tags: { none: { eq: "new" } }""", "o-3,o-4")]
    [InlineData("""tags: { any: true }""", "o-1,o-2,o-4")]
    [InlineData("""tags: { any: false }""", "o-3")]
    [InlineData("""tags: { some: { startsWith: "50%_" } }""", "o-4")]
    [InlineData("""tags: { some: { contains: "%" } }""", "o-4")]
    [InlineData("""lines: { some: { sku: { eq: "s-1" }, qty: { gt: 1 } } }""", "o-1")]
    [InlineData("""lines: { some: { qty: { gte: 7 } } }""", "o-2")]
    public async Task Nested_filters_return_the_right_rows(string where, string expected)
        => Assert.Equal(expected, string.Join(",", await FilterAsync(where)));

    [Fact]
    public async Task Names_with_dots_are_addressed_by_their_parts()
    {
        var data = await trino.ExecuteAsync("{ sales { id customerInfo { name } } }");

        Assert.Equal("s-1", data.GetProperty("sales")[0].GetProperty("id").GetString());
        Assert.Equal("Acme Corp", data.GetProperty("sales")[0].GetProperty("customerInfo").GetProperty("name").GetString());
    }

    // BUG-03
    [Fact]
    public async Task A_timestamp_without_zone_is_compared_with_a_literal_of_its_type()
    {
        var first = await trino.ExecuteAsync(
            """{ plainOrders(first: 1, where: { created: { gte: "2024-01-16T09:00:00Z" } }, order: [{ created: ASC }]) { nodes { id created } pageInfo { endCursor } } }""");

        var page = first.GetProperty("plainOrders");

        Assert.Equal("o-3", page.GetProperty("nodes")[0].GetProperty("id").GetString());
        Assert.StartsWith("2024-01-16T09:00:00", page.GetProperty("nodes")[0].GetProperty("created").GetString());

        var next = await trino.ExecuteAsync(
            $$"""{ plainOrders(first: 5, after: "{{page.GetProperty("pageInfo").GetProperty("endCursor").GetString()}}", where: { created: { gte: "2024-01-16T09:00:00Z" } }, order: [{ created: ASC }]) { nodes { id } } }""");

        Assert.Equal(["o-4", "o-5"], Ids(next.GetProperty("plainOrders").GetProperty("nodes")));
        Assert.DoesNotContain(trino.Runner.Statements.TakeLast(2), sql => sql.Contains("UTC'"));
    }

    [Fact]
    public async Task Complex_values_are_mapped()
    {
        var data = await trino.ExecuteAsync(
            """{ orders(where: { id: { eq: "o-2" } }) { created tags address { city zip } lines { sku qty } customerUpper } }""");

        var order = data.GetProperty("orders")[0];

        Assert.StartsWith("2024-01-15T11:00:00", order.GetProperty("created").GetString());
        Assert.Equal("new", order.GetProperty("tags")[0].GetString());
        Assert.Equal("Lviv", order.GetProperty("address").GetProperty("city").GetString());
        Assert.Equal(79000, order.GetProperty("address").GetProperty("zip").GetInt32());
        Assert.Equal(2, order.GetProperty("lines").GetArrayLength());
        Assert.Equal(7, order.GetProperty("lines")[1].GetProperty("qty").GetInt32());
        Assert.Equal("ACME", order.GetProperty("customerUpper").GetString());
    }

    [Fact]
    public async Task Null_complex_values_are_null()
    {
        var data = await trino.ExecuteAsync(
            """{ orders(where: { id: { in: ["o-4", "o-5"] } }, order: [{ id: ASC }]) { tags address { city } lines { sku } } }""");

        Assert.Equal(JsonValueKind.Null, data.GetProperty("orders")[0].GetProperty("address").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("orders")[1].GetProperty("tags").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("orders")[1].GetProperty("lines").ValueKind);
    }

    [Fact]
    public async Task Offset_paging_counts_all_rows()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              orderPages(skip: 2, take: 2, where: { qty: { gt: 1 } }, order: [{ id: ASC }]) {
                items { id }
                pageInfo { hasNextPage hasPreviousPage }
                totalCount
              }
            }
            """);

        var page = data.GetProperty("orderPages");

        Assert.Equal(["o-4", "o-5"], Ids(page.GetProperty("items")));
        Assert.False(page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.True(page.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
        Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
    }

    [Theory]
    [InlineData("[{ customer: ASC }]", "o-1,o-2,o-3,o-5,o-4")]
    [InlineData("[{ customer: DESC }]", "o-5,o-3,o-1,o-2,o-4")]
    [InlineData("[{ day: DESC }, { qty: ASC }]", "o-5,o-3,o-4,o-1,o-2")]
    [InlineData("[]", "o-1,o-2,o-3,o-4,o-5")]
    public async Task Cursor_paging_visits_every_row_once(string order, string expected)
    {
        var ids = new List<string>();
        string? after = null;

        while (true)
        {
            var data = await trino.ExecuteAsync(
                $$"""
                {
                  orderConnection(first: 2, after: {{(after is null ? "null" : $"\"{after}\"")}}, order: {{order}}) {
                    nodes { id }
                    pageInfo { hasNextPage endCursor }
                    totalCount
                  }
                }
                """);

            var connection = data.GetProperty("orderConnection");
            ids.AddRange(Ids(connection.GetProperty("nodes")));

            Assert.Equal(5, connection.GetProperty("totalCount").GetInt32());

            if (!connection.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            after = connection.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        Assert.Equal(expected, string.Join(",", ids));
    }

    [Theory]
    [InlineData("[{ customer: ASC }]", "o-1,o-2,o-3,o-5,o-4")]
    [InlineData("[{ customer: DESC }]", "o-5,o-3,o-1,o-2,o-4")]
    [InlineData("[{ day: DESC }, { qty: ASC }]", "o-5,o-3,o-4,o-1,o-2")]
    [InlineData("[]", "o-1,o-2,o-3,o-4,o-5")]
    public async Task Backward_cursor_paging_visits_every_row_once(string order, string expected)
    {
        var pages = new List<string[]>();
        string? before = null;

        while (true)
        {
            var data = await trino.ExecuteAsync(
                $$"""
                {
                  orderConnectionBothWays(last: 2, before: {{(before is null ? "null" : $"\"{before}\"")}}, order: {{order}}) {
                    nodes { id }
                    pageInfo { hasPreviousPage startCursor }
                  }
                }
                """);

            var connection = data.GetProperty("orderConnectionBothWays");
            pages.Insert(0, Ids(connection.GetProperty("nodes")));

            if (!connection.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean())
            {
                break;
            }

            before = connection.GetProperty("pageInfo").GetProperty("startCursor").GetString();
        }

        Assert.Equal(expected, string.Join(",", pages.SelectMany(p => p)));
    }

    [Theory]
    [InlineData("""customer: { matches: "^(acme|glob.x)$" }""", "o-1,o-2,o-3")]
    [InlineData("""customer: { ieq: "ACME" }""", "o-1,o-2")]
    [InlineData("""customer: { icontains: "LOB" }""", "o-3")]
    [InlineData("""customer: { istartsWith: "IT" }""", "o-5")]
    [InlineData("""customer: { iendsWith: "EX" }""", "o-3")]
    [InlineData("""tags: { some: { matches: "^v" } }""", "o-1")]
    public async Task Athena_operators_return_the_right_rows(string where, string expected)
        => Assert.Equal(expected, string.Join(",", await FilterAsync(where)));

    [Fact]
    public async Task Rollup_having_and_approximate_aggregates()
    {
        var data = await trino.ExecuteAsync("{ rollupStats(minCount: 2) { customer count days avgQty } }");

        var rows = data.GetProperty("rollupStats").EnumerateArray()
            .ToDictionary(r => r.GetProperty("customer").GetString() ?? "<total>", r => r);

        // acme has two orders, the grand total of the rollup has five; the single-order customers are filtered out.
        Assert.Equal(["<total>", "acme"], rows.Keys.Order());
        Assert.Equal(5, rows["<total>"].GetProperty("count").GetInt64());
        Assert.Equal(3, rows["<total>"].GetProperty("days").GetInt64());
        Assert.Equal(1, rows["acme"].GetProperty("days").GetInt64());
    }

    [Fact]
    public async Task Client_shaped_aggregation()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ordersAggregate(
                where: { qty: { gte: 1 } }
                groupBy: [DAY]
                having: [{ function: COUNT, gte: 2 }]
                order: [{ function: SUM, field: AMOUNT, direction: DESC }]
              ) {
                keys { day customer }
                count
                sum { amount qty }
                avg { qty }
                min { created customer }
                max { amount }
                countDistinct { customer }
                approxDistinct { customer }
              }
            }
            """);

        var groups = data.GetProperty("ordersAggregate");

        // 2024-01-16: 7.25 + 99.99, 2024-01-15: 10.50 + 20.00; 2024-01-17 has a single order.
        Assert.Equal(2, groups.GetArrayLength());
        Assert.Equal("2024-01-16", groups[0].GetProperty("keys").GetProperty("day").GetString());
        Assert.Equal(JsonValueKind.Null, groups[0].GetProperty("keys").GetProperty("customer").ValueKind);
        Assert.Equal(2, groups[0].GetProperty("count").GetInt64());
        Assert.Equal(107.24m, groups[0].GetProperty("sum").GetProperty("amount").GetDecimal());
        Assert.Equal(11, groups[0].GetProperty("sum").GetProperty("qty").GetInt64());
        Assert.Equal(5.5, groups[0].GetProperty("avg").GetProperty("qty").GetDouble());
        Assert.StartsWith("2024-01-16T09:00:00", groups[0].GetProperty("min").GetProperty("created").GetString());
        Assert.Equal("globex", groups[0].GetProperty("min").GetProperty("customer").GetString());
        Assert.Equal(99.99m, groups[0].GetProperty("max").GetProperty("amount").GetDecimal());
        Assert.Equal(1, groups[0].GetProperty("countDistinct").GetProperty("customer").GetInt64());
        Assert.Equal(1, groups[1].GetProperty("approxDistinct").GetProperty("customer").GetInt64());
    }

    [Fact]
    public async Task Client_shaped_totals_with_rollup()
    {
        var totals = await trino.ExecuteAsync("{ ordersAggregate { count max { qty } } }");
        Assert.Equal(5, totals.GetProperty("ordersAggregate")[0].GetProperty("count").GetInt64());
        Assert.Equal(9, totals.GetProperty("ordersAggregate")[0].GetProperty("max").GetProperty("qty").GetInt32());

        var rollup = await trino.ExecuteAsync(
            "{ ordersAggregate(groupBy: [DAY], grouping: ROLLUP, order: [{ key: DAY }]) { keys { day } count } }");

        // Three days and the grand total, whose key is NULL and sorts last.
        var groups = rollup.GetProperty("ordersAggregate");
        Assert.Equal(4, groups.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, groups[3].GetProperty("keys").GetProperty("day").ValueKind);
        Assert.Equal(5, groups[3].GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task Field_arguments_shape_the_query()
    {
        var distinct = await trino.ExecuteAsync(
            "{ ordersWithArguments(distinct: true, order: [{ day: DESC }], skip: 1, take: 5) { day } }");

        Assert.Equal(
            ["2024-01-16", "2024-01-15"],
            distinct.GetProperty("ordersWithArguments").EnumerateArray().Select(o => o.GetProperty("day").GetString()));

        var sampled = await trino.ExecuteAsync("{ ordersWithArguments(sample: 100) { id } }");
        Assert.Equal(5, sampled.GetProperty("ordersWithArguments").GetArrayLength());
    }

    [Fact]
    public async Task Relations_in_both_directions()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              customers(order: [{ id: ASC }]) {
                name
                orders(where: { qty: { gte: 2 } }, order: [{ amount: DESC }]) { id amount customerInfo { tier } }
              }
            }
            """);

        var customers = data.GetProperty("customers");

        Assert.Equal(3, customers.GetArrayLength());
        Assert.Equal("Acme Corp", customers[0].GetProperty("name").GetString());
        Assert.Equal(["o-2"], Ids(customers[0].GetProperty("orders")));
        Assert.Equal(1, customers[0].GetProperty("orders")[0].GetProperty("customerInfo").GetProperty("tier").GetInt32());
        Assert.Equal(["o-3"], Ids(customers[1].GetProperty("orders")));
        Assert.Equal(0, customers[2].GetProperty("orders").GetArrayLength());

        // An order without a customer and one whose customer does not exist.
        var orders = await trino.ExecuteAsync(
            """{ orders(where: { id: { in: ["o-4", "o-5"] } }, order: [{ id: ASC }]) { id customerInfo { name } } }""");

        Assert.Equal(JsonValueKind.Null, orders.GetProperty("orders")[0].GetProperty("customerInfo").ValueKind);
        Assert.Equal(JsonValueKind.Null, orders.GetProperty("orders")[1].GetProperty("customerInfo").ValueKind);
    }

    [Fact]
    public async Task Aggregates_by_group()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              customerStats(where: { customer: { neq: null } }, order: [{ total: DESC }]) {
                customer count total avgQty maxQty days
              }
            }
            """);

        var stats = data.GetProperty("customerStats");

        Assert.Equal(3, stats.GetArrayLength());
        Assert.Equal("acme", stats[0].GetProperty("customer").GetString());
        Assert.Equal(2, stats[0].GetProperty("count").GetInt64());
        Assert.Equal(30.50m, stats[0].GetProperty("total").GetDecimal());
        Assert.Equal(3.0, stats[0].GetProperty("avgQty").GetDouble());
        Assert.Equal(5, stats[0].GetProperty("maxQty").GetInt32());
        Assert.Equal(1, stats[0].GetProperty("days").GetInt64());
    }

    [Fact]
    public async Task Aggregates_without_group()
    {
        var data = await trino.ExecuteAsync("{ totals { count minAmount } }");

        Assert.Equal(2, data.GetProperty("totals")[0].GetProperty("count").GetInt64());
        Assert.Equal(10.50m, data.GetProperty("totals")[0].GetProperty("minAmount").GetDecimal());
    }

    [Fact]
    public async Task Distinct_rows_are_counted()
    {
        var data = await trino.ExecuteAsync("{ distinctOrders { items { day } totalCount } }");

        Assert.Equal(3, data.GetProperty("distinctOrders").GetProperty("items").GetArrayLength());
        Assert.Equal(3, data.GetProperty("distinctOrders").GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task Sampling_is_accepted()
    {
        var data = await trino.ExecuteAsync("{ sampledOrders { id } }");

        Assert.Equal(5, data.GetProperty("sampledOrders").GetArrayLength());
    }

    private async Task<string[]> FilterAsync(string where)
    {
        var data = await trino.ExecuteAsync($"{{ orders(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");
        return Ids(data.GetProperty("orders"));
    }

    private static string[] Ids(JsonElement items)
        => items.EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToArray();
}

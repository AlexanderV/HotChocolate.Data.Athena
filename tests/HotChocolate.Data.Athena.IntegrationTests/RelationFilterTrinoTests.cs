using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-08: acme has o-1 (10.50) and o-2 (20.00), globex has o-3 (7.25), initech has no orders; o-4 and o-5 belong to nobody in `customers`.
[Collection(TrinoCollection.Name)]
public class RelationFilterTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("orders: { some: { amount: { gt: 15 } } }", "acme")]
    [InlineData("orders: { some: { amount: { gt: 5 } } }", "acme globex")]
    [InlineData("orders: { none: { amount: { gt: 15 } } }", "globex initech")]
    // initech has no order that fails, so it satisfies `all`.
    [InlineData("orders: { all: { amount: { lt: 15 } } }", "globex initech")]
    [InlineData("orders: { any: true }", "acme globex")]
    [InlineData("orders: { any: false }", "initech")]
    [InlineData("orders: { some: { amount: { gt: 5 }, qty: { eq: 2 } } }", "globex")]
    public async Task The_parents_are_chosen_by_their_related_rows(string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ customers(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, Ids(data, "customers"));
    }

    [Fact]
    public async Task A_to_one_relation_is_filtered_by_the_fields_of_the_related_row()
    {
        var data = await trino.ExecuteAsync(
            "{ orders(where: { customerInfo: { tier: { eq: 1 } } }, order: [{ id: ASC }]) { id } }");

        Assert.Equal("o-1 o-2", Ids(data, "orders"));
    }

    [Fact]
    public async Task An_order_without_a_customer_matches_nothing_and_a_missing_customer_row_is_no_match()
    {
        // o-4 has no customer, o-5 has one that is not in the table: neither has a related row.
        var data = await trino.ExecuteAsync(
            "{ orders(where: { customerInfo: { tier: { gte: 0 } } }, order: [{ id: ASC }]) { id } }");

        Assert.Equal("o-1 o-2 o-3", Ids(data, "orders"));
    }

    [Fact]
    public async Task The_conditions_combine_with_the_other_conditions_of_the_filter()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              customers(
                where: { or: [{ name: { eq: "Initech" } }, { orders: { some: { amount: { gt: 15 } } } }] },
                order: [{ id: ASC }]
              ) { id }
            }
            """);

        Assert.Equal("acme initech", Ids(data, "customers"));
    }

    [Fact]
    public async Task The_page_and_its_total_count_follow_the_filter()
    {
        var data = await trino.ExecuteAsync(
            "{ customers(where: { orders: { some: { amount: { gt: 5 } } } }, order: [{ id: ASC }]) { id orders { id } } }");

        Assert.Equal("acme globex", Ids(data, "customers"));

        var pages = await trino.ExecuteAsync(
            "{ orderPages(where: { customerInfo: { tier: { lte: 2 } } }, order: [{ id: ASC }], take: 1) { totalCount items { id } } }");

        Assert.Equal(3, pages.GetProperty("orderPages").GetProperty("totalCount").GetInt32());
        Assert.Equal("o-1", Ids(pages.GetProperty("orderPages"), "items"));
    }

    [Fact]
    public async Task The_filter_of_an_aggregation_may_name_a_relation()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregate(where: { customerInfo: { tier: { eq: 1 } } }) { count } }");

        Assert.Equal(2, data.GetProperty("ordersAggregate")[0].GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task The_server_asks_for_related_rows_in_code()
    {
        Assert.Equal("acme", Ids(await trino.ExecuteAsync("{ bigSpenders(order: [{ id: ASC }]) { id } }"), "bigSpenders"));
        Assert.Equal(
            "globex initech",
            Ids(await trino.ExecuteAsync("{ customersWithoutBigOrders(order: [{ id: ASC }]) { id } }"), "customersWithoutBigOrders"));
    }

    private static string Ids(JsonElement data, string field)
        => string.Join(" ", data.GetProperty(field).EnumerateArray().Select(row => row.GetProperty("id").GetString()));
}

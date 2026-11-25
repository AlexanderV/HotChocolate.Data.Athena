using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-13: o-1 and o-2 belong to Acme Corp, o-3 to Globex; o-4 has no customer and o-5 has one that is not in the table.
[Collection(TrinoCollection.Name)]
public class RelationSortTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_orders_are_sorted_by_the_name_of_their_customer()
    {
        var descending = await trino.ExecuteAsync(
            "{ orders(order: [{ customerJoined: { name: DESC } }, { id: ASC }]) { id } }");

        // The rows without a customer come last in both directions.
        Assert.Equal("o-3 o-1 o-2 o-4 o-5", Ids(descending));

        var ascending = await trino.ExecuteAsync(
            "{ orders(order: [{ customerJoined: { name: ASC } }, { id: DESC }]) { id } }");

        Assert.Equal("o-2 o-1 o-3 o-5 o-4", Ids(ascending));
    }

    [Fact]
    public async Task The_relation_may_be_selected_and_sorted_by_together()
    {
        var data = await trino.ExecuteAsync(
            "{ orders(order: [{ customerJoined: { tier: DESC } }, { id: ASC }]) { id customerJoined { name tier } } }");

        Assert.Equal("o-3 o-1 o-2 o-4 o-5", Ids(data));
        Assert.Equal("Globex", data.GetProperty("orders")[0].GetProperty("customerJoined").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_page_by_skip_follows_the_order_and_counts_all_the_rows()
    {
        var data = await trino.ExecuteAsync(
            "{ orderPages(order: [{ customerJoined: { name: DESC } }, { id: ASC }], skip: 1, take: 2) { totalCount items { id } } }");

        var page = data.GetProperty("orderPages");

        Assert.Equal(5, page.GetProperty("totalCount").GetInt32());
        Assert.Equal("o-1 o-2", string.Join(" ", page.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("id").GetString())));
    }

    [Fact]
    public async Task The_filter_and_the_order_work_together_over_a_relation()
    {
        var data = await trino.ExecuteAsync(
            "{ orders(where: { amount: { gt: 5 } }, order: [{ customerJoined: { name: ASC } }, { amount: DESC }]) { id } }");

        Assert.Equal("o-2 o-1 o-3 o-4", Ids(data));
    }

    private static string Ids(JsonElement data)
        => string.Join(" ", data.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("id").GetString()));
}

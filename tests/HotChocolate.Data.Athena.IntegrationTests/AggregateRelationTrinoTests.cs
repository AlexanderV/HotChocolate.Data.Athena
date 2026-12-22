using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// MIX-09: the orders by customer are acme (o-1, o-2: 10.50 and 20.00), globex (o-3: 7.25), nobody (o-4: 99.99, no customer)
// and "it's" (o-5: 1.00); the customers table has acme, globex and initech.
[Collection(TrinoCollection.Name)]
public class AggregateRelationTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_key_of_a_group_leads_to_the_row_of_the_customer()
    {
        var data = await trino.ExecuteAsync(
            "{ customerGroups(order: [{ customer: ASC }]) { customer count total account { name tier } } }");

        var groups = data.GetProperty("customerGroups").EnumerateArray().ToArray();

        Assert.Equal(["acme", "globex", "it's", null], groups.Select(g => g.GetProperty("customer").GetString()));
        Assert.Equal(["Acme Corp", "Globex", null, null], groups.Select(g => g.GetProperty("account") is { ValueKind: JsonValueKind.Object } a ? a.GetProperty("name").GetString() : null));
        Assert.Equal(2, groups[0].GetProperty("count").GetInt32());
        Assert.Equal(30.5m, groups[0].GetProperty("total").GetDecimal());
        Assert.Equal(2, groups[1].GetProperty("account").GetProperty("tier").GetInt32());
    }

    [Fact]
    public async Task The_orders_of_every_group_are_read_by_one_statement_and_paged_per_group()
    {
        var data = await trino.ExecuteAsync(
            "{ customerGroups(order: [{ customer: ASC }]) { customer orders(order: [{ id: DESC }], take: 1) { id } } }");

        var groups = data.GetProperty("customerGroups").EnumerateArray().ToArray();

        string[] Ids(int group) => [.. groups[group].GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("id").GetString()!)];

        // acme has o-1 and o-2: the newest first, one of them; the group without a customer has no orders to read.
        Assert.Equal(["o-2"], Ids(0));
        Assert.Equal(["o-3"], Ids(1));
        Assert.Equal(["o-5"], Ids(2));
        Assert.Empty(Ids(3));
    }

    [Fact]
    public async Task The_aggregate_of_the_orders_of_a_group_is_chosen_by_the_client()
    {
        var data = await trino.ExecuteAsync(
            "{ customerGroups(order: [{ customer: ASC }]) { customer bigOrders { count sum { amount } } } }");

        var groups = data.GetProperty("customerGroups").EnumerateArray().ToArray();

        // Only the orders above 15 are the orders of the group: acme has one, globex none.
        Assert.Equal(1, groups[0].GetProperty("bigOrders").GetProperty("count").GetInt32());
        Assert.Equal(20.00m, groups[0].GetProperty("bigOrders").GetProperty("sum").GetProperty("amount").GetDecimal());
        Assert.Equal(0, groups[1].GetProperty("bigOrders").GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task The_filter_of_the_source_rows_narrows_the_groups_and_their_rows_follow()
    {
        var data = await trino.ExecuteAsync(
            "{ customerGroups(where: { day: { eq: \"2024-01-16\" } }, order: [{ customer: ASC }]) { customer count account { name } } }");

        var groups = data.GetProperty("customerGroups").EnumerateArray().ToArray();

        // The orders of the 16th: o-3 (globex) and o-4 (no customer).
        Assert.Equal(["globex", null], groups.Select(g => g.GetProperty("customer").GetString()));
        Assert.Equal("Globex", groups[0].GetProperty("account").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, groups[1].GetProperty("account").ValueKind);
    }
}

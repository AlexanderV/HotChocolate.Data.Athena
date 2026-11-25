using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-29: acme has o-1 (10.50) and o-2 (20.00), globex has o-3 (7.25); acme is of tier 1, globex of tier 2.
[Collection(TrinoCollection.Name)]
public class RelationPredicateTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_related_rows_are_those_that_satisfy_the_condition_of_the_server()
    {
        var data = await trino.ExecuteAsync("{ customers(order: [{ id: ASC }]) { id bigOrders { id } } }");

        Assert.Equal(
            "acme:o-2 globex: initech:",
            string.Join(" ", data.GetProperty("customers").EnumerateArray().Select(c =>
                $"{c.GetProperty("id").GetString()}:{string.Join(",", c.GetProperty("bigOrders").EnumerateArray().Select(o => o.GetProperty("id").GetString()))}")));
    }

    [Fact]
    public async Task The_filter_by_the_relation_sees_the_same_rows()
    {
        var data = await trino.ExecuteAsync("{ customers(where: { bigOrders: { any: true } }, order: [{ id: ASC }]) { id } }");

        Assert.Equal("acme", string.Join(" ", data.GetProperty("customers").EnumerateArray().Select(c => c.GetProperty("id").GetString())));

        // The client's condition is on top of the server's: o-1 (10.50) is a row of acme, but not a related one.
        var none = await trino.ExecuteAsync(
            """{ customers(where: { bigOrders: { some: { id: { eq: "o-1" } } } }) { id } }""");

        Assert.Equal(0, none.GetProperty("customers").GetArrayLength());
    }

    [Fact]
    public async Task The_join_has_it_too()
    {
        var data = await trino.ExecuteAsync("{ orders(order: [{ id: ASC }]) { id firstTierCustomer { name } } }");

        Assert.Equal(
            "o-1:Acme Corp o-2:Acme Corp o-3: o-4: o-5:",
            string.Join(" ", data.GetProperty("orders").EnumerateArray().Select(o =>
                $"{o.GetProperty("id").GetString()}:{(o.GetProperty("firstTierCustomer").ValueKind == JsonValueKind.Null ? "" : o.GetProperty("firstTierCustomer").GetProperty("name").GetString())}")));
    }
}

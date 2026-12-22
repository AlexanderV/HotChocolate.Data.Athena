using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// MIX-10: the orders by customer are acme (o-1, o-2: 10.50 and 20.00), globex (o-3: 7.25), nobody (o-4: 99.99, no customer)
// and "it's" (o-5: 1.00); the customers table has acme (tier 1), globex (2) and initech (3, no orders).
[Collection(TrinoCollection.Name)]
public class AggregationKeyRelationTrinoTests(TrinoFixture trino)
{
    private static string? Name(JsonElement row, string field)
        => row.GetProperty("keys").GetProperty(field) is { ValueKind: JsonValueKind.Object } related ? related.GetProperty("name").GetString() : null;

    [Fact]
    public async Task The_customer_of_every_group_of_orders_is_read_by_the_key_of_the_group()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregate(groupBy: [CUSTOMER], order: [{ key: CUSTOMER }]) { keys { customer customerInfo { name tier } } count } }");

        var groups = data.GetProperty("ordersAggregate").EnumerateArray().ToArray();

        // The groups are acme, globex, "it's" and the orders without a customer: only the first two are in the customers table.
        Assert.Equal(["acme", "globex", "it's", null], groups.Select(g => g.GetProperty("keys").GetProperty("customer").GetString()));
        Assert.Equal(["Acme Corp", "Globex", null, null], groups.Select(g => Name(g, "customerInfo")));
        Assert.Equal(2, groups[0].GetProperty("count").GetInt32());
        Assert.Equal(2, groups[1].GetProperty("keys").GetProperty("customerInfo").GetProperty("tier").GetInt32());
    }

    [Fact]
    public async Task The_customer_of_a_subtotal_is_not_there_and_the_groups_before_it_have_theirs()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregate(groupBy: [CUSTOMER], grouping: ROLLUP, order: [{ key: CUSTOMER }]) { keys { customer customerInfo { name } } } }");

        var groups = data.GetProperty("ordersAggregate").EnumerateArray().ToArray();

        // The engine puts the subtotal and the orders without a customer both under a null key.
        Assert.Contains("Acme Corp", groups.Select(g => Name(g, "customerInfo")));
        Assert.Contains("Globex", groups.Select(g => Name(g, "customerInfo")));
        Assert.All(groups.Where(g => g.GetProperty("keys").GetProperty("customer").ValueKind == JsonValueKind.Null), g => Assert.Null(Name(g, "customerInfo")));
    }

    [Fact]
    public async Task The_condition_of_the_server_and_the_join_of_a_relation_hold_for_the_groups()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregate(groupBy: [CUSTOMER], order: [{ key: CUSTOMER }]) { keys { customerJoined { name } firstTierCustomer { name } } } }");

        var groups = data.GetProperty("ordersAggregate").EnumerateArray().ToArray();

        // A group has no row to join into: the customer is read by a statement of its own, and only acme is of the first tier.
        Assert.Equal(["Acme Corp", "Globex", null, null], groups.Select(g => Name(g, "customerJoined")));
        Assert.Equal(["Acme Corp", null, null, null], groups.Select(g => Name(g, "firstTierCustomer")));
    }

    [Fact]
    public async Task The_orders_of_every_customer_are_read_by_one_statement_and_paged_for_every_group()
    {
        var data = await trino.ExecuteAsync(
            "{ customersAggregate(groupBy: [ID], order: [{ key: ID }]) { keys { id pagedOrders(take: 1, order: [{ id: DESC }]) { id } orders(order: [{ id: DESC }]) { id } } } }");

        var groups = data.GetProperty("customersAggregate").EnumerateArray().ToArray();

        string[] Ids(int group, string field) => [.. groups[group].GetProperty("keys").GetProperty(field).EnumerateArray().Select(o => o.GetProperty("id").GetString()!)];

        Assert.Equal(["acme", "globex", "initech"], groups.Select(g => g.GetProperty("keys").GetProperty("id").GetString()));
        Assert.Equal(["o-2"], Ids(0, "pagedOrders"));
        Assert.Equal(["o-2", "o-1"], Ids(0, "orders"));
        Assert.Equal(["o-3"], Ids(1, "orders"));
        Assert.Empty(Ids(2, "orders"));
    }

    [Fact]
    public async Task The_aggregate_and_the_pages_of_the_orders_of_a_customer_are_fields_of_its_keys()
    {
        var data = await trino.ExecuteAsync(
            "{ customersAggregate(groupBy: [ID], order: [{ key: ID }]) { keys { id orderStats { count sum { amount } } bigOrderStats { count } orderConnection(first: 1) { nodes { id } } } } }");

        var groups = data.GetProperty("customersAggregate").EnumerateArray().Select(g => g.GetProperty("keys")).ToArray();

        Assert.Equal([2, 1, 0], groups.Select(g => g.GetProperty("orderStats").GetProperty("count").GetInt32()));
        Assert.Equal(30.5m, groups[0].GetProperty("orderStats").GetProperty("sum").GetProperty("amount").GetDecimal());

        // The orders above 15: acme has one.
        Assert.Equal([1, 0, 0], groups.Select(g => g.GetProperty("bigOrderStats").GetProperty("count").GetInt32()));
        Assert.Equal(["o-1"], groups[0].GetProperty("orderConnection").GetProperty("nodes").EnumerateArray().Select(o => o.GetProperty("id").GetString()));
        Assert.Empty(groups[2].GetProperty("orderConnection").GetProperty("nodes").EnumerateArray());
    }

    [Fact]
    public async Task A_group_the_request_did_not_make_by_the_key_has_no_related_rows()
    {
        var data = await trino.ExecuteAsync(
            "{ customersAggregate(groupBy: [TIER], order: [{ key: TIER }]) { keys { tier orders { id } } } }");

        Assert.All(
            data.GetProperty("customersAggregate").EnumerateArray(),
            g => Assert.Empty(g.GetProperty("keys").GetProperty("orders").EnumerateArray()));
    }
}

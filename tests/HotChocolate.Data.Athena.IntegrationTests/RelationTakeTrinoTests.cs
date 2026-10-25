using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-03: acme has o-1 (10.50, 2024-01-15) and o-2 (20.00, 2024-01-15), globex has o-3, initech has none.
[Collection(TrinoCollection.Name)]
public class RelationTakeTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("order: [{ amount: DESC }], take: 1", "acme:o-2 globex:o-3 initech:")]
    [InlineData("order: [{ amount: ASC }], take: 1", "acme:o-1 globex:o-3 initech:")]
    [InlineData("order: [{ amount: DESC }], skip: 1, take: 1", "acme:o-1 globex: initech:")]
    [InlineData("order: [{ amount: DESC }], skip: 1", "acme:o-1 globex: initech:")]
    [InlineData("order: [{ amount: DESC }], take: 5", "acme:o-2,o-1 globex:o-3 initech:")]
    [InlineData("take: 1", "acme:o-1 globex:o-3 initech:")]
    public async Task Every_customer_gets_its_own_orders(string arguments, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ customers(order: [{{ id: ASC }}]) {{ id pagedOrders({arguments}) {{ id }} }} }}");

        Assert.Equal(expected, Render(data, "pagedOrders", "id"));
    }

    [Fact]
    public async Task The_limit_of_the_server_holds_whatever_the_client_asks()
    {
        var data = await trino.ExecuteAsync(
            "{ customers(order: [{ id: ASC }]) { id topOrder(order: [{ amount: DESC }], take: 5) { id } } }");

        Assert.Equal("acme:o-2 globex:o-3 initech:", Render(data, "topOrder", "id"));
    }

    // Both orders of acme are of one day: distinct leaves one row, which fits into take: 2 alone.
    [Fact]
    public async Task Distinct_rows_are_counted_once()
    {
        var data = await trino.ExecuteAsync(
            "{ customers(order: [{ id: ASC }]) { id pagedOrders(distinct: true, order: [{ day: ASC }], take: 2) { day } } }");

        Assert.Equal("acme:2024-01-15 globex:2024-01-16 initech:", Render(data, "pagedOrders", "day"));
    }

    private static string Render(JsonElement data, string field, string value)
        => string.Join(" ", data.GetProperty("customers").EnumerateArray().Select(customer =>
            $"{customer.GetProperty("id").GetString()}:"
            + string.Join(",", customer.GetProperty(field).EnumerateArray().Select(o => o.GetProperty(value).GetString()))));
}

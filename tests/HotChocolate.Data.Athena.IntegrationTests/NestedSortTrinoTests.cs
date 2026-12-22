using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// MIX-01: order by the fields of a column that holds a row.
[Collection(TrinoCollection.Name)]
public class NestedSortTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("price: { unitPrice: ASC }", "s-2,s-1,s-3")]
    [InlineData("price: { unitPrice: DESC }", "s-1,s-2,s-3")]
    [InlineData("price: { currency: DESC_NULLS_FIRST }", "s-3,s-2,s-1")]
    [InlineData("price: { currency: ASC }", "s-1,s-2,s-3")]
    // A row whose fields have no names: by position.
    [InlineData("point: { y: ASC }", "s-2,s-1,s-3")]
    [InlineData("point: { x: DESC }", "s-2,s-1,s-3")]
    public async Task The_rows_come_in_the_order_of_the_field(string order, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ shapes(order: [{{ {order} }}]) {{ id }} }}");

        Assert.Equal(expected, Ids(data, "shapes"));
    }

    [Fact]
    public async Task A_row_in_a_row_is_ordered_by_its_inner_field()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              city: routes(order: [{ leg: { fromStop: { city: ASC } } }, { id: ASC }]) { id }
              zip: routes(order: [{ leg: { fromStop: { zip: DESC } } }, { id: ASC }]) { id }
              km: routes(order: [{ leg: { km: DESC } }, { id: ASC }]) { id }
              first: routes(order: [{ leg: { fromStop: { city: ASC_NULLS_FIRST } } }, { id: DESC }]) { id }
            }
            """);

        Assert.Equal("r-2,r-1,r-3,r-4", Ids(data, "city"));
        Assert.Equal("r-1,r-2,r-3,r-4", Ids(data, "zip"));
        Assert.Equal("r-1,r-2,r-3,r-4", Ids(data, "km"));

        // The rows with no city and the row that is NULL come first, the ties in the order of the key.
        Assert.Equal("r-4,r-3,r-2,r-1", Ids(data, "first"));
    }

    [Fact]
    public async Task A_row_that_is_selected_is_ordered_by_its_field_all_the_same()
    {
        var data = await trino.ExecuteAsync(
            "{ shapes(order: [{ price: { unitPrice: ASC } }]) { id price { unitPrice currency } } }");

        var shapes = data.GetProperty("shapes");

        Assert.Equal("s-2,s-1,s-3", Ids(data, "shapes"));
        Assert.Equal(3.00m, shapes[0].GetProperty("price").GetProperty("unitPrice").GetDecimal());
        Assert.Equal("UAH", shapes[1].GetProperty("price").GetProperty("currency").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, shapes[2].GetProperty("price").ValueKind);
    }

    [Fact]
    public async Task The_field_of_a_row_that_is_not_selected_orders_the_rows_too()
    {
        // `char(3)` country of the row: the padding does not take part in the order.
        var data = await trino.ExecuteAsync("{ places(order: [{ origin: { country: DESC } }, { id: ASC }]) { id } }");

        Assert.Equal("p-1,p-2,p-3,p-4", Ids(data, "places"));
    }

    [Fact]
    public async Task The_filter_and_the_order_work_together_on_the_same_row()
    {
        var data = await trino.ExecuteAsync(
            "{ orders(where: { address: { city: { in: [\"Kyiv\", \"Lviv\"] } } }, order: [{ address: { zip: DESC } }]) { id address { city zip } } }");

        Assert.Equal("o-2,o-3,o-1", Ids(data, "orders"));
    }

    [Fact]
    public async Task The_order_by_a_field_of_a_row_is_the_order_of_the_pages_of_an_offset()
    {
        var data = await trino.ExecuteAsync(
            "{ orderPages(skip: 1, take: 2, order: [{ address: { city: ASC } }, { id: ASC }]) { items { id } } }");

        Assert.Equal("o-3,o-2", string.Join(",", data.GetProperty("orderPages").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString())));
    }

    [Fact]
    public async Task A_masked_row_is_ordered_by_what_the_user_sees_of_it()
    {
        var data = await trino.ExecuteAsync(
            "{ orders(order: [{ address: { city: DESC } }, { id: ASC }]) { id } }",
            configureServices: s => s.AddAthenaColumnMask<Order, Address?>(o => o.Address, AthenaColumnMask.Null));

        // Every city is NULL for this user: only the key orders the rows.
        Assert.Equal("o-1,o-2,o-3,o-4,o-5", Ids(data, "orders"));
    }

    [Fact]
    public async Task Distinct_rows_are_not_sorted_by_a_field_of_a_row()
    {
        var json = await trino.ExecuteRawAsync(
            "{ ordersWithArguments(distinct: true, order: [{ address: { city: ASC } }]) { id address { city } } }");

        Assert.Contains("ATHENA_INVALID_DISTINCT", json);
        Assert.Contains("address.city", json);
    }

    private static string Ids(System.Text.Json.JsonElement data, string field)
        => string.Join(",", data.GetProperty(field).EnumerateArray().Select(row => row.GetProperty("id").GetString()));
}

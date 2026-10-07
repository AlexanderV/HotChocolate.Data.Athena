using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// BUG-14
[Collection(TrinoCollection.Name)]
public class NestedRowTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Rows_without_field_names_and_renamed_fields_are_read()
    {
        var data = await trino.ExecuteAsync(
            "{ shapes(order: [{ id: ASC }]) { id point { x y } track { x y } price { unitPrice currency } } }");

        var shapes = data.GetProperty("shapes");

        Assert.Equal(1.5, shapes[0].GetProperty("point").GetProperty("x").GetDouble());
        Assert.Equal(7, shapes[0].GetProperty("point").GetProperty("y").GetDouble());
        Assert.Equal(3, shapes[0].GetProperty("track")[1].GetProperty("y").GetDouble());
        Assert.Equal(12.50m, shapes[0].GetProperty("price").GetProperty("unitPrice").GetDecimal());
        Assert.Equal("UAH", shapes[0].GetProperty("price").GetProperty("currency").GetString());
        Assert.Equal(JsonValueKind.Null, shapes[2].GetProperty("point").ValueKind);
        Assert.Equal(JsonValueKind.Null, shapes[2].GetProperty("track").ValueKind);
    }

    [Theory]
    [InlineData("point: { y: { gt: 5 } }", "s-1")]
    [InlineData("point: { x: { gte: 9 } }", "s-2")]
    [InlineData("track: { some: { x: { eq: 2 } } }", "s-1")]
    [InlineData("price: { unitPrice: { lt: 10 } }", "s-2")]
    public async Task Filters_reach_the_same_fields(string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ shapes(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, string.Join(",", data.GetProperty("shapes").EnumerateArray().Select(s => s.GetProperty("id").GetString())));
    }
}

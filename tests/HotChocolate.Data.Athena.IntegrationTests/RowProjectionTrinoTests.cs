using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// TYPE-03
[Collection(TrinoCollection.Name)]
public class RowProjectionTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_selected_field_of_a_row_is_read_and_the_others_are_not()
    {
        trino.Runner.Statements.Clear();

        var data = await trino.ExecuteAsync("{ shapes(order: [{ id: ASC }]) { id price { currency } } }");

        var shapes = data.GetProperty("shapes");

        Assert.Equal("UAH", shapes[0].GetProperty("price").GetProperty("currency").GetString());
        Assert.Equal("USD", shapes[1].GetProperty("price").GetProperty("currency").GetString());
        Assert.Equal(JsonValueKind.Null, shapes[2].GetProperty("price").ValueKind);

        var sql = Assert.Single(trino.Runner.Statements);

        Assert.Contains("ROW('currency'", sql);
        Assert.DoesNotContain("unit_price", sql);
    }

    [Fact]
    public async Task The_other_field_of_the_same_row_is_read_correctly_too()
    {
        var data = await trino.ExecuteAsync("{ shapes(order: [{ id: ASC }]) { price { unitPrice } } }");

        var shapes = data.GetProperty("shapes");

        Assert.Equal(12.50m, shapes[0].GetProperty("price").GetProperty("unitPrice").GetDecimal());
        Assert.Equal(3.00m, shapes[1].GetProperty("price").GetProperty("unitPrice").GetDecimal());
    }

    [Fact]
    public async Task Fields_of_a_row_without_names_are_read_by_position()
    {
        var data = await trino.ExecuteAsync("{ shapes(order: [{ id: ASC }]) { point { y } track { x } } }");

        var shapes = data.GetProperty("shapes");

        Assert.Equal(7, shapes[0].GetProperty("point").GetProperty("y").GetDouble());
        Assert.Equal(2, shapes[1].GetProperty("point").GetProperty("y").GetDouble());
        Assert.Equal(2, shapes[0].GetProperty("track")[1].GetProperty("x").GetDouble());
        Assert.Equal(0, shapes[1].GetProperty("track").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, shapes[2].GetProperty("point").ValueKind);
        Assert.Equal(JsonValueKind.Null, shapes[2].GetProperty("track").ValueKind);
    }

    [Fact]
    public async Task A_field_of_a_row_that_an_expression_computes_is_read()
    {
        var data = await trino.ExecuteAsync("{ shapes(order: [{ id: ASC }]) { priceCopy { currency } } }");

        var shapes = data.GetProperty("shapes");

        Assert.Equal("UAH", shapes[0].GetProperty("priceCopy").GetProperty("currency").GetString());
        Assert.Equal(JsonValueKind.Null, shapes[2].GetProperty("priceCopy").ValueKind);
    }

    [Fact]
    public async Task Two_selections_of_one_row_give_each_its_own_fields()
    {
        var data = await trino.ExecuteAsync("{ shapes(order: [{ id: ASC }]) { a: price { currency } b: price { unitPrice } } }");

        var first = data.GetProperty("shapes")[0];

        Assert.Equal("UAH", first.GetProperty("a").GetProperty("currency").GetString());
        Assert.Equal(12.50m, first.GetProperty("b").GetProperty("unitPrice").GetDecimal());
    }
}

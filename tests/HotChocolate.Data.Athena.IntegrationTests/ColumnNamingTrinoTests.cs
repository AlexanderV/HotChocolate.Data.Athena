using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// TYPE-09
[Collection(TrinoCollection.Name)]
public class ColumnNamingTrinoTests(TrinoFixture trino)
{
    private static string Ids(JsonElement list) => string.Join(",", list.EnumerateArray().Select(t => t.GetProperty("id").GetString()));

    [Fact]
    public async Task Columns_and_the_fields_of_a_row_are_found_by_their_snake_case_names()
    {
        var data = await trino.ExecuteAsync("{ pickLines(order: [{ lineNo: ASC }]) { id userName lineNo price { unitPrice currencyCode } } }");

        var lines = data.GetProperty("pickLines");

        Assert.Equal("Olena", lines[0].GetProperty("userName").GetString());
        Assert.Equal(1, lines[0].GetProperty("lineNo").GetInt32());
        Assert.Equal(12.50m, lines[0].GetProperty("price").GetProperty("unitPrice").GetDecimal());
        Assert.Equal("UAH", lines[0].GetProperty("price").GetProperty("currencyCode").GetString());
        Assert.Equal(JsonValueKind.Null, lines[2].GetProperty("price").ValueKind);
    }

    [Theory]
    [InlineData("""userName: { eq: "Olena" }""", "p-1,p-3")]
    [InlineData("""lineNo: { gt: 1 }""", "p-2,p-3")]
    [InlineData("""price: { currencyCode: { eq: "USD" } }""", "p-2")]
    public async Task Filters_use_the_names_of_the_policy(string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ pickLines(where: {{ {where} }}, order: [{{ lineNo: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, Ids(data.GetProperty("pickLines")));
    }

    [Fact]
    public async Task Pages_by_a_cursor_follow_the_order_by_a_snake_case_column()
    {
        var first = await trino.ExecuteAsync("{ pickLinePages(first: 2, order: [{ lineNo: DESC }]) { nodes { id } pageInfo { endCursor } } }");

        var page = first.GetProperty("pickLinePages");
        var cursor = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();

        Assert.Equal("p-3,p-2", Ids(page.GetProperty("nodes")));

        var second = await trino.ExecuteAsync($$"""{ pickLinePages(first: 2, after: "{{cursor}}", order: [{ lineNo: DESC }]) { nodes { id } } }""");

        Assert.Equal("p-1", Ids(second.GetProperty("pickLinePages").GetProperty("nodes")));
    }
}

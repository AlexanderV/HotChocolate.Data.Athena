namespace HotChocolate.Data.Athena.IntegrationTests;

// FLT-10: b-1 has four items, four quantities and three lines; b-2 has empty arrays; b-3 has none.
[Collection(TrinoCollection.Name)]
public class ArrayArgumentsTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("items", "", "apple,banana,cherry,avocado")]
    [InlineData("items(take: 2)", "", "apple,banana")]
    [InlineData("items(skip: 1, take: 2)", "", "banana,cherry")]
    [InlineData("items(skip: 2)", "", "cherry,avocado")]
    [InlineData("items(skip: 10)", "", "")]
    [InlineData("items(take: 0)", "", "")]
    [InlineData("""items(where: { startsWith: "a" })""", "", "apple,avocado")]
    [InlineData("""items(where: { startsWith: "a" }, skip: 1)""", "", "avocado")]
    [InlineData("""items(where: { in: ["apple", "zzz"] })""", "", "apple")]
    [InlineData("""items(where: { neq: "banana", contains: "e" }, take: 5)""", "", "apple,cherry")]
    [InlineData("""items(where: { gt: "b", lt: "c" })""", "", "banana")]
    public async Task The_items_are_cut_by_the_engine(string field, string _, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ baskets(order: [{{ id: ASC }}]) {{ id {field} }} }}");
        var items = data.GetProperty("baskets")[0].GetProperty("items").EnumerateArray().Select(e => e.GetString());

        Assert.Equal(expected, string.Join(",", items));
    }

    [Theory]
    [InlineData("quantities(where: { gt: 10 })", "20,100")]
    [InlineData("quantities(where: { gt: 10 }, take: 1)", "20")]
    [InlineData("quantities(where: { in: [3, 5] })", "5,3")]
    [InlineData("quantities(skip: 3)", "100")]
    public async Task The_numbers_are_cut_too(string field, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ baskets(order: [{{ id: ASC }}]) {{ id {field} }} }}");
        var numbers = data.GetProperty("baskets")[0].GetProperty("quantities").EnumerateArray().Select(e => e.GetInt64().ToString());

        Assert.Equal(expected, string.Join(",", numbers));
    }

    [Fact]
    public async Task An_array_of_rows_has_a_window()
    {
        var data = await trino.ExecuteAsync("{ baskets(order: [{ id: ASC }]) { id lines(skip: 1, take: 1) { sku qty } } }");
        var lines = data.GetProperty("baskets")[0].GetProperty("lines");

        Assert.Equal(1, lines.GetArrayLength());
        Assert.Equal("s-2", lines[0].GetProperty("sku").GetString());
        Assert.Equal(2, lines[0].GetProperty("qty").GetInt64());
    }

    [Fact]
    public async Task An_empty_array_stays_empty_and_a_missing_one_stays_missing()
    {
        var data = await trino.ExecuteAsync(
            """{ baskets(order: [{ id: ASC }]) { id items(where: { eq: "x" }, take: 1) lines(take: 1) { sku } } }""");
        var baskets = data.GetProperty("baskets");

        Assert.Equal(0, baskets[1].GetProperty("items").GetArrayLength());
        Assert.Equal(0, baskets[1].GetProperty("lines").GetArrayLength());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, baskets[2].GetProperty("items").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, baskets[2].GetProperty("lines").ValueKind);
    }

    [Fact]
    public async Task The_arrays_are_read_whole_without_arguments()
    {
        var data = await trino.ExecuteAsync("{ baskets(order: [{ id: ASC }]) { id items quantities lines { sku } } }");
        var basket = data.GetProperty("baskets")[0];

        Assert.Equal(4, basket.GetProperty("items").GetArrayLength());
        Assert.Equal(4, basket.GetProperty("quantities").GetArrayLength());
        Assert.Equal(3, basket.GetProperty("lines").GetArrayLength());
    }
}

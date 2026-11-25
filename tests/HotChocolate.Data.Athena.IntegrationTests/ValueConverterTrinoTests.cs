using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// TYPE-05
[Collection(TrinoCollection.Name)]
public class ValueConverterTrinoTests(TrinoFixture trino)
{
    private static string Ids(JsonElement list) => string.Join(",", list.EnumerateArray().Select(t => t.GetProperty("id").GetString()));

    [Fact]
    public async Task Values_are_read_through_the_converters()
    {
        var data = await trino.ExecuteAsync("{ ticks(order: [{ id: ASC }]) { id at active day } }");

        var ticks = data.GetProperty("ticks");

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1700000000000), ticks[0].GetProperty("at").GetDateTimeOffset());
        Assert.True(ticks[0].GetProperty("active").GetBoolean());
        Assert.False(ticks[1].GetProperty("active").GetBoolean());
        Assert.Equal("2026-03-04", ticks[0].GetProperty("day").GetString());
        Assert.Equal(JsonValueKind.Null, ticks[3].GetProperty("at").ValueKind);
        Assert.Equal(JsonValueKind.Null, ticks[3].GetProperty("day").ValueKind);
    }

    [Theory]
    [InlineData("""at: { eq: "2023-11-14T22:13:20Z" }""", "k-1")]
    [InlineData("""at: { gt: "2023-11-14T22:13:20Z" }""", "k-2")]
    [InlineData("""at: { lte: "2023-11-14T22:13:20Z" }""", "k-1,k-3")]
    [InlineData("""at: { in: ["2023-11-14T22:13:20Z", "2023-11-14T22:11:40Z"] }""", "k-1,k-3")]
    [InlineData("""at: { eq: null }""", "k-4")]
    [InlineData("""active: { eq: true }""", "k-1,k-3")]
    [InlineData("""active: { eq: false }""", "k-2,k-4")]
    [InlineData("""active: { neq: true }""", "k-2,k-4")]
    [InlineData("""day: { eq: "2026-03-05" }""", "k-2")]
    [InlineData("""day: { gte: "2026-03-05" }""", "k-2,k-3")]
    [InlineData("""day: { in: ["2026-03-04", "2026-03-06"] }""", "k-1,k-3")]
    [InlineData("""active: { eq: true }, at: { lt: "2023-11-14T22:13:20Z" }""", "k-3")]
    public async Task Filters_compare_the_column_with_what_it_holds(string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ ticks(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, Ids(data.GetProperty("ticks")));
    }

    [Fact]
    public async Task The_order_is_the_order_of_the_column()
    {
        var data = await trino.ExecuteAsync("{ ticks(where: { at: { neq: null } }, order: [{ at: DESC }]) { id } }");

        Assert.Equal("k-2,k-1,k-3", Ids(data.GetProperty("ticks")));
    }

    [Fact]
    public async Task A_condition_the_server_wrote_in_code_holds()
    {
        var data = await trino.ExecuteAsync("{ activeTicks { id } }");

        Assert.Equal("k-1", Ids(data.GetProperty("activeTicks")));
    }

    [Fact]
    public async Task Pages_by_a_cursor_follow_one_another_in_the_order_of_the_column()
    {
        var first = await trino.ExecuteAsync("{ tickPages(first: 2, where: { at: { neq: null } }, order: [{ at: ASC }]) { nodes { id } pageInfo { endCursor hasNextPage } } }");

        var page = first.GetProperty("tickPages");
        var cursor = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();

        Assert.Equal("k-3,k-1", string.Join(",", page.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetString())));
        Assert.True(page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());

        var second = await trino.ExecuteAsync($$"""{ tickPages(first: 2, after: "{{cursor}}", where: { at: { neq: null } }, order: [{ at: ASC }]) { nodes { id } } }""");

        Assert.Equal("k-2", Ids(second.GetProperty("tickPages").GetProperty("nodes")));
    }
}

namespace HotChocolate.Data.Athena.IntegrationTests;

// FLT-04: g-1 {color: red, size: L}, {hits: 50}; g-2 {color: blue}, {hits: 5, misses: 1}; g-3 {}, no counters; g-4 has no maps at all.
[Collection(TrinoCollection.Name)]
public class MapFilterTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("""attributes: { some: { key: { eq: "color" }, value: { eq: "red" } } }""", "g-1")]
    [InlineData("""attributes: { some: { key: { eq: "color" } } }""", "g-1,g-2")]
    [InlineData("""attributes: { some: { value: { startsWith: "b" } } }""", "g-2")]
    [InlineData("""attributes: { some: { key: { in: ["size", "weight"] } } }""", "g-1")]
    [InlineData("""attributes: { none: { key: { eq: "color" } } }""", "g-3")]
    // Every entry of an empty map satisfies it.
    [InlineData("""attributes: { all: { value: { eq: "blue" } } }""", "g-2,g-3")]
    [InlineData("""attributes: { hasKey: "size" }""", "g-1")]
    [InlineData("""attributes: { hasKey: "color" }""", "g-1,g-2")]
    [InlineData("""attributes: { any: true }""", "g-1,g-2")]
    [InlineData("""attributes: { any: false }""", "g-3")]
    [InlineData("""counters: { some: { key: { eq: "hits" }, value: { gt: 10 } } }""", "g-1")]
    [InlineData("""counters: { some: { key: { eq: "hits" }, value: { lte: 5 } } }""", "g-2")]
    [InlineData("""counters: { hasKey: "misses" }""", "g-2")]
    [InlineData("""or: [{ attributes: { hasKey: "size" } }, { counters: { hasKey: "misses" } }]""", "g-1,g-2")]
    public async Task A_map_is_filtered_by_its_entries(string where, string expected)
    {
        var data = await trino.ExecuteAsync($$"""{ gadgets(where: { {{where}} }, order: [{ id: ASC }]) { id } }""");

        Assert.Equal(expected, string.Join(",", data.GetProperty("gadgets").EnumerateArray().Select(r => r.GetProperty("id").GetString())));
    }

    [Fact]
    public async Task The_map_is_still_read_as_its_entries()
    {
        var data = await trino.ExecuteAsync(
            """{ gadgets(where: { attributes: { hasKey: "size" } }) { id attributes { key value } } }""");
        var attributes = data.GetProperty("gadgets")[0].GetProperty("attributes").EnumerateArray()
            .ToDictionary(e => e.GetProperty("key").GetString()!, e => e.GetProperty("value").GetString());

        Assert.Equal("red", attributes["color"]);
        Assert.Equal("L", attributes["size"]);
    }
}

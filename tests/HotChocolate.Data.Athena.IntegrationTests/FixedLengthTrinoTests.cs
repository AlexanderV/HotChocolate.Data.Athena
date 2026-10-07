using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// BUG-13
[Collection(TrinoCollection.Name)]
public class FixedLengthTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Values_come_without_their_padding()
    {
        var data = await trino.ExecuteAsync("{ places(order: [{ id: ASC }]) { id code codes origin { country city } } }");
        var places = data.GetProperty("places");

        Assert.Equal("ab", places[0].GetProperty("code").GetString());
        Assert.Equal(["ab", "xyz"], places[0].GetProperty("codes").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal("UA", places[0].GetProperty("origin").GetProperty("country").GetString());
        Assert.Equal("Kyiv", places[0].GetProperty("origin").GetProperty("city").GetString());
        Assert.Equal("abcde", places[1].GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, places[2].GetProperty("origin").ValueKind);
        Assert.Equal(JsonValueKind.Null, places[3].GetProperty("code").ValueKind);
    }

    [Theory]
    [InlineData("""code: { eq: "ab" }""", "p-1,p-3")]
    [InlineData("""code: { in: ["abcde", null] }""", "p-2,p-4")]
    [InlineData("""code: { endsWith: "b" }""", "p-1,p-3")]
    [InlineData("""code: { contains: "cd" }""", "p-2")]
    [InlineData("""code: { nstartsWith: "abc" }""", "p-1,p-3")]
    [InlineData("""code: { matches: "^ab$" }""", "p-1,p-3")]
    [InlineData("""code: { ieq: "AB" }""", "p-1,p-3")]
    [InlineData("""code: { iendsWith: "DE" }""", "p-2")]
    [InlineData("""codes: { some: { endsWith: "z" } }""", "p-1")]
    [InlineData("""codes: { some: { eq: "ab" } }""", "p-1")]
    [InlineData("""origin: { country: { endsWith: "L" } }""", "p-2")]
    public async Task Filters_ignore_the_padding(string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ places(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, string.Join(",", data.GetProperty("places").EnumerateArray().Select(p => p.GetProperty("id").GetString())));
    }

    [Fact]
    public async Task Group_keys_come_without_their_padding()
    {
        var data = await trino.ExecuteAsync(
            "{ placesAggregate(groupBy: [CODE], order: [{ key: CODE }]) { keys { code } count max { code } } }");

        var groups = data.GetProperty("placesAggregate");

        Assert.Equal("ab", groups[0].GetProperty("keys").GetProperty("code").GetString());
        Assert.Equal(2, groups[0].GetProperty("count").GetInt32());
        Assert.Equal("ab", groups[0].GetProperty("max").GetProperty("code").GetString());
        Assert.Equal("abcde", groups[1].GetProperty("keys").GetProperty("code").GetString());
    }
}

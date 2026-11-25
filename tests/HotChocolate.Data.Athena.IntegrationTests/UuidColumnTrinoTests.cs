using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// TYPE-06
[Collection(TrinoCollection.Name)]
public class UuidColumnTrinoTests(TrinoFixture trino)
{
    private const string Id1 = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
    private const string Id2 = "6ba7b810-9dad-11d1-80b4-00c04fd430c8";

    private static string Ids(JsonElement list) => string.Join(",", list.EnumerateArray().Select(t => t.GetProperty("id").GetString()));

    [Theory]
    [InlineData($"uid: {{ eq: \"{Id1}\" }}", "t-1,t-3")]
    [InlineData($"uid: {{ neq: \"{Id1}\" }}", "t-2")]
    [InlineData($"uid: {{ in: [\"{Id1}\", \"{Id2}\"] }}", "t-1,t-2,t-3")]
    [InlineData($"uid: {{ nin: [\"{Id2}\"] }}", "t-1,t-3")]
    [InlineData("uid: { eq: null }", "t-4")]
    [InlineData($"text: {{ eq: \"{Id2}\" }}", "t-2")]
    public async Task A_uuid_column_is_compared_with_a_uuid_literal(string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ tokens(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, Ids(data.GetProperty("tokens")));
    }

    [Fact]
    public async Task A_uuid_is_read_as_a_guid()
    {
        var data = await trino.ExecuteAsync("{ tokens(order: [{ id: ASC }]) { id uid text } }");

        var tokens = data.GetProperty("tokens");

        Assert.Equal(Id1, tokens[0].GetProperty("uid").GetString());
        Assert.Equal(Id1, tokens[0].GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, tokens[3].GetProperty("uid").ValueKind);
    }

    [Fact]
    public async Task Without_the_flag_the_engine_refuses_to_compare_a_uuid_with_text()
    {
        var json = await trino.ExecuteRawAsync($$"""{ plainTokens(where: { uid: { eq: "{{Id1}}" } }) { id } }""");

        Assert.Contains("errors", json);
        Assert.Contains("uuid", json, StringComparison.OrdinalIgnoreCase);
    }
}

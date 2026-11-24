namespace HotChocolate.Data.Athena.IntegrationTests;

// FLT-05: e-1 {user u-1, total 50, paid, tags [vip, x], ratio 0.7, odd key q}; e-2 {user U-2, total 5, not paid, no tags, ratio 0.2};
// e-3 is not JSON; e-4 has no payload.
[Collection(TrinoCollection.Name)]
public class JsonFieldFilterTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("""userId: { eq: "u-1" }""", "e-1")]
    [InlineData("""userId: { in: ["u-1", "U-2"] }""", "e-1,e-2")]
    [InlineData("""userId: { ieq: "u-2" }""", "e-2")]
    [InlineData("""userId: { startsWith: "U" }""", "e-2")]
    // A missing path, a payload that is not JSON and no payload all read as NULL.
    [InlineData("""userId: { eq: null }""", "e-3,e-4")]
    [InlineData("""amount: { gt: 10 }""", "e-1")]
    [InlineData("""amount: { lt: 100 }""", "e-1,e-2")]
    [InlineData("""ratio: { lte: 0.5 }""", "e-2")]
    [InlineData("""paid: { eq: true }""", "e-1")]
    [InlineData("""paid: { eq: false }""", "e-2")]
    [InlineData("""firstTag: { eq: "vip" }""", "e-1")]
    [InlineData("""quoted: { eq: "q" }""", "e-1")]
    [InlineData("""userId: { eq: "u-1" }, amount: { gt: 10 }, paid: { eq: true }""", "e-1")]
    [InlineData("""or: [{ userId: { eq: "u-1" } }, { ratio: { lt: 0.5 } }]""", "e-1,e-2")]
    public async Task A_declared_path_is_filtered_like_a_field(string where, string expected)
    {
        var data = await trino.ExecuteAsync($$"""{ envelopes(where: { {{where}} }, order: [{ id: ASC }]) { id } }""");

        Assert.Equal(expected, string.Join(",", data.GetProperty("envelopes").EnumerateArray().Select(r => r.GetProperty("id").GetString())));
    }
}

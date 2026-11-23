namespace HotChocolate.Data.Athena.IntegrationTests;

// FLT-07
[Collection(TrinoCollection.Name)]
public class NullSafeNegationTrinoTests(TrinoFixture trino)
{
    // o-4 has no customer.
    [Theory]
    [InlineData("""customer: { neq: "acme" }""", false, "o-3,o-5")]
    [InlineData("""customer: { nin: ["acme", "globex"] }""", false, "o-5")]
    [InlineData("""customer: { neqOrNull: "acme" }""", false, "o-3,o-4,o-5")]
    [InlineData("""customer: { ninOrNull: ["acme", "globex"] }""", false, "o-4,o-5")]
    [InlineData("""customer: { ninOrNull: ["acme", null] }""", false, "o-3,o-5")]
    [InlineData("""customer: { neqOrNull: null }""", false, "o-1,o-2,o-3,o-5")]
    [InlineData("""customer: { neq: "acme" }""", true, "o-3,o-4,o-5")]
    [InlineData("""customer: { nin: ["acme", "globex"] }""", true, "o-4,o-5")]
    [InlineData("""customer: { nin: [] }""", true, "o-1,o-2,o-3,o-4,o-5")]
    [InlineData("""customer: { neq: null }""", true, "o-1,o-2,o-3,o-5")]
    public async Task The_rows_without_a_value_are_there_when_asked_for(string where, bool negationMatchesNull, string expected)
    {
        var data = await trino.ExecuteAsync(
            $$"""{ orders(where: { {{where}} }, order: [{ id: ASC }]) { id } }""",
            o => o.NegationMatchesNull = negationMatchesNull);

        Assert.Equal(expected, string.Join(",", data.GetProperty("orders").EnumerateArray().Select(r => r.GetProperty("id").GetString())));
    }
}

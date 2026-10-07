using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// BUG-02
[Collection(TrinoCollection.Name)]
public class LargeDecimalTrinoTests(TrinoFixture trino)
{
    private const string Large = "123456789012345678901234567890123456.78";
    private const string Units = "12345678901234567890123456789012345678";

    [Fact]
    public async Task Reads_every_digit_of_plain_and_nested_values()
    {
        var data = await trino.ExecuteAsync("{ accounts(order: [{ id: ASC }]) { id balance history units } }");
        var accounts = data.GetProperty("accounts");

        Assert.Equal(Large, accounts[0].GetProperty("balance").GetString());
        Assert.Equal(Large, accounts[0].GetProperty("history")[0].GetString());
        Assert.Equal("0.50", accounts[0].GetProperty("history")[1].GetString());
        Assert.Equal(Units, accounts[0].GetProperty("units").GetString());
        Assert.Equal("-0.05", accounts[1].GetProperty("balance").GetString());
        Assert.Equal(JsonValueKind.Null, accounts[2].GetProperty("balance").ValueKind);
    }

    [Theory]
    [InlineData($$"""balance: { eq: "{{Large}}" }""", "a-1")]
    [InlineData($$"""units: { eq: "{{Units}}" }""", "a-1")]
    [InlineData("""balance: { lt: 0 }""", "a-2")]
    [InlineData("""balance: { in: [-0.05, null] }""", "a-2,a-3")]
    [InlineData($$"""units: { gte: 7, lt: "{{Units}}" }""", "a-2")]
    public async Task Filters_compare_exactly(string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ accounts(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, string.Join(",", data.GetProperty("accounts").EnumerateArray().Select(a => a.GetProperty("id").GetString())));
    }

    [Fact]
    public async Task Sorts_and_aggregates()
    {
        var data = await trino.ExecuteAsync(
            "{ accounts(order: [{ balance: DESC }]) { id } accountsAggregate { sum { balance } max { units } min { balance } } }");

        Assert.Equal("a-1", data.GetProperty("accounts")[0].GetProperty("id").GetString());

        var totals = data.GetProperty("accountsAggregate")[0];

        Assert.Equal("123456789012345678901234567890123456.73", totals.GetProperty("sum").GetProperty("balance").GetString());
        Assert.Equal(Units, totals.GetProperty("max").GetProperty("units").GetString());
        Assert.Equal("-0.05", totals.GetProperty("min").GetProperty("balance").GetString());
    }
}

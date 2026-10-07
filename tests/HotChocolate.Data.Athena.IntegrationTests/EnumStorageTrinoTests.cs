using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// BUG-08
[Collection(TrinoCollection.Name)]
public class EnumStorageTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("priority: { eq: HIGH }", "t-1")]
    [InlineData("priority: { in: [LOW, NORMAL] }", "t-2")]
    [InlineData("priority: { neq: LOW }", "t-1")]
    [InlineData("status: { eq: IN_PROGRESS }", "t-1")]
    [InlineData("status: { nin: [IN_PROGRESS] }", "t-2")]
    [InlineData("status: { in: [DONE, null] }", "t-2,t-3")]
    [InlineData("labels: { some: { eq: OPEN } }", "t-1")]
    public async Task Filters_compare_with_the_stored_values(string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ tickets(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, string.Join(",", data.GetProperty("tickets").EnumerateArray().Select(t => t.GetProperty("id").GetString())));
    }

    [Fact]
    public async Task Stored_values_are_read_and_grouped()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              tickets(order: [{ id: ASC }]) { id priority status labels }
              ticketsAggregate(groupBy: [STATUS], order: [{ key: STATUS }]) { keys { status } count max { priority } }
            }
            """);

        var tickets = data.GetProperty("tickets");

        Assert.Equal("HIGH", tickets[0].GetProperty("priority").GetString());
        Assert.Equal("IN_PROGRESS", tickets[0].GetProperty("status").GetString());
        Assert.Equal("OPEN", tickets[0].GetProperty("labels")[0].GetString());
        Assert.Equal("DONE", tickets[1].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, tickets[2].GetProperty("priority").ValueKind);

        var groups = data.GetProperty("ticketsAggregate");

        Assert.Equal("DONE", groups[0].GetProperty("keys").GetProperty("status").GetString());
        Assert.Equal("LOW", groups[0].GetProperty("max").GetProperty("priority").GetString());
        Assert.Equal("IN_PROGRESS", groups[1].GetProperty("keys").GetProperty("status").GetString());
    }
}

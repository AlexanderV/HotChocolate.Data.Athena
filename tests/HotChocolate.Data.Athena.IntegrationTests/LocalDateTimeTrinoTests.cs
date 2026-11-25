using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// TYPE-07
[Collection(TrinoCollection.Name)]
public class LocalDateTimeTrinoTests(TrinoFixture trino)
{
    private static string Ids(JsonElement list) => string.Join(",", list.EnumerateArray().Select(t => t.GetProperty("id").GetString()));

    private Task<JsonElement> Local(string query)
        => trino.ExecuteAsync(query, configureSchema: builder => builder.AddAthenaLocalDateTime());

    [Fact]
    public async Task A_timestamp_is_read_as_the_wall_clock()
    {
        var data = await Local("{ stamps(order: [{ id: ASC }]) { id at atZone } }");

        var stamps = data.GetProperty("stamps");

        Assert.Equal("2024-01-15T10:30:00.123", stamps[0].GetProperty("at").GetString());
        Assert.Equal("2024-01-15T23:59:59", stamps[1].GetProperty("at").GetString());

        // A moment with a zone is turned into UTC.
        Assert.Equal("2024-01-15T08:30:00.123", stamps[0].GetProperty("atZone").GetString());
        Assert.Equal(JsonValueKind.Null, stamps[2].GetProperty("atZone").ValueKind);
    }

    [Theory]
    [InlineData("""at: { eq: "2024-01-15T10:30:00.123" }""", "s-1")]
    [InlineData("""at: { gt: "2024-01-15T10:30:00.123" }""", "s-2,s-3")]
    [InlineData("""at: { lt: "2024-01-15T23:59:59" }""", "s-1")]
    [InlineData("""at: { in: ["2024-01-15T23:59:59", "2024-01-16T00:00:00"] }""", "s-2,s-3")]
    [InlineData("""at: { sameDayAs: "2024-01-15T00:00:00" }""", "s-1,s-2")]
    [InlineData("""at: { year: 2024, month: 1, dayOfMonth: 16 }""", "s-3")]
    public async Task A_filter_compares_the_wall_clock(string where, string expected)
    {
        var data = await Local($"{{ stamps(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, Ids(data.GetProperty("stamps")));
    }

    [Fact]
    public async Task Without_the_call_a_timestamp_is_a_moment_of_utc()
    {
        var data = await trino.ExecuteAsync("{ stamps(order: [{ id: ASC }]) { at } }");

        Assert.EndsWith("Z", data.GetProperty("stamps")[0].GetProperty("at").GetString());
    }
}

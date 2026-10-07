namespace HotChocolate.Data.Athena.IntegrationTests;

// COST-09: an Iceberg table PARTITIONED BY (day(ts), bucket(user_id, 4)).
[Collection(TrinoCollection.Name)]
public class HiddenPartitionTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("""ts: { gte: "2024-01-01T00:00:00Z", lt: "2024-01-02T00:00:00Z" }""", "c-1,c-2")]
    [InlineData("""ts: { gte: "2024-01-02T00:00:00Z" }""", "c-3,c-4")]
    [InlineData("""ts: { eq: "2024-01-01T10:00:00Z" }""", "c-1")]
    [InlineData("userId: { eq: 1 }", "c-1,c-3")]
    [InlineData("userId: { in: [2, 3] }", "c-2,c-4")]
    [InlineData("""userId: { gte: 2 }, ts: { lt: "2024-02-01T00:00:00Z" }""", "c-2")]
    public async Task Filters_by_the_source_columns_find_the_rows(string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ hiddenClicks(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, string.Join(",", data.GetProperty("hiddenClicks").EnumerateArray().Select(row => row.GetProperty("id").GetString())));
    }
}

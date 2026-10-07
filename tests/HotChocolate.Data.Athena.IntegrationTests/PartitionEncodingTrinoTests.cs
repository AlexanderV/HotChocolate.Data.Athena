namespace HotChocolate.Data.Athena.IntegrationTests;

// COST-08
[Collection(TrinoCollection.Name)]
public class PartitionEncodingTrinoTests(TrinoFixture trino)
{
    public static TheoryData<string, string, string> Cases()
    {
        var data = new TheoryData<string, string, string>();

        (string Where, string Expected)[] filters =
        [
            ("""eq: "2024-01-05" """, "d-2"),
            ("""neq: "2024-01-05" """, "d-1,d-3,d-4,d-5"),
            ("""in: ["2023-12-31", "2025-01-01"]""", "d-1,d-5"),
            ("""nin: ["2023-12-31", "2025-01-01"]""", "d-2,d-3,d-4"),
            ("""gte: "2024-01-05" """, "d-2,d-3,d-4,d-5"),
            ("""gt: "2024-01-05" """, "d-3,d-4,d-5"),
            ("""lt: "2024-02-01" """, "d-1,d-2,d-3"),
            ("""lte: "2024-02-01" """, "d-1,d-2,d-3,d-4"),
            ("""gte: "2024-01-01", lt: "2024-02-01" """, "d-2,d-3"),
            ("""gt: "2023-12-31", lte: "2024-01-20" """, "d-2,d-3"),
            ("""gte: "2024-06-01", lt: "2024-12-31" """, "")
        ];

        foreach (var field in new[] { "dailyFormatted", "dailyEuropean", "dailySplit", "dailySplitText" })
        {
            foreach (var (where, expected) in filters)
            {
                data.Add(field, where, expected);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Every_stored_form_finds_the_same_rows(string field, string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ {field}(where: {{ date: {{ {where} }} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, string.Join(",", data.GetProperty(field).EnumerateArray().Select(row => row.GetProperty("id").GetString())));
    }

    [Theory]
    [InlineData("dailyFormatted")]
    [InlineData("dailyEuropean")]
    [InlineData("dailySplit")]
    [InlineData("dailySplitText")]
    public async Task The_date_is_read_and_sorted_as_a_date(string field)
    {
        var data = await trino.ExecuteAsync($"{{ {field}(order: [{{ date: DESC }}]) {{ id date }} }}");
        var rows = data.GetProperty(field).EnumerateArray().ToArray();

        Assert.Equal(
            ["d-5 2025-01-01", "d-4 2024-02-01", "d-3 2024-01-20", "d-2 2024-01-05", "d-1 2023-12-31"],
            rows.Select(row => $"{row.GetProperty("id").GetString()} {row.GetProperty("date").GetString()}"));

        // Sorted by the date without reading it.
        data = await trino.ExecuteAsync($"{{ {field}(order: [{{ date: ASC }}]) {{ id }} }}");

        Assert.Equal(
            ["d-1", "d-2", "d-3", "d-4", "d-5"],
            data.GetProperty(field).EnumerateArray().Select(row => row.GetProperty("id").GetString()));
    }

    [Theory]
    [InlineData("dailyFormatted")]
    [InlineData("dailySplit")]
    public async Task Pages_are_ordered_by_the_date(string field)
    {
        var data = await trino.ExecuteAsync($"{{ {field}Pages(first: 2, order: [{{ date: DESC }}]) {{ nodes {{ id }} pageInfo {{ endCursor }} }} }}");
        var page = data.GetProperty($"{field}Pages");

        Assert.Equal(["d-5", "d-4"], page.GetProperty("nodes").EnumerateArray().Select(row => row.GetProperty("id").GetString()));

        var cursor = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        data = await trino.ExecuteAsync($"{{ {field}Pages(first: 2, after: \"{cursor}\", order: [{{ date: DESC }}]) {{ nodes {{ id }} }} }}");

        Assert.Equal(
            ["d-3", "d-2"],
            data.GetProperty($"{field}Pages").GetProperty("nodes").EnumerateArray().Select(row => row.GetProperty("id").GetString()));
    }
}

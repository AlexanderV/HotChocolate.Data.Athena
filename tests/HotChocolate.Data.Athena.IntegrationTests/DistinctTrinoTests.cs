using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// BUG-09, BUG-10, SRC-05
[Collection(TrinoCollection.Name)]
public class DistinctTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Cursor_paging_visits_every_distinct_row_once()
    {
        var pairs = new List<string>();
        string? after = null;

        while (true)
        {
            var data = await trino.ExecuteAsync(
                $$"""
                {
                  distinctOrderConnection(first: 2, after: {{(after is null ? "null" : $"\"{after}\"")}}, order: [{ day: DESC }]) {
                    nodes { customer day }
                    pageInfo { hasNextPage endCursor }
                    totalCount
                  }
                }
                """);

            var page = data.GetProperty("distinctOrderConnection");

            Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
            pairs.AddRange(page.GetProperty("nodes").EnumerateArray().Select(Pair));

            if (!page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            after = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        Assert.Equal(["2024-01-17 it's", "2024-01-16 globex", "2024-01-16 ", "2024-01-15 acme"], pairs);
    }

    [Fact]
    public async Task The_last_page_of_distinct_rows_is_read_backwards()
    {
        var data = await trino.ExecuteAsync(
            "{ distinctOrderConnection(last: 2, order: [{ day: DESC }]) { nodes { customer day } pageInfo { hasPreviousPage } } }");

        var page = data.GetProperty("distinctOrderConnection");

        Assert.Equal(["2024-01-16 ", "2024-01-15 acme"], page.GetProperty("nodes").EnumerateArray().Select(Pair));
        Assert.True(page.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
    }

    [Fact]
    public async Task A_resolver_field_reads_its_declared_columns()
    {
        var data = await trino.ExecuteAsync("{ distinctOrderConnection(first: 10) { nodes { customerDay } totalCount } }");

        var page = data.GetProperty("distinctOrderConnection");

        Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
        Assert.Contains("acme@2024-01-15", page.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("customerDay").GetString()));
        Assert.DoesNotContain("\"amount\"", trino.Runner.Statements[^1]);
    }

    private static string Pair(JsonElement node)
        => $"{node.GetProperty("day").GetString()} {node.GetProperty("customer").GetString()}";
}

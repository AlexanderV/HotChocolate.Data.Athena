using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// GQL-16
[Collection(TrinoCollection.Name)]
public class ServerOrderTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Offset_pages_without_an_order_visit_every_row_once()
    {
        var ids = new List<string>();

        for (var skip = 0; ; skip += 2)
        {
            var page = (await trino.ExecuteAsync($"{{ orderPages(skip: {skip}, take: 2) {{ items {{ id }} pageInfo {{ hasNextPage }} }} }}"))
                .GetProperty("orderPages");

            ids.AddRange(Ids(page.GetProperty("items")));

            if (!page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }
        }

        Assert.Equal(["o-1", "o-2", "o-3", "o-4", "o-5"], ids);
        Assert.Contains("""ORDER BY "id" ASC OFFSET 4 LIMIT 3""", trino.Runner.Statements[^1]);
    }

    [Fact]
    public async Task The_client_sorts_the_rows_the_forced_order_leaves_in_a_tie()
    {
        var data = await trino.ExecuteAsync("{ ordersByCustomer(order: [{ customer: DESC }, { amount: DESC }]) { id } }");

        // The customer stays ascending with NULL last, the amount decides between the two rows of acme.
        Assert.Equal(["o-2", "o-1", "o-3", "o-5", "o-4"], Ids(data.GetProperty("ordersByCustomer")));
    }

    [Fact]
    public async Task Cursor_pages_in_the_default_order_visit_every_row_once()
    {
        var ids = new List<string>();
        string? after = null;

        while (true)
        {
            var page = (await trino.ExecuteAsync(
                    $"{{ newestOrderConnection(first: 2, after: {(after is null ? "null" : $"\"{after}\"")}) {{ nodes {{ id }} pageInfo {{ hasNextPage endCursor }} }} }}"))
                .GetProperty("newestOrderConnection");

            ids.AddRange(Ids(page.GetProperty("nodes")));

            if (!page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            after = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        Assert.Equal(["o-5", "o-4", "o-3", "o-2", "o-1"], ids);
    }

    private static IEnumerable<string> Ids(JsonElement items)
        => items.EnumerateArray().Select(item => item.GetProperty("id").GetString()!);
}

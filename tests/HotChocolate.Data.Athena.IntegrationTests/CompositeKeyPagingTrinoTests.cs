using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// MIX-05: the orders by customer and id are acme/o-1, acme/o-2, globex/o-3, it's/o-5 and, last, nobody/o-4: the customer is missing.
[Collection(TrinoCollection.Name)]
public class CompositeKeyPagingTrinoTests(TrinoFixture trino)
{
    private static readonly Action<AthenaOptions> s_signed = o => o.CursorSigningKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public async Task The_pages_follow_both_columns_of_the_key_even_where_the_first_is_missing_or_repeats()
    {
        var (ids, pages) = await WalkForwardAsync(string.Empty, null);

        // acme has two rows, so the customer alone would lose one at the end of a page; the row without a customer comes last.
        Assert.Equal(["o-1", "o-2", "o-3", "o-5", "o-4"], ids);
        Assert.Equal(3, pages);
    }

    [Fact]
    public async Task The_pages_backwards_read_the_same_rows_from_the_end()
    {
        var ids = new List<string>();
        string? before = null;

        for (var guard = 0; guard < 10; guard++)
        {
            var page = await PageAsync($"last: 2{(before is null ? string.Empty : $", before: \"{before}\"")}", null);

            ids.InsertRange(0, page.Ids);

            if (!page.HasPrevious)
            {
                break;
            }

            before = page.StartCursor;
        }

        Assert.Equal(["o-1", "o-2", "o-3", "o-5", "o-4"], ids);
    }

    [Fact]
    public async Task The_order_of_the_client_comes_first_and_the_key_follows_it()
    {
        var (ids, _) = await WalkForwardAsync(", order: [{ customer: DESC }]", null);

        // The customers go backwards, the ids of one customer stay in the order of the key; the missing one is still last.
        Assert.Equal(["o-5", "o-3", "o-1", "o-2", "o-4"], ids);
    }

    [Fact]
    public async Task Signed_cursors_follow_the_pages_of_a_composite_key_too()
    {
        var (ids, _) = await WalkForwardAsync(string.Empty, s_signed);

        Assert.Equal(["o-1", "o-2", "o-3", "o-5", "o-4"], ids);
    }

    [Fact]
    public async Task A_cursor_that_holds_one_value_of_two_is_refused()
    {
        var cursor = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""["acme"]"""));
        var json = await trino.ExecuteRawAsync($$"""{ orderKeyConnection(first: 2, after: "{{cursor}}") { nodes { id } } }""");

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
    }

    private async Task<(List<string> Ids, int Pages)> WalkForwardAsync(string arguments, Action<AthenaOptions>? configure)
    {
        var ids = new List<string>();
        string? after = null;
        var pages = 0;

        // A page that does not end is a defect of the paging: the loop is bounded.
        for (var guard = 0; guard < 10; guard++)
        {
            var page = await PageAsync($"first: 2{arguments}{(after is null ? string.Empty : $", after: \"{after}\"")}", configure);

            pages++;
            ids.AddRange(page.Ids);

            if (!page.HasNext)
            {
                break;
            }

            after = page.EndCursor;
        }

        return (ids, pages);
    }

    private async Task<(List<string> Ids, bool HasNext, bool HasPrevious, string? StartCursor, string? EndCursor)> PageAsync(string arguments, Action<AthenaOptions>? configure)
    {
        var data = await trino.ExecuteAsync(
            $"{{ orderKeyConnection({arguments}) {{ nodes {{ id }} pageInfo {{ hasNextPage hasPreviousPage startCursor endCursor }} }} }}",
            configure);

        var connection = data.GetProperty("orderKeyConnection");
        var info = connection.GetProperty("pageInfo");

        return (
            [.. connection.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetString()!)],
            info.GetProperty("hasNextPage").GetBoolean(),
            info.GetProperty("hasPreviousPage").GetBoolean(),
            info.GetProperty("startCursor").ValueKind == JsonValueKind.Null ? null : info.GetProperty("startCursor").GetString(),
            info.GetProperty("endCursor").ValueKind == JsonValueKind.Null ? null : info.GetProperty("endCursor").GetString());
    }
}

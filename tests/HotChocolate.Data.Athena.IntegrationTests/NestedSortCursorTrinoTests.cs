using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// MIX-08: the orders have the addresses o-1 Kyiv 1001, o-2 Lviv 79000, o-3 Kyiv 1002, o-4 none (the row is NULL) and o-5 Odesa 65000.
[Collection(TrinoCollection.Name)]
public class NestedSortCursorTrinoTests(TrinoFixture trino) : IAsyncLifetime
{
    private static readonly byte[] s_signing = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static void Pinned(AthenaOptions options)
    {
        options.CursorSigningKey = s_signing;
        options.SnapshotCursors = true;
    }

    public async Task InitializeAsync()
    {
        await trino.Runner.ExecuteAsync("DROP TABLE IF EXISTS iceberg.lake.nest_pins");
        await trino.Runner.ExecuteAsync("CREATE TABLE iceberg.lake.nest_pins (id varchar, loc ROW(city varchar, zip integer))");
        await trino.Runner.ExecuteAsync(
            "INSERT INTO iceberg.lake.nest_pins VALUES ('n-1', ROW('Kyiv', 10)), ('n-2', ROW('Lviv', 20)), ('n-3', ROW('Odesa', 30)), ('n-4', ROW('Poltava', 40)), ('n-5', NULL)");
    }

    public async Task DisposeAsync() => await trino.Runner.ExecuteAsync("DROP TABLE IF EXISTS iceberg.lake.nest_pins");

    // ---- the pages follow the order of the engine

    [Theory]
    [InlineData("address: { city: ASC }")]
    [InlineData("address: { city: DESC }")]
    [InlineData("address: { city: ASC_NULLS_FIRST }")]
    [InlineData("address: { city: DESC_NULLS_FIRST }")]
    [InlineData("address: { zip: ASC }")]
    [InlineData("address: { zip: DESC }")]
    public async Task The_pages_of_two_rows_walk_the_rows_in_the_order_of_the_field_of_the_row(string order)
    {
        var all = await trino.ExecuteAsync($"{{ orders(order: [{{ {order} }}, {{ id: ASC }}]) {{ id }} }}");
        var expected = Ids(all, "orders");

        Assert.Equal(5, expected.Count);

        var ids = new List<string>();
        string? after = null;

        for (var guard = 0; guard < 10; guard++)
        {
            var page = await trino.ExecuteAsync(
                $$"""{ orderConnectionBothWays(first: 2, order: [{ {{order}} }]{{(after is null ? "" : $", after: \"{after}\"")}}) { nodes { id } pageInfo { hasNextPage endCursor } } }""");
            var connection = page.GetProperty("orderConnectionBothWays");

            ids.AddRange(Ids(page, "orderConnectionBothWays"));

            if (!connection.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            after = connection.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        Assert.Equal(expected, ids);
    }

    [Theory]
    [InlineData("address: { city: ASC }")]
    [InlineData("address: { zip: DESC }")]
    public async Task The_pages_backwards_walk_the_same_rows_the_other_way(string order)
    {
        var all = await trino.ExecuteAsync($"{{ orders(order: [{{ {order} }}, {{ id: ASC }}]) {{ id }} }}");
        var expected = Ids(all, "orders");

        var ids = new List<string>();
        string? before = null;

        for (var guard = 0; guard < 10; guard++)
        {
            var page = await trino.ExecuteAsync(
                $$"""{ orderConnectionBothWays(last: 2, order: [{ {{order}} }]{{(before is null ? "" : $", before: \"{before}\"")}}) { nodes { id } pageInfo { hasPreviousPage startCursor } } }""");
            var connection = page.GetProperty("orderConnectionBothWays");

            ids.InsertRange(0, Ids(page, "orderConnectionBothWays"));

            if (!connection.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean())
            {
                break;
            }

            before = connection.GetProperty("pageInfo").GetProperty("startCursor").GetString();
        }

        Assert.Equal(expected, ids);
    }

    [Theory]
    [InlineData("leg: { fromStop: { city: ASC } }")]
    [InlineData("leg: { fromStop: { zip: DESC } }")]
    [InlineData("leg: { km: DESC }")]
    public async Task A_row_in_a_row_with_a_column_of_another_name_pages_too(string order)
    {
        var all = await trino.ExecuteAsync($"{{ routes(order: [{{ {order} }}, {{ id: ASC }}]) {{ id }} }}");
        var expected = Ids(all, "routes");

        var ids = new List<string>();
        string? after = null;

        for (var guard = 0; guard < 10; guard++)
        {
            var page = await trino.ExecuteAsync(
                $$"""{ routeConnection(first: 1, order: [{ {{order}} }]{{(after is null ? "" : $", after: \"{after}\"")}}) { nodes { id } pageInfo { hasNextPage endCursor } } }""");
            var connection = page.GetProperty("routeConnection");

            ids.AddRange(Ids(page, "routeConnection"));

            if (!connection.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            after = connection.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        Assert.Equal(expected, ids);
    }

    [Fact]
    public async Task A_row_that_is_selected_too_is_paged_by_its_field_all_the_same()
    {
        var first = await trino.ExecuteAsync(
            "{ orderConnectionBothWays(first: 2, order: [{ address: { city: ASC } }]) { nodes { id address { city zip } } pageInfo { endCursor } } }");
        var page = first.GetProperty("orderConnectionBothWays");

        Assert.Equal(["o-1", "o-3"], Ids(page));
        Assert.Equal(1002, page.GetProperty("nodes")[1].GetProperty("address").GetProperty("zip").GetInt32());

        var next = await trino.ExecuteAsync(
            $$"""{ orderConnectionBothWays(first: 2, after: "{{page.GetProperty("pageInfo").GetProperty("endCursor").GetString()}}", order: [{ address: { city: ASC } }]) { nodes { id address { city } } } }""");

        // Lviv, Odesa, and the order without an address last.
        Assert.Equal(["o-2", "o-5"], Ids(next.GetProperty("orderConnectionBothWays")));
    }

    // ---- the rows of every parent

    [Fact]
    public async Task The_connection_of_the_orders_of_a_customer_pages_by_the_field_of_the_address()
    {
        var first = await trino.ExecuteAsync(
            "{ customers(order: [{ id: ASC }]) { id orderConnection(first: 1, order: [{ address: { city: DESC } }]) { nodes { id } pageInfo { hasNextPage endCursor } } } }");

        var acme = first.GetProperty("customers").EnumerateArray().First(c => c.GetProperty("id").GetString() == "acme").GetProperty("orderConnection");

        // The orders of acme: o-2 (Lviv) and o-1 (Kyiv).
        Assert.Equal(["o-2"], Ids(acme));
        Assert.True(acme.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());

        var cursor = acme.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        var next = await trino.ExecuteAsync(
            $$"""{ customers(order: [{ id: ASC }]) { id orderConnection(first: 1, after: "{{cursor}}", order: [{ address: { city: DESC } }]) { nodes { id } pageInfo { hasNextPage } } } }""");

        var second = next.GetProperty("customers").EnumerateArray().First(c => c.GetProperty("id").GetString() == "acme").GetProperty("orderConnection");

        Assert.Equal(["o-1"], Ids(second));
        Assert.False(second.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
    }

    // ---- the snapshot of a cursor

    [Fact]
    public async Task A_walk_by_a_field_of_a_row_reads_one_version_though_rows_are_written_between_the_pages()
    {
        var first = await trino.ExecuteAsync(
            "{ nestPins(first: 2, order: [{ loc: { city: ASC } }]) { nodes { id } totalCount pageInfo { endCursor } } }", Pinned);

        Assert.Equal(["n-1", "n-2"], Ids(first, "nestPins"));

        // Between the pages: a row is added on the way of the walk, and one that is still to come is taken away.
        await trino.Runner.ExecuteAsync("INSERT INTO iceberg.lake.nest_pins VALUES ('n-25', ROW('Mykolaiv', 25))");
        await trino.Runner.ExecuteAsync("DELETE FROM iceberg.lake.nest_pins WHERE id = 'n-3'");

        var ids = new List<string>();
        var after = first.GetProperty("nestPins").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        for (var guard = 0; guard < 10 && after is not null; guard++)
        {
            var page = await trino.ExecuteAsync(
                $$"""{ nestPins(first: 2, after: "{{after}}", order: [{ loc: { city: ASC } }]) { nodes { id } totalCount pageInfo { hasNextPage endCursor } } }""", Pinned);
            var pins = page.GetProperty("nestPins");

            ids.AddRange(Ids(page, "nestPins"));
            Assert.Equal(5, pins.GetProperty("totalCount").GetInt32());
            after = pins.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean() ? pins.GetProperty("pageInfo").GetProperty("endCursor").GetString() : null;
        }

        // The rows as they were when the walk began, the row without a value last.
        Assert.Equal(["n-3", "n-4", "n-5"], ids);
    }

    private static List<string> Ids(JsonElement data, string field)
        => data.GetProperty(field).ValueKind == JsonValueKind.Object
            ? Ids(data.GetProperty(field))
            : [.. data.GetProperty(field).EnumerateArray().Select(row => row.GetProperty("id").GetString()!)];

    private static List<string> Ids(JsonElement connection)
        => [.. connection.GetProperty("nodes").EnumerateArray().Select(row => row.GetProperty("id").GetString()!)];
}

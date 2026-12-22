using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// MIX-06: the Iceberg table iceberg.lake.pins has p-1 .. p-5 (zones A, A, B, B, C); the tests write to it between two pages.
[Collection(TrinoCollection.Name)]
public class SnapshotCursorTrinoTests(TrinoFixture trino) : IAsyncLifetime
{
    private static readonly byte[] s_signing = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static void Pinned(AthenaOptions options)
    {
        options.CursorSigningKey = s_signing;
        options.SnapshotCursors = true;
    }

    private static void Signed(AthenaOptions options) => options.CursorSigningKey = s_signing;

    public async Task InitializeAsync()
    {
        await trino.Runner.ExecuteAsync("DROP TABLE IF EXISTS iceberg.lake.pins");
        await trino.Runner.ExecuteAsync("CREATE TABLE iceberg.lake.pins (id varchar, zone varchar, n integer)");
        await trino.Runner.ExecuteAsync("INSERT INTO iceberg.lake.pins VALUES ('p-1', 'A', 1), ('p-2', 'A', 2), ('p-3', 'B', 3), ('p-4', 'B', 4), ('p-5', 'C', 5)");
    }

    public async Task DisposeAsync() => await trino.Runner.ExecuteAsync("DROP TABLE IF EXISTS iceberg.lake.pins");

    [Fact]
    public async Task A_walk_with_the_setting_on_reads_one_version_though_rows_are_written_between_the_pages()
    {
        var first = await trino.ExecuteAsync("{ pins(first: 2) { nodes { id } totalCount pageInfo { endCursor } } }", Pinned);

        Assert.Equal(["p-1", "p-2"], Ids(first, "pins"));
        Assert.Equal(5, first.GetProperty("pins").GetProperty("totalCount").GetInt32());

        // Between the pages: a row is added ahead of the cursor's way, and one that is still to come is taken away.
        await trino.Runner.ExecuteAsync("INSERT INTO iceberg.lake.pins VALUES ('p-25', 'A', 25)");
        await trino.Runner.ExecuteAsync("DELETE FROM iceberg.lake.pins WHERE id = 'p-3'");

        var ids = new List<string>();
        var after = first.GetProperty("pins").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        for (var guard = 0; guard < 10 && after is not null; guard++)
        {
            var page = await trino.ExecuteAsync($$"""{ pins(first: 2, after: "{{after}}") { nodes { id } totalCount pageInfo { hasNextPage endCursor } } }""", Pinned);
            var pins = page.GetProperty("pins");

            ids.AddRange(Ids(page, "pins"));
            Assert.Equal(5, pins.GetProperty("totalCount").GetInt32());
            after = pins.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean() ? pins.GetProperty("pageInfo").GetProperty("endCursor").GetString() : null;
        }

        // The rows as they were when the walk began: p-3 is still there, p-25 is not.
        Assert.Equal(["p-3", "p-4", "p-5"], ids);
    }

    [Fact]
    public async Task Without_the_setting_the_same_walk_sees_the_writes()
    {
        var first = await trino.ExecuteAsync("{ pins(first: 2) { nodes { id } pageInfo { endCursor } } }", Signed);
        var after = first.GetProperty("pins").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        await trino.Runner.ExecuteAsync("INSERT INTO iceberg.lake.pins VALUES ('p-25', 'A', 25)");
        await trino.Runner.ExecuteAsync("DELETE FROM iceberg.lake.pins WHERE id = 'p-3'");

        var page = await trino.ExecuteAsync($$"""{ pins(first: 5, after: "{{after}}") { nodes { id } totalCount } }""", Signed);

        // p-25 sorts before p-3, and p-3 is gone: the rows of the pages after the first are not the rows of the table it read.
        Assert.Equal(["p-25", "p-4", "p-5"], Ids(page, "pins"));
        Assert.Equal(5, page.GetProperty("pins").GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task A_new_walk_begins_at_the_version_that_is_current_then()
    {
        await trino.ExecuteAsync("{ pins(first: 2) { pageInfo { endCursor } } }", Pinned);
        await trino.Runner.ExecuteAsync("INSERT INTO iceberg.lake.pins VALUES ('p-0', 'A', 0)");

        var page = await trino.ExecuteAsync("{ pins(first: 2) { nodes { id } totalCount } }", Pinned);

        Assert.Equal(["p-0", "p-1"], Ids(page, "pins"));
        Assert.Equal(6, page.GetProperty("pins").GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task The_groups_of_an_aggregation_are_read_from_one_version_too()
    {
        var first = await trino.ExecuteAsync(
            "{ pinsAggregateConnection(groupBy: [ZONE], first: 1) { totalCount edges { cursor node { keys { zone } count sum { n } } } } }", Pinned);
        var group = first.GetProperty("pinsAggregateConnection").GetProperty("edges")[0];

        Assert.Equal("A", group.GetProperty("node").GetProperty("keys").GetProperty("zone").GetString());
        Assert.Equal(2, group.GetProperty("node").GetProperty("count").GetInt64());

        // The rows of a group still to be read change, and a group is added.
        await trino.Runner.ExecuteAsync("INSERT INTO iceberg.lake.pins VALUES ('p-6', 'B', 60), ('p-7', 'D', 70)");

        var second = await trino.ExecuteAsync(
            $$"""{ pinsAggregateConnection(groupBy: [ZONE], first: 5, after: "{{group.GetProperty("cursor").GetString()}}") { totalCount edges { node { keys { zone } count sum { n } } } } }""",
            Pinned);
        var page = second.GetProperty("pinsAggregateConnection");

        Assert.Equal(
            ["B:2:7", "C:1:5"],
            page.GetProperty("edges").EnumerateArray().Select(e => $"{e.GetProperty("node").GetProperty("keys").GetProperty("zone").GetString()}:{e.GetProperty("node").GetProperty("count").GetInt64()}:{e.GetProperty("node").GetProperty("sum").GetProperty("n").GetInt64()}"));
        Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task A_cursor_of_a_version_that_the_table_does_not_have_any_more_is_not_read()
    {
        var first = await trino.ExecuteAsync("{ pins(first: 2) { pageInfo { endCursor } } }", Pinned);
        var after = first.GetProperty("pins").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        // The table is made again: its versions are others (the engine keeps a version for 7 days at least, so one cannot be expired in a test).
        await InitializeAsync();

        var json = await trino.ExecuteRawAsync($$"""{ pins(first: 2, after: "{{after}}") { nodes { id } } }""", Pinned);

        // The engine does not have the version: the page is an error, not the rows of another version.
        Assert.Contains("errors", json);
        Assert.DoesNotContain("p-3", json);
    }

    private static string[] Ids(JsonElement data, string field)
        => [.. data.GetProperty(field).GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetString()!)];
}

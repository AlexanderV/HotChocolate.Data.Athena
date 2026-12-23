using System.Text.Json;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-23: the playlists are p-1 [zeta, alpha, mid], p-2 [solo], p-3 [], p-4 NULL, p-5 [dup, dup]. The songs of p-1 are not in the
// order of the alphabet, so the position is not the rank of the value; the two dups are equal and only the position tells them apart.
[Collection(TrinoCollection.Name)]
public class UnnestOrdinalityTrinoTests(TrinoFixture trino) : IAsyncLifetime
{
    private const string Table = "memory.default.ordinality_playlists";

    public async Task InitializeAsync()
    {
        await trino.Runner.ExecuteAsync($"DROP TABLE IF EXISTS {Table}");
        await trino.Runner.ExecuteAsync($"CREATE TABLE {Table} (id varchar, songs array(varchar), lines array(row(sku varchar, qty bigint)))");
        await trino.Runner.ExecuteAsync(
            $"""
            INSERT INTO {Table} VALUES
            ('p-1', ARRAY['zeta', 'alpha', 'mid'], ARRAY[ROW('a', BIGINT '1'), ROW('b', BIGINT '5')]),
            ('p-2', ARRAY['solo'], ARRAY[ROW('c', BIGINT '2')]),
            ('p-3', ARRAY[], NULL),
            ('p-4', NULL, NULL),
            ('p-5', ARRAY['dup', 'dup'], NULL)
            """);
    }

    public async Task DisposeAsync() => await trino.Runner.ExecuteAsync($"DROP TABLE IF EXISTS {Table}");

    // ---- the semantics of the engine

    [Fact]
    public async Task The_position_counts_from_one_in_the_order_of_the_array_and_not_in_the_order_of_the_values()
    {
        var data = await ExecuteAsync("{ playlistSongs(order: [{ id: ASC }, { position: ASC }]) { id song position } }");

        Assert.Equal(
            "p-1:zeta:1 p-1:alpha:2 p-1:mid:3 p-2:solo:1 p-5:dup:1 p-5:dup:2",
            Rows(data.GetProperty("playlistSongs"), "song"));
    }

    [Fact]
    public async Task Rows_with_an_empty_or_missing_array_have_no_element_and_so_no_position()
    {
        var data = await ExecuteAsync("{ playlistSongPages { totalCount items { id } } }");

        var ids = data.GetProperty("playlistSongPages").GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetString()!).Distinct().ToArray();

        Assert.Equal(["p-1", "p-2", "p-5"], ids);
        Assert.Equal(6, data.GetProperty("playlistSongPages").GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task Kept_rows_without_an_element_have_a_null_position()
    {
        var data = await ExecuteAsync("{ keptPlaylistSongs(order: [{ id: ASC }, { position: ASC }]) { id song position } }");

        Assert.Equal(
            "p-1:zeta:1 p-1:alpha:2 p-1:mid:3 p-2:solo:1 p-3:: p-4:: p-5:dup:1 p-5:dup:2",
            Rows(data.GetProperty("keptPlaylistSongs"), "song"));
    }

    // ---- what the client does with it

    [Fact]
    public async Task Equal_elements_are_told_apart_by_the_position()
    {
        var data = await ExecuteAsync(
            """{ playlistSongs(where: { song: { eq: "dup" } }, order: [{ position: DESC }]) { id song position } }""");

        Assert.Equal("p-5:dup:2 p-5:dup:1", Rows(data.GetProperty("playlistSongs"), "song"));
    }

    [Fact]
    public async Task A_condition_on_the_position_picks_the_elements_by_their_place()
    {
        var first = await ExecuteAsync("{ playlistSongs(where: { position: { eq: 1 } }, order: [{ id: ASC }]) { id song position } }");
        var later = await ExecuteAsync("{ playlistSongs(where: { position: { gt: 1 } }, order: [{ id: ASC }, { position: ASC }]) { id song position } }");

        Assert.Equal("p-1:zeta:1 p-2:solo:1 p-5:dup:1", Rows(first.GetProperty("playlistSongs"), "song"));
        Assert.Equal("p-1:alpha:2 p-1:mid:3 p-5:dup:2", Rows(later.GetProperty("playlistSongs"), "song"));
    }

    [Fact]
    public async Task The_rows_are_sorted_by_the_position_descending()
    {
        var data = await ExecuteAsync("{ playlistSongs(order: [{ position: DESC }, { id: ASC }]) { id position } }");

        Assert.Equal(
            "p-1:3 p-1:2 p-5:2 p-1:1 p-2:1 p-5:1",
            string.Join(" ", data.GetProperty("playlistSongs").EnumerateArray().Select(r => $"{r.GetProperty("id").GetString()}:{r.GetProperty("position").GetInt64()}")));
    }

    [Fact]
    public async Task An_aggregation_counts_the_elements_at_every_position()
    {
        var data = await ExecuteAsync(
            "{ playlistSongsAggregate(groupBy: [POSITION], order: [{ key: POSITION }]) { keys { position } count } }");

        var groups = data.GetProperty("playlistSongsAggregate").EnumerateArray()
            .Select(g => $"{g.GetProperty("keys").GetProperty("position").GetInt64()}:{g.GetProperty("count").GetInt64()}")
            .ToArray();

        Assert.Equal(["1:3", "2:2", "3:1"], groups);
    }

    [Fact]
    public async Task The_element_that_is_a_row_has_a_position()
    {
        var data = await ExecuteAsync(
            "{ playlistLines(where: { line: { qty: { gte: 2 } } }, order: [{ id: ASC }, { position: ASC }]) { id position line { sku qty } } }");

        var rows = data.GetProperty("playlistLines").EnumerateArray()
            .Select(r => $"{r.GetProperty("id").GetString()}:{r.GetProperty("position").GetInt64()}:{r.GetProperty("line").GetProperty("sku").GetString()}")
            .ToArray();

        Assert.Equal(["p-1:2:b", "p-2:1:c"], rows);
    }

    [Fact]
    public async Task A_mask_of_the_position_decides_what_the_order_sees()
    {
        var data = await ExecuteAsync(
            "{ playlistSongs(order: [{ position: DESC }, { id: ASC }, { song: ASC }]) { id position } }",
            configureServices: services => services.AddAthenaColumnMask<PlaylistSong, long>(s => s.Position, AthenaColumnMask.Sql("{0} * -10")));

        // The positions the user sees are -10, -20 and -30, and they are sorted as such.
        Assert.Equal(
            "p-1:-10 p-2:-10 p-5:-10 p-1:-20 p-5:-20 p-1:-30",
            string.Join(" ", data.GetProperty("playlistSongs").EnumerateArray().Select(r => $"{r.GetProperty("id").GetString()}:{r.GetProperty("position").GetInt64()}")));
    }

    // ---- pages

    [Fact]
    public async Task Pages_by_skip_without_an_order_do_not_repeat_or_lose_rows()
    {
        var all = new List<string>();

        for (var skip = 0; skip < 6; skip += 2)
        {
            var data = await ExecuteAsync($"{{ playlistSongPages(skip: {skip}, take: 2) {{ items {{ id song position }} }} }}");
            all.Add(Rows(data.GetProperty("playlistSongPages").GetProperty("items"), "song"));
        }

        // The key and the position sort the rows: the two dups of p-5 are not swapped between pages.
        Assert.Equal(["p-1:zeta:1 p-1:alpha:2", "p-1:mid:3 p-2:solo:1", "p-5:dup:1 p-5:dup:2"], all);
    }

    [Fact]
    public async Task Cursor_pages_walk_every_row_once_forwards_and_backwards()
    {
        var forward = await WalkAsync("playlistSongConnection", "", backward: false);
        var backward = await WalkAsync("playlistSongConnection", "", backward: true);

        var expected = new[] { "p-1:zeta:1", "p-1:alpha:2", "p-1:mid:3", "p-2:solo:1", "p-5:dup:1", "p-5:dup:2" };

        Assert.Equal(expected, forward);
        Assert.Equal(expected, backward);
    }

    [Fact]
    public async Task Cursor_pages_ordered_by_the_element_walk_every_row_once_even_where_the_elements_are_equal()
    {
        var all = await ExecuteAsync("{ playlistSongs(order: [{ song: ASC }, { id: ASC }, { position: ASC }]) { id song position } }");
        var expected = Rows(all.GetProperty("playlistSongs"), "song").Split(' ');
        var walked = await WalkAsync("playlistSongConnection", ", order: [{ song: ASC }]", backward: false);

        // `dup` is twice in p-5: without the position the cursor would stop in front of the second one or skip it.
        Assert.Equal(["p-1:alpha:2", "p-5:dup:1", "p-5:dup:2", "p-1:mid:3", "p-2:solo:1", "p-1:zeta:1"], expected);
        Assert.Equal(expected, walked);
    }

    [Fact]
    public async Task Cursor_pages_walk_the_kept_rows_whose_position_is_null()
    {
        var forward = await WalkAsync("keptPlaylistSongConnection", "", backward: false);
        var backward = await WalkAsync("keptPlaylistSongConnection", "", backward: true);

        var expected = new[] { "p-1:zeta:1", "p-1:alpha:2", "p-1:mid:3", "p-2:solo:1", "p-3::", "p-4::", "p-5:dup:1", "p-5:dup:2" };

        Assert.Equal(expected, forward);
        Assert.Equal(expected, backward);
    }

    [Fact]
    public async Task The_total_of_cursor_pages_counts_the_numbered_rows()
    {
        var data = await ExecuteAsync("{ playlistSongConnection(first: 1) { totalCount nodes { id } } }");

        Assert.Equal(6, data.GetProperty("playlistSongConnection").GetProperty("totalCount").GetInt32());
    }

    // ---- the statement of the server

    [Fact]
    public async Task A_select_of_the_server_with_ordinality_passes_the_guard_and_runs()
    {
        var data = await ExecuteAsync("{ sqlPlaylistSongs(order: [{ id: ASC }, { position: ASC }]) { id song position } }");

        Assert.Equal(
            "p-1:zeta:1 p-1:alpha:2 p-1:mid:3 p-2:solo:1 p-5:dup:1 p-5:dup:2",
            Rows(data.GetProperty("sqlPlaylistSongs"), "song"));
        Assert.Contains(trino.Runner.Statements, sql => sql.Contains("WITH ORDINALITY", StringComparison.Ordinal));
    }

    // ---- the plumbing

    private Task<JsonElement> ExecuteAsync(string query, Action<IServiceCollection>? configureServices = null)
        => trino.ExecuteAsync(query, configureServices: configureServices, configureSchema: schema => schema.AddTypeExtension<Fields>());

    // The rows of a connection, page after page, in the order the cursors walk them.
    private async Task<List<string>> WalkAsync(string field, string arguments, bool backward)
    {
        var rows = new List<string>();
        string? cursor = null;

        // A page that does not end is a defect of the paging: the loop is bounded.
        for (var guard = 0; guard < 20; guard++)
        {
            var position = cursor is null ? string.Empty : backward ? $", before: \"{cursor}\"" : $", after: \"{cursor}\"";
            var data = await ExecuteAsync(
                $"{{ {field}({(backward ? "last" : "first")}: 3{position}{arguments}) {{ nodes {{ id song position }} pageInfo {{ hasNextPage hasPreviousPage startCursor endCursor }} }} }}");
            var connection = data.GetProperty(field);
            var page = Rows(connection.GetProperty("nodes"), "song").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var info = connection.GetProperty("pageInfo");

            rows.InsertRange(backward ? 0 : rows.Count, page);

            if (!info.GetProperty(backward ? "hasPreviousPage" : "hasNextPage").GetBoolean())
            {
                return rows;
            }

            cursor = info.GetProperty(backward ? "startCursor" : "endCursor").GetString();
        }

        throw new InvalidOperationException("The pages do not end.");
    }

    private static string Rows(JsonElement items, string element)
        => string.Join(" ", items.EnumerateArray().Select(r =>
            $"{r.GetProperty("id").GetString()}:{Text(r, element)}:{Text(r, "position")}"));

    private static string Text(JsonElement row, string name)
        => !row.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null
            ? string.Empty
            : value.ValueKind == JsonValueKind.Number ? value.GetInt64().ToString() : value.GetString()!;

    [ExtendObjectType(typeof(Query))]
    public class Fields
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<PlaylistSong> GetPlaylistSongs(IResolverContext context) => context.AthenaQuery<PlaylistSong>(Table);

        [UseFiltering]
        [UseSorting]
        public IExecutable<KeptPlaylistSong> GetKeptPlaylistSongs(IResolverContext context) => context.AthenaQuery<KeptPlaylistSong>(Table);

        [UseFiltering]
        [UseSorting]
        public IExecutable<PlaylistLine> GetPlaylistLines(IResolverContext context) => context.AthenaQuery<PlaylistLine>(Table);

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<PlaylistSong>> GetPlaylistSongPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<PlaylistSong>(Table).ToCollectionSegmentAsync(context, ct);

        [UsePaging(IncludeTotalCount = true)]
        [UseSorting]
        public Task<Connection<PlaylistSong>> GetPlaylistSongConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<PlaylistSong>(Table).ToConnectionAsync(context, ct);

        [UsePaging]
        [UseSorting]
        public Task<Connection<KeptPlaylistSong>> GetKeptPlaylistSongConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<KeptPlaylistSong>(Table).ToConnectionAsync(context, ct);

        [UseAthenaAggregation<PlaylistSong>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPlaylistSongsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<PlaylistSong>(Table).ExecuteAsync(ct);

        [UseFiltering]
        [UseSorting]
        public IExecutable<SqlPlaylistSong> GetSqlPlaylistSongs(IResolverContext context)
            => context.AthenaSql<SqlPlaylistSong>(
                $"SELECT p.id, t.song, t.pos AS position FROM {Table} p CROSS JOIN UNNEST(p.songs) WITH ORDINALITY AS t(song, pos)");
    }

    public class PlaylistSong
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("songs")]
        public string? Song { get; set; }

        [AthenaOrdinality]
        public long Position { get; set; }
    }

    public class KeptPlaylistSong
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("songs", KeepEmpty = true)]
        public string? Song { get; set; }

        [AthenaOrdinality]
        public long? Position { get; set; }
    }

    public class PlaylistLine
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("lines")]
        public LineItem? Line { get; set; }

        [AthenaOrdinality]
        public long Position { get; set; }
    }

    public class LineItem
    {
        public string? Sku { get; set; }

        public long Qty { get; set; }
    }

    public class SqlPlaylistSong
    {
        public string Id { get; set; } = string.Empty;

        public string? Song { get; set; }

        public long Position { get; set; }
    }
}

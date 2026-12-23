using System.Reflection;
using System.Text;
using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-23: the position of the element of an unnested array.
public class UnnestOrdinalityTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
            ? new AthenaResultSet(["_col0"], [["4"]])
            : new AthenaResultSet(
                ["id", "song", "position", "line"],
                [["p-1", "zeta", "1", null], ["p-1", "alpha", "2", null], ["p-2", "solo", "1", null]])
    };

    // ---- the statement

    [Fact]
    public async Task The_elements_are_numbered_by_the_engine_and_the_number_is_the_position()
    {
        var json = await ExecuteAsync("{ playlistSongs { id song position } }");

        Assert.Equal(
            """SELECT "id", "athena_e" AS "song", "athena_o" AS "position" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") LIMIT 100""",
            _runner.Sql);

        // The positions are numbers in the response, in the order the rows came.
        Assert.Contains("\"position\": 1", json);
        Assert.Contains("\"position\": 2", json);
        Assert.Equal(3, json.Split("\"position\"").Length - 1);
    }

    [Fact]
    public async Task An_entity_without_a_position_is_read_as_before()
    {
        await ExecuteAsync("{ plainSongs { id song } }");

        Assert.Equal(
            """SELECT "id", "athena_e" AS "song" FROM "playlists" CROSS JOIN UNNEST ("songs") AS "athena_u" ("athena_e") LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_elements_stay_numbered_when_the_client_does_not_read_the_position()
    {
        await ExecuteAsync("{ playlistSongs { id } }");

        // The position may be asked for by the next query, the statement does not depend on the selection set.
        Assert.Equal(
            """SELECT "id" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_condition_on_the_position_is_a_condition_after_the_numbering()
    {
        await ExecuteAsync("{ playlistSongs(where: { position: { lte: 2 }, song: { neq: \"x\" } }) { id position } }");

        Assert.Equal(
            """SELECT "id", "athena_o" AS "position" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") WHERE ("athena_o") <= 2 AND ("athena_e") <> 'x' LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_rows_are_sorted_by_the_position_like_by_any_column()
    {
        await ExecuteAsync("{ playlistSongs(order: [{ position: DESC }, { id: ASC }]) { id position } }");

        Assert.Equal(
            """SELECT "id", "athena_o" AS "position" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") ORDER BY ("athena_o") DESC, "id" ASC LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Rows_without_elements_are_kept_with_a_position_that_is_null()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(["id", "song", "position"], [["p-1", "zeta", "1"], ["p-3", null, null]])
        };

        var json = await ExecuteAsync("{ keptSongs { id song position } }", runner);

        Assert.Equal(
            """SELECT "id", "athena_e" AS "song", "athena_o" AS "position" FROM "playlists" LEFT JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") ON TRUE LIMIT 100""",
            runner.Sql);
        Assert.Contains("\"position\": null", json);
        Assert.Contains("\"position\": 1", json);
    }

    [Fact]
    public async Task A_position_that_is_null_is_refused_for_a_property_that_cannot_hold_it()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(["id", "position"], [["p-3", null]])
        };

        var executor = await CreateExecutorAsync(runner);
        var result = (await executor.ExecuteAsync("{ keptNonNullableSongs { id position } }")).ExpectOperationResult();

        // The same rule as for any column: NullHandling decides, and by default a NULL does not fit a long.
        Assert.Contains(
            "The column `position` is NULL in row 1, but the property `KeptNonNullableSong.Position` does not accept null.",
            result.Errors![0].Message);
    }

    [Fact]
    public async Task The_element_that_is_a_row_is_numbered_too()
    {
        await ExecuteAsync("{ songRows(where: { line: { qty: { gte: 2 } } }) { id position line { sku qty } } }");

        // The engine spreads the fields of a row over columns: the row is wrapped in a row of its own, and the position comes after it.
        Assert.Contains("""UNNEST (transform("lines", x -> ROW(x))) WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o")""", _runner.Sql);
        Assert.Contains("""WHERE ("athena_e")."qty" >= 2""", _runner.Sql);
        Assert.Contains("\"athena_o\" AS \"position\"", _runner.Sql);
    }

    // ---- the pages

    [Fact]
    public async Task The_pages_by_skip_follow_the_key_and_the_position_and_the_count_numbers_too()
    {
        await ExecuteAsync("{ songPages(skip: 2, take: 2) { totalCount items { id position } } }");

        Assert.Equal(
            """SELECT "id", "athena_o" AS "position" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") ORDER BY "id" ASC, ("athena_o") ASC OFFSET 2 LIMIT 3""",
            _runner.Statements.First(sql => !sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)));
        Assert.Equal(
            """SELECT count(*) FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o")""",
            _runner.Statements.Single(sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_pages_by_cursor_follow_the_key_and_the_position()
    {
        var json = await ExecuteAsync("{ songConnection(first: 2) { edges { cursor node { id } } pageInfo { hasNextPage } } }");

        Assert.Equal(
            """SELECT "id", "athena_o" AS "position" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") ORDER BY "id" ASC, ("athena_o") ASC LIMIT 3""",
            _runner.Sql);
        Assert.Contains("\"hasNextPage\": true", json);

        // The row is told apart by its key and its position: both are in the cursor.
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var cursor = document.RootElement.GetProperty("data").GetProperty("songConnection").GetProperty("edges")[1].GetProperty("cursor").GetString()!;

        Assert.Equal("""["p-1",2]""", Decode(cursor));
    }

    [Fact]
    public async Task A_page_by_cursor_can_be_filtered_and_ordered_by_the_position()
    {
        await ExecuteAsync("{ songConnection(first: 2, where: { position: { lte: 2 } }, order: [{ position: DESC }]) { nodes { id song position } } }");

        Assert.Equal(
            """SELECT "id", "athena_e" AS "song", "athena_o" AS "position" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") WHERE ("athena_o") <= 2 ORDER BY ("athena_o") DESC, "id" ASC LIMIT 3""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_page_after_a_cursor_starts_behind_the_position_of_the_last_row()
    {
        await ExecuteAsync($$"""{ songConnection(first: 2, after: "{{Encode("""["p-1",2]""")}}") { nodes { id } } }""");

        Assert.Equal(
            """SELECT "id", "athena_o" AS "position" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") WHERE ("id" > 'p-1' OR ("id" = 'p-1' AND ("athena_o") > 2)) ORDER BY "id" ASC, ("athena_o") ASC LIMIT 3""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_page_backwards_reads_the_position_from_its_end()
    {
        await ExecuteAsync($$"""{ songConnection(last: 2, before: "{{Encode("""["p-2",1]""")}}") { nodes { id } } }""");

        Assert.Equal(
            """SELECT "id", "athena_o" AS "position" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") WHERE ("id" < 'p-2' OR ("id" = 'p-2' AND ("athena_o") < 1)) ORDER BY "id" DESC, ("athena_o") DESC LIMIT 3""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_order_of_the_client_comes_first_and_the_key_and_the_position_tell_equal_rows_apart()
    {
        await ExecuteAsync("{ songConnection(first: 2, order: [{ song: ASC }]) { nodes { id } } }");

        Assert.Equal(
            """SELECT "id", "athena_e" AS "song", "athena_o" AS "position" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") ORDER BY ("athena_e") ASC, "id" ASC, ("athena_o") ASC LIMIT 3""",
            _runner.Sql);
    }

    [Fact]
    public async Task Cursor_pages_stay_refused_for_an_entity_that_numbers_nothing()
    {
        var executor = await CreateExecutorAsync();
        var result = (await executor.ExecuteAsync("{ plainConnection(first: 2) { nodes { id } } }")).ExpectOperationResult();
        var message = result.Errors![0].Exception!.Message;

        Assert.Contains("its rows share a key", message);
        Assert.Contains("[AthenaOrdinality]", message);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Cursor_pages_need_a_key_besides_the_position()
    {
        var executor = await CreateExecutorAsync();
        var result = (await executor.ExecuteAsync("{ unkeyedConnection(first: 2) { nodes { song } } }")).ExpectOperationResult();

        Assert.Contains("has no key for the pages", result.Errors![0].Exception!.Message);
        Assert.Empty(_runner.Statements);
    }

    // ---- aggregation

    [Fact]
    public async Task An_aggregation_groups_by_the_position_as_by_a_column()
    {
        await ExecuteAsync("{ playlistSongsAggregate(groupBy: [POSITION]) { keys { position } count } }");

        Assert.Equal(
            """SELECT ("athena_o") AS "k_position", count(*) AS "count" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") GROUP BY ("athena_o") LIMIT 100""",
            _runner.Sql);
    }

    // ---- who may see it

    [Fact]
    public async Task The_permissions_of_the_position_are_those_of_its_property()
    {
        foreach (var query in new[]
        {
            "{ playlistSongs { id position } }",
            "{ playlistSongs(where: { position: { eq: 1 } }) { id } }",
            "{ playlistSongs(order: [{ position: ASC }]) { id } }"
        })
        {
            var json = await ExecuteAsync(
                query,
                configureServices: services => services.AddSingleton<IAthenaColumnAuthorizer>(new Deny()),
                expectErrors: true);

            Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        }

        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_mask_of_the_position_applies_to_the_position()
    {
        await ExecuteAsync(
            "{ playlistSongs { position } }",
            configureServices: services => services.AddScoped<IAthenaColumnMasker>(_ => new Masker()));

        Assert.Equal(
            """SELECT ("athena_o") - 1 AS "position" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY AS "athena_u" ("athena_e", "athena_o") LIMIT 100""",
            _runner.Sql);
    }

    // ---- the guard

    [Fact]
    public void The_guard_reads_a_statement_with_ordinality_and_sees_the_table_only()
    {
        var sources = AthenaSqlSources.Read(
            """SELECT p.id, t.song, t.pos FROM playlists p CROSS JOIN UNNEST(p.songs) WITH ORDINALITY AS t(song, pos) WHERE t.pos < 3""");

        Assert.Equal(["playlists"], sources.Tables);
        Assert.Empty(sources.TableFunctions);
        Assert.All(sources.Functions, function => Assert.Contains(function, AthenaSqlSources.BuiltInFunctions));
    }

    [Fact]
    public async Task A_select_of_the_server_may_number_the_elements_itself()
    {
        var json = await ExecuteAsync("{ sqlSongs { id song position } }");

        Assert.Contains(
            "WITH ORDINALITY",
            _runner.Sql);
        Assert.Contains("\"position\": 2", json);
    }

    // ---- the declaration

    [Fact]
    public void The_position_belongs_to_an_entity_that_unnests_an_array()
    {
        var ex = Assert.ThrowsAny<Exception>(() => AthenaEntityMap.For<NoArray>());

        Assert.Contains("unnests no array", ex.InnerException?.Message ?? ex.Message);
    }

    [Fact]
    public void An_entity_has_one_position()
    {
        var ex = Assert.ThrowsAny<Exception>(() => AthenaEntityMap.For<TwoPositions>());

        Assert.Contains("2 properties with [AthenaOrdinality] (First, Second)", ex.InnerException?.Message ?? ex.Message);
    }

    [Theory]
    [InlineData(typeof(TextPosition))]
    [InlineData(typeof(IntPosition))]
    public void The_position_is_a_long(Type entity)
    {
        var ex = Assert.ThrowsAny<Exception>(() => AthenaEntityMap.For(entity));

        Assert.Contains("is not `long` or `long?`", ex.InnerException?.Message ?? ex.Message);
    }

    [Fact]
    public void The_element_cannot_be_its_own_position()
    {
        var ex = Assert.ThrowsAny<Exception>(() => AthenaEntityMap.For<ElementAndPosition>());

        Assert.Contains("the element or its position, not both", ex.InnerException?.Message ?? ex.Message);
    }

    [Theory]
    [InlineData(typeof(ComputedPosition))]
    [InlineData(typeof(PartitionPosition))]
    public void The_position_has_no_expression_and_no_partition(Type entity)
    {
        var ex = Assert.ThrowsAny<Exception>(() => AthenaEntityMap.For(entity));

        Assert.Contains("an expression or a partition", ex.InnerException?.Message ?? ex.Message);
    }

    [Fact]
    public void The_position_has_no_converter_and_no_cast()
    {
        var converter = Assert.ThrowsAny<Exception>(() => AthenaEntityMap.For<ConvertedPosition>());
        var cast = Assert.ThrowsAny<Exception>(() => AthenaEntityMap.For<CastPosition>());

        Assert.Contains("position of an unnested array and has a converter", converter.InnerException?.Message ?? converter.Message);
        Assert.Contains("has TryCast and is computed", cast.InnerException?.Message ?? cast.Message);
    }

    [Fact]
    public void The_map_knows_which_column_is_the_position()
    {
        var map = AthenaEntityMap.For<PlaylistSong>();

        Assert.Equal(nameof(PlaylistSong.Position), map.OrdinalityColumn?.Property.Name);
        Assert.Null(AthenaEntityMap.For<PlainSong>().OrdinalityColumn);
        Assert.True(map.Unnest!.Ordinality);
        Assert.False(AthenaEntityMap.For<PlainSong>().Unnest!.Ordinality);
    }

    [Fact]
    public void A_computed_column_that_reads_a_column_of_the_table_does_not_read_the_position_of_the_same_name()
    {
        var doubled = AthenaEntityMap.For<ShadowedPosition>().Columns.Single(c => c.Property.Name == nameof(ShadowedPosition.Doubled));

        // The position is made by the statement: it is not a column of the table, whatever a column of the table is called.
        Assert.Empty(doubled.Reads);
    }

    // ---- support

    private static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    private static string Decode(string cursor) => Encoding.UTF8.GetString(Convert.FromBase64String(cursor));

    private Task<IRequestExecutor> CreateExecutorAsync(FakeRunner? runner = null, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(runner ?? _runner);
        configureServices?.Invoke(services);

        return TestGateway.BuildAsync(services
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());
    }

    private async Task<string> ExecuteAsync(
        string query,
        FakeRunner? runner = null,
        Action<IServiceCollection>? configureServices = null,
        bool expectErrors = false)
    {
        var json = (await (await CreateExecutorAsync(runner, configureServices)).ExecuteAsync(query)).ToJson();

        if (!expectErrors)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }

        return json;
    }

    private sealed class Masker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo info)
            => entityType == typeof(PlaylistSong) && info.Name == nameof(PlaylistSong.Position) ? AthenaColumnMask.Sql("{0} - 1") : null;
    }

    private sealed class Deny : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo member, AthenaColumnUsage usage)
            => member.Name != nameof(PlaylistSong.Position);
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<PlaylistSong> GetPlaylistSongs(IResolverContext context) => context.AthenaQuery<PlaylistSong>("playlists");

        [UseFiltering]
        public IExecutable<PlainSong> GetPlainSongs(IResolverContext context) => context.AthenaQuery<PlainSong>("playlists");

        [UseFiltering]
        public IExecutable<KeptSong> GetKeptSongs(IResolverContext context) => context.AthenaQuery<KeptSong>("playlists");

        [UseFiltering]
        public IExecutable<KeptNonNullableSong> GetKeptNonNullableSongs(IResolverContext context) => context.AthenaQuery<KeptNonNullableSong>("playlists");

        [UseFiltering]
        public IExecutable<SongRow> GetSongRows(IResolverContext context) => context.AthenaQuery<SongRow>("playlists");

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<PlaylistSong>> GetSongPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<PlaylistSong>("playlists").ToCollectionSegmentAsync(context, ct);

        [UsePaging]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<PlaylistSong>> GetSongConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<PlaylistSong>("playlists").ToConnectionAsync(context, ct);

        [UsePaging]
        public Task<Connection<PlainSong>> GetPlainConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<PlainSong>("playlists").ToConnectionAsync(context, ct);

        [UsePaging]
        public Task<Connection<UnkeyedSong>> GetUnkeyedConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<UnkeyedSong>("playlists").ToConnectionAsync(context, ct);

        [UseAthenaAggregation<PlaylistSong>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPlaylistSongsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<PlaylistSong>("playlists").ExecuteAsync(ct);

        [UseFiltering]
        public IExecutable<SqlSong> GetSqlSongs(IResolverContext context)
            => context.AthenaSql<SqlSong>(
                "SELECT p.id, t.song, t.pos AS position FROM playlists p CROSS JOIN UNNEST(p.songs) WITH ORDINALITY AS t(song, pos)");
    }

    public class PlaylistSong
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("songs")]
        public string? Song { get; set; }

        [AthenaOrdinality]
        public long Position { get; set; }
    }

    public class PlainSong
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("songs")]
        public string? Song { get; set; }
    }

    public class KeptSong
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("songs", KeepEmpty = true)]
        public string? Song { get; set; }

        [AthenaOrdinality]
        public long? Position { get; set; }
    }

    public class KeptNonNullableSong
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("songs", KeepEmpty = true)]
        public string? Song { get; set; }

        [AthenaOrdinality]
        public long Position { get; set; }
    }

    public class SongRow
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("lines")]
        public OrderLine? Line { get; set; }

        [AthenaOrdinality]
        public long Position { get; set; }
    }

    public class OrderLine
    {
        public string? Sku { get; set; }

        public long Qty { get; set; }
    }

    public class UnkeyedSong
    {
        [AthenaUnnest("songs")]
        public string? Song { get; set; }

        [AthenaOrdinality]
        public long Position { get; set; }
    }

    public class SqlSong
    {
        public string Id { get; set; } = string.Empty;

        public string? Song { get; set; }

        public long Position { get; set; }
    }

    public class NoArray
    {
        public string Id { get; set; } = string.Empty;

        [AthenaOrdinality]
        public long Position { get; set; }
    }

    public class TwoPositions
    {
        [AthenaUnnest("songs")]
        public string? Song { get; set; }

        [AthenaOrdinality]
        public long First { get; set; }

        [AthenaOrdinality]
        public long Second { get; set; }
    }

    public class TextPosition
    {
        [AthenaUnnest("songs")]
        public string? Song { get; set; }

        [AthenaOrdinality]
        public string? Position { get; set; }
    }

    public class IntPosition
    {
        [AthenaUnnest("songs")]
        public string? Song { get; set; }

        [AthenaOrdinality]
        public int Position { get; set; }
    }

    public class ElementAndPosition
    {
        [AthenaUnnest("songs")]
        [AthenaOrdinality]
        public long? Song { get; set; }
    }

    public class ComputedPosition
    {
        [AthenaUnnest("songs")]
        public string? Song { get; set; }

        [AthenaOrdinality]
        [AthenaExpression("1")]
        public long Position { get; set; }
    }

    public class PartitionPosition
    {
        [AthenaUnnest("songs")]
        public string? Song { get; set; }

        [AthenaOrdinality]
        [AthenaPartition]
        public long Position { get; set; }
    }

    public sealed class NoopConverter : AthenaValueConverter<long, long>
    {
        public override long FromStored(long stored) => stored;

        public override long ToStored(long model) => model;
    }

    public class ShadowedPosition
    {
        [AthenaUnnest("songs")]
        public string? Song { get; set; }

        [AthenaOrdinality]
        public long Position { get; set; }

        [AthenaExpression("\"position\" * 2")]
        public long? Doubled { get; set; }
    }

    public class ConvertedPosition
    {
        [AthenaUnnest("songs")]
        public string? Song { get; set; }

        [AthenaOrdinality]
        [AthenaConverter(typeof(NoopConverter))]
        public long Position { get; set; }
    }

    public class CastPosition
    {
        [AthenaUnnest("songs")]
        public string? Song { get; set; }

        [AthenaOrdinality]
        [AthenaColumn(TryCast = true)]
        public long Position { get; set; }
    }
}

using System.Text;
using System.Text.Json;
using GreenDonut.Data;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// MIX-06: the pages of one cursor are read from one snapshot of an Iceberg table.
public class SnapshotCursorTests
{
    private static readonly byte[] s_signing = "0123456789abcdef0123456789abcdef"u8.ToArray();

    // The snapshot that is the current one when a first page is read.
    private long _current = 4001;

    private readonly FakeRunner _runner;

    public SnapshotCursorTests()
        => _runner = new FakeRunner
        {
            Handler = sql => sql.Contains("$history", StringComparison.Ordinal)
                ? new AthenaResultSet(["made_current_at", "snapshot_id", "parent_id", "is_current_ancestor"], [["2024-01-15 10:00:00.000 UTC", _current.ToString(), null, "true"]])
                : sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
                    ? new AthenaResultSet(["_col0"], [["7"]])
                    : sql.Contains("\"k_zone\"", StringComparison.Ordinal) || sql.Contains("AS \"k_zone\"", StringComparison.Ordinal)
                        ? new AthenaResultSet(["k_zone", "count", "athena_o0"], [["A", "3", "A"], ["B", "2", "B"], ["C", "1", "C"]])
                        : new AthenaResultSet(["id"], [["e-1"], ["e-2"], ["e-3"]])
        };

    // ---- the pages of rows

    [Fact]
    public async Task The_first_page_reads_the_current_snapshot_and_the_cursors_hold_it()
    {
        var json = await ExecuteAsync("{ events(first: 2) { edges { cursor node { id } } totalCount } }", Signed);

        Assert.Equal(
            [
                """SELECT "made_current_at", "snapshot_id", "parent_id", "is_current_ancestor" FROM "lake"."events$history" ORDER BY "made_current_at" DESC LIMIT 1""",
                """SELECT "id" FROM "lake"."events" FOR VERSION AS OF 4001 ORDER BY "id" ASC LIMIT 3""",
                """SELECT count(*) FROM "lake"."events" FOR VERSION AS OF 4001"""
            ],
            _runner.Statements.OrderBy(s => s.Contains("$history", StringComparison.Ordinal) ? 0 : s.StartsWith("SELECT count", StringComparison.Ordinal) ? 2 : 1));

        // The snapshot is the last value of the cursor, which is signed.
        Assert.Equal("""["e-2",4001]""", Read(Edges(json, "events")[1].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task The_next_pages_read_the_snapshot_of_the_cursor_though_the_table_has_a_newer_one()
    {
        var first = await ExecuteAsync("{ events(first: 2) { edges { cursor } } }", Signed);
        var cursor = Edges(first, "events")[1].GetProperty("cursor").GetString()!;

        _current = 4002;
        _runner.Statements.Clear();

        var next = await ExecuteAsync($$"""{ events(first: 2, after: "{{cursor}}") { totalCount edges { cursor } } }""", Signed);

        // No look at the history: the cursor says which version.
        Assert.DoesNotContain(_runner.Statements, s => s.Contains("$history", StringComparison.Ordinal));
        Assert.Contains(
            """SELECT "id" FROM "lake"."events" FOR VERSION AS OF 4001 WHERE ("id" > 'e-2') ORDER BY "id" ASC LIMIT 3""",
            _runner.Statements);
        Assert.Contains("""SELECT count(*) FROM "lake"."events" FOR VERSION AS OF 4001""", _runner.Statements);

        // And it passes the snapshot on.
        Assert.Equal("""["e-2",4001]""", Read(Edges(next, "events")[1].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task A_new_walk_from_the_first_page_reads_the_snapshot_that_is_current_then()
    {
        await ExecuteAsync("{ events(first: 2) { edges { cursor } } }", Signed);

        _current = 4002;
        _runner.Statements.Clear();

        await ExecuteAsync("{ events(first: 2) { edges { cursor } } }", Signed);

        Assert.Contains("""SELECT "id" FROM "lake"."events" FOR VERSION AS OF 4002 ORDER BY "id" ASC LIMIT 3""", _runner.Statements);
    }

    [Fact]
    public async Task A_deferred_count_is_the_count_of_the_snapshot_too()
    {
        var executor = await CreateAsync(Signed, schema: builder => builder.AddAthenaDefer());
        await using var result = await executor.ExecuteAsync("{ events(first: 2) { edges { node { id } } ... @defer { totalCount } } }").WaitAsync(TimeSpan.FromSeconds(30));
        var parts = new StringBuilder();

        await foreach (var part in Assert.IsAssignableFrom<IResponseStream>(result).ReadResultsAsync())
        {
            parts.AppendLine(part.ToJson());
        }

        Assert.Contains("\"totalCount\": 7", parts.ToString());
        Assert.Contains("""SELECT count(*) FROM "lake"."events" FOR VERSION AS OF 4001""", _runner.Statements);
    }

    [Fact]
    public async Task The_pages_without_the_resolver_context_and_the_pages_of_a_data_loader_hold_the_snapshot_too()
    {
        var factory = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                Signed(o);
            })
            .BuildServiceProvider()
            .GetRequiredService<IAthenaQueryFactory>();

        var page = await factory.Query<Event>("lake.events").ToPageAsync(new PagingArguments(first: 2));

        Assert.Contains("""SELECT "id", "zone" FROM "lake"."events" FOR VERSION AS OF 4001 ORDER BY "id" ASC LIMIT 3""", _runner.Statements);
        Assert.Equal("""["e-2",4001]""", Read(page.CreateCursor(page.Last!.Value)));
    }

    [Fact]
    public async Task The_pages_backwards_read_the_snapshot_too()
    {
        var cursor = Protect("""["e-3",4001]""");

        _runner.Statements.Clear();
        var json = await ExecuteAsync($$"""{ events(last: 2, before: "{{cursor}}") { edges { cursor } } }""", Signed);

        Assert.Contains(
            """SELECT "id" FROM "lake"."events" FOR VERSION AS OF 4001 WHERE ("id" < 'e-3') ORDER BY "id" DESC LIMIT 3""",
            _runner.Statements);
        Assert.DoesNotContain(_runner.Statements, s => s.Contains("$history", StringComparison.Ordinal));
        Assert.EndsWith(",4001]", Read(Edges(json, "events")[0].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task Without_the_setting_nothing_changes_and_the_cursors_stay_as_they_were()
    {
        var json = await ExecuteAsync("{ events(first: 2) { edges { cursor } } }");

        Assert.Equal(["""SELECT "id" FROM "lake"."events" ORDER BY "id" ASC LIMIT 3"""], _runner.Statements);
        Assert.Equal("""["e-2"]""", Decode(Edges(json, "events")[1].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task A_cursor_with_a_snapshot_is_refused_by_a_field_that_has_none_and_the_other_way_round()
    {
        var withSnapshot = await ExecuteAsync(
            $$"""{ events(first: 2, after: "{{Protect("""["e-2",4001]""")}}") { edges { cursor } } }""", o => o.CursorSigningKey = s_signing, expectErrors: true);
        var without = await ExecuteAsync($$"""{ events(first: 2, after: "{{Protect("""["e-2"]""")}}") { edges { cursor } } }""", Signed, expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidCursor, withSnapshot);
        Assert.Contains(AthenaErrorCodes.InvalidCursor, without);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("""["e-2",null]""")]
    [InlineData("""["e-2","x"]""")]
    [InlineData("""["e-2",4001,1]""")]
    public async Task A_snapshot_that_is_not_an_id_is_refused(string content)
    {
        var json = await ExecuteAsync($$"""{ events(first: 2, after: "{{Protect(content)}}") { edges { cursor } } }""", Signed, expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_cursor_that_is_not_signed_cannot_name_a_snapshot()
    {
        // The snapshot is a number the client could write: the cursor must be one the server made.
        var json = await ExecuteAsync($$"""{ events(first: 2, after: "{{Encode("""["e-2",1]""")}}") { edges { cursor } } }""", Signed, expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_setting_of_a_user_needs_the_key_that_signs_the_cursors()
    {
        // The options are checked when they are read; a user is known only when its request comes.
        var executor = await CreateAsync(services: s => s.AddAthenaUserSettings(_ => new AthenaUserSettings { Query = { SnapshotCursors = true } }));
        var result = await executor.ExecuteAsync("{ events(first: 2) { edges { cursor } } }");
        var exception = Assert.IsType<InvalidOperationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains("Snapshot cursors need AthenaOptions.CursorSigningKey", exception.Message);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_query_with_a_moment_of_its_own_keeps_it()
    {
        var json = await ExecuteAsync("{ eventsAtVersion(first: 2) { edges { cursor } } }", Signed);

        Assert.Equal(["""SELECT "id" FROM "lake"."events" FOR VERSION AS OF 99 ORDER BY "id" ASC LIMIT 3"""], _runner.Statements);
        Assert.Equal("""["e-2"]""", Read(Edges(json, "eventsAtVersion")[1].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task The_rows_of_a_query_of_the_server_are_not_a_table_and_have_no_snapshot()
    {
        var json = await ExecuteAsync("{ eventsFromSql(first: 2) { edges { cursor } } }", Signed);

        Assert.Equal(["""SELECT "id" FROM (SELECT id FROM lake.events) ORDER BY "id" ASC LIMIT 3"""], _runner.Statements);
        Assert.Equal("""["e-2"]""", Read(Edges(json, "eventsFromSql")[1].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task The_snapshot_replaces_the_moment_of_the_request_of_a_consistent_read()
    {
        // Without the setting every request has a moment of its own, so two pages of one walk may differ ...
        await ExecuteAsync("{ events(first: 2) { edges { cursor } } }", o => o.ConsistentRead = true);

        Assert.Single(_runner.Statements);
        Assert.Contains("FOR TIMESTAMP AS OF", _runner.Sql);

        // ... and with it the version of the cursor is the one that is read.
        _runner.Statements.Clear();
        await ExecuteAsync("{ events(first: 2) { edges { cursor } } }", o =>
        {
            Signed(o);
            o.ConsistentRead = true;
        });

        Assert.All(_runner.Statements.Where(s => !s.Contains("$history", StringComparison.Ordinal)), s => Assert.DoesNotContain("FOR TIMESTAMP", s));
        Assert.Contains(_runner.Statements, s => s.Contains("FOR VERSION AS OF 4001", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_table_without_a_snapshot_is_read_as_it_is()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("$history", StringComparison.Ordinal)
                ? new AthenaResultSet(["made_current_at", "snapshot_id", "parent_id", "is_current_ancestor"], [])
                : new AthenaResultSet(["id"], [])
        };

        var json = (await (await CreateAsync(Signed, runner)).ExecuteAsync("{ events(first: 2) { edges { cursor } pageInfo { hasNextPage } } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "lake"."events" ORDER BY "id" ASC LIMIT 3""", runner.Statements.Last());
    }

    [Fact]
    public async Task The_layers_of_the_settings_choose_the_entities_and_the_fields()
    {
        // The entity.
        await ExecuteAsync("{ events(first: 2) { edges { cursor } } }", o =>
        {
            o.CursorSigningKey = s_signing;
            o.Entities["Event"] = new AthenaSettings { SnapshotCursors = true };
        });
        Assert.Contains(_runner.Statements, s => s.Contains("FOR VERSION AS OF 4001", StringComparison.Ordinal));

        // The field, by its attribute.
        _runner.Statements.Clear();
        await ExecuteAsync("{ eventsByField(first: 2) { edges { cursor } } }", o => o.CursorSigningKey = s_signing);
        Assert.Contains(_runner.Statements, s => s.Contains("FOR VERSION AS OF 4001", StringComparison.Ordinal));

        // And the entity that is switched off while the rest is on.
        _runner.Statements.Clear();
        await ExecuteAsync("{ events(first: 2) { edges { cursor } } }", o =>
        {
            Signed(o);
            o.Entities["Event"] = new AthenaSettings { SnapshotCursors = false };
        });
        Assert.DoesNotContain(_runner.Statements, s => s.Contains("FOR VERSION", StringComparison.Ordinal));
    }

    // ---- the pages of groups

    [Fact]
    public async Task The_pages_of_the_groups_of_an_aggregation_read_one_snapshot_too()
    {
        var first = await ExecuteAsync("{ groups(groupBy: [ZONE], first: 2) { totalCount edges { cursor node { keys { zone } count } } } }", Signed);

        Assert.Contains("""SELECT "made_current_at", "snapshot_id", "parent_id", "is_current_ancestor" FROM "lake"."events$history" ORDER BY "made_current_at" DESC LIMIT 1""", _runner.Statements);
        Assert.Contains(
            """SELECT "zone" AS "k_zone", count(*) AS "count", "zone" AS "athena_o0" FROM "lake"."events" FOR VERSION AS OF 4001 GROUP BY "zone" ORDER BY "athena_o0" ASC LIMIT 3""",
            _runner.Statements);
        Assert.Contains("""SELECT count(*) FROM (SELECT 1 FROM "lake"."events" FOR VERSION AS OF 4001 GROUP BY "zone")""", _runner.Statements);

        var cursor = Edges(first, "groups")[1].GetProperty("cursor").GetString()!;

        _current = 4002;
        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ groups(groupBy: [ZONE], first: 2, after: "{{cursor}}") { totalCount edges { cursor node { count } } } }""", Signed);

        Assert.DoesNotContain(_runner.Statements, s => s.Contains("$history", StringComparison.Ordinal));
        Assert.Contains(
            """SELECT * FROM (SELECT "zone" AS "k_zone", count(*) AS "count", "zone" AS "athena_o0" FROM "lake"."events" FOR VERSION AS OF 4001 GROUP BY "zone") WHERE ("athena_o0" > 'B' OR "athena_o0" IS NULL) ORDER BY "athena_o0" ASC LIMIT 3""",
            _runner.Statements);
        Assert.Contains("""SELECT count(*) FROM (SELECT 1 FROM "lake"."events" FOR VERSION AS OF 4001 GROUP BY "zone")""", _runner.Statements);
    }

    [Fact]
    public async Task A_cursor_of_groups_that_holds_no_snapshot_is_refused_when_the_setting_is_on()
    {
        // A cursor the field made before the setting was on: signed as it is now, with no snapshot.
        var before = await ExecuteAsync("{ groups(groupBy: [ZONE], first: 2) { edges { cursor } } }", o => o.CursorSigningKey = s_signing);
        var cursor = Edges(before, "groups")[1].GetProperty("cursor").GetString()!;

        _runner.Statements.Clear();
        var json = await ExecuteAsync($$"""{ groups(groupBy: [ZONE], first: 2, after: "{{cursor}}") { edges { cursor } } }""", Signed, expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Without_the_setting_the_pages_of_groups_are_as_they_were()
    {
        var json = await ExecuteAsync("{ groups(groupBy: [ZONE], first: 2) { edges { cursor } } }");

        Assert.DoesNotContain(_runner.Statements, s => s.Contains("FOR VERSION", StringComparison.Ordinal) || s.Contains("$history", StringComparison.Ordinal));
        Assert.Equal("""["B"]""", Decode(Edges(json, "groups")[1].GetProperty("cursor").GetString()!));
    }

    // ---- the options

    [Fact]
    public void The_setting_in_any_layer_without_the_key_is_refused_when_the_options_are_read()
    {
        AssertFails(o => o.SnapshotCursors = true, "SnapshotCursors needs CursorSigningKey");
        AssertFails(o => o.Entities["Event"] = new AthenaSettings { SnapshotCursors = true }, "Entities[\"Event\"].SnapshotCursors needs CursorSigningKey");
        AssertFails(o => o.Fields["events"] = new AthenaSettings { SnapshotCursors = true }, "Fields[\"events\"].SnapshotCursors needs CursorSigningKey");

        // With the key, or switched off, nothing is wrong.
        Assert.NotNull(Read(o =>
        {
            o.SnapshotCursors = true;
            o.CursorSigningKey = s_signing;
        }));
        Assert.NotNull(Read(o => o.Entities["Event"] = new AthenaSettings { SnapshotCursors = false }));
    }

    // ---- the plumbing

    private static void Signed(AthenaOptions options)
    {
        options.CursorSigningKey = s_signing;
        options.SnapshotCursors = true;
    }

    private static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    private static string Decode(string cursor) => Encoding.UTF8.GetString(Convert.FromBase64String(cursor));

    // What a cursor of the server holds: the signature is checked and taken off.
    private static string Read(string cursor) => Encoding.UTF8.GetString(Keys().Unprotect(cursor, string.Empty, Binding));

    // A cursor of the field `events` signed as the server signs it, with the content the test wants.
    private static string Protect(string content) => Keys().Protect(Encoding.UTF8.GetBytes(content), string.Empty, Binding);

    private static AthenaCursorKeys Keys() => new(s_signing);

    // What the signature of the cursors of the field `events` is bound to: its order.
    private static string Binding => new AthenaSortItem(Metadata.AthenaEntityMap.For<Event>().Key!, Descending: false).Sql;

    private static JsonElement[] Edges(string json, string field)
    {
        using var document = JsonDocument.Parse(json);

        return [.. document.RootElement.GetProperty("data").GetProperty(field).GetProperty("edges").EnumerateArray().Select(e => e.Clone())];
    }

    private Task<IRequestExecutor> CreateAsync(
        Action<AthenaOptions>? configure = null,
        FakeRunner? runner = null,
        Action<IServiceCollection>? services = null,
        Action<IRequestExecutorBuilder>? schema = null)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(runner ?? _runner);

        services?.Invoke(collection);

        var builder = collection
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddAthenaSorting();

        schema?.Invoke(builder);

        return TestGateway.BuildAsync(builder);
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null, bool expectErrors = false)
    {
        var json = (await (await CreateAsync(configure)).ExecuteAsync(query)).ToJson();

        Assert.True(expectErrors == json.Contains("\"errors\"", StringComparison.Ordinal), json);
        return json;
    }

    private static void AssertFails(Action<AthenaOptions> configure, string message)
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Read(configure));

        Assert.Contains("AthenaOptions." + message, exception.Message);
    }

    private static AthenaOptions Read(Action<AthenaOptions> configure)
    {
        using var provider = new ServiceCollection().AddAthenaGateway(configure).BuildServiceProvider();

        return provider.GetRequiredService<IOptions<AthenaOptions>>().Value;
    }

    public class Query
    {
        [UsePaging(IncludeTotalCount = true)]
        public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("lake.events").ToConnectionAsync(context, ct);

        [UsePaging]
        public Task<Connection<Event>> GetEventsAtVersion(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("lake.events").AsOfVersion(99).ToConnectionAsync(context, ct);

        [UsePaging]
        public Task<Connection<Event>> GetEventsFromSql(IResolverContext context, CancellationToken ct)
            => context.AthenaSql<Event>("SELECT id FROM lake.events").ToConnectionAsync(context, ct);

        [UsePaging]
        [AthenaSettings(SnapshotCursors = true)]
        public Task<Connection<Event>> GetEventsByField(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("lake.events").ToConnectionAsync(context, ct);

        [UseAthenaAggregation<Event>(Connection = true)]
        public Task<Connection<AthenaAggregateRow>> GetGroups(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("lake.events").ToConnectionAsync(context, ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }
    }
}

using System.Text;
using Microsoft.Extensions.DependencyInjection;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// MIX-07: the result of a query of an Iceberg table is kept for as long as the table has the snapshot it was read at.
public class SnapshotCacheTests
{
    private static readonly byte[] s_signing = "0123456789abcdef0123456789abcdef"u8.ToArray();

    // The snapshot that is the current one of the table.
    private long _current = 4001;

    private readonly Clock _clock = new(new DateTimeOffset(2024, 6, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeRunner _inner;

    public SnapshotCacheTests()
        => _inner = new FakeRunner
        {
            Handler = sql => sql.Contains("$history", StringComparison.Ordinal)
                ? new AthenaResultSet(["made_current_at", "snapshot_id", "parent_id", "is_current_ancestor"], [["2024-01-15 10:00:00.000 UTC", _current.ToString(), null, "true"]])
                : sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
                    ? new AthenaResultSet(["_col0"], [["7"]])
                    : new AthenaResultSet(["id", "zone"], [["e-1", "A"], ["e-2", "B"]])
        };

    private IEnumerable<string> Data => _inner.Statements.Where(s => !s.Contains("$history", StringComparison.Ordinal));

    private IEnumerable<string> History => _inner.Statements.Where(s => s.Contains("$history", StringComparison.Ordinal));

    // ---- the query is read at the snapshot that is current, and the result stays

    [Fact]
    public async Task A_query_reads_the_current_snapshot_and_its_result_is_kept_whatever_time_passes()
    {
        var executor = await CreateAsync(SnapshotCache);

        await executor.ExecuteAsync("{ events { id } }");

        Assert.Single(History);
        Assert.Equal("""SELECT "id" FROM "lake"."events" FOR VERSION AS OF 4001 LIMIT 100""", Assert.Single(Data));
        Assert.True(_inner.LastStatement!.Immutable);

        // A week later the table is the same, and so is the answer: only the history is asked.
        _clock.Advance(TimeSpan.FromDays(7));
        await executor.ExecuteAsync("{ events { id } }");

        Assert.Equal(2, History.Count());
        Assert.Single(Data);
    }

    [Fact]
    public async Task A_new_snapshot_is_a_new_key_and_the_old_result_stays_for_a_table_that_goes_back()
    {
        var executor = await CreateAsync(SnapshotCache);

        await executor.ExecuteAsync("{ events { id } }");

        _current = 4002;
        await executor.ExecuteAsync("{ events { id } }");

        Assert.Equal(
            ["""SELECT "id" FROM "lake"."events" FOR VERSION AS OF 4001 LIMIT 100""", """SELECT "id" FROM "lake"."events" FOR VERSION AS OF 4002 LIMIT 100"""],
            Data);

        // A rollback: the table has the first snapshot again, and its result was kept.
        _current = 4001;
        await executor.ExecuteAsync("{ events { id } }");

        Assert.Equal(2, Data.Count());
    }

    [Fact]
    public async Task The_cache_duration_says_how_old_the_answer_to_which_snapshot_is_current_may_be()
    {
        var executor = await CreateAsync(o =>
        {
            SnapshotCache(o);
            o.CacheDuration = TimeSpan.FromSeconds(30);
        });

        await executor.ExecuteAsync("{ events { id } }");
        _clock.Advance(TimeSpan.FromSeconds(10));
        _current = 4002;
        _inner.Statements.Clear();

        // Within the duration the table is taken for what it was: no statement at all.
        await executor.ExecuteAsync("{ events { id } }");
        Assert.Empty(_inner.Statements);

        // After it the history is asked again, and the table is read at the new snapshot.
        _clock.Advance(TimeSpan.FromSeconds(21));
        await executor.ExecuteAsync("{ events { id } }");

        Assert.Single(History);
        Assert.Equal("""SELECT "id" FROM "lake"."events" FOR VERSION AS OF 4002 LIMIT 100""", Assert.Single(Data));
    }

    [Fact]
    public async Task Without_the_setting_nothing_is_pinned_and_nothing_is_kept_by_it()
    {
        var executor = await CreateAsync();

        await executor.ExecuteAsync("{ events { id } }");

        Assert.Empty(History);
        Assert.Equal("""SELECT "id" FROM "lake"."events" LIMIT 100""", Assert.Single(Data));
        Assert.False(_inner.LastStatement!.Immutable);

        await executor.ExecuteAsync("{ events { id } }");

        Assert.Equal(2, Data.Count());
    }

    // ---- a snapshot that was named is a result for ever, when the cache is on

    [Fact]
    public async Task The_result_of_a_snapshot_that_the_query_names_does_not_expire_when_the_cache_is_on()
    {
        var executor = await CreateAsync(o => o.CacheDuration = TimeSpan.FromSeconds(30));

        await executor.ExecuteAsync("{ eventsAtVersion { id } }");
        await executor.ExecuteAsync("{ eventsAtMoment { id } }");
        _clock.Advance(TimeSpan.FromHours(1));
        await executor.ExecuteAsync("{ eventsAtVersion { id } }");
        await executor.ExecuteAsync("{ eventsAtMoment { id } }");

        // The version is kept; the moment may be the current snapshot of the table, which changes, and is kept for the duration.
        Assert.Equal(3, Data.Count());
        Assert.Empty(History);
        Assert.Equal(2, Data.Count(s => s.Contains("FOR TIMESTAMP AS OF", StringComparison.Ordinal)));
        Assert.Single(Data, s => s.Contains("FOR VERSION AS OF 99", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_snapshot_that_the_query_names_is_not_kept_when_the_cache_is_off()
    {
        var executor = await CreateAsync();

        await executor.ExecuteAsync("{ eventsAtVersion { id } }");
        await executor.ExecuteAsync("{ eventsAtVersion { id } }");

        Assert.Equal(2, Data.Count());
        Assert.False(_inner.LastStatement!.Immutable);
    }

    [Fact]
    public async Task A_snapshot_that_the_query_names_is_not_kept_when_only_athena_reuses_results()
    {
        var executor = await CreateAsync(o => o.ResultReuseMaxAge = TimeSpan.FromMinutes(10));

        await executor.ExecuteAsync("{ eventsAtVersion { id } }");
        await executor.ExecuteAsync("{ eventsAtVersion { id } }");

        Assert.Equal(2, Data.Count());
        Assert.False(_inner.LastStatement!.Immutable);
    }

    [Fact]
    public async Task A_request_that_wants_no_cached_answer_keeps_nothing_and_asks_the_history_every_time()
    {
        void Configure(IServiceCollection services) => services.AddSingleton<IAthenaRequestLimitsProvider>(new MaxAgeZero());

        var named = await CreateAsync(o => o.CacheDuration = TimeSpan.FromSeconds(30), services: Configure);

        await named.ExecuteAsync("{ eventsAtVersion { id } }");
        await named.ExecuteAsync("{ eventsAtVersion { id } }");

        Assert.Equal(2, Data.Count());

        // The snapshot is still the key: the history is asked again, the rows are not.
        _inner.Statements.Clear();
        var current = await CreateAsync(o =>
        {
            SnapshotCache(o);
            o.CacheDuration = TimeSpan.FromSeconds(30);
        }, services: Configure);

        await current.ExecuteAsync("{ events { id } }");
        await current.ExecuteAsync("{ events { id } }");

        Assert.Equal(2, History.Count());
        Assert.Single(Data);
    }

    [Fact]
    public async Task A_query_that_asks_for_no_cache_is_not_kept_for_ever()
    {
        var executor = await CreateAsync(o => o.CacheDuration = TimeSpan.Zero);

        await executor.ExecuteAsync("{ eventsAtVersion { id } }");

        Assert.False(_inner.LastStatement!.Immutable);
    }

    // ---- what is not read at a snapshot

    [Fact]
    public async Task A_query_that_reads_other_tables_too_is_not_pinned_and_not_kept_for_ever()
    {
        await ExecuteAsync("{ zones { id keeper { name } } }", SnapshotCache);

        Assert.Empty(History);
        Assert.Contains("LEFT JOIN", _inner.Statements[0], StringComparison.Ordinal);
        Assert.DoesNotContain("FOR VERSION", _inner.Statements[0], StringComparison.Ordinal);
        Assert.False(_inner.LastStatement!.Immutable);
    }

    [Fact]
    public async Task A_query_with_a_filter_by_related_rows_is_not_pinned_either()
    {
        await ExecuteAsync("""{ zonesFiltered(where: { keeper: { name: { eq: "Olena" } } }) { id } }""", SnapshotCache);

        Assert.Empty(History);
        Assert.Contains("EXISTS (SELECT 1 FROM \"lake\".\"keepers\"", Assert.Single(_inner.Statements), StringComparison.Ordinal);
        Assert.DoesNotContain("FOR VERSION", _inner.Statements[0], StringComparison.Ordinal);
        Assert.False(_inner.LastStatement!.Immutable);
    }

    [Fact]
    public async Task The_rows_of_a_query_of_the_server_and_a_table_of_metadata_are_not_pinned()
    {
        await ExecuteAsync("{ eventsFromSql { id } }", SnapshotCache);

        Assert.Empty(History);
        Assert.DoesNotContain("FOR VERSION", Assert.Single(_inner.Statements), StringComparison.Ordinal);

        // One that reads no table has none to ask the history of.
        _inner.Statements.Clear();
        await ExecuteAsync("{ eventsFromConstant { id } }", SnapshotCache);

        Assert.Empty(History);
        Assert.False(_inner.LastStatement!.Immutable);

        // The history itself is read as it is: it would ask for its own history for ever.
        _inner.Statements.Clear();
        await ExecuteAsync("{ eventsHistory { snapshotId } }", SnapshotCache);

        Assert.DoesNotContain("FOR VERSION", Assert.Single(_inner.Statements), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_statement_that_calls_a_function_that_changes_is_not_kept_for_ever()
    {
        await ExecuteAsync("{ eventsSeen { id seen } }", SnapshotCache);

        Assert.Equal(
            """SELECT "id", now() AS "seen" FROM "lake"."events" FOR VERSION AS OF 4001 LIMIT 100""",
            Assert.Single(Data));
        Assert.False(_inner.LastStatement!.Immutable);
        Assert.Equal(TimeSpan.Zero, _inner.LastStatement.CacheDuration);
    }

    [Fact]
    public async Task The_snapshot_replaces_the_moment_of_the_request_of_a_consistent_read()
    {
        await ExecuteAsync("{ events { id } }", o =>
        {
            SnapshotCache(o);
            o.ConsistentRead = true;
        });

        Assert.DoesNotContain(Data, s => s.Contains("FOR TIMESTAMP", StringComparison.Ordinal));
        Assert.Contains(Data, s => s.Contains("FOR VERSION AS OF 4001", StringComparison.Ordinal));
        Assert.True(_inner.LastStatement!.Immutable);
    }

    [Fact]
    public async Task A_table_without_a_snapshot_is_read_as_it_is_and_asked_again()
    {
        var empty = new FakeRunner
        {
            Handler = sql => sql.Contains("$history", StringComparison.Ordinal)
                ? new AthenaResultSet(["made_current_at", "snapshot_id", "parent_id", "is_current_ancestor"], [])
                : new AthenaResultSet(["id", "zone"], [])
        };
        var executor = await CreateAsync(SnapshotCache, empty);

        await executor.ExecuteAsync("{ events { id } }");
        await executor.ExecuteAsync("{ events { id } }");

        Assert.Equal(["""SELECT "id" FROM "lake"."events" LIMIT 100""", """SELECT "id" FROM "lake"."events" LIMIT 100"""], empty.Statements.Where(s => !s.Contains("$history", StringComparison.Ordinal)));
        Assert.False(empty.LastStatement!.Immutable);
    }

    [Fact]
    public async Task The_groups_of_an_aggregation_are_read_at_the_snapshot_and_kept_as_well()
    {
        var executor = await CreateAsync(SnapshotCache);

        await executor.ExecuteAsync("{ eventsAggregate(groupBy: [ZONE]) { keys { zone } count } }");
        await executor.ExecuteAsync("{ eventsAggregate(groupBy: [ZONE]) { keys { zone } count } }");

        Assert.Equal(2, History.Count());
        Assert.Contains("FOR VERSION AS OF 4001 GROUP BY", Assert.Single(Data), StringComparison.Ordinal);
    }

    // ---- pages

    [Fact]
    public async Task A_page_and_its_count_are_read_at_one_snapshot_that_was_asked_for_once()
    {
        // The table is written the moment its history is read: whoever asks next gets a newer snapshot. The runner of the gateway
        // would merge two questions that arrive together, so the engine itself is the runner here.
        var asked = 0;
        var handler = _inner.Handler!;
        var writing = new FakeRunner { Handler = sql => { var result = handler(sql); asked += sql.Contains("$history", StringComparison.Ordinal) ? 1 : 0; _current += asked; return result; } };

        var executor = await CreateAsync(SnapshotCache, writing, cache: false);
        await executor.ExecuteAsync("{ eventsConnection(first: 2) { nodes { id } totalCount } }");

        Assert.Equal(1, asked);
        Assert.Equal(
            ["""SELECT "id" FROM "lake"."events" FOR VERSION AS OF 4001 ORDER BY "id" ASC LIMIT 3""", """SELECT count(*) FROM "lake"."events" FOR VERSION AS OF 4001"""],
            writing.Statements.Where(s => !s.Contains("$history", StringComparison.Ordinal)).OrderBy(s => s.StartsWith("SELECT count", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_page_of_groups_and_its_count_are_read_at_one_snapshot_that_was_asked_for_once()
    {
        var asked = 0;
        var handler = _inner.Handler!;
        var writing = new FakeRunner { Handler = sql => { var result = handler(sql); asked += sql.Contains("$history", StringComparison.Ordinal) ? 1 : 0; _current += asked; return result; } };
        var executor = await CreateAsync(SnapshotCache, writing, cache: false);

        await executor.ExecuteAsync("{ groups(groupBy: [ZONE], first: 2) { totalCount edges { node { count } } } }");

        Assert.Equal(1, asked);
        Assert.All(writing.Statements.Where(s => !s.Contains("$history", StringComparison.Ordinal)), s => Assert.Contains("FOR VERSION AS OF 4001", s, StringComparison.Ordinal));
        Assert.Equal(2, writing.Statements.Count - 1);
    }

    [Theory]
    [InlineData("SELECT * FROM t FOR VERSION AS OF 1", true)]
    [InlineData("SELECT * FROM t FOR VERSION AS OF 1 WHERE id IN (SELECT id FROM t FOR VERSION AS OF 1)", true)]
    [InlineData("SELECT * FROM t", false)]
    [InlineData("SELECT 1", false)]
    [InlineData("SELECT * FROM t FOR TIMESTAMP AS OF TIMESTAMP '2024-01-01 00:00:00 UTC'", false)]
    [InlineData("SELECT * FROM t FOR VERSION AS OF 1 WHERE id IN (SELECT id FROM t)", false)]
    [InlineData("SELECT * FROM t FOR VERSION AS OF 1 JOIN u ON t.id = u.id", false)]
    [InlineData("SELECT * FROM t FOR VERSION AS OF 1 JOIN u FOR VERSION AS OF 2 ON t.id = u.id", true)]
    [InlineData("WITH r AS (SELECT * FROM t FOR VERSION AS OF 1) SELECT * FROM r", false)]
    [InlineData("SELECT * FROM t FOR VERSION AS OF 1 CROSS JOIN TABLE(sequence(0, 5))", false)]
    public void A_statement_reads_fixed_snapshots_when_every_table_it_names_has_one(string sql, bool fixedSnapshots)
        => Assert.Equal(fixedSnapshots, Antlr.AthenaSqlSources.Read(sql).ReadsFixedSnapshots);

    [Fact]
    public async Task The_pages_of_a_walk_that_hold_their_snapshot_are_answered_from_the_cache_when_they_are_read_again()
    {
        void Both(AthenaOptions o)
        {
            SnapshotCache(o);
            o.CursorSigningKey = s_signing;
            o.SnapshotCursors = true;
        }

        var executor = await CreateAsync(Both);
        var first = (await executor.ExecuteAsync("{ eventsConnection(first: 1) { edges { cursor } } }")).ToJson();
        var cursor = System.Text.Json.JsonDocument.Parse(first).RootElement.GetProperty("data").GetProperty("eventsConnection").GetProperty("edges")[0].GetProperty("cursor").GetString()!;

        _inner.Statements.Clear();
        _current = 4002;

        // The second page twice: the cursor names the snapshot, so nothing asks the history, and the second read is a hit.
        await executor.ExecuteAsync($$"""{ eventsConnection(first: 1, after: "{{cursor}}") { nodes { id } } }""");
        await executor.ExecuteAsync($$"""{ eventsConnection(first: 1, after: "{{cursor}}") { nodes { id } } }""");

        Assert.Empty(History);
        Assert.Contains("FOR VERSION AS OF 4001", Assert.Single(Data), StringComparison.Ordinal);
    }

    // ---- the layers of the settings

    [Fact]
    public async Task The_entity_and_the_field_choose_and_an_entity_can_switch_it_off()
    {
        await ExecuteAsync("{ events { id } }", o => o.Entities["Event"] = new AthenaSettings { SnapshotCache = true });
        Assert.Single(History);

        _inner.Statements.Clear();
        await ExecuteAsync("{ eventsByField { id } }");
        Assert.Single(History);

        _inner.Statements.Clear();
        await ExecuteAsync("{ events { id } }", o =>
        {
            SnapshotCache(o);
            o.Entities["Event"] = new AthenaSettings { SnapshotCache = false };
        });
        Assert.Empty(History);
    }

    // ---- the runner

    [Fact]
    public async Task A_result_that_cannot_change_does_not_expire_in_the_runner()
    {
        var runner = new CachingAthenaQueryRunner(_inner, Options.Create(new AthenaOptions()), _clock);
        var statement = new AthenaStatement("SELECT 1 FROM t FOR VERSION AS OF 1", []) { Immutable = true };

        await runner.ExecuteAsync(statement);
        _clock.Advance(TimeSpan.FromDays(365));
        await runner.ExecuteAsync(statement);
        _clock.Advance(TimeSpan.FromDays(365));
        var third = await runner.ExecuteAsync(statement);

        Assert.True(third.FromCache);
        Assert.Single(_inner.Statements);
        Assert.Equal(1, runner.CachedCount);
    }

    [Fact]
    public async Task A_reader_that_does_not_know_it_cannot_change_takes_it_for_the_duration_only()
    {
        var runner = new CachingAthenaQueryRunner(_inner, Options.Create(new AthenaOptions()), _clock);

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Immutable = true });

        Assert.False((await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.Zero })).FromCache);
        Assert.True((await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromSeconds(30) })).FromCache);

        _clock.Advance(TimeSpan.FromHours(1));

        Assert.False((await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromSeconds(30) })).FromCache);
    }

    [Fact]
    public async Task Only_the_limits_of_the_cache_push_out_a_result_that_cannot_change()
    {
        var runner = new CachingAthenaQueryRunner(_inner, Options.Create(new AthenaOptions { CacheMaxEntries = 2 }), _clock);
        AthenaStatement Fixed(int n) => new($"SELECT {n}", []) { Immutable = true };

        await runner.ExecuteAsync(Fixed(1));
        await runner.ExecuteAsync(new AthenaStatement("SELECT 2", []) { CacheDuration = TimeSpan.FromSeconds(5) });

        // A timed result goes with time; the one that cannot change stays through it.
        _clock.Advance(TimeSpan.FromMinutes(1));
        await runner.ExecuteAsync(Fixed(3));

        Assert.Equal(2, runner.CachedCount);
        Assert.True((await runner.ExecuteAsync(Fixed(1))).FromCache);

        // The limit: the third in the cache pushes out the one used longest ago, whatever it is.
        await runner.ExecuteAsync(Fixed(4));

        Assert.Equal(2, runner.CachedCount);
        Assert.False((await runner.ExecuteAsync(Fixed(3))).FromCache);
    }

    [Fact]
    public async Task Statements_of_different_principals_still_do_not_meet()
    {
        var runner = new CachingAthenaQueryRunner(_inner, Options.Create(new AthenaOptions()), _clock);

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Immutable = true, Principal = "a" });

        Assert.False((await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Immutable = true, Principal = "b" })).FromCache);
    }

    // ---- the plumbing

    private static void SnapshotCache(AthenaOptions options) => options.SnapshotCache = true;

    private Task<IRequestExecutor> CreateAsync(
        Action<AthenaOptions>? configure = null,
        FakeRunner? inner = null,
        bool cache = true,
        Action<IServiceCollection>? services = null)
    {
        var options = new AthenaOptions { RequirePartitionFilter = false };

        configure?.Invoke(options);

        // The runner of the gateway is the one that keeps the results; the options are the ones of the test.
        IAthenaQueryRunner runner = cache ? new CachingAthenaQueryRunner(inner ?? _inner, Options.Create(options), _clock) : inner ?? _inner;

        var collection = new ServiceCollection();

        services?.Invoke(collection);

        return TestGateway.BuildAsync(collection
            .AddSingleton(runner)
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddAthenaSorting());
    }

    private async Task ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var json = (await (await CreateAsync(configure)).ExecuteAsync(query)).ToJson();

        Assert.DoesNotContain("\"errors\"", json, StringComparison.Ordinal);
    }

    // The client wants an answer as old as no time: nothing it is told is taken from the cache.
    private sealed class MaxAgeZero : IAthenaRequestLimitsProvider
    {
        public AthenaRequestLimits? GetLimits(IResolverContext context) => new() { MaxAge = TimeSpan.Zero };
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    public class Query
    {
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("lake.events");

        public IExecutable<Event> GetEventsAtVersion(IResolverContext context) => context.AthenaQuery<Event>("lake.events").AsOfVersion(99);

        public IExecutable<Event> GetEventsAtMoment(IResolverContext context)
            => context.AthenaQuery<Event>("lake.events").AsOf(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));

        public IExecutable<Event> GetEventsFromSql(IResolverContext context) => context.AthenaSql<Event>("SELECT id, zone FROM lake.events");

        [AthenaSettings(SnapshotCache = true)]
        public IExecutable<Event> GetEventsByField(IResolverContext context) => context.AthenaQuery<Event>("lake.events");

        public IExecutable<SeenEvent> GetEventsSeen(IResolverContext context) => context.AthenaQuery<SeenEvent>("lake.events");

        public IExecutable<AthenaIcebergHistory> GetEventsHistory(IResolverContext context) => context.AthenaQuery<AthenaIcebergHistory>("lake.events$history");

        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("lake.zones");

        [UseFiltering]
        public IExecutable<Zone> GetZonesFiltered(IResolverContext context) => context.AthenaQuery<Zone>("lake.zones");

        public IExecutable<Event> GetEventsFromConstant(IResolverContext context) => context.AthenaSql<Event>("SELECT 'e-1' AS id, 'A' AS zone");

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("lake.events").ExecuteAsync(ct);

        [UseAthenaAggregation<Event>(Connection = true)]
        public Task<Connection<AthenaAggregateRow>> GetGroups(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("lake.events").ToConnectionAsync(context, ct);

        [UsePaging(IncludeTotalCount = true)]
        public Task<Connection<Event>> GetEventsConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("lake.events").ToConnectionAsync(context, ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }
    }

    public class SeenEvent
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("now()")]
        public DateTimeOffset? Seen { get; set; }
    }

    public class Keeper
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        public string? KeeperId { get; set; }

        [AthenaRelation("lake.keepers", nameof(KeeperId), nameof(Keeper.Id), Join = true)]
        public Keeper? Keeper { get; set; }
    }
}

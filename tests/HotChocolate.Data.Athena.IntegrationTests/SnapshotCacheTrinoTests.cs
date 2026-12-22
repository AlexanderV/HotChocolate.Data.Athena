using System.Text.Json;
using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.IntegrationTests;

// MIX-07: the Iceberg table iceberg.lake.pins has p-1 .. p-5; the tests write to it between two queries.
[Collection(TrinoCollection.Name)]
public class SnapshotCacheTrinoTests(TrinoFixture trino) : IAsyncLifetime
{
    private readonly ManualClock _clock = new(new DateTimeOffset(2024, 6, 15, 12, 0, 0, TimeSpan.Zero));

    public async Task InitializeAsync()
    {
        await trino.Runner.ExecuteAsync("DROP TABLE IF EXISTS iceberg.lake.pins");
        await trino.Runner.ExecuteAsync("CREATE TABLE iceberg.lake.pins (id varchar, zone varchar, n integer)");
        await trino.Runner.ExecuteAsync("INSERT INTO iceberg.lake.pins VALUES ('p-1', 'A', 1), ('p-2', 'A', 2), ('p-3', 'B', 3), ('p-4', 'B', 4), ('p-5', 'C', 5)");
    }

    public async Task DisposeAsync() => await trino.Runner.ExecuteAsync("DROP TABLE IF EXISTS iceberg.lake.pins");

    [Fact]
    public async Task A_result_is_kept_until_the_table_has_another_snapshot()
    {
        var (executor, engine) = await CreateAsync(o => o.SnapshotCache = true);

        var first = await ExecuteAsync(executor, "{ pinList { id } }");
        var asked = engine.Statements.Count;

        Assert.Equal(["p-1", "p-2", "p-3", "p-4", "p-5"], Ids(first, "pinList"));
        Assert.Equal(2, asked);

        // The same query again: only the history is asked, the rows come from the gateway.
        var again = await ExecuteAsync(executor, "{ pinList { id } }");

        Assert.Equal(Ids(first, "pinList"), Ids(again, "pinList"));
        Assert.Equal(asked + 1, engine.Statements.Count);
        Assert.Contains("$history", engine.Statements[^1], StringComparison.Ordinal);

        // A write is a new snapshot: the next query reads the table again, and the one after it is a hit.
        await trino.Runner.ExecuteAsync("INSERT INTO iceberg.lake.pins VALUES ('p-6', 'C', 6)");
        var written = await ExecuteAsync(executor, "{ pinList { id } }");

        Assert.Equal(["p-1", "p-2", "p-3", "p-4", "p-5", "p-6"], Ids(written, "pinList"));
        Assert.Equal(asked + 3, engine.Statements.Count);

        await ExecuteAsync(executor, "{ pinList { id } }");

        Assert.Equal(asked + 4, engine.Statements.Count);
    }

    [Fact]
    public async Task The_cache_duration_is_how_long_a_write_may_go_unseen()
    {
        var (executor, engine) = await CreateAsync(o =>
        {
            o.SnapshotCache = true;
            o.CacheDuration = TimeSpan.FromSeconds(30);
        });

        await ExecuteAsync(executor, "{ pinList { id } }");
        var asked = engine.Statements.Count;

        await trino.Runner.ExecuteAsync("INSERT INTO iceberg.lake.pins VALUES ('p-6', 'C', 6)");
        _clock.Advance(TimeSpan.FromSeconds(10));

        // The table is taken for what it was: nothing reaches the engine.
        var stale = await ExecuteAsync(executor, "{ pinList { id } }");

        Assert.Equal(5, Ids(stale, "pinList").Length);
        Assert.Equal(asked, engine.Statements.Count);

        _clock.Advance(TimeSpan.FromSeconds(21));
        var fresh = await ExecuteAsync(executor, "{ pinList { id } }");

        Assert.Equal(6, Ids(fresh, "pinList").Length);
    }

    [Fact]
    public async Task A_snapshot_that_the_client_names_is_kept_for_ever_when_the_cache_is_on()
    {
        var current = (await trino.Runner.ExecuteAsync("""SELECT snapshot_id FROM iceberg.lake."pins$history" ORDER BY made_current_at DESC LIMIT 1""")).Rows[0][0];
        var (executor, engine) = await CreateAsync(o => o.CacheDuration = TimeSpan.FromSeconds(30));

        var first = await ExecuteAsync(executor, $"{{ pinListAt(version: {current}) {{ id }} }}");

        await trino.Runner.ExecuteAsync("INSERT INTO iceberg.lake.pins VALUES ('p-6', 'C', 6)");
        _clock.Advance(TimeSpan.FromDays(30));

        var later = await ExecuteAsync(executor, $"{{ pinListAt(version: {current}) {{ id }} }}");

        // The version is what it was whatever the table has become, and no time has used it up.
        Assert.Equal(Ids(first, "pinListAt"), Ids(later, "pinListAt"));
        Assert.Equal(5, Ids(later, "pinListAt").Length);
        Assert.Single(engine.Statements);

        // A query of the table as it is stays for the duration only.
        await ExecuteAsync(executor, "{ pinList { id } }");
        _clock.Advance(TimeSpan.FromSeconds(31));
        var now = await ExecuteAsync(executor, "{ pinList { id } }");

        Assert.Equal(6, Ids(now, "pinList").Length);
        Assert.Equal(3, engine.Statements.Count);
    }

    [Fact]
    public async Task The_groups_of_an_aggregation_are_kept_by_the_snapshot_too()
    {
        var (executor, engine) = await CreateAsync(o => o.SnapshotCache = true);
        const string Query = "{ pinsAggregate(groupBy: [ZONE]) { keys { zone } count sum { n } } }";

        var first = await ExecuteAsync(executor, Query);

        Assert.Equal(["A:2:3", "B:2:7", "C:1:5"], Groups(first));

        var asked = engine.Statements.Count;
        var again = await ExecuteAsync(executor, Query);

        Assert.Equal(Groups(first), Groups(again));
        Assert.Equal(asked + 1, engine.Statements.Count);

        await trino.Runner.ExecuteAsync("INSERT INTO iceberg.lake.pins VALUES ('p-6', 'C', 60)");

        Assert.Equal(["A:2:3", "B:2:7", "C:2:65"], Groups(await ExecuteAsync(executor, Query)));
    }

    private async Task<(IRequestExecutor Executor, CountingRunner Engine)> CreateAsync(Action<AthenaOptions> configure)
    {
        var options = new AthenaOptions();

        configure(options);

        var engine = new CountingRunner(trino.Runner);
        var executor = await new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(new CachingAthenaQueryRunner(engine, Options.Create(options), _clock))
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddAthenaSorting()
            .BuildRequestExecutorAsync();

        return (executor, engine);
    }

    private static async Task<JsonElement> ExecuteAsync(IRequestExecutor executor, string query)
    {
        var json = (await executor.ExecuteAsync(query)).ToJson();
        var document = JsonDocument.Parse(json);

        Assert.False(document.RootElement.TryGetProperty("errors", out _), json);
        return document.RootElement.GetProperty("data");
    }

    private static string[] Ids(JsonElement data, string field)
        => [.. data.GetProperty(field).EnumerateArray().Select(n => n.GetProperty("id").GetString()!).Order()];

    private static string[] Groups(JsonElement data)
        => [.. data.GetProperty("pinsAggregate").EnumerateArray()
            .Select(g => $"{g.GetProperty("keys").GetProperty("zone").GetString()}:{g.GetProperty("count").GetInt64()}:{g.GetProperty("sum").GetProperty("n").GetInt64()}")
            .Order()];

    // The statements that reach the engine.
    private sealed class CountingRunner(IAthenaQueryRunner inner) : IAthenaQueryRunner
    {
        public List<string> Statements { get; } = [];

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            lock (Statements)
            {
                Statements.Add(statement.Sql);
            }

            return inner.ExecuteAsync(statement, cancellationToken);
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

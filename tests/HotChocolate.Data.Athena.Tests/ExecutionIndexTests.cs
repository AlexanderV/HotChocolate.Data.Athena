using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// PERF-08: the instances tell each other which query in Athena holds the result of a statement
public class ExecutionIndexTests
{
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
    private readonly DistributedCacheTests.FakeDistributedCache _index;
    private readonly List<object> _events = [];
    private readonly AthenaOptions _options = new() { CacheDuration = TimeSpan.FromMinutes(1) };
    private readonly FakeAthena _athena = new();

    public ExecutionIndexTests()
    {
        _index = new DistributedCacheTests.FakeDistributedCache(_clock);
    }

    // ---- what is read from the query of another instance

    [Fact]
    public async Task What_one_instance_ran_another_reads_from_its_query_and_starts_none()
    {
        var first = Instance();
        var second = Instance();

        var ran = await first.ExecuteAsync("SELECT 1");
        var read = await second.ExecuteAsync("SELECT 1");

        Assert.Equal(1, _athena.Started);
        Assert.False(ran.FromCache);
        Assert.True(read.FromCache);
        Assert.Equal(_clock.Now, read.CachedAt);
        Assert.Equal(ran.Columns, read.Columns);
        Assert.Equal(ran.Rows.Select(r => r.ToArray()), read.Rows.Select(r => r.ToArray()));
        Assert.Equal(ran.ColumnInfo, read.ColumnInfo);
        Assert.Equal(["q-1"], _athena.Reads.Select(r => r.QueryExecutionId));
        Assert.Null(read.Statistics);
    }

    [Fact]
    public async Task A_result_of_many_pages_is_read_whole()
    {
        _athena.RowCount = 2500;
        var first = Instance();
        var second = Instance();
        await first.ExecuteAsync("SELECT 1");

        var read = await second.ExecuteAsync("SELECT 1");

        Assert.Equal(2500, read.Rows.Count);
        Assert.Equal("row-2499", read.Rows[^1][0]);
        Assert.Equal([null, "t-1", "t-2"], _athena.Reads.Select(r => r.Token));
        Assert.All(_athena.Reads, r => Assert.Equal(AthenaResultPage.MaxRows, r.MaxRows));
        Assert.Equal(1, _athena.Started);
    }

    // PERF-12: what an instance read is served expired for the window like what it ran itself
    [Fact]
    public async Task What_was_read_from_the_query_of_another_instance_may_be_served_expired_as_well()
    {
        var statement = new AthenaStatement("SELECT 1", []) { StaleWhileRevalidate = TimeSpan.FromMinutes(2) };
        var first = Instance();
        var second = Instance();
        await first.ExecuteAsync(statement);
        await second.ExecuteAsync(statement);

        _clock.Now += TimeSpan.FromSeconds(150);
        var read = await second.ExecuteAsync(statement);

        Assert.True(read.FromCache);
        Assert.True(read.Stale);
        Assert.Equal(1, _athena.Started);
        Assert.Single(_athena.Reads);
    }

    [Fact]
    public async Task What_was_read_is_kept_in_the_memory_of_the_instance()
    {
        var first = Instance();
        var second = Instance();
        await first.ExecuteAsync("SELECT 1");

        await second.ExecuteAsync("SELECT 1");
        await second.ExecuteAsync("SELECT 1");

        Assert.Single(_athena.Reads);
        Assert.Equal(1, second.CachedCount);
    }

    [Fact]
    public async Task The_listeners_hear_that_the_result_was_not_the_memory_of_the_instance()
    {
        var first = Instance();
        var second = Instance();
        await first.ExecuteAsync("SELECT 1");

        await second.ExecuteAsync("SELECT 1");

        Assert.True(Assert.Single(_events.OfType<AthenaCacheHitEvent>()).Distributed);
    }

    // ---- who reads it

    [Fact]
    public async Task The_query_is_read_with_the_client_of_the_principal_that_asks_and_only_for_that_principal()
    {
        var first = Instance();
        var second = Instance();
        await first.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "tenant-a" });

        await second.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "tenant-b" });

        Assert.Equal(2, _athena.Started);
        Assert.Empty(_athena.Reads);

        var third = Instance();
        await third.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "tenant-a" });

        Assert.Equal(2, _athena.Started);
        var read = Assert.Single(_athena.Reads);
        Assert.Equal("tenant-a", read.Principal);
        Assert.Equal("q-1", read.QueryExecutionId);
    }

    [Fact]
    public async Task The_index_holds_an_id_and_neither_rows_nor_the_statement()
    {
        var first = Instance();

        await first.ExecuteAsync(new AthenaStatement("SELECT secret FROM tenant_table", []) { Principal = "tenant-a" });

        var key = Assert.Single(_index.Keys);
        Assert.StartsWith("athena:execution:", key);
        Assert.DoesNotContain("secret", key, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tenant", key, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, _index.Stored);
        Assert.Equal(TimeSpan.FromMinutes(1), Assert.Single(_index.Lifetimes));
    }

    // ---- how fresh it is

    [Fact]
    public async Task A_reader_takes_what_is_fresh_for_it()
    {
        var first = Instance();
        await first.ExecuteAsync("SELECT 1");
        _clock.Now += TimeSpan.FromSeconds(30);

        var fresh = Instance();
        var stale = Instance();

        Assert.True((await fresh.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromMinutes(10) })).FromCache);
        Assert.False((await stale.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromSeconds(10) })).FromCache);
        Assert.Equal(2, _athena.Started);
    }

    [Fact]
    public async Task A_result_that_cannot_change_is_remembered_for_the_immutable_lifetime()
    {
        _options.CacheDuration = null;
        var first = Instance();
        await first.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Immutable = true, CacheDuration = TimeSpan.FromMinutes(1) });

        Assert.Equal(TimeSpan.FromDays(1), Assert.Single(_index.Lifetimes));

        _clock.Now += TimeSpan.FromHours(20);

        Assert.True((await Instance().ExecuteAsync(new AthenaStatement("SELECT 1", []) { Immutable = true, CacheDuration = TimeSpan.FromMinutes(1) })).FromCache);
        Assert.Equal(1, _athena.Started);
    }

    [Fact]
    public async Task A_statement_that_is_not_cached_does_not_touch_the_index()
    {
        var instance = Instance();

        await instance.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.Zero });

        Assert.Equal(0, _index.Gets);
        Assert.Equal(0, _index.Sets);
    }

    // ---- what goes wrong

    [Fact]
    public async Task A_result_that_is_gone_is_run_again_and_the_new_query_is_remembered()
    {
        var first = Instance();
        await first.ExecuteAsync("SELECT 1");
        _athena.Gone.Add("q-1");

        var second = Instance();
        var result = await second.ExecuteAsync("SELECT 1");

        Assert.False(result.FromCache);
        Assert.Equal(2, _athena.Started);

        var third = Instance();
        await third.ExecuteAsync("SELECT 1");

        Assert.Equal(2, _athena.Started);
        Assert.Equal("q-2", _athena.Reads[^1].QueryExecutionId);
    }

    [Fact]
    public async Task A_result_bigger_than_the_limit_is_left_to_the_query_to_refuse()
    {
        _athena.RowCount = 10;
        var first = Instance();
        await first.ExecuteAsync(new AthenaStatement("SELECT 1", []) { MaxResultBytes = 10 });

        var second = Instance();
        await second.ExecuteAsync(new AthenaStatement("SELECT 1", []) { MaxResultBytes = 10 });

        Assert.Equal(2, _athena.Started);
        Assert.Equal(1, _athena.Reads.Count);
    }

    [Fact]
    public async Task An_index_that_fails_does_not_fail_the_query()
    {
        _index.Failure = new InvalidOperationException("the index is down");
        var instance = Instance();

        var result = await instance.ExecuteAsync("SELECT 1");

        Assert.False(result.FromCache);
        Assert.Equal(1, _athena.Started);
    }

    [Fact]
    public async Task An_index_that_does_not_answer_in_time_is_a_miss()
    {
        _options.ExecutionIndex.Timeout = TimeSpan.FromMilliseconds(50);
        _index.Hang = true;
        var instance = Instance();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var result = await instance.ExecuteAsync(new AthenaStatement("SELECT 1", []), guard.Token);

        Assert.False(result.FromCache);
        Assert.Equal(1, _athena.Started);
        Assert.Equal(0, _index.Stored);
    }

    [Fact]
    public async Task An_entry_that_cannot_be_read_is_a_miss()
    {
        await Instance().ExecuteAsync("SELECT 1");
        _index.Corrupt();

        var result = await Instance().ExecuteAsync("SELECT 1");

        Assert.False(result.FromCache);
        Assert.Equal(2, _athena.Started);
    }

    [Fact]
    public async Task An_entry_of_another_layout_is_a_miss()
    {
        await Instance().ExecuteAsync("SELECT 1");
        _index.ChangeVersion();

        Assert.False((await Instance().ExecuteAsync("SELECT 1")).FromCache);
        Assert.Equal(2, _athena.Started);
    }

    [Fact]
    public async Task A_runner_that_cannot_read_stored_results_does_not_use_the_index()
    {
        var plain = new PlainRunner();
        var runner = new CachingAthenaQueryRunner(plain, Options.Create(_options), _clock, null, null, null, new DistributedAthenaExecutionIndex(_index, Options.Create(_options)));

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(0, _index.Gets);
        Assert.Equal(0, _index.Sets);
    }

    [Fact]
    public async Task Without_an_index_nothing_is_shared()
    {
        var first = new CachingAthenaQueryRunner(new InstanceRunner(_athena), Options.Create(_options), _clock);
        var second = new CachingAthenaQueryRunner(new InstanceRunner(_athena), Options.Create(_options), _clock);

        await first.ExecuteAsync("SELECT 1");
        await second.ExecuteAsync("SELECT 1");

        Assert.Equal(2, _athena.Started);
    }

    // ---- with the cache of the results

    [Fact]
    public async Task The_cache_of_the_results_is_asked_first_and_what_was_read_goes_into_it()
    {
        var results = new DistributedCacheTests.FakeDistributedCache(_clock);
        var first = Instance(results);
        await first.ExecuteAsync("SELECT 1");

        // The second instance has the pointer only for the rows of the first: it reads them from the store of the results.
        var second = Instance(results);
        await second.ExecuteAsync("SELECT 1");

        Assert.Empty(_athena.Reads);

        // A third instance finds the store of the results empty: it reads from the query and writes the rows to the store.
        var emptied = new DistributedCacheTests.FakeDistributedCache(_clock);
        var third = Instance(emptied);
        await third.ExecuteAsync("SELECT 1");

        Assert.Single(_athena.Reads);
        Assert.Equal(1, emptied.Stored);

        var fourth = Instance(emptied);
        await fourth.ExecuteAsync("SELECT 1");

        Assert.Single(_athena.Reads);
        Assert.Equal(1, _athena.Started);
    }

    // ---- the gateway

    [Fact]
    public async Task The_index_takes_an_entry_it_cannot_read_for_none()
    {
        var index = new DistributedAthenaExecutionIndex(_index, Options.Create(_options));
        await index.SetAsync("k", new AthenaExecutionPointer("q-9", _clock.Now, false), TimeSpan.FromMinutes(1));

        var read = await index.GetAsync("k");

        Assert.Equal("q-9", read!.QueryExecutionId);
        Assert.Equal(_clock.Now, read.StoredAt);
        Assert.False(read.Immutable);

        _index.Corrupt();

        Assert.Null(await index.GetAsync("k"));
        Assert.Null(await index.GetAsync("another"));
    }

    [Fact]
    public async Task The_gateway_reads_from_the_query_of_another_instance_when_it_is_asked_to()
    {
        var athena = ResultSizeTests.Athena(scanned: 0);

        IAthenaQueryRunner Gateway(bool share)
        {
            var services = new ServiceCollection()
                .AddSingleton(athena)
                .AddSingleton<TimeProvider>(_clock)
                .AddSingleton<IDistributedCache>(_index)
                .AddAthenaGateway(o =>
                {
                    o.CacheDuration = TimeSpan.FromMinutes(1);
                    o.PollInterval = TimeSpan.FromMilliseconds(1);
                });

            if (share)
            {
                services.AddAthenaExecutionIndex();
            }

            return services.BuildServiceProvider().GetRequiredService<IAthenaQueryRunner>();
        }

        var first = await Gateway(share: true).ExecuteAsync("SELECT 1");
        var second = await Gateway(share: true).ExecuteAsync("SELECT 1");

        Assert.True(second.FromCache);
        Assert.Equal(first.Rows.Select(r => r.ToArray()), second.Rows.Select(r => r.ToArray()));
        await athena.Received(1).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());

        Assert.False((await Gateway(share: false).ExecuteAsync("SELECT 1")).FromCache);
        await athena.Received(2).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    // ---- the options

    [Fact]
    public void The_defaults_are_valid()
    {
        var index = new AthenaOptions().ExecutionIndex;

        Assert.Equal(TimeSpan.FromSeconds(2), index.Timeout);
        Assert.Equal("athena:execution:", index.KeyPrefix);
        Assert.Equal(TimeSpan.FromDays(1), index.ImmutableLifetime);
        Assert.True(new AthenaOptionsValidator().Validate(null, new AthenaOptions()).Succeeded);
    }

    [Theory]
    [InlineData("Timeout")]
    [InlineData("ImmutableLifetime")]
    [InlineData("KeyPrefix")]
    [InlineData("Null")]
    public void A_setting_that_cannot_work_is_refused(string which)
    {
        var options = new AthenaOptions();

        switch (which)
        {
            case "Timeout": options.ExecutionIndex.Timeout = TimeSpan.Zero; break;
            case "ImmutableLifetime": options.ExecutionIndex.ImmutableLifetime = TimeSpan.Zero; break;
            case "KeyPrefix": options.ExecutionIndex.KeyPrefix = ""; break;
            default: options.ExecutionIndex = null!; break;
        }

        var result = new AthenaOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("ExecutionIndex", result.FailureMessage);
    }

    // ---- helpers

    // An instance of the gateway: its own memory and runner; Athena and the index are the ones all share.
    private CachingAthenaQueryRunner Instance(IDistributedCache? results = null)
    {
        var options = Options.Create(_options);

        return new CachingAthenaQueryRunner(
            new InstanceRunner(_athena),
            options,
            _clock,
            [new Recorder(_events)],
            null,
            results is null ? null : new DistributedAthenaResultStore(results, options),
            new DistributedAthenaExecutionIndex(_index, options));
    }

    private sealed class Recorder(List<object> events) : AthenaDiagnosticEventListener
    {
        public override void CacheHit(AthenaCacheHitEvent e)
        {
            lock (events)
            {
                events.Add(e);
            }
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Athena as the instances share it: the queries that ran and the rows they hold.
    private sealed class FakeAthena
    {
        public int Started { get; set; }

        public int RowCount { get; set; } = 2;

        public HashSet<string> Gone { get; } = [];

        public List<(string QueryExecutionId, string? Token, int MaxRows, string? Principal)> Reads { get; } = [];

        public Dictionary<string, int> Rows { get; } = [];
    }

    private sealed class InstanceRunner(FakeAthena athena) : IAthenaQueryRunner, IAthenaStoredResultRunner
    {
        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            var id = $"q-{++athena.Started}";
            athena.Rows[id] = athena.RowCount;

            return Task.FromResult(Page(id, 0, athena.RowCount, statistics: true));
        }

        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<AthenaResultPage> ReadAsync(string queryExecutionId, string? pageToken, int maxRows, string? principal = null, CancellationToken cancellationToken = default)
        {
            athena.Reads.Add((queryExecutionId, pageToken, maxRows, principal));

            if (athena.Gone.Contains(queryExecutionId))
            {
                throw new GraphQLException(ErrorBuilder.New().SetMessage("gone").SetCode(AthenaErrorCodes.InvalidCursor).Build());
            }

            var from = pageToken is null ? 0 : int.Parse(pageToken["t-".Length..]) * maxRows;
            var count = Math.Min(maxRows, athena.Rows[queryExecutionId] - from);
            var next = from + count < athena.Rows[queryExecutionId] ? $"t-{(from + count) / maxRows}" : null;

            return Task.FromResult(new AthenaResultPage(Page(queryExecutionId, from, count, statistics: false), next));
        }

        private static AthenaResultSet Page(string id, int from, int count, bool statistics)
            => new(
                ["id", "name"],
                [.. Enumerable.Range(from, count).Select(i => (IReadOnlyList<string?>)[$"row-{i}", i % 2 == 0 ? null : "name"])],
                statistics ? new AthenaQueryStatistics(id, 100, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false) : null)
            {
                ColumnInfo = [new AthenaColumnInfo("id", "varchar", 10, 0, false), new AthenaColumnInfo("name", "varchar", 10, 0, true)]
            };
    }

    private sealed class PlainRunner : IAthenaQueryRunner
    {
        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaResultSet(["id"], [["1"]], new AthenaQueryStatistics("q-plain", 1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false)));
    }
}

using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// PERF-07: the cache of results the instances of the gateway share
public class DistributedCacheTests
{
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeDistributedCache _shared;
    private readonly List<object> _events = [];
    private readonly AthenaOptions _options = new() { CacheDuration = TimeSpan.FromMinutes(1) };

    public DistributedCacheTests()
    {
        _shared = new FakeDistributedCache(_clock);
    }

    // ---- one instance writes, another reads

    [Fact]
    public async Task What_one_instance_ran_another_reads_without_a_query()
    {
        var (first, firstRunner) = Instance();
        var (second, secondRunner) = Instance();

        var ran = await firstRunner.ExecuteAsync("SELECT 1");
        var read = await secondRunner.ExecuteAsync("SELECT 1");

        Assert.False(ran.FromCache);
        Assert.Equal(1, first.Calls);
        Assert.Equal(0, second.Calls);
        Assert.True(read.FromCache);
        Assert.Equal(_clock.Now, read.CachedAt);
        Assert.Equal(ran.Columns, read.Columns);
        Assert.Equal(ran.Rows.Select(r => r.ToArray()), read.Rows.Select(r => r.ToArray()));
        Assert.Equal(ran.ColumnInfo, read.ColumnInfo);
        Assert.Equal(ran.Statistics, read.Statistics);
    }

    [Fact]
    public async Task What_was_read_from_the_store_is_kept_in_the_memory_of_the_instance()
    {
        var (_, firstRunner) = Instance();
        var (second, secondRunner) = Instance();
        await firstRunner.ExecuteAsync("SELECT 1");
        var gets = _shared.Gets;

        await secondRunner.ExecuteAsync("SELECT 1");
        await secondRunner.ExecuteAsync("SELECT 1");

        Assert.Equal(gets + 1, _shared.Gets);
        Assert.Equal(0, second.Calls);
        Assert.Equal(1, secondRunner.CachedCount);
    }

    [Fact]
    public async Task The_store_is_asked_once_for_the_callers_that_come_together()
    {
        var (_, firstRunner) = Instance();
        var (second, secondRunner) = Instance();
        await firstRunner.ExecuteAsync("SELECT 1");
        var gets = _shared.Gets;

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => secondRunner.ExecuteAsync("SELECT 1")));

        Assert.All(results, r => Assert.True(r.FromCache));
        Assert.Equal(gets + 1, _shared.Gets);
        Assert.Equal(0, second.Calls);
    }

    [Fact]
    public async Task The_listeners_hear_that_the_result_came_from_the_store_and_later_from_the_memory()
    {
        var (_, firstRunner) = Instance();
        var (_, secondRunner) = Instance();
        await firstRunner.ExecuteAsync("SELECT 1");
        _events.Clear();

        await secondRunner.ExecuteAsync("SELECT 1");
        await secondRunner.ExecuteAsync("SELECT 1");

        Assert.Equal([true, false], _events.OfType<AthenaCacheHitEvent>().Select(e => e.Distributed));
    }

    // ---- who may read it

    [Fact]
    public async Task The_principal_is_part_of_the_key()
    {
        var (_, firstRunner) = Instance();
        var (second, secondRunner) = Instance();
        await firstRunner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "tenant-a" });

        Assert.False((await secondRunner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "tenant-b" })).FromCache);
        Assert.False((await secondRunner.ExecuteAsync("SELECT 1")).FromCache);
        Assert.Equal(2, second.Calls);

        var (third, thirdRunner) = Instance();

        Assert.True((await thirdRunner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "tenant-a" })).FromCache);
        Assert.Equal(0, third.Calls);
    }

    [Fact]
    public async Task What_makes_a_statement_another_one_for_the_memory_makes_it_another_one_for_the_store()
    {
        var (_, firstRunner) = Instance();
        var (second, secondRunner) = Instance();
        await firstRunner.ExecuteAsync(new AthenaStatement("SELECT ?", ["1"]) { WorkGroup = "wg-1" });

        await secondRunner.ExecuteAsync(new AthenaStatement("SELECT ?", ["2"]) { WorkGroup = "wg-1" });
        await secondRunner.ExecuteAsync(new AthenaStatement("SELECT ?", ["1"]) { WorkGroup = "wg-2" });
        await secondRunner.ExecuteAsync(new AthenaStatement("SELECT ?", ["1"]) { WorkGroup = "wg-1", OutputLocation = "s3://other/" });
        await secondRunner.ExecuteAsync(new AthenaStatement("SELECT ? ", ["1"]) { WorkGroup = "wg-1" });

        Assert.Equal(4, second.Calls);
        Assert.True((await secondRunner.ExecuteAsync(new AthenaStatement("SELECT ?", ["1"]) { WorkGroup = "wg-1" })).FromCache);
    }

    [Fact]
    public async Task The_key_is_prefixed_and_does_not_show_the_statement_or_the_principal()
    {
        var (_, runner) = Instance();

        await runner.ExecuteAsync(new AthenaStatement("SELECT secret FROM tenant_table", []) { Principal = "tenant-a" });

        var key = Assert.Single(_shared.Keys);
        Assert.StartsWith("athena:result:", key);
        Assert.DoesNotContain("secret", key, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tenant", key, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_prefix_is_the_one_of_the_options()
    {
        _options.DistributedCache.KeyPrefix = "app:athena:";
        var (_, runner) = Instance();

        await runner.ExecuteAsync("SELECT 1");

        Assert.StartsWith("app:athena:", Assert.Single(_shared.Keys));
    }

    // ---- how fresh it is

    [Fact]
    public async Task A_reader_takes_what_is_fresh_for_it_whoever_stored_it()
    {
        var (_, firstRunner) = Instance();
        await firstRunner.ExecuteAsync("SELECT 1");
        _clock.Now += TimeSpan.FromSeconds(30);

        var (fresh, freshRunner) = Instance();
        var (stale, staleRunner) = Instance();

        Assert.True((await freshRunner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromMinutes(10) })).FromCache);
        Assert.False((await staleRunner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromSeconds(10) })).FromCache);
        Assert.Equal(0, fresh.Calls);
        Assert.Equal(1, stale.Calls);
    }

    // The store drops a result when the duration of the statement that wrote it is over, a longer one of a reader does not bring it back.
    [Fact]
    public async Task A_result_is_gone_when_the_store_drops_it_whatever_the_reader_accepts()
    {
        var (_, firstRunner) = Instance();
        await firstRunner.ExecuteAsync("SELECT 1");
        _clock.Now += TimeSpan.FromMinutes(2);

        var (second, secondRunner) = Instance();

        Assert.False((await secondRunner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromMinutes(10) })).FromCache);
        Assert.Equal(1, second.Calls);
    }

    [Fact]
    public async Task The_store_keeps_the_result_for_the_time_the_statement_is_cached()
    {
        var (_, runner) = Instance();

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromMinutes(7) });

        Assert.Equal(TimeSpan.FromMinutes(7), Assert.Single(_shared.Lifetimes));
    }

    [Fact]
    public async Task A_result_that_cannot_change_is_kept_for_the_immutable_lifetime_and_read_as_long_as_it_is_there()
    {
        _options.CacheDuration = null;
        var (_, firstRunner) = Instance();
        await firstRunner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Immutable = true, CacheDuration = TimeSpan.FromMinutes(1) });

        Assert.Equal(TimeSpan.FromDays(1), Assert.Single(_shared.Lifetimes));

        _clock.Now += TimeSpan.FromHours(20);
        var (second, secondRunner) = Instance();

        Assert.True((await secondRunner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Immutable = true })).FromCache);
        Assert.Equal(0, second.Calls);

        // A reader that is no sure of it takes only what is fresh for it.
        var (third, thirdRunner) = Instance();

        Assert.False((await thirdRunner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromMinutes(1) })).FromCache);
        Assert.Equal(1, third.Calls);

        _clock.Now += TimeSpan.FromHours(5);
        var (fourth, fourthRunner) = Instance();

        Assert.False((await fourthRunner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Immutable = true })).FromCache);
        Assert.Equal(1, fourth.Calls);
    }

    [Fact]
    public async Task A_statement_that_is_not_cached_does_not_touch_the_store()
    {
        var (_, runner) = Instance();

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.Zero });
        _options.CacheDuration = null;
        await runner.ExecuteAsync("SELECT 2");

        Assert.Equal(0, _shared.Gets);
        Assert.Equal(0, _shared.Sets);
    }

    // ---- what it must not do

    [Fact]
    public async Task A_store_that_fails_does_not_fail_the_query()
    {
        var (first, runner) = Instance();
        _shared.Failure = new InvalidOperationException("the store is down");

        var result = await runner.ExecuteAsync("SELECT 1");

        Assert.False(result.FromCache);
        Assert.Equal(1, first.Calls);
        Assert.True((await runner.ExecuteAsync("SELECT 1")).FromCache);
    }

    [Fact]
    public async Task A_store_that_does_not_answer_in_time_is_a_miss_and_the_result_is_not_written()
    {
        _options.DistributedCache.Timeout = TimeSpan.FromMilliseconds(50);
        _shared.Hang = true;
        var (first, runner) = Instance();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var result = await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []), guard.Token);

        Assert.False(result.FromCache);
        Assert.Equal(1, first.Calls);
        Assert.Equal(0, _shared.Stored);
    }

    [Fact]
    public async Task A_result_bigger_than_the_limit_is_not_shared()
    {
        _options.DistributedCache.MaxBytes = 10;
        var (_, firstRunner) = Instance();
        var (second, secondRunner) = Instance();

        await firstRunner.ExecuteAsync("SELECT 1");
        await secondRunner.ExecuteAsync("SELECT 1");

        Assert.Equal(0, _shared.Stored);
        Assert.Equal(1, second.Calls);
    }

    [Fact]
    public async Task An_entry_that_cannot_be_read_is_a_miss_and_is_written_again()
    {
        var (_, firstRunner) = Instance();
        await firstRunner.ExecuteAsync("SELECT 1");
        _shared.Corrupt();

        var (second, secondRunner) = Instance();
        var result = await secondRunner.ExecuteAsync("SELECT 1");

        Assert.False(result.FromCache);
        Assert.Equal(1, second.Calls);

        var (third, thirdRunner) = Instance();

        Assert.True((await thirdRunner.ExecuteAsync("SELECT 1")).FromCache);
        Assert.Equal(0, third.Calls);
    }

    [Fact]
    public async Task An_entry_of_another_layout_is_a_miss()
    {
        var (_, firstRunner) = Instance();
        await firstRunner.ExecuteAsync("SELECT 1");
        _shared.ChangeVersion();

        var (second, secondRunner) = Instance();

        Assert.False((await secondRunner.ExecuteAsync("SELECT 1")).FromCache);
        Assert.Equal(1, second.Calls);
    }

    // PERF-12: what an instance read from the store is served expired for the window like what it ran itself
    [Fact]
    public async Task What_was_read_from_the_store_may_be_served_expired_as_well()
    {
        var statement = new AthenaStatement("SELECT 1", []) { StaleWhileRevalidate = TimeSpan.FromMinutes(2) };
        var first = Instance();
        var second = Instance();
        await first.Runner.ExecuteAsync(statement);
        await second.Runner.ExecuteAsync(statement);

        _clock.Now += TimeSpan.FromSeconds(150);
        var read = await second.Runner.ExecuteAsync(statement);

        Assert.True(read.FromCache);
        Assert.True(read.Stale);
        Assert.Equal(0, second.Inner.Calls);
    }

    [Fact]
    public async Task An_instance_without_the_result_in_memory_does_not_get_it_expired_from_the_store()
    {
        var statement = new AthenaStatement("SELECT 1", []) { StaleWhileRevalidate = TimeSpan.FromMinutes(2) };
        var first = Instance();
        var second = Instance();
        await first.Runner.ExecuteAsync(statement);

        _clock.Now += TimeSpan.FromSeconds(90);
        var read = await second.Runner.ExecuteAsync(statement);

        Assert.False(read.FromCache);
        Assert.False(read.Stale);
        Assert.Equal(1, second.Inner.Calls);
    }

    [Fact]
    public async Task Without_a_store_nothing_is_shared()
    {
        var first = new CountingRunner();
        var second = new CountingRunner();
        var firstRunner = new CachingAthenaQueryRunner(first, Options.Create(_options), _clock);
        var secondRunner = new CachingAthenaQueryRunner(second, Options.Create(_options), _clock);

        await firstRunner.ExecuteAsync("SELECT 1");
        await secondRunner.ExecuteAsync("SELECT 1");

        Assert.Equal(1, second.Calls);
        Assert.Equal(0, _shared.Gets);
    }

    // ---- the store of the gateway

    [Fact]
    public async Task The_store_gives_back_what_it_was_given()
    {
        var store = new DistributedAthenaResultStore(_shared, Options.Create(_options));
        var entry = new AthenaStoredResult(CountingRunner.Result with { FromCache = true }, _clock.Now, true);

        await store.SetAsync("k", entry, null);
        var read = await store.GetAsync("k");

        Assert.NotNull(read);
        Assert.Equal(entry.StoredAt, read.StoredAt);
        Assert.True(read.Immutable);
        Assert.Equal(entry.Result.Columns, read.Result.Columns);
        Assert.Equal(entry.Result.Rows.Select(r => r.ToArray()), read.Result.Rows.Select(r => r.ToArray()));
        Assert.Equal(entry.Result.ColumnInfo, read.Result.ColumnInfo);
        Assert.Equal(entry.Result.Statistics, read.Result.Statistics);
        Assert.Null(await store.GetAsync("another"));
    }

    [Fact]
    public async Task The_store_takes_an_entry_it_cannot_read_for_none()
    {
        var store = new DistributedAthenaResultStore(_shared, Options.Create(_options));
        await store.SetAsync("k", new AthenaStoredResult(CountingRunner.Result, _clock.Now, false), TimeSpan.FromMinutes(1));
        _shared.Corrupt();

        Assert.Null(await store.GetAsync("k"));
    }

    [Fact]
    public async Task The_gateway_shares_the_cache_when_it_is_asked_to()
    {
        IAthenaQueryRunner Gateway(bool share)
        {
            var services = new ServiceCollection()
                .AddSingleton(ResultSizeTests.Athena(scanned: 0))
                .AddSingleton<TimeProvider>(_clock)
                .AddSingleton<IDistributedCache>(_shared)
                .AddAthenaGateway(o =>
                {
                    o.CacheDuration = TimeSpan.FromMinutes(1);
                    o.PollInterval = TimeSpan.FromMilliseconds(1);
                });

            if (share)
            {
                services.AddAthenaDistributedCache();
            }

            return services.BuildServiceProvider().GetRequiredService<IAthenaQueryRunner>();
        }

        await Gateway(share: true).ExecuteAsync("SELECT 1");

        Assert.True((await Gateway(share: true).ExecuteAsync("SELECT 1")).FromCache);
        Assert.False((await Gateway(share: false).ExecuteAsync("SELECT 1")).FromCache);
    }

    // ---- the options

    [Fact]
    public void The_defaults_are_valid()
    {
        var shared = new AthenaOptions().DistributedCache;

        Assert.Equal(4 * 1024 * 1024, shared.MaxBytes);
        Assert.Equal(TimeSpan.FromSeconds(2), shared.Timeout);
        Assert.Equal("athena:result:", shared.KeyPrefix);
        Assert.Equal(TimeSpan.FromDays(1), shared.ImmutableLifetime);
        Assert.True(new AthenaOptionsValidator().Validate(null, new AthenaOptions()).Succeeded);
    }

    [Theory]
    [InlineData("MaxBytes")]
    [InlineData("Timeout")]
    [InlineData("ImmutableLifetime")]
    [InlineData("KeyPrefix")]
    [InlineData("Null")]
    public void A_setting_that_cannot_work_is_refused(string which)
    {
        var options = new AthenaOptions();

        switch (which)
        {
            case "MaxBytes": options.DistributedCache.MaxBytes = 0; break;
            case "Timeout": options.DistributedCache.Timeout = TimeSpan.Zero; break;
            case "ImmutableLifetime": options.DistributedCache.ImmutableLifetime = TimeSpan.Zero; break;
            case "KeyPrefix": options.DistributedCache.KeyPrefix = " "; break;
            default: options.DistributedCache = null!; break;
        }

        var result = new AthenaOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("DistributedCache", result.FailureMessage);
    }

    [Fact]
    public void No_limit_is_allowed_for_the_size_and_the_time()
    {
        var options = new AthenaOptions();
        options.DistributedCache.MaxBytes = null;
        options.DistributedCache.Timeout = Timeout.InfiniteTimeSpan;

        Assert.True(new AthenaOptionsValidator().Validate(null, options).Succeeded);
    }

    // ---- helpers

    // An instance of the gateway: its own memory and runner, the store is the one all share.
    private (CountingRunner Inner, CachingAthenaQueryRunner Runner) Instance()
    {
        var inner = new CountingRunner();
        var store = new DistributedAthenaResultStore(_shared, Options.Create(_options));

        return (inner, new CachingAthenaQueryRunner(inner, Options.Create(_options), _clock, [new Recorder(_events)], null, store));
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

    private sealed class CountingRunner : IAthenaQueryRunner
    {
        public static readonly AthenaResultSet Result = new(
            ["id", "name"],
            [["1", "one"], ["2", null]],
            new AthenaQueryStatistics("q-1", 1234, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(100), false)
            {
                EngineVersion = "Athena engine version 3"
            })
        {
            ColumnInfo = [new AthenaColumnInfo("id", "bigint", 19, 0, false), new AthenaColumnInfo("name", "varchar", 2147483647, 0, true)]
        };

        public int Calls { get; private set; }

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Calls++;

            return Task.FromResult(Result);
        }
    }

    // What a store of the application does, on a clock of its own and with the failures a test asks for.
    internal sealed class FakeDistributedCache(TimeProvider time) : IDistributedCache
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, (byte[] Value, DateTimeOffset? Expires)> _entries = [];

        public int Gets { get; private set; }

        public int Sets { get; private set; }

        public int Stored
        {
            get
            {
                lock (_sync)
                {
                    return _entries.Count;
                }
            }
        }

        public List<TimeSpan?> Lifetimes { get; } = [];

        public Exception? Failure { get; set; }

        public bool Hang { get; set; }

        public IReadOnlyList<string> Keys
        {
            get
            {
                lock (_sync)
                {
                    return [.. _entries.Keys];
                }
            }
        }

        public void Corrupt()
        {
            lock (_sync)
            {
                foreach (var key in _entries.Keys.ToList())
                {
                    _entries[key] = ([1, 2, 3], _entries[key].Expires);
                }
            }
        }

        // The entry is still JSON, of a layout the gateway does not know.
        public void ChangeVersion()
        {
            lock (_sync)
            {
                foreach (var key in _entries.Keys.ToList())
                {
                    var text = System.Text.Encoding.UTF8.GetString(_entries[key].Value).Replace("\"Version\":1", "\"Version\":99", StringComparison.Ordinal);
                    _entries[key] = (System.Text.Encoding.UTF8.GetBytes(text), _entries[key].Expires);
                }
            }
        }

        public byte[]? Get(string key) => throw new NotSupportedException();

        public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
        {
            lock (_sync)
            {
                Gets++;
            }

            await Wait(token);

            lock (_sync)
            {
                if (_entries.TryGetValue(key, out var entry) && (entry.Expires is null || entry.Expires > time.GetUtcNow()))
                {
                    return entry.Value;
                }

                return null;
            }
        }

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => throw new NotSupportedException();

        public async Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            lock (_sync)
            {
                Sets++;
                Lifetimes.Add(options.AbsoluteExpirationRelativeToNow);
            }

            await Wait(token);

            lock (_sync)
            {
                _entries[key] = (value, options.AbsoluteExpirationRelativeToNow is { } lifetime ? time.GetUtcNow() + lifetime : null);
            }
        }

        public void Refresh(string key)
        {
        }

        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

        public void Remove(string key)
        {
            lock (_sync)
            {
                _entries.Remove(key);
            }
        }

        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            Remove(key);

            return Task.CompletedTask;
        }

        private async Task Wait(CancellationToken token)
        {
            if (Failure is { } failure)
            {
                throw failure;
            }

            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, token);
            }
        }
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// PERF-06
public class CacheBoundsTests
{
    private readonly Clock _clock = new(new DateTimeOffset(2024, 6, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly SizedRunner _inner = new();
    private readonly AthenaOptions _options = new() { CacheDuration = TimeSpan.FromMinutes(1) };

    // ---- the one used longest ago goes first

    [Fact]
    public async Task A_result_that_is_read_stays_and_the_one_used_longest_ago_goes()
    {
        _options.CacheMaxEntries = 2;
        var runner = CreateRunner();

        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 2");
        // SELECT 1 is read again: SELECT 2 is now the one used longest ago.
        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 3");

        Assert.True((await runner.ExecuteAsync("SELECT 1")).FromCache);
        Assert.False((await runner.ExecuteAsync("SELECT 2")).FromCache);
        Assert.Equal(4, _inner.Calls);
    }

    // ---- memory

    [Fact]
    public async Task The_cache_holds_no_more_than_its_bytes()
    {
        // Each result holds one value of 100 characters: 200 bytes, the column name 2 more.
        _options.CacheMaxBytes = 500;
        var runner = CreateRunner();

        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 2");
        await runner.ExecuteAsync("SELECT 3");

        Assert.Equal(2, runner.CachedCount);
        Assert.Equal(404, runner.CachedBytes);
        Assert.False((await runner.ExecuteAsync("SELECT 1")).FromCache);
        Assert.True((await runner.ExecuteAsync("SELECT 3")).FromCache);
    }

    [Fact]
    public async Task A_result_bigger_than_the_cache_is_not_stored_and_pushes_nothing_out()
    {
        _options.CacheMaxBytes = 500;
        var runner = CreateRunner();

        await runner.ExecuteAsync("SELECT 1");
        _inner.Characters = 1000;
        await runner.ExecuteAsync("SELECT 2");

        Assert.Equal(1, runner.CachedCount);
        Assert.True((await runner.ExecuteAsync("SELECT 1")).FromCache);
        Assert.False((await runner.ExecuteAsync("SELECT 2")).FromCache);
    }

    [Fact]
    public async Task Without_a_limit_of_bytes_only_the_number_counts()
    {
        _options.CacheMaxBytes = null;
        _inner.Characters = 1_000_000;
        var runner = CreateRunner();

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(1, runner.CachedCount);
        Assert.Equal(256 * 1024 * 1024, new AthenaOptions().CacheMaxBytes);
    }

    [Fact]
    public async Task A_result_stored_again_is_counted_once()
    {
        var runner = CreateRunner();

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromSeconds(10) });
        _clock.Now += TimeSpan.FromSeconds(20);
        // Too old for this caller: it runs again and replaces the result.
        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromSeconds(10) });

        Assert.Equal(2, _inner.Calls);
        Assert.Equal(1, runner.CachedCount);
        Assert.Equal(202, runner.CachedBytes);
    }

    // ---- expired results

    [Fact]
    public async Task An_expired_result_leaves_the_memory_without_waiting_for_newer_ones()
    {
        var runner = CreateRunner();

        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 2");
        _clock.Now += TimeSpan.FromMinutes(2);

        // Any call looks for expired results.
        await runner.ExecuteAsync("SELECT 3");

        Assert.Equal(1, runner.CachedCount);
        Assert.Equal(202, runner.CachedBytes);
    }

    // A reader may accept an older result than its writer: what a longer duration still reads stays.
    [Fact]
    public async Task A_result_stays_while_a_longer_duration_may_still_read_it()
    {
        var runner = CreateRunner();

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromMinutes(10) });
        await runner.ExecuteAsync("SELECT 2");
        _clock.Now += TimeSpan.FromMinutes(5);

        // Older than the minute of SELECT 2, younger than the ten minutes some reader may ask for.
        var result = await runner.ExecuteAsync(new AthenaStatement("SELECT 2", []) { CacheDuration = TimeSpan.FromMinutes(10) });

        Assert.True(result.FromCache);
    }

    // With the clock of the system the third call would still be within the minute.
    [Fact]
    public async Task The_gateway_gives_the_cache_its_clock()
    {
        await using var provider = new ServiceCollection()
            .AddSingleton(ResultSizeTests.Athena(scanned: 0))
            .AddSingleton<TimeProvider>(_clock)
            .AddAthenaGateway(o =>
            {
                o.CacheDuration = TimeSpan.FromMinutes(1);
                o.PollInterval = TimeSpan.FromMilliseconds(1);
            })
            .BuildServiceProvider();
        var runner = provider.GetRequiredService<IAthenaQueryRunner>();

        await runner.ExecuteAsync("SELECT 1");
        Assert.True((await runner.ExecuteAsync("SELECT 1")).FromCache);

        _clock.Now += TimeSpan.FromMinutes(2);

        Assert.False((await runner.ExecuteAsync("SELECT 1")).FromCache);
    }

    private CachingAthenaQueryRunner CreateRunner() => new(_inner, Options.Create(_options), _clock);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Every result has the column "v" and one value of the given length.
    private sealed class SizedRunner : IAthenaQueryRunner
    {
        public int Calls { get; private set; }

        public int Characters { get; set; } = 100;

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new AthenaResultSet(["v"], [[new string('x', Characters)]]));
        }
    }
}

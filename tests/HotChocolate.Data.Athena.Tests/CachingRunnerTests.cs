using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

public class CachingRunnerTests
{
    private readonly AthenaOptions _options = new();
    private readonly SlowRunner _inner = new();

    [Fact]
    public async Task Concurrent_identical_statements_run_once()
    {
        var runner = CreateRunner();

        var tasks = Enumerable.Range(0, 5).Select(_ => runner.ExecuteAsync("SELECT 1")).ToArray();
        _inner.Release();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, _inner.Calls);
        Assert.All(results, r => Assert.Same(results[0], r));
    }

    [Fact]
    public async Task Different_statements_parameters_and_work_groups_run_separately()
    {
        var runner = CreateRunner();

        var tasks = new[]
        {
            runner.ExecuteAsync("SELECT 1"),
            runner.ExecuteAsync("SELECT 2"),
            runner.ExecuteAsync(new AthenaStatement("SELECT ?", ["1"])),
            runner.ExecuteAsync(new AthenaStatement("SELECT ?", ["2"])),
            runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { WorkGroup = "reports" })
        };
        _inner.Release();
        await Task.WhenAll(tasks);

        Assert.Equal(5, _inner.Calls);
    }

    [Fact]
    public async Task Sequential_statements_are_not_cached_by_default()
    {
        var runner = CreateRunner();
        _inner.Release();

        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(2, _inner.Calls);
    }

    [Fact]
    public async Task Results_are_cached_for_the_configured_time()
    {
        _options.CacheDuration = TimeSpan.FromMilliseconds(150);
        var runner = CreateRunner();
        _inner.Release();

        var first = await runner.ExecuteAsync("SELECT 1");
        var second = await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(1, _inner.Calls);
        Assert.False(first.FromCache);
        Assert.True(second.FromCache);

        await Task.Delay(250);
        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(2, _inner.Calls);
    }

    [Fact]
    public async Task Cache_evicts_the_oldest_entries()
    {
        _options.CacheDuration = TimeSpan.FromMinutes(1);
        _options.CacheMaxEntries = 2;
        var runner = CreateRunner();
        _inner.Release();

        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 2");
        await runner.ExecuteAsync("SELECT 3");
        await runner.ExecuteAsync("SELECT 3");
        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(4, _inner.Calls);
    }

    [Fact]
    public async Task Failures_are_not_cached()
    {
        _options.CacheDuration = TimeSpan.FromMinutes(1);
        _inner.Fail = true;
        var runner = CreateRunner();
        _inner.Release();

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.ExecuteAsync("SELECT 1"));
        _inner.Fail = false;
        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(2, _inner.Calls);
    }

    [Fact]
    public async Task One_cancelled_waiter_does_not_cancel_the_others()
    {
        var runner = CreateRunner();
        using var cts = new CancellationTokenSource();

        var cancelled = runner.ExecuteAsync("SELECT 1", cts.Token);
        var waiting = runner.ExecuteAsync("SELECT 1");

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(_inner.Cancelled);

        _inner.Release();
        await waiting;

        Assert.Equal(1, _inner.Calls);
    }

    [Fact]
    public async Task The_query_is_cancelled_when_every_waiter_is_gone()
    {
        var runner = CreateRunner();
        using var cts = new CancellationTokenSource();

        var first = runner.ExecuteAsync("SELECT 1", cts.Token);
        var second = runner.ExecuteAsync("SELECT 1", cts.Token);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        await _inner.WaitForCancellationAsync();
        Assert.True(_inner.Cancelled);
    }

    private CachingAthenaQueryRunner CreateRunner() => new(_inner, Options.Create(_options));

    private sealed class SlowRunner : IAthenaQueryRunner
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => _calls;

        public bool Fail { get; set; }

        public bool Cancelled => _cancelled.Task.IsCompleted;

        public void Release() => _gate.TrySetResult();

        public Task WaitForCancellationAsync() => _cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            await using var registration = cancellationToken.Register(() => _cancelled.TrySetResult());
            await _gate.Task.WaitAsync(cancellationToken);

            if (Fail)
            {
                throw new InvalidOperationException("boom");
            }

            return new AthenaResultSet(["a"], [[statement.Sql]]);
        }
    }
}

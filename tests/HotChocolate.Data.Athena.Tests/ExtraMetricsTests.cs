using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Polly;
using Polly.Retry;

namespace HotChocolate.Data.Athena.Tests;

// OBS-06: the cache, the single-flight, the retries, the throttling, the queue, the size of the result and the polls are counted
public class ExtraMetricsTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private int _started;

    private readonly AthenaOptions _options = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2),
        RetryDelay = TimeSpan.FromMilliseconds(1),
        MaxRetries = 0
    };

    public ExtraMetricsTests()
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new StartQueryExecutionResponse { QueryExecutionId = $"q-{Interlocked.Increment(ref _started)}" });
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
    }

    // ---- the outcome of a query that was cancelled

    [Fact]
    public async Task A_query_the_caller_cancels_while_it_runs_is_counted_as_cancelled()
    {
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.RUNNING);
        using var caller = new CancellationTokenSource();

        var running = Runner().ExecuteAsync("SELECT 1", caller.Token);
        await WaitUntilAsync(() => probe.Sum("athena.polls") >= 1);

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        Assert.Equal(["cancelled"], probe.Of("athena.queries").Select(m => m.Tags["outcome"]));
        Assert.Single(probe.Of("athena.query.duration"));
    }

    [Fact]
    public async Task A_query_the_caller_cancels_in_the_queue_is_counted_as_cancelled_and_waited_without_a_place()
    {
        _options.MaxConcurrentQueries = 1;
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.RUNNING);
        using var holder = new CancellationTokenSource();
        using var waiter = new CancellationTokenSource();
        var runner = Runner();

        var first = runner.ExecuteAsync("SELECT 1", holder.Token);
        await WaitUntilAsync(() => probe.Sum("athena.polls") >= 1);
        var second = runner.ExecuteAsync("SELECT 2", waiter.Token);
        await WaitUntilAsync(() => probe.Sum("athena.queries.waiting") >= 1);

        await waiter.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        Assert.Equal(["cancelled"], probe.Of("athena.queries").Select(m => m.Tags["outcome"]));
        Assert.Equal([true, false], probe.Of("athena.queue.duration").Select(m => m.Tags["entered"]));

        await holder.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    [Fact]
    public async Task A_query_that_ran_out_of_its_total_time_is_failed_and_not_cancelled()
    {
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.RUNNING);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => Runner().ExecuteAsync(new AthenaStatement("SELECT 1", []) { Timeout = TimeSpan.FromMilliseconds(100) }));

        Assert.Equal(AthenaErrorCodes.QueryTimeout, exception.Errors[0].Code);
        Assert.Equal(["failed"], probe.Of("athena.queries").Select(m => m.Tags["outcome"]));
    }

    [Fact]
    public async Task A_query_that_ran_out_of_its_total_time_in_the_queue_is_failed_and_not_cancelled()
    {
        _options.MaxConcurrentQueries = 1;
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.RUNNING);
        using var holder = new CancellationTokenSource();
        var runner = Runner();

        var first = runner.ExecuteAsync("SELECT 1", holder.Token);
        await WaitUntilAsync(() => probe.Sum("athena.polls") >= 1);

        await Assert.ThrowsAnyAsync<GraphQLException>(
            () => runner.ExecuteAsync(new AthenaStatement("SELECT 2", []) { Timeout = TimeSpan.FromMilliseconds(100) }));

        Assert.Equal(["failed"], probe.Of("athena.queries").Select(m => m.Tags["outcome"]));
        Assert.Equal([true, false], probe.Of("athena.queue.duration").Select(m => m.Tags["entered"]));

        await holder.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    [Fact]
    public async Task A_query_that_succeeded_is_not_counted_as_cancelled()
    {
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.SUCCEEDED);

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal(["succeeded"], probe.Of("athena.queries").Select(m => m.Tags["outcome"]));
    }

    // ---- the queue

    [Fact]
    public async Task The_time_in_the_queue_is_measured_for_every_query()
    {
        _options.MaxConcurrentQueries = 1;
        using var probe = MetricsProbe.Start();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Status(release.Task.IsCompleted ? QueryExecutionState.SUCCEEDED : QueryExecutionState.RUNNING)));
        var runner = Runner();

        var first = runner.ExecuteAsync("SELECT 1");
        await WaitUntilAsync(() => probe.Sum("athena.polls") >= 1);
        var second = runner.ExecuteAsync("SELECT 2");
        await WaitUntilAsync(() => probe.Sum("athena.queries.waiting") >= 1);

        // It waits at least as long as the first one is held.
        await Task.Delay(200);
        release.SetResult();
        await Task.WhenAll(first, second);

        var waited = probe.Of("athena.queue.duration");

        Assert.Equal(2, waited.Count);
        Assert.All(waited, m => Assert.Equal(true, m.Tags["entered"]));
        Assert.True(waited.Max(m => m.Value) >= 150, string.Join(", ", waited.Select(m => m.Value)));
    }

    [Fact]
    public async Task A_query_the_queue_refuses_is_measured_as_one_that_did_not_get_a_place()
    {
        _options.MaxConcurrentQueries = 1;
        _options.QueueTimeout = TimeSpan.FromMilliseconds(100);
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.RUNNING);
        using var holder = new CancellationTokenSource();
        var runner = Runner();

        var first = runner.ExecuteAsync("SELECT 1", holder.Token);
        await WaitUntilAsync(() => probe.Sum("athena.polls") >= 1);

        var busy = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 2"));

        Assert.Equal(AthenaErrorCodes.Busy, busy.Errors[0].Code);
        Assert.Equal([true, false], probe.Of("athena.queue.duration").Select(m => m.Tags["entered"]));
        Assert.Empty(probe.Of("athena.queries"));

        await holder.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    // ---- the size of the result

    [Fact]
    public async Task The_rows_and_the_memory_of_a_result_are_measured()
    {
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.SUCCEEDED);
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(Results(["id", "name"], ["1", "one"], ["22", null], ["333", "three"]));

        var result = await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal(3, result.Rows.Count);
        Assert.Equal([3d], probe.Of("athena.result.rows").Select(m => m.Value));
        // Two bytes a character: the names of the columns (6 characters) and the values (14).
        Assert.Equal([40d], probe.Of("athena.result.bytes").Select(m => m.Value));
    }

    [Fact]
    public async Task A_result_that_was_not_read_is_not_measured()
    {
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.SUCCEEDED);

        await Runner().StartAsync("SELECT 1");

        Assert.Empty(probe.Of("athena.result.rows"));
        Assert.Empty(probe.Of("athena.result.bytes"));
    }

    [Fact]
    public async Task A_result_served_from_the_cache_is_not_measured_again()
    {
        _options.CacheDuration = TimeSpan.FromMinutes(1);
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.SUCCEEDED);
        var runner = new CachingAthenaQueryRunner(new AthenaQueryRunner(_athena, Options.Create(_options)), Options.Create(_options), _clock);

        await runner.ExecuteAsync("SELECT 1");
        var again = await runner.ExecuteAsync("SELECT 1");

        Assert.True(again.FromCache);
        Assert.Single(probe.Of("athena.result.rows"));
        Assert.Single(probe.Of("athena.result.bytes"));
        Assert.Single(probe.Of("athena.queries"));
    }

    [Fact]
    public async Task Statements_that_join_a_run_do_not_count_as_queries_of_their_own()
    {
        _options.CacheDuration = TimeSpan.FromMinutes(1);
        using var probe = MetricsProbe.Start();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Status(release.Task.IsCompleted ? QueryExecutionState.SUCCEEDED : QueryExecutionState.RUNNING)));
        var runner = new CachingAthenaQueryRunner(new AthenaQueryRunner(_athena, Options.Create(_options)), Options.Create(_options), _clock);

        var all = Enumerable.Range(0, 3).Select(_ => runner.ExecuteAsync("SELECT 1")).ToArray();
        await WaitUntilAsync(() => probe.Sum("athena.flight.joined") >= 2);
        release.SetResult();
        await Task.WhenAll(all);

        Assert.Single(probe.Of("athena.queries"));
        Assert.Single(probe.Of("athena.query.duration"));
        Assert.Single(probe.Of("athena.result.rows"));
    }

    [Fact]
    public async Task A_result_of_a_query_that_failed_is_not_measured()
    {
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.FAILED);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"));

        Assert.Empty(probe.Of("athena.result.rows"));
    }

    // ---- the polls and the restarts

    [Fact]
    public async Task Every_ask_for_the_state_of_a_running_query_is_a_poll()
    {
        using var probe = MetricsProbe.Start();
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Status(QueryExecutionState.RUNNING), Status(QueryExecutionState.RUNNING), Status(QueryExecutionState.SUCCEEDED));

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal(3, probe.Sum("athena.polls"));
    }

    [Fact]
    public async Task The_shared_poll_of_many_queries_counts_a_poll_for_every_query()
    {
        _options.BatchStatusPolling = true;
        _options.StatusPollBatchWindow = TimeSpan.FromMilliseconds(1);
        using var probe = MetricsProbe.Start();
        _athena.BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new BatchGetQueryExecutionResponse
            {
                QueryExecutions = [.. call.Arg<BatchGetQueryExecutionRequest>().QueryExecutionIds.Select(id =>
                {
                    var execution = Status(QueryExecutionState.SUCCEEDED).QueryExecution;
                    execution.QueryExecutionId = id;

                    return execution;
                })]
            });

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal(1, probe.Sum("athena.polls"));
    }

    [Fact]
    public async Task Every_restart_of_a_query_that_failed_with_a_retryable_error_is_counted()
    {
        _options.MaxRetries = 2;
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.FAILED, retryable: true);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"));

        Assert.Equal(2, probe.Sum("athena.query.retries"));
    }

    [Fact]
    public async Task A_failure_that_is_not_retryable_is_not_a_restart()
    {
        _options.MaxRetries = 2;
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.FAILED, retryable: false);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"));

        Assert.Empty(probe.Of("athena.query.retries"));
    }

    // ---- the throttling

    [Fact]
    public async Task Every_throttled_call_is_counted_by_its_kind()
    {
        _options.MaxRetries = 3;
        using var probe = MetricsProbe.Start();
        var starts = 0;
        var polls = 0;
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref starts) <= 2
                ? throw Throttling()
                : Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = "q-1" }));
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref polls) <= 1
                ? throw Throttling()
                : Task.FromResult(Status(QueryExecutionState.SUCCEEDED)));

        await Runner().ExecuteAsync("SELECT 1");

        var throttled = probe.Of("athena.api.throttled");

        Assert.Equal(3, throttled.Count);
        Assert.Equal(2, throttled.Count(m => (string?)m.Tags["call"] == "start"));
        Assert.Equal(1, throttled.Count(m => (string?)m.Tags["call"] == "status"));
    }

    [Fact]
    public async Task A_call_that_gave_up_is_counted_once_more_than_it_was_repeated()
    {
        _options.MaxRetries = 2;
        using var probe = MetricsProbe.Start();
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns<StartQueryExecutionResponse>(_ => throw Throttling());

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.Throttled, exception.Errors[0].Code);
        Assert.Equal(3, probe.Sum("athena.api.throttled"));
    }

    [Fact]
    public async Task The_attempts_of_a_policy_of_the_application_are_counted_one_by_one()
    {
        using var probe = MetricsProbe.Start();
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns<StartQueryExecutionResponse>(_ => throw Throttling());
        var policy = new ServiceCollection()
            .AddAthenaResilience(p => p.AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = 2,
                Delay = TimeSpan.Zero,
                ShouldHandle = new PredicateBuilder().Handle<AmazonAthenaException>()
            }))
            .BuildServiceProvider()
            .GetRequiredService<IAthenaCallPolicy>();

        await Assert.ThrowsAnyAsync<GraphQLException>(
            () => new AthenaQueryRunner(_athena, Options.Create(_options), callPolicy: policy).ExecuteAsync("SELECT 1"));

        // Three attempts: the last answer of the pipeline is not a call.
        Assert.Equal(3, probe.Sum("athena.api.throttled"));
    }

    [Fact]
    public async Task A_call_the_gateway_held_back_itself_is_not_throttling_of_Athena()
    {
        _options.ApiRateLimits.Start = new AthenaApiRate { CallsPerSecond = 50, Burst = 1 };
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.SUCCEEDED);
        var runner = Runner().WithStoppedRateClock(_options.ApiRateLimits);

        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 2");

        // The second start waited for its place, and that is not the throttling of Athena.
        Assert.Equal(1, probe.Sum("athena.api.rate_limited"));
        Assert.Empty(probe.Of("athena.api.throttled"));
    }

    // ---- the cache of the gateway

    [Fact]
    public async Task A_result_the_cache_could_have_answered_but_did_not_is_a_miss_and_the_next_one_is_a_hit()
    {
        using var probe = MetricsProbe.Start();
        var runner = Cache(new CountingRunner(), new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) });

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(1, probe.Sum("athena.cache.misses"));
        Assert.Empty(probe.Of("athena.cache.hits"));

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(1, probe.Sum("athena.cache.misses"));
        var hit = Assert.Single(probe.Of("athena.cache.hits"));
        Assert.Equal("memory", hit.Tags["source"]);
        Assert.Equal(false, hit.Tags["stale"]);
    }

    [Fact]
    public async Task A_result_served_after_its_term_is_a_stale_hit()
    {
        using var probe = MetricsProbe.Start();
        var runner = Cache(new CountingRunner(), new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) });
        var statement = new AthenaStatement("SELECT 1", []) { StaleWhileRevalidate = TimeSpan.FromMinutes(2) };

        await runner.ExecuteAsync(statement);
        _clock.Now += TimeSpan.FromSeconds(90);
        await runner.ExecuteAsync(statement);

        var hit = Assert.Single(probe.Of("athena.cache.hits"));
        Assert.Equal(true, hit.Tags["stale"]);
        Assert.Equal(1, probe.Sum("athena.cache.misses"));
    }

    [Fact]
    public async Task A_statement_that_is_not_cached_is_neither_a_hit_nor_a_miss()
    {
        using var probe = MetricsProbe.Start();
        var inner = new CountingRunner();
        var runner = Cache(inner, new AthenaOptions { CacheDuration = TimeSpan.Zero });

        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(2, inner.Calls);
        Assert.Empty(probe.Of("athena.cache.hits"));
        Assert.Empty(probe.Of("athena.cache.misses"));
    }

    [Fact]
    public async Task A_statement_that_cannot_change_is_kept_without_a_term_and_counted_too()
    {
        using var probe = MetricsProbe.Start();
        var runner = Cache(new CountingRunner(), new AthenaOptions { CacheDuration = TimeSpan.Zero });
        var statement = new AthenaStatement("SELECT 1", []) { Immutable = true };

        await runner.ExecuteAsync(statement);
        await runner.ExecuteAsync(statement);

        Assert.Equal(1, probe.Sum("athena.cache.misses"));
        Assert.Equal("memory", Assert.Single(probe.Of("athena.cache.hits")).Tags["source"]);
    }

    [Fact]
    public async Task A_refresh_of_an_expired_result_is_not_a_miss()
    {
        using var probe = MetricsProbe.Start();
        var inner = new CountingRunner();
        var runner = Cache(inner, new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) });

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Revalidating = true });

        Assert.Equal(1, inner.Calls);
        Assert.Empty(probe.Of("athena.cache.misses"));
        Assert.Empty(probe.Of("athena.cache.hits"));
    }

    [Fact]
    public async Task A_statement_that_joins_the_run_of_an_equal_one_is_counted_as_joined_and_is_no_miss()
    {
        using var probe = MetricsProbe.Start();
        var inner = new CountingRunner { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var runner = Cache(inner, new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) });

        var all = Enumerable.Range(0, 3).Select(_ => runner.ExecuteAsync("SELECT 1")).ToArray();
        await WaitUntilAsync(() => probe.Sum("athena.flight.joined") >= 2);
        inner.Gate.SetResult();
        await Task.WhenAll(all);

        Assert.Equal(1, inner.Calls);
        Assert.Equal(2, probe.Sum("athena.flight.joined"));
        Assert.Equal(1, probe.Sum("athena.cache.misses"));
        Assert.Empty(probe.Of("athena.cache.hits"));
    }

    [Fact]
    public async Task A_result_another_instance_stored_is_a_shared_hit()
    {
        using var probe = MetricsProbe.Start();
        var shared = new DistributedCacheTests.FakeDistributedCache(_clock);
        var options = new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) };
        var first = Cache(new CountingRunner(), options, store: new DistributedAthenaResultStore(shared, Options.Create(options)));
        var second = Cache(new CountingRunner(), options, store: new DistributedAthenaResultStore(shared, Options.Create(options)));

        await first.ExecuteAsync("SELECT 1");
        await second.ExecuteAsync("SELECT 1");

        var hit = Assert.Single(probe.Of("athena.cache.hits"));
        Assert.Equal("shared", hit.Tags["source"]);
        Assert.Equal(false, hit.Tags["stale"]);
        // Only the first instance asked Athena.
        Assert.Equal(1, probe.Sum("athena.cache.misses"));
    }

    [Fact]
    public async Task A_result_read_from_the_query_of_another_instance_is_a_hit_of_the_index()
    {
        using var probe = MetricsProbe.Start();
        var index = new DistributedCacheTests.FakeDistributedCache(_clock);
        var options = new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) };
        var first = Cache(new StoredRunner(), options, index: new DistributedAthenaExecutionIndex(index, Options.Create(options)));
        var second = Cache(new StoredRunner(), options, index: new DistributedAthenaExecutionIndex(index, Options.Create(options)));

        await first.ExecuteAsync("SELECT 1");
        await second.ExecuteAsync("SELECT 1");

        var hit = Assert.Single(probe.Of("athena.cache.hits"));
        Assert.Equal("index", hit.Tags["source"]);
        Assert.Equal(1, probe.Sum("athena.cache.misses"));
    }

    // ---- helpers

    private AthenaQueryRunner Runner() => new(_athena, Options.Create(_options));

    private CachingAthenaQueryRunner Cache(
        IAthenaQueryRunner inner,
        AthenaOptions options,
        IAthenaResultStore? store = null,
        IAthenaExecutionIndex? index = null)
        => new(inner, Options.Create(options), _clock, null, null, store, index);

    private void State(QueryExecutionState state, bool? retryable = null)
        => _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Status(state, retryable));

    private static GetQueryExecutionResponse Status(QueryExecutionState state, bool? retryable = null)
        => new()
        {
            QueryExecution = new QueryExecution
            {
                Status = new QueryExecutionStatus
                {
                    State = state,
                    StateChangeReason = "INTERNAL_ERROR",
                    AthenaError = retryable is null ? null : new AthenaError { Retryable = retryable }
                },
                Statistics = new QueryExecutionStatistics()
            }
        };

    private static AmazonAthenaException Throttling() => new("Rate exceeded") { ErrorCode = "ThrottlingException" };

    private static GetQueryResultsResponse Results(string[] columns, params string?[][] rows)
        => new()
        {
            ResultSet = new ResultSet
            {
                ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [.. columns.Select(c => new ColumnInfo { Name = c })] },
                Rows =
                [
                    // Athena sends the names of the columns as the first row.
                    new Row { Data = [.. columns.Select(c => new Datum { VarCharValue = c })] },
                    .. rows.Select(row => new Row { Data = [.. row.Select(v => new Datum { VarCharValue = v })] })
                ]
            }
        };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(30);

        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The condition did not come true in 30 seconds.");
            await Task.Delay(5);
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private class CountingRunner : IAthenaQueryRunner
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public TaskCompletionSource? Gate { get; init; }

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            if (Gate is not null)
            {
                await Gate.Task;
            }

            return new AthenaResultSet(["a"], [["1"]], new AthenaQueryStatistics("q-1", 1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false));
        }
    }

    // A runner whose queries hold their rows, as the index of the instances needs.
    private sealed class StoredRunner : CountingRunner, IAthenaStoredResultRunner
    {
        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<AthenaResultPage> ReadAsync(string queryExecutionId, string? pageToken, int maxRows, string? principal = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaResultPage(new AthenaResultSet(["a"], [["1"]]), null));
    }
}

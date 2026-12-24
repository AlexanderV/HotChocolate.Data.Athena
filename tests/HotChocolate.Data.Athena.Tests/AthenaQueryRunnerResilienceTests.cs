using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

public class AthenaQueryRunnerResilienceTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly List<StartQueryExecutionRequest> _starts = [];
    private readonly ListLogger _logger = new();

    private readonly AthenaOptions _options = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2),
        RetryDelay = TimeSpan.FromMilliseconds(1)
    };

    public AthenaQueryRunnerResilienceTests()
    {
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
    }

    [Fact]
    public async Task Retries_a_throttled_start_with_the_same_token()
    {
        SetStarts(Throttled, Throttled, Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner().ExecuteAsync("SELECT 1");

        Assert.Equal(3, _starts.Count);
        Assert.Single(_starts.Select(s => s.ClientRequestToken).Distinct());
        Assert.True(_starts[0].ClientRequestToken.Length >= 32);
    }

    [Fact]
    public async Task Gives_up_when_throttling_does_not_stop()
    {
        _options.MaxRetries = 2;
        SetStarts(Throttled);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.Throttled, exception.Errors[0].Code);
        Assert.Equal(3, _starts.Count);
    }

    [Fact]
    public async Task Retries_a_throttled_status_poll()
    {
        SetStarts(Started("q-1"));
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => throw new AmazonAthenaException("Rate exceeded") { ErrorCode = "ThrottlingException" },
                _ => Task.FromResult(Status(QueryExecutionState.SUCCEEDED)));

        await CreateRunner().ExecuteAsync("SELECT 1");

        Assert.Single(_starts);
    }

    [Fact]
    public async Task Restarts_a_query_that_failed_with_a_retryable_error()
    {
        SetStarts(Started("q-1"), Started("q-2"));
        SetStates(
            Status(QueryExecutionState.FAILED, retryable: true),
            Status(QueryExecutionState.SUCCEEDED));

        var result = await CreateRunner().ExecuteAsync("SELECT 1");

        Assert.Equal("q-2", result.Statistics!.QueryExecutionId);
        Assert.Equal(2, _starts.Count);
        Assert.Equal(2, _starts.Select(s => s.ClientRequestToken).Distinct().Count());
    }

    [Fact]
    public async Task Does_not_restart_a_query_that_failed_for_good()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.FAILED, retryable: false));

        await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Single(_starts);
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("q-1"));
    }

    [Fact]
    public async Task Limits_the_number_of_concurrent_queries()
    {
        _options.MaxConcurrentQueries = 2;
        var running = 0;
        var maxRunning = 0;
        // The queries end when the test says so, not after a while the others may not start within.
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref maxRunning, now);
                return Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = "q" });
            });
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await finish.Task;
                Interlocked.Decrement(ref running);
                return Status(QueryExecutionState.SUCCEEDED);
            });

        var runner = CreateRunner();
        var queries = Enumerable.Range(0, 8).Select(_ => runner.ExecuteAsync("SELECT 1")).ToArray();

        // Every query that may start has started, the others wait for a place.
        await WaitUntilAsync(() => Volatile.Read(ref running) >= 2);
        finish.SetResult();
        await Task.WhenAll(queries);

        Assert.Equal(2, maxRunning);
    }

    [Fact]
    public async Task Returns_and_logs_the_statistics()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        var result = await CreateRunner().ExecuteAsync("SELECT 1");

        var statistics = result.Statistics!;
        Assert.Equal("q-1", statistics.QueryExecutionId);
        Assert.Equal(1_048_576, statistics.DataScannedInBytes);
        Assert.Equal(TimeSpan.FromMilliseconds(800), statistics.EngineExecutionTime);
        Assert.Equal(TimeSpan.FromMilliseconds(150), statistics.QueueTime);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), statistics.TotalExecutionTime);
        Assert.True(statistics.ReusedPreviousResult);

        Assert.Contains(
            _logger.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("q-1") && e.Message.Contains("1048576"));
    }

    [Fact]
    public async Task Asks_for_result_reuse_when_configured()
    {
        _options.ResultReuseMaxAge = TimeSpan.FromMinutes(10);
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner().ExecuteAsync("SELECT 1");

        var reuse = _starts[0].ResultReuseConfiguration.ResultReuseByAgeConfiguration;
        Assert.True(reuse.Enabled);
        Assert.Equal(10, reuse.MaxAgeInMinutes);
    }

    [Fact]
    public async Task Does_not_ask_for_result_reuse_by_default()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner().ExecuteAsync("SELECT 1");

        Assert.Null(_starts[0].ResultReuseConfiguration);
    }

    // ---- BUG-12: one deadline for the queue, the restarts and the run

    [Fact]
    public async Task The_total_timeout_covers_restarts()
    {
        _options.MaxRetries = 1000;
        // Long enough for the first query to start on a slow machine.
        _options.TotalTimeout = TimeSpan.FromSeconds(2);
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.FAILED, retryable: true));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.QueryTimeout, exception.Errors[0].Code);
        Assert.Contains("waiting and retries included", exception.Errors[0].Message);
        Assert.InRange(_starts.Count, 1, 999);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task The_total_timeout_stops_the_running_query()
    {
        // The query has to be running when the time is up: a slow machine takes a while to start it.
        _options.TotalTimeout = TimeSpan.FromSeconds(2);
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.RUNNING));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.QueryTimeout, exception.Errors[0].Code);
        await _athena.Received(1).StopQueryExecutionAsync(
            Arg.Is<StopQueryExecutionRequest>(r => r.QueryExecutionId == "q-1"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_total_timeout_covers_the_wait_for_a_free_slot()
    {
        _options.MaxConcurrentQueries = 1;
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.RUNNING));

        var runner = CreateRunner();
        using var first = new CancellationTokenSource();
        var running = runner.ExecuteAsync("SELECT 1", first.Token);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => runner.ExecuteAsync(new AthenaStatement("SELECT 2", []) { Timeout = TimeSpan.FromMilliseconds(60) }));

        Assert.Equal(AthenaErrorCodes.QueryTimeout, exception.Errors[0].Code);
        Assert.Single(_starts);

        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task The_timeout_of_the_statement_replaces_the_one_of_the_gateway()
    {
        _options.TotalTimeout = TimeSpan.FromMinutes(1);
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.RUNNING));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => CreateRunner().ExecuteAsync(new AthenaStatement("SELECT 1", []) { Timeout = TimeSpan.FromMilliseconds(60) }));

        Assert.Equal(AthenaErrorCodes.QueryTimeout, exception.Errors[0].Code);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), watch.Elapsed.ToString());
    }

    // API-20: a narrower layer may raise a limit as well as lower it.
    [Theory]
    [InlineData(60_000)]
    [InlineData(-1)]
    public async Task A_statement_may_take_longer_than_the_gateway_allows_by_default(int statement)
    {
        _options.TotalTimeout = TimeSpan.FromMilliseconds(60);
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.RUNNING));

        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));

        // It is the caller who gives up, not the deadline of the gateway.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateRunner().ExecuteAsync(
            new AthenaStatement("SELECT 1", []) { Timeout = TimeSpan.FromMilliseconds(statement) },
            caller.Token));
    }

    [Fact]
    public async Task A_cancelled_caller_is_not_reported_as_a_timeout()
    {
        _options.TotalTimeout = TimeSpan.FromMinutes(1);
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.RUNNING));

        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateRunner().ExecuteAsync("SELECT 1", caller.Token));
    }

    // ---- BUG-27: a synchronous dispose stops the running queries too

    [Fact]
    public async Task Dispose_stops_the_running_queries()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.RUNNING));

        var runner = CreateRunner();
        using var caller = new CancellationTokenSource();
        var running = runner.ExecuteAsync("SELECT 1", caller.Token);

        await WaitUntilAsync(() => _athena.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAmazonAthena.GetQueryExecutionAsync)));

        runner.Dispose();

        await _athena.Received().StopQueryExecutionAsync(
            Arg.Is<StopQueryExecutionRequest>(r => r.QueryExecutionId == "q-1"),
            Arg.Any<CancellationToken>());

        caller.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => running);
    }

    // ---- BUG-29: the queue never holds more than its limit

    [Fact]
    public async Task The_queue_limit_holds_under_a_burst()
    {
        _options.MaxConcurrentQueries = 1;
        _options.MaxQueuedQueries = 2;
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.RUNNING));

        for (var round = 0; round < 20; round++)
        {
            var runner = CreateRunner();
            using var caller = new CancellationTokenSource();
            var blocker = runner.ExecuteAsync("SELECT 0", caller.Token);

            await WaitUntilAsync(() => _starts.Count > 0);

            // Awaited, not waited for: 64 blocked threads would starve the thread pool of the other tests.
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = 0;
            var burst = Enumerable.Range(0, 64)
                .Select(_ => Task.Run(async () =>
                {
                    await start.Task;

                    try
                    {
                        var query = runner.ExecuteAsync("SELECT 1", caller.Token);
                        Interlocked.Increment(ref entered);
                        await query;
                        return false;
                    }
                    catch (GraphQLException)
                    {
                        // Rejected at once: the queue was full.
                        return false;
                    }
                    catch (OperationCanceledException)
                    {
                        // It was waiting in the queue until the test ended.
                        return true;
                    }
                }))
                .ToArray();

            start.SetResult();

            // On a busy machine the thread pool starts the callers slowly; one that only starts after the
            // cancellation would be counted as if it had waited in the queue.
            await WaitUntilAsync(() => Volatile.Read(ref entered) == 64);
            await Task.Delay(50);
            caller.Cancel();

            var queued = (await Task.WhenAll(burst)).Count(waited => waited);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocker);

            Assert.InRange(queued, 0, 2);
            _starts.Clear();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private AthenaQueryRunner CreateRunner() => new(_athena, Options.Create(_options), _logger);

    private static Task<StartQueryExecutionResponse> Throttled()
        => throw new TooManyRequestsException("Too many queries");

    private static Func<Task<StartQueryExecutionResponse>> Started(string id)
        => () => Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = id });

    // The last response repeats.
    private void SetStarts(params Func<Task<StartQueryExecutionResponse>>[] responses)
    {
        var index = 0;

        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _starts.Add(call.Arg<StartQueryExecutionRequest>());
                return responses[Math.Min(index++, responses.Length - 1)]();
            });
    }

    private void SetStates(params GetQueryExecutionResponse[] responses)
        => _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(responses[0], responses[1..]);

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
                Statistics = new QueryExecutionStatistics
                {
                    DataScannedInBytes = 1_048_576,
                    EngineExecutionTimeInMillis = 800,
                    QueryQueueTimeInMillis = 150,
                    TotalExecutionTimeInMillis = 1000,
                    ResultReuseInformation = new ResultReuseInformation { ReusedPreviousResult = true }
                }
            }
        };

    private static void InterlockedMax(ref int target, int value)
    {
        int current;

        while (value > (current = Volatile.Read(ref target)))
        {
            Interlocked.CompareExchange(ref target, value, current);
        }
    }

    private sealed class ListLogger : ILogger<AthenaQueryRunner>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}

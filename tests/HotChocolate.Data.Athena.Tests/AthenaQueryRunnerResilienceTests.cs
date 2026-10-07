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

        var exception = await Assert.ThrowsAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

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

        await Assert.ThrowsAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Single(_starts);
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("q-1"));
    }

    [Fact]
    public async Task Limits_the_number_of_concurrent_queries()
    {
        _options.MaxConcurrentQueries = 2;
        var running = 0;
        var maxRunning = 0;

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
                await Task.Delay(20);
                Interlocked.Decrement(ref running);
                return Status(QueryExecutionState.SUCCEEDED);
            });

        var runner = CreateRunner();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => runner.ExecuteAsync("SELECT 1")));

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

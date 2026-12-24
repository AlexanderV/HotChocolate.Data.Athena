using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-09: the queries that wait at the same time ask for their state in one BatchGetQueryExecution call.
public class BatchStatusPollingTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly List<BatchGetQueryExecutionRequest> _batches = [];
    private int _started;

    private readonly AthenaOptions _options = new()
    {
        BatchStatusPolling = true,
        StatusPollBatchWindow = TimeSpan.FromMilliseconds(60),
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2),
        RetryDelay = TimeSpan.FromMilliseconds(1)
    };

    public BatchStatusPollingTests()
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new StartQueryExecutionResponse { QueryExecutionId = $"q-{Interlocked.Increment(ref _started)}" });
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
    }

    [Fact]
    public async Task Queries_that_wait_together_share_one_call()
    {
        // The five have to be waiting before the window of the first closes, also on a slow machine.
        _options.StatusPollBatchWindow = TimeSpan.FromSeconds(1);
        SetBatch(ids => ids.Select(id => Execution(id, QueryExecutionState.SUCCEEDED)).ToList());

        var runner = CreateRunner();
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => runner.ExecuteAsync("SELECT 1")));

        Assert.Equal(5, results.Select(r => r.Statistics!.QueryExecutionId).Distinct().Count());
        Assert.Single(_batches);
        Assert.Equal(5, _batches[0].QueryExecutionIds.Count);
        await _athena.DidNotReceive().GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_call_asks_for_at_most_50_queries()
    {
        _options.MaxConcurrentQueries = 200;
        SetBatch(ids => ids.Select(id => Execution(id, QueryExecutionState.SUCCEEDED)).ToList());

        var runner = CreateRunner();
        await Task.WhenAll(Enumerable.Range(0, 120).Select(_ => runner.ExecuteAsync("SELECT 1")));

        Assert.All(_batches, b => Assert.InRange(b.QueryExecutionIds.Count, 1, 50));
        Assert.Equal(120, _batches.Sum(b => b.QueryExecutionIds.Count));
    }

    [Fact]
    public async Task Every_query_gets_its_own_state()
    {
        SetBatch(ids => ids
            .Select(id => Execution(id, id == "q-2" ? QueryExecutionState.FAILED : QueryExecutionState.SUCCEEDED))
            .ToList());

        var runner = CreateRunner();
        var tasks = Enumerable.Range(0, 3).Select(_ => runner.ExecuteAsync("SELECT 1")).ToArray();
        await Task.WhenAll(tasks.Select(t => t.ContinueWith(_ => { })));

        var failed = tasks.Where(t => t.IsFaulted).ToArray();
        var exception = Assert.IsAssignableFrom<GraphQLException>(Assert.Single(failed).Exception!.InnerException);
        Assert.Equal(AthenaErrorCodes.QueryFailed, exception.Errors[0].Code);
        Assert.Equal(2, tasks.Count(t => t.IsCompletedSuccessfully));
    }

    [Fact]
    public async Task A_query_that_still_runs_is_asked_again()
    {
        var round = 0;
        SetBatch(ids => ids
            .Select(id => Execution(id, Interlocked.Increment(ref round) < 3 ? QueryExecutionState.RUNNING : QueryExecutionState.SUCCEEDED))
            .ToList());

        await CreateRunner().ExecuteAsync("SELECT 1");

        Assert.Equal(3, _batches.Count);
    }

    [Fact]
    public async Task A_state_that_was_not_processed_is_asked_for_again()
    {
        var calls = 0;
        _athena.BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<BatchGetQueryExecutionRequest>();
                _batches.Add(request);

                return Task.FromResult(Interlocked.Increment(ref calls) == 1
                    ? new BatchGetQueryExecutionResponse
                    {
                        UnprocessedQueryExecutionIds = request.QueryExecutionIds
                            .Select(id => new UnprocessedQueryExecutionId { QueryExecutionId = id, ErrorCode = "INTERNAL_FAILURE" })
                            .ToList()
                    }
                    : new BatchGetQueryExecutionResponse
                    {
                        QueryExecutions = request.QueryExecutionIds.Select(id => Execution(id, QueryExecutionState.SUCCEEDED)).ToList()
                    });
            });

        var result = await CreateRunner().ExecuteAsync("SELECT 1");

        Assert.Equal("q-1", result.Statistics!.QueryExecutionId);
        Assert.Equal(2, _batches.Count);
    }

    [Fact]
    public async Task A_query_that_cannot_be_read_fails_with_the_error_of_Athena()
    {
        _athena.BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new BatchGetQueryExecutionResponse
            {
                UnprocessedQueryExecutionIds = call.Arg<BatchGetQueryExecutionRequest>().QueryExecutionIds
                    .Select(id => new UnprocessedQueryExecutionId { QueryExecutionId = id, ErrorCode = "INVALID_REQUEST", ErrorMessage = "no such query" })
                    .ToList()
            });

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Errors[0].Code);
    }

    [Fact]
    public async Task A_throttled_call_is_repeated()
    {
        var calls = 0;
        _athena.BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _batches.Add(call.Arg<BatchGetQueryExecutionRequest>());

                return Interlocked.Increment(ref calls) == 1
                    ? throw new AmazonAthenaException("Rate exceeded") { ErrorCode = "ThrottlingException" }
                    : Task.FromResult(new BatchGetQueryExecutionResponse
                    {
                        QueryExecutions = call.Arg<BatchGetQueryExecutionRequest>().QueryExecutionIds
                            .Select(id => Execution(id, QueryExecutionState.SUCCEEDED))
                            .ToList()
                    });
            });

        await CreateRunner().ExecuteAsync("SELECT 1");

        Assert.Equal(2, _batches.Count);
    }

    [Fact]
    public async Task A_cancelled_query_is_stopped_and_does_not_hold_the_others()
    {
        SetBatch(ids => ids.Select(id => Execution(id, id == "q-1" ? QueryExecutionState.RUNNING : QueryExecutionState.SUCCEEDED)).ToList());

        var runner = CreateRunner();
        using var caller = new CancellationTokenSource();
        var cancelled = runner.ExecuteAsync("SELECT 1", caller.Token);
        await WaitUntilAsync(() => _started == 1);
        var other = runner.ExecuteAsync("SELECT 2");

        await other;
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await _athena.Received().StopQueryExecutionAsync(
            Arg.Is<StopQueryExecutionRequest>(r => r.QueryExecutionId == "q-1"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_query_timeout_still_applies()
    {
        _options.QueryTimeout = TimeSpan.FromMilliseconds(80);
        SetBatch(ids => ids.Select(id => Execution(id, QueryExecutionState.RUNNING)).ToList());

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.QueryTimeout, exception.Errors[0].Code);
    }

    [Fact]
    public async Task The_scan_budget_still_stops_a_running_query()
    {
        _options.MaxScannedBytesPerQuery = 100;
        SetBatch(ids => ids.Select(id => Execution(id, QueryExecutionState.RUNNING, scanned: 1_000)).ToList());

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, exception.Errors[0].Code);
    }

    [Fact]
    public async Task Queries_of_different_clients_are_not_mixed()
    {
        var other = Substitute.For<IAmazonAthena>();
        other.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "other-1" });
        other.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
        var otherBatches = new List<BatchGetQueryExecutionRequest>();
        other.BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                otherBatches.Add(call.Arg<BatchGetQueryExecutionRequest>());
                return new BatchGetQueryExecutionResponse
                {
                    QueryExecutions = call.Arg<BatchGetQueryExecutionRequest>().QueryExecutionIds
                        .Select(id => Execution(id, QueryExecutionState.SUCCEEDED))
                        .ToList()
                };
            });
        SetBatch(ids => ids.Select(id => Execution(id, QueryExecutionState.SUCCEEDED)).ToList());

        var runner = new AthenaQueryRunner(_athena, Options.Create(_options), NullLogger<AthenaQueryRunner>.Instance, new FixedClient(other));
        await Task.WhenAll(
            runner.ExecuteAsync("SELECT 1"),
            runner.ExecuteAsync(new AthenaStatement("SELECT 2", []) { Principal = "alice" }));

        Assert.Equal(["q-1"], _batches.SelectMany(b => b.QueryExecutionIds));
        Assert.Equal(["other-1"], otherBatches.SelectMany(b => b.QueryExecutionIds));
    }

    [Fact]
    public async Task Is_off_by_default()
    {
        var options = new AthenaOptions { PollInterval = TimeSpan.FromMilliseconds(1), MaxPollInterval = TimeSpan.FromMilliseconds(2) };
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse { QueryExecution = Execution("q-1", QueryExecutionState.SUCCEEDED) });

        await new AthenaQueryRunner(_athena, Options.Create(options)).ExecuteAsync("SELECT 1");

        await _athena.DidNotReceive().BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
        await _athena.Received(1).GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void A_negative_window_is_refused_when_the_host_starts()
    {
        var validator = new AthenaOptionsValidator();

        var result = validator.Validate(null, new AthenaOptions { StatusPollBatchWindow = TimeSpan.FromMilliseconds(-1) });

        Assert.True(result.Failed);
        Assert.Contains(nameof(AthenaOptions.StatusPollBatchWindow), string.Join(' ', result.Failures!));
    }

    private AthenaQueryRunner CreateRunner() => new(_athena, Options.Create(_options), NullLogger<AthenaQueryRunner>.Instance);

    private void SetBatch(Func<IEnumerable<string>, List<QueryExecution>> answer)
        => _athena.BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<BatchGetQueryExecutionRequest>();
                lock (_batches)
                {
                    _batches.Add(request);
                }

                return Task.FromResult(new BatchGetQueryExecutionResponse { QueryExecutions = answer(request.QueryExecutionIds) });
            });

    private static QueryExecution Execution(string id, QueryExecutionState state, long scanned = 1_024)
        => new()
        {
            QueryExecutionId = id,
            Status = new QueryExecutionStatus
            {
                State = state,
                StateChangeReason = "INTERNAL_ERROR",
                AthenaError = state == QueryExecutionState.FAILED ? new AthenaError { Retryable = false } : null
            },
            Statistics = new QueryExecutionStatistics { DataScannedInBytes = scanned }
        };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private sealed class FixedClient(IAmazonAthena client) : IAthenaClientFactory
    {
        public IAmazonAthena CreateClient(string principal) => client;
    }
}

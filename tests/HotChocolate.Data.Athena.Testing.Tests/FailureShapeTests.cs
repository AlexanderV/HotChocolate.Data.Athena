using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Data.Athena.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace HotChocolate.Data.Athena.Testing.Tests;

// The failures of the fake have to be the failures of the real runner: each one is compared with what the real runner gives for the
// same trouble, with the client of AWS replaced.
public class FailureShapeTests
{
    [Fact]
    public async Task Throttling_is_what_the_runner_gives_when_athena_throttles_beyond_the_retries()
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new TooManyRequestsException("Too many queries"));

        var real = await FailAsync(Runner(athena, o => o.MaxRetries = 0));

        AssertSame(AthenaFailures.Throttled(), real);
    }

    [Theory]
    [InlineData(2, 1, false)]
    [InlineData(2, 5, true)]
    [InlineData(3, null, null)]
    [InlineData(null, null, null)]
    public async Task A_failed_query_is_what_the_runner_gives_for_a_query_athena_ended_with_an_error(int? category, int? type, bool? retryable)
    {
        var athena = Finished(QueryExecutionState.FAILED, "SYNTAX_ERROR: line 1", category, type, retryable);

        var real = await FailAsync(Runner(athena, o => o.MaxRetries = 0));

        AssertSame(AthenaFailures.QueryFailed("SYNTAX_ERROR: line 1", category, type, retryable, "q-1"), real);
    }

    [Fact]
    public async Task A_failure_of_the_service_is_what_the_runner_gives_for_a_category_one_error()
    {
        var athena = Finished(QueryExecutionState.FAILED, "INTERNAL", category: 1, type: 0, retryable: true);

        var real = await FailAsync(Runner(athena, o => o.MaxRetries = 0));

        AssertSame(AthenaFailures.QueryFailed("INTERNAL", 1, 0, true, "q-1"), real);
        Assert.Equal(AthenaErrorCodes.ServiceError, real.Errors[0].Code);
    }

    [Fact]
    public async Task A_cancelled_query_is_what_the_runner_gives_for_a_query_that_was_stopped()
    {
        var athena = Finished(QueryExecutionState.CANCELLED, "USER_CANCELLED", category: null, type: null, retryable: null);

        var real = await FailAsync(Runner(athena));

        AssertSame(AthenaFailures.QueryCancelled("USER_CANCELLED", "q-1"), real);
    }

    [Fact]
    public async Task A_rejected_request_is_what_the_runner_gives_for_an_error_of_the_api()
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new AmazonAthenaException("User is not authorized") { ErrorCode = "AccessDeniedException" });

        var real = await FailAsync(Runner(athena));

        AssertSame(AthenaFailures.RequestFailed("AccessDeniedException", "User is not authorized"), real);
    }

    [Fact]
    public async Task A_rejected_request_without_a_code_is_what_the_runner_gives_for_an_error_without_one()
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new AmazonAthenaException("No way"));

        var real = await FailAsync(Runner(athena));

        AssertSame(AthenaFailures.RequestFailed(null, "No way"), real);
    }

    [Fact]
    public async Task A_timeout_is_what_the_runner_gives_for_a_query_that_runs_too_long()
    {
        var athena = Finished(QueryExecutionState.RUNNING, null, null, null, null);

        var real = await FailAsync(Runner(athena, o =>
        {
            o.QueryTimeout = TimeSpan.FromMilliseconds(50);
            o.PollInterval = TimeSpan.FromMilliseconds(100);
        }));

        AssertSame(AthenaFailures.QueryTimeout(TimeSpan.FromMilliseconds(50), "q-1"), real);
    }

    [Fact]
    public async Task A_query_over_its_scan_budget_is_what_the_runner_gives_for_a_query_that_scans_too_much()
    {
        var athena = Finished(QueryExecutionState.RUNNING, null, null, null, null, scanned: 9_000);

        var real = await FailAsync(Runner(athena, o => o.MaxScannedBytesPerQuery = 5_000));

        AssertSame(AthenaFailures.ScanBudgetExceeded(9_000, 5_000, "q-1"), real);
    }

    [Fact]
    public async Task A_result_that_is_too_large_is_what_the_runner_gives_for_rows_that_do_not_fit()
    {
        var athena = Finished(QueryExecutionState.SUCCEEDED, null, null, null, null, scanned: 7_000);
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse
            {
                ResultSet = new ResultSet
                {
                    Rows =
                    [
                        new Row { Data = [new Datum { VarCharValue = "col" }] },
                        new Row { Data = [new Datum { VarCharValue = new string('x', 5_000) }] }
                    ]
                }
            });

        var real = await FailAsync(Runner(athena, o => o.MaxResultBytes = 1_000));

        AssertSame(AthenaFailures.ResultTooLarge(1_000, 7_000, "q-1"), real);
    }

    [Fact]
    public async Task A_busy_gateway_is_what_the_runner_gives_when_the_queue_is_full()
    {
        var athena = Substitute.For<IAmazonAthena>();
        var gate = new TaskCompletionSource<StartQueryExecutionResponse>();
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>()).Returns(_ => gate.Task);
        var runner = Runner(athena, o =>
        {
            o.MaxConcurrentQueries = 1;
            o.MaxQueuedQueries = 0;
        });

        var running = runner.ExecuteAsync("SELECT 1");
        var real = await FailAsync(runner);
        gate.SetException(new InvalidOperationException("stop"));
        await Assert.ThrowsAnyAsync<Exception>(() => running);

        Assert.Equal(AthenaErrorCodes.Busy, real.Errors[0].Code);
        Assert.StartsWith("The gateway is busy, try again later.", real.Errors[0].Message);
        Assert.Equal(AthenaErrorCodes.Busy, AthenaFailures.Busy("The queue is full.").Errors[0].Code);
        Assert.StartsWith("The gateway is busy, try again later.", AthenaFailures.Busy("The queue is full.").Errors[0].Message);
        Assert.EndsWith("The queue is full.", AthenaFailures.Busy("The queue is full.").Errors[0].Message);
    }

    [Fact]
    public async Task An_open_circuit_is_what_the_runner_gives_after_the_failures_it_counts()
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new TooManyRequestsException("Too many queries"));
        var runner = Runner(athena, o =>
        {
            o.MaxRetries = 0;
            o.CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = 1, BreakDuration = TimeSpan.FromSeconds(30) };
        });

        await FailAsync(runner);
        var real = await FailAsync(runner);

        AssertSame(AthenaFailures.CircuitOpen(TimeSpan.FromSeconds(30)), real);
    }

    [Theory]
    [InlineData(0.1, 1)]
    [InlineData(29.2, 30)]
    [InlineData(30, 30)]
    public void An_open_circuit_says_the_seconds_it_still_lasts_rounded_up(double seconds, int expected)
    {
        var error = AthenaFailures.CircuitOpen(TimeSpan.FromSeconds(seconds)).Errors[0];

        Assert.Equal(expected, error.Extensions!["retryAfterSeconds"]);
    }

    [Fact]
    public void An_open_circuit_that_does_not_know_when_it_closes_has_no_hint()
    {
        Assert.DoesNotContain("retryAfterSeconds", AthenaFailures.CircuitOpen().Errors[0].Extensions!.Keys);
    }

    [Fact]
    public async Task A_query_that_is_too_long_is_what_the_runner_gives_for_a_statement_over_the_limit()
    {
        const string sql = "SELECT 1 FROM a_table_with_a_long_name";
        var runner = Runner(Substitute.For<IAmazonAthena>(), o => o.MaxQueryLength = 20);

        var real = await FailAsync(runner, sql);

        AssertSame(AthenaFailures.QueryTooLarge(System.Text.Encoding.UTF8.GetByteCount(sql), 20), real);
    }

    [Fact]
    public async Task A_total_timeout_is_what_the_runner_gives_when_waiting_and_retries_take_too_long()
    {
        var athena = Finished(QueryExecutionState.RUNNING, null, null, null, null);

        var real = await FailAsync(Runner(athena, o =>
        {
            o.TotalTimeout = TimeSpan.FromMilliseconds(50);
            o.PollInterval = TimeSpan.FromMilliseconds(500);
            o.MaxPollInterval = TimeSpan.FromMilliseconds(500);
        }));

        AssertSame(AthenaFailures.TotalTimeout(TimeSpan.FromMilliseconds(50)), real);
    }

    // ---- what is the same

    private static void AssertSame(GraphQLException fake, GraphQLException real)
    {
        Assert.Equal(real.GetType(), fake.GetType());

        var expected = fake.Errors[0];
        var actual = real.Errors[0];

        Assert.Equal(actual.Code, expected.Code);
        Assert.Equal(actual.Message, expected.Message);
        Assert.Equal(
            actual.Extensions?.Where(e => e.Key != "code").OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}") ?? [],
            expected.Extensions?.Where(e => e.Key != "code").OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}") ?? []);

        Assert.Equal(actual.Exception?.GetType(), expected.Exception?.GetType());

        if (actual.Exception is AthenaQueryException realException)
        {
            var fakeException = Assert.IsType<AthenaQueryException>(expected.Exception);

            Assert.Equal(realException.QueryExecutionId, fakeException.QueryExecutionId);
            Assert.Equal(realException.ErrorCategory, fakeException.ErrorCategory);
            Assert.Equal(realException.ErrorType, fakeException.ErrorType);
            Assert.Equal(realException.Retryable, fakeException.Retryable);
            Assert.Equal(realException.AwsErrorCode, fakeException.AwsErrorCode);
            Assert.Equal(realException.Message, fakeException.Message);
        }
    }

    private static async Task<GraphQLException> FailAsync(AthenaQueryRunner runner, string sql = "SELECT 1")
        => await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync(sql));

    private static AthenaQueryRunner Runner(IAmazonAthena athena, Action<AthenaOptions>? configure = null)
    {
        var options = new AthenaOptions { PollInterval = TimeSpan.FromMilliseconds(1), MaxPollInterval = TimeSpan.FromMilliseconds(2), RetryDelay = TimeSpan.FromMilliseconds(1) };
        configure?.Invoke(options);

        return new AthenaQueryRunner(athena, Options.Create(options), NullLogger<AthenaQueryRunner>.Instance);
    }

    private static IAmazonAthena Finished(QueryExecutionState state, string? reason, int? category, int? type, bool? retryable, long scanned = 0)
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });

        var status = new QueryExecutionStatus { State = state, StateChangeReason = reason };

        if (category is not null || type is not null || retryable is not null)
        {
            status.AthenaError = new AthenaError { ErrorCategory = category, ErrorType = type, Retryable = retryable };
        }

        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = status,
                    Statistics = new QueryExecutionStatistics { DataScannedInBytes = scanned }
                }
            });

        return athena;
    }
}

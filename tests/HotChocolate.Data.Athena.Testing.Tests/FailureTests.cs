using System.Text.Json;
using HotChocolate.Data.Athena.Testing;
using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Testing.Tests;

// What the application sees when Athena throttles or fails: the errors of the response, with the codes the real runner gives them.
public class FailureTests
{
    [Fact]
    public async Task Throttling_that_comes_once_is_an_error_of_one_request_and_the_next_one_gets_its_rows()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a-1"]));
        fake.WhenAny().Throws(AthenaFailures.Throttled(), times: 1);
        var executor = await Zoo.BuildAsync(fake);

        var first = await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        var second = await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Equal(AthenaErrorCodes.Throttled, Zoo.ErrorCode(first));
        Assert.Null(Zoo.ErrorCode(second));
        Assert.Contains("a-1", second);
        Assert.Equal([true, false], fake.Statements.Select(s => s.Failed));
    }

    [Fact]
    public async Task Throttling_that_comes_n_times_fails_n_requests()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a-1"]));
        fake.WhenAny().Throws(AthenaFailures.Throttled(), times: 3);
        var executor = await Zoo.BuildAsync(fake);

        var codes = new List<string?>();

        for (var i = 0; i < 5; i++)
        {
            codes.Add(Zoo.ErrorCode(await Zoo.ExecuteAsync(executor, "{ animals { id } }")));
        }

        Assert.Equal([AthenaErrorCodes.Throttled, AthenaErrorCodes.Throttled, AthenaErrorCodes.Throttled, null, null], codes);
    }

    [Fact]
    public async Task Throttling_without_a_limit_fails_every_request()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Throws(AthenaFailures.Throttled());
        var executor = await Zoo.BuildAsync(fake);

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(AthenaErrorCodes.Throttled, Zoo.ErrorCode(await Zoo.ExecuteAsync(executor, "{ animals { id } }")));
        }

        Assert.Equal(4, fake.Statements.Count);
    }

    [Fact]
    public async Task One_table_can_fail_while_the_other_is_answered()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["x-1"]));
        fake.When("\"keepers\"").Throws(AthenaFailures.QueryFailed("TABLE_NOT_FOUND"));
        var executor = await Zoo.BuildAsync(fake);

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id } keepers { id } }");

        // The list of keepers cannot be null, so the response has no data: the failed field is the error.
        using var document = JsonDocument.Parse(json);
        var errors = document.RootElement.GetProperty("errors");
        Assert.Equal(1, errors.GetArrayLength());
        Assert.Equal(AthenaErrorCodes.QueryFailed, errors[0].GetProperty("extensions").GetProperty("code").GetString());
        Assert.Equal("keepers", errors[0].GetProperty("path")[0].GetString());
        Assert.Equal(2, fake.Statements.Count);
        Assert.Equal([false, true], fake.Statements.OrderBy(s => s.Sql).Select(s => s.Failed));
    }

    [Fact]
    public async Task A_failed_query_has_the_category_the_type_and_the_id_of_athena()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Throws(AthenaFailures.QueryFailed("HIVE_BAD_DATA: bad row", errorCategory: 2, errorType: 1, retryable: false, queryExecutionId: "q-42"));
        var executor = await Zoo.BuildAsync(fake);

        var result = await executor.ExecuteAsync("{ animals { id } }");

        var error = result.ExpectOperationResult().Errors![0];
        Assert.Equal(AthenaErrorCodes.QueryFailed, error.Code);
        Assert.Equal("q-42", error.Extensions!["queryExecutionId"]);
        Assert.Equal("USER", error.Extensions["errorCategory"]);
        Assert.Equal(1, error.Extensions["errorType"]);
        Assert.Equal(false, error.Extensions["retryable"]);
    }

    [Fact]
    public async Task The_text_of_athena_is_for_the_server_and_not_for_the_client()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Throws(AthenaFailures.QueryFailed("HIVE_CANNOT_OPEN_SPLIT: s3://secret-bucket/path", errorType: 7));
        Exception? seen = null;
        var executor = await Zoo.BuildAsync(
            fake,
            configureSchema: b => b
                .ModifyRequestOptions(o => o.IncludeExceptionDetails = false)
                .AddErrorFilter(error =>
                {
                    seen = error.Exception;
                    return error;
                }));

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.DoesNotContain("secret-bucket", json);
        var exception = Assert.IsType<AthenaQueryException>(seen);
        Assert.Contains("secret-bucket", exception.Message);
        Assert.Equal(7, exception.ErrorType);
    }

    [Fact]
    public void The_failure_carries_what_athena_said_for_the_server()
    {
        var failure = AthenaFailures.QueryFailed("TABLE_NOT_FOUND", errorCategory: 2, errorType: 3, retryable: false, queryExecutionId: "q-1");

        var exception = Assert.IsType<AthenaQueryException>(failure.Errors[0].Exception);
        Assert.Equal("TABLE_NOT_FOUND", exception.Message);
        Assert.Equal("q-1", exception.QueryExecutionId);
        Assert.Equal(2, exception.ErrorCategory);
        Assert.Equal(3, exception.ErrorType);
        Assert.False(exception.Retryable);
    }

    [Fact]
    public async Task A_failure_of_the_service_has_a_code_of_its_own()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Throws(AthenaFailures.QueryFailed("INTERNAL", errorCategory: 1, retryable: true));
        var executor = await Zoo.BuildAsync(fake);

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Equal(AthenaErrorCodes.ServiceError, Zoo.ErrorCode(json));
        Assert.Contains("\"errorCategory\": \"SYSTEM\"", json);
        Assert.Contains("\"retryable\": true", json);
    }

    [Fact]
    public async Task A_cancelled_query_a_timeout_and_a_rejected_request_have_their_codes()
    {
        var fake = new FakeAthenaRunner();
        var executor = await Zoo.BuildAsync(fake);

        fake.WhenAny().Throws(AthenaFailures.QueryCancelled(), times: 1);
        Assert.Equal(AthenaErrorCodes.QueryCancelled, Zoo.ErrorCode(await Zoo.ExecuteAsync(executor, "{ animals { id } }")));

        fake.WhenAny().Throws(AthenaFailures.QueryTimeout(TimeSpan.FromMinutes(30)), times: 1);
        var timeout = await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        Assert.Equal(AthenaErrorCodes.QueryTimeout, Zoo.ErrorCode(timeout));
        Assert.Contains("00:30:00", timeout);

        fake.WhenAny().Throws(AthenaFailures.RequestFailed("AccessDeniedException", "User is not authorized"), times: 1);
        var denied = await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        Assert.Equal(AthenaErrorCodes.RequestFailed, Zoo.ErrorCode(denied));
        Assert.Contains("\"awsErrorCode\": \"AccessDeniedException\"", denied);
        Assert.DoesNotContain("not authorized", denied);
    }

    [Fact]
    public async Task An_open_circuit_and_a_busy_gateway_have_their_codes()
    {
        var fake = new FakeAthenaRunner();
        var executor = await Zoo.BuildAsync(fake);

        fake.WhenAny().Throws(AthenaFailures.CircuitOpen(TimeSpan.FromSeconds(30)), times: 1);
        var open = await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        Assert.Equal(AthenaErrorCodes.CircuitOpen, Zoo.ErrorCode(open));
        Assert.Contains("\"retryAfterSeconds\": 30", open);

        fake.WhenAny().Throws(AthenaFailures.Busy("The queue is full."), times: 1);
        var busy = await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        Assert.Equal(AthenaErrorCodes.Busy, Zoo.ErrorCode(busy));
        Assert.Contains("The queue is full.", busy);
    }

    [Fact]
    public async Task A_result_that_is_too_large_and_a_scan_over_the_budget_say_how_much_was_scanned()
    {
        var fake = new FakeAthenaRunner();
        var executor = await Zoo.BuildAsync(fake);

        fake.WhenAny().Throws(AthenaFailures.ResultTooLarge(maxBytes: 1_000, dataScannedInBytes: 7_000), times: 1);
        var large = await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        Assert.Equal(AthenaErrorCodes.ResultTooLarge, Zoo.ErrorCode(large));
        Assert.Contains("\"dataScannedInBytes\": 7000", large);
        Assert.Contains("\"maxResultBytes\": 1000", large);

        fake.WhenAny().Throws(AthenaFailures.ScanBudgetExceeded(dataScannedInBytes: 9_000, budgetBytes: 5_000), times: 1);
        var scanned = await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, Zoo.ErrorCode(scanned));
        Assert.Contains("\"dataScannedInBytes\": 9000", scanned);
    }

    [Fact]
    public async Task Any_code_can_be_simulated()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Throws(AthenaFailures.Of(AthenaErrorCodes.QuotaExceeded, "The quota is used up."));
        var executor = await Zoo.BuildAsync(fake);

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Equal(AthenaErrorCodes.QuotaExceeded, Zoo.ErrorCode(json));
        Assert.Contains("The quota is used up.", json);
    }

    [Fact]
    public async Task An_exception_that_is_not_an_error_of_graphql_is_thrown_as_it_is()
    {
        var fake = new FakeAthenaRunner();
        var boom = new TimeoutException("the network");
        fake.WhenAny().Throws(boom);

        var thrown = await Assert.ThrowsAsync<TimeoutException>(() => fake.ExecuteAsync("SELECT 1"));

        Assert.Same(boom, thrown);
    }

    [Fact]
    public async Task A_statement_waits_for_the_clock_of_the_fake_before_it_fails()
    {
        var time = new ManualTime();
        var fake = new FakeAthenaRunner(time);
        fake.WhenAny().Throws(AthenaFailures.QueryTimeout(TimeSpan.FromSeconds(30)), delay: TimeSpan.FromSeconds(30));

        var run = fake.ExecuteAsync("SELECT 1");

        Assert.False(run.IsCompleted);
        Assert.Equal(1, time.Pending);

        time.Advance(TimeSpan.FromSeconds(29));
        Assert.False(run.IsCompleted);

        time.Advance(TimeSpan.FromSeconds(1));
        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => run);
        Assert.Equal(AthenaErrorCodes.QueryTimeout, exception.Errors[0].Code);
    }

    [Fact]
    public async Task A_delay_holds_back_a_result_too()
    {
        var time = new ManualTime();
        var fake = new FakeAthenaRunner(time);
        fake.WhenAny().Returns(AthenaResults.Of(["n"], ["1"]), delay: TimeSpan.FromSeconds(5));

        var run = fake.ExecuteAsync("SELECT 1");

        Assert.False(run.IsCompleted);

        time.Advance(TimeSpan.FromSeconds(5));

        Assert.Single((await run).Rows);
    }

    [Fact]
    public async Task A_delay_is_cut_short_by_the_cancellation_of_the_caller()
    {
        var time = new ManualTime();
        var fake = new FakeAthenaRunner(time);
        fake.WhenAny().Returns(AthenaResults.Empty, delay: TimeSpan.FromMinutes(5));
        using var cancel = new CancellationTokenSource();

        var run = fake.ExecuteAsync("SELECT 1", cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Failures_and_results_can_follow_each_other_in_one_rule()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny()
            .Throws(AthenaFailures.Throttled(), times: 2)
            .Returns(AthenaResults.Of(["id"], ["a-1"]), times: 1)
            .Throws(AthenaFailures.QueryFailed("late"));
        var executor = await Zoo.BuildAsync(fake);

        var codes = new List<string?>();

        for (var i = 0; i < 5; i++)
        {
            codes.Add(Zoo.ErrorCode(await Zoo.ExecuteAsync(executor, "{ animals { id } }")));
        }

        Assert.Equal(
            [AthenaErrorCodes.Throttled, AthenaErrorCodes.Throttled, null, AthenaErrorCodes.QueryFailed, AthenaErrorCodes.QueryFailed],
            codes);
    }

    [Fact]
    public async Task Throttling_does_not_stop_a_circuit_of_the_gateway_that_the_fake_replaced()
    {
        // The retries, the queue and the breaker belong to the real runner: with the fake in its place the application sees
        // every failure the fake gives, once.
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Throws(AthenaFailures.Throttled());
        var executor = await Zoo.BuildAsync(fake, o => o.MaxRetries = 5);

        await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Single(fake.Statements);
    }
}

using System.Net;
using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace HotChocolate.Data.Athena.Tests;

// PERF-15: the policy of the calls to the Athena API comes from the application
public class ResiliencePolicyTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly List<StartQueryExecutionRequest> _starts = [];
    private readonly ThrottleRecorder _events = new();

    private readonly AthenaOptions _options = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2),
        RetryDelay = TimeSpan.FromMilliseconds(1),
        MaxRetries = 0
    };

    public ResiliencePolicyTests()
    {
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
    }

    // ---- the pipeline retries

    [Fact]
    public async Task The_pipeline_retries_a_throttled_start_and_the_gateway_does_not()
    {
        // The gateway would not retry at all: MaxRetries is 0.
        SetStarts(Throttled, Throttled, Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner(Policy(p => p.AddRetry(Retry(3)))).ExecuteAsync("SELECT 1");

        Assert.Equal(3, _starts.Count);
        Assert.Single(_starts.Select(s => s.ClientRequestToken).Distinct());
    }

    [Fact]
    public async Task The_gateway_does_not_retry_throttling_when_the_pipeline_does_not()
    {
        _options.MaxRetries = 5;
        SetStarts(Throttled, Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner(Policy(p => p.AddTimeout(TimeSpan.FromMinutes(1)))).ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.Throttled, exception.Errors[0].Code);
        Assert.Single(_starts);
    }

    [Fact]
    public async Task Throttling_that_outlasts_the_pipeline_is_the_answer()
    {
        SetStarts(Throttled);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner(Policy(p => p.AddRetry(Retry(2)))).ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.Throttled, exception.Errors[0].Code);
        Assert.Equal(3, _starts.Count);

        // Every throttled attempt is told, and once more when the pipeline gave up (the attempt is the last one).
        var throttled = _events.Throttled.Where(e => e.Source == AthenaThrottleSource.Athena).ToArray();

        Assert.Equal([false, false, false, true], throttled.Select(e => e.GaveUp));
        Assert.Equal([0, 1, 2, 2], throttled.Select(e => e.Attempt));
        Assert.All(throttled, e => Assert.Equal(TimeSpan.Zero, e.Delay));
    }

    [Fact]
    public async Task The_pipeline_decides_which_failures_are_retried()
    {
        SetStarts(() => throw new InternalServerException("boom"), Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner(Policy(p => p.AddRetry(Retry(3, AthenaTransientErrors.IsTransient)))).ExecuteAsync("SELECT 1");

        Assert.Equal(2, _starts.Count);
    }

    [Fact]
    public async Task A_failure_the_pipeline_does_not_handle_goes_on_as_it_is()
    {
        SetStarts(() => throw new InvalidRequestException("no such table"));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner(Policy(p => p.AddRetry(Retry(3, AthenaTransientErrors.IsTransient)))).ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Errors[0].Code);
        Assert.Single(_starts);
        Assert.Empty(_events.Throttled);
    }

    // ---- the pipeline sees every call

    [Fact]
    public async Task The_pipeline_runs_the_start_the_polls_and_the_reading_of_the_result()
    {
        var kinds = new List<AthenaApiCall>();

        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.RUNNING), Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner(Policy(p => p.AddStrategy(_ => new Recording(kinds), new RecordingOptions()))).ExecuteAsync("SELECT 1");

        Assert.Equal([AthenaApiCall.Start, AthenaApiCall.Status, AthenaApiCall.Status, AthenaApiCall.Results], kinds);
    }

    [Fact]
    public async Task The_pipeline_can_treat_the_kinds_of_calls_otherwise()
    {
        SetStarts(Started("q-1"));
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => throw new AmazonAthenaException("Rate exceeded") { ErrorCode = "ThrottlingException" },
                _ => Task.FromResult(Status(QueryExecutionState.SUCCEEDED)));

        // Only the start is retried: the poll that is throttled fails the query.
        var policy = Policy(p => p.AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = 3,
            Delay = TimeSpan.Zero,
            ShouldHandle = args => ValueTask.FromResult(args.Context.Properties.TryGetValue(AthenaResilience.CallKey, out var kind) && kind == AthenaApiCall.Start)
        }));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner(policy).ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.Throttled, exception.Errors[0].Code);
    }

    [Fact]
    public async Task The_stop_of_a_query_goes_through_the_pipeline_too()
    {
        var kinds = new List<AthenaApiCall>();
        var runner = CreateRunner(Policy(p => p.AddStrategy(_ => new Recording(kinds), new RecordingOptions())));
        SetStates(Status(QueryExecutionState.CANCELLED));

        await runner.CancelAsync("q-1");

        Assert.Equal([AthenaApiCall.Other, AthenaApiCall.Status], kinds);
        await _athena.Received(1).StopQueryExecutionAsync(Arg.Is<StopQueryExecutionRequest>(r => r.QueryExecutionId == "q-1"), Arg.Any<CancellationToken>());
    }

    // ---- the token of the pipeline

    [Fact]
    public async Task A_timeout_of_the_pipeline_cancels_the_call()
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                }
                catch (OperationCanceledException)
                {
                    cancelled.SetResult(true);
                    throw;
                }

                return new StartQueryExecutionResponse();
            });

        await Assert.ThrowsAsync<TimeoutRejectedException>(
            () => CreateRunner(Policy(p => p.AddTimeout(TimeSpan.FromMilliseconds(50)))).ExecuteAsync("SELECT 1"));

        Assert.True(await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task The_cancellation_of_the_request_still_cancels_the_call()
    {
        using var caller = new CancellationTokenSource();

        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await caller.CancelAsync();
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());

                return new StartQueryExecutionResponse();
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateRunner(Policy(p => p.AddRetry(Retry(3)))).ExecuteAsync("SELECT 1", caller.Token));

        await _athena.Received(1).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    // ---- the limit of the gateway

    [Fact]
    public async Task Every_attempt_of_the_pipeline_waits_for_its_place_under_the_limit_of_the_gateway()
    {
        // One call at once, the clock of the limit stands still: the retries come at once and have to wait, whatever the speed of the machine.
        _options.ApiRateLimits.Start = new AthenaApiRate { CallsPerSecond = 50, Burst = 1 };
        SetStarts(Throttled, Throttled, Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner(Policy(p => p.AddRetry(Retry(3)))).WithStoppedRateClock(_options.ApiRateLimits).ExecuteAsync("SELECT 1");

        Assert.Equal(2, _events.Throttled.Count(e => e.Source == AthenaThrottleSource.Gateway));
    }

    [Fact]
    public async Task The_wait_for_a_place_under_the_limit_is_cut_short_by_the_timeout_of_the_pipeline()
    {
        // The second attempt would have to wait ten seconds for a place: the timeout of the attempt ends the wait.
        _options.ApiRateLimits.Start = new AthenaApiRate { CallsPerSecond = 0.1, Burst = 1 };
        SetStarts(Throttled, Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        var watch = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutRejectedException>(
            () => CreateRunner(Policy(p => p.AddRetry(Retry(2)).AddTimeout(TimeSpan.FromMilliseconds(200)))).ExecuteAsync("SELECT 1"));

        Assert.Single(_starts);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), watch.Elapsed.ToString());
    }

    // ---- what stays

    [Fact]
    public async Task A_query_that_Athena_ended_with_a_retryable_error_is_restarted_by_the_gateway_as_before()
    {
        _options.MaxRetries = 1;
        SetStarts(Started("q-1"), Started("q-2"));
        SetStates(Status(QueryExecutionState.FAILED, retryable: true), Status(QueryExecutionState.SUCCEEDED));

        var result = await CreateRunner(Policy(p => p.AddTimeout(TimeSpan.FromMinutes(1)))).ExecuteAsync("SELECT 1");

        Assert.Equal("q-2", result.Statistics!.QueryExecutionId);
        Assert.Equal(2, _starts.Count);
    }

    [Fact]
    public async Task Without_a_policy_the_gateway_retries_as_it_did()
    {
        _options.MaxRetries = 3;
        SetStarts(Throttled, Throttled, Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await new AthenaQueryRunner(_athena, Options.Create(_options)).ExecuteAsync("SELECT 1");

        Assert.Equal(3, _starts.Count);
    }

    // ---- the registration

    [Fact]
    public async Task The_gateway_takes_the_policy_from_the_services()
    {
        SetStarts(Throttled, Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await using var services = new ServiceCollection()
            .AddSingleton(_athena)
            .AddAthenaGateway(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(1);
                o.MaxRetries = 0;
            })
            .AddAthenaResilience(p => p.AddRetry(Retry(2)))
            .BuildServiceProvider();

        await services.GetRequiredService<IAthenaQueryRunner>().ExecuteAsync("SELECT 1");

        Assert.Equal(2, _starts.Count);
    }

    [Fact]
    public async Task A_pipeline_of_the_application_is_named()
    {
        SetStarts(Throttled, Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await using var services = new ServiceCollection()
            .AddResiliencePipeline("calls-of-athena", p => p.AddRetry(Retry(2)))
            .AddAthenaResilience("calls-of-athena")
            .BuildServiceProvider();

        await CreateRunner(services.GetRequiredService<IAthenaCallPolicy>()).ExecuteAsync("SELECT 1");

        Assert.Equal(2, _starts.Count);
    }

    [Fact]
    public async Task A_pipeline_that_is_not_defined_fails_at_the_first_call()
    {
        await using var services = new ServiceCollection()
            .AddResiliencePipeline("other", p => p.AddTimeout(TimeSpan.FromMinutes(1)))
            .AddAthenaResilience("calls-of-athena")
            .BuildServiceProvider();

        await Assert.ThrowsAsync<System.Collections.Generic.KeyNotFoundException>(
            () => CreateRunner(services.GetRequiredService<IAthenaCallPolicy>()).ExecuteAsync("SELECT 1"));

        await _athena.DidNotReceive().StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_last_registration_is_the_one_that_counts()
    {
        SetStarts(Throttled, Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await using var services = new ServiceCollection()
            .AddAthenaResilience(p => p.AddTimeout(TimeSpan.FromMinutes(1)))
            .AddResiliencePipeline("retrying", p => p.AddRetry(Retry(2)))
            .AddAthenaResilience("retrying")
            .BuildServiceProvider();

        await CreateRunner(services.GetRequiredService<IAthenaCallPolicy>()).ExecuteAsync("SELECT 1");

        Assert.Equal(2, _starts.Count);
    }

    [Fact]
    public void A_name_is_needed()
    {
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddAthenaResilience(" "));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddAthenaResilience((Action<ResiliencePipelineBuilder>)null!));
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddAthenaResilience("athena"));
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddAthenaResilience(p => p.AddTimeout(TimeSpan.FromSeconds(1))));
    }

    // ---- the other calls of the runner

    [Fact]
    public async Task The_history_goes_through_the_pipeline()
    {
        var kinds = new List<AthenaApiCall>();
        _athena.ListQueryExecutionsAsync(Arg.Any<ListQueryExecutionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListQueryExecutionsResponse { QueryExecutionIds = ["q-1"] });
        _athena.BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new BatchGetQueryExecutionResponse { QueryExecutions = [] });

        await CreateRunner(Recorded(kinds)).ListAsync(new AthenaHistoryQuery(), principal: null);

        Assert.Equal([AthenaApiCall.Other, AthenaApiCall.Status], kinds);
    }

    [Fact]
    public async Task The_statistics_of_the_stages_go_through_the_pipeline()
    {
        var kinds = new List<AthenaApiCall>();
        _athena.GetQueryRuntimeStatisticsAsync(Arg.Any<GetQueryRuntimeStatisticsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryRuntimeStatisticsResponse { QueryRuntimeStatistics = new QueryRuntimeStatistics() });

        await CreateRunner(Recorded(kinds)).GetRuntimeStatisticsAsync("q-1", principal: null);

        Assert.Equal([AthenaApiCall.Other], kinds);
    }

    [Fact]
    public async Task The_metadata_of_a_table_goes_through_the_pipeline()
    {
        var kinds = new List<AthenaApiCall>();
        _athena.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetTableMetadataResponse { TableMetadata = new TableMetadata { Name = "orders" } });

        await CreateRunner(Recorded(kinds)).GetPartitionTableAsync(new AthenaTable("orders", "sales"), principal: null);

        Assert.Equal([AthenaApiCall.Other], kinds);
    }

    [Fact]
    public async Task The_shared_poll_of_many_queries_goes_through_the_pipeline_and_is_retried_by_it()
    {
        _options.BatchStatusPolling = true;
        _options.StatusPollBatchWindow = TimeSpan.FromMilliseconds(1);
        SetStarts(Started("q-1"));

        var done = Status(QueryExecutionState.SUCCEEDED).QueryExecution;
        done.QueryExecutionId = "q-1";
        var batches = 0;

        _athena.BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref batches) == 1
                ? throw new AmazonAthenaException("Rate exceeded") { ErrorCode = "ThrottlingException" }
                : Task.FromResult(new BatchGetQueryExecutionResponse { QueryExecutions = [done] }));

        var kinds = new List<AthenaApiCall>();

        await CreateRunner(Policy(p => p.AddRetry(Retry(3)).AddStrategy(_ => new Recording(kinds), new RecordingOptions()))).ExecuteAsync("SELECT 1");

        Assert.Equal(2, batches);
        Assert.Single(_starts);
        Assert.Equal([AthenaApiCall.Start, AthenaApiCall.Status, AthenaApiCall.Status, AthenaApiCall.Results], kinds);
        await _athena.DidNotReceive().GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_timeout_of_the_pipeline_cancels_the_shared_poll_too()
    {
        _options.BatchStatusPolling = true;
        _options.StatusPollBatchWindow = TimeSpan.FromMilliseconds(1);
        SetStarts(Started("q-1"));

        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _athena.BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), call.Arg<CancellationToken>());
                }
                catch (OperationCanceledException)
                {
                    cancelled.SetResult(true);
                    throw;
                }

                return new BatchGetQueryExecutionResponse();
            });

        await Assert.ThrowsAsync<TimeoutRejectedException>(
            () => CreateRunner(Policy(p => p.AddTimeout(TimeSpan.FromMilliseconds(100)))).ExecuteAsync("SELECT 1"));

        Assert.True(await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    // ---- the circuit breaker

    [Fact]
    public async Task Throttling_that_outlasts_the_pipeline_is_one_failure_for_the_circuit_breaker()
    {
        _options.CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = 1, BreakDuration = TimeSpan.FromMinutes(5) };
        SetStarts(Throttled);

        var runner = CreateRunner(Policy(p => p.AddRetry(Retry(2))));
        var first = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 1"));
        var second = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 2"));

        Assert.Equal(AthenaErrorCodes.Throttled, first.Errors[0].Code);
        Assert.Equal(AthenaErrorCodes.CircuitOpen, second.Errors[0].Code);
        // The three attempts of the first query are one failure, the second query did not ask Athena.
        Assert.Equal(3, _starts.Count);
    }

    // ---- which failures pass

    [Theory]
    [InlineData("throttling", true)]
    [InlineData("throttling-code", true)]
    [InlineData("too-many-code", true)]
    [InlineData("internal", true)]
    [InlineData("status-503", true)]
    [InlineData("status-500", true)]
    [InlineData("status-429", true)]
    [InlineData("status-408", true)]
    [InlineData("status-400", false)]
    [InlineData("status-499", false)]
    [InlineData("invalid", false)]
    [InlineData("http", true)]
    [InlineData("io", true)]
    [InlineData("timeout", true)]
    [InlineData("cancelled", false)]
    [InlineData("argument", false)]
    [InlineData("graphql", false)]
    public void Only_the_failures_that_may_pass_are_transient(string kind, bool expected)
    {
        Exception exception = kind switch
        {
            "throttling" => new TooManyRequestsException("slow down"),
            "throttling-code" => new AmazonAthenaException("Rate exceeded") { ErrorCode = "ThrottlingException" },
            "too-many-code" => new AmazonAthenaException("Rate exceeded") { ErrorCode = "TooManyRequestsException" },
            "internal" => new InternalServerException("boom"),
            "invalid" => new InvalidRequestException("no such table"),
            "http" => new HttpRequestException("connection reset"),
            "io" => new IOException("broken pipe"),
            "timeout" => new TimeoutException(),
            "cancelled" => new OperationCanceledException(),
            "argument" => new ArgumentException("no"),
            "graphql" => new GraphQLException("no"),
            _ => new AmazonAthenaException("status") { StatusCode = (HttpStatusCode)int.Parse(kind["status-".Length..]) }
        };

        Assert.Equal(expected, AthenaTransientErrors.IsTransient(exception));
    }

    [Fact]
    public void An_exception_is_needed_to_ask()
        => Assert.Throws<ArgumentNullException>(() => AthenaTransientErrors.IsTransient(null!));

    // ---- helpers

    private static RetryStrategyOptions Retry(int attempts, Func<Exception, bool>? handles = null)
        => new()
        {
            MaxRetryAttempts = attempts,
            Delay = TimeSpan.Zero,
            ShouldHandle = new PredicateBuilder().Handle<AmazonAthenaException>(ex => (handles ?? AthenaTransientErrors.IsTransient)(ex))
        };

    private static IAthenaCallPolicy Recorded(List<AthenaApiCall> kinds)
        => Policy(p => p.AddStrategy(_ => new Recording(kinds), new RecordingOptions()));

    private static IAthenaCallPolicy Policy(Action<ResiliencePipelineBuilder> configure)
        => new ServiceCollection().AddAthenaResilience(configure).BuildServiceProvider().GetRequiredService<IAthenaCallPolicy>();

    private AthenaQueryRunner CreateRunner(IAthenaCallPolicy policy)
        => new(_athena, Options.Create(_options), listeners: [_events], callPolicy: policy);

    private static Task<StartQueryExecutionResponse> Throttled()
        => throw new AmazonAthenaException("Rate exceeded") { ErrorCode = "ThrottlingException" };

    private static Func<Task<StartQueryExecutionResponse>> Started(string id)
        => () => Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = id });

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
                Statistics = new QueryExecutionStatistics()
            }
        };

    // Writes down the kind of every call the pipeline sees.
    private sealed class RecordingOptions : ResilienceStrategyOptions;

    private sealed class Recording(List<AthenaApiCall> kinds) : ResilienceStrategy
    {
        protected override ValueTask<Outcome<TResult>> ExecuteCore<TResult, TState>(
            Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback,
            ResilienceContext context,
            TState state)
        {
            lock (kinds)
            {
                kinds.Add(context.Properties.GetValue(AthenaResilience.CallKey, default));
            }

            return callback(context, state);
        }
    }

    private sealed class ThrottleRecorder : AthenaDiagnosticEventListener
    {
        private readonly List<AthenaApiThrottledEvent> _all = [];

        public IReadOnlyList<AthenaApiThrottledEvent> Throttled
        {
            get
            {
                lock (_all)
                {
                    return [.. _all];
                }
            }
        }

        public override void ApiThrottled(AthenaApiThrottledEvent e)
        {
            lock (_all)
            {
                _all.Add(e);
            }
        }
    }
}

using System.Diagnostics.Metrics;
using System.Net;
using Amazon.Athena;
using Amazon.Athena.Model;
using Amazon.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// PERF-05: the circuit breaker stops sending queries to Athena after it failed several times in a row
public class CircuitBreakerTests
{
    private static readonly TimeSpan s_break = TimeSpan.FromSeconds(30);

    // The meter is shared by every test of the process: only what this test counts is kept.
    private static readonly AsyncLocal<List<string>?> s_current = new();

    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly Clock _clock = new();
    private readonly List<object> _events = [];
    private readonly AthenaOptions _options = new()
    {
        MaxRetries = 0,
        RetryDelay = TimeSpan.FromMilliseconds(1),
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2),
        Jitter = 0,
        CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = 3, BreakDuration = s_break }
    };

    private Func<Task<StartQueryExecutionResponse>> _start = Started;
    private GetQueryExecutionResponse _state = Status(QueryExecutionState.SUCCEEDED);

    public CircuitBreakerTests()
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => _start());
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => _state);
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
    }

    // ---- what opens the circuit

    [Fact]
    public async Task There_is_no_circuit_breaker_by_default()
    {
        Assert.Null(new AthenaOptions().CircuitBreaker);

        _options.CircuitBreaker = null;
        Down();
        var runner = CreateRunner();

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(AthenaErrorCodes.RequestFailed, await CodeOf(runner));
        }

        Assert.Null(runner.CircuitState);
        await _athena.Received(10).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Queries_are_refused_without_asking_athena_once_it_failed_the_threshold_in_a_row()
    {
        Down();
        var runner = CreateRunner();

        await Fail(runner, 3);

        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
        Assert.Equal(AthenaErrorCodes.CircuitOpen, await CodeOf(runner));
        Assert.Equal(AthenaErrorCodes.CircuitOpen, await CodeOf(runner));
        await _athena.Received(3).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_circuit_stays_closed_below_the_threshold()
    {
        Down();
        var runner = CreateRunner();

        await Fail(runner, 2);

        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);

        Up();
        Assert.Null(await CodeOf(runner));
    }

    [Fact]
    public async Task A_query_that_athena_answered_starts_the_count_again()
    {
        var runner = CreateRunner();

        Down();
        await Fail(runner, 2);

        Up();
        Assert.Null(await CodeOf(runner));

        Down();
        await Fail(runner, 2);

        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);

        await Fail(runner, 1);

        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
    }

    [Fact]
    public async Task An_error_of_the_query_is_an_answer_and_not_a_failure()
    {
        var runner = CreateRunner();

        Down();
        await Fail(runner, 2);

        Up();
        _state = Status(QueryExecutionState.FAILED, category: 2, retryable: false);
        Assert.Equal(AthenaErrorCodes.QueryFailed, await CodeOf(runner));

        _state = Status(QueryExecutionState.SUCCEEDED);
        Down();
        await Fail(runner, 2);

        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
    }

    [Fact]
    public async Task A_rejected_request_is_no_failure_of_athena()
    {
        _start = () => Task.FromException<StartQueryExecutionResponse>(new InvalidRequestException("no such workgroup"));
        var runner = CreateRunner();

        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(AthenaErrorCodes.RequestFailed, await CodeOf(runner));
        }

        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
    }

    [Fact]
    public async Task A_throttling_that_the_retries_did_not_end_is_a_failure()
    {
        _start = () => Task.FromException<StartQueryExecutionResponse>(new TooManyRequestsException("slow down"));
        var runner = CreateRunner();

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(AthenaErrorCodes.Throttled, await CodeOf(runner));
        }

        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
    }

    [Fact]
    public async Task A_query_that_failed_with_an_error_of_the_service_is_a_failure()
    {
        _state = Status(QueryExecutionState.FAILED, category: 1, retryable: false);
        var runner = CreateRunner();

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(AthenaErrorCodes.ServiceError, await CodeOf(runner));
        }

        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
    }

    [Fact]
    public async Task A_retryable_failure_that_the_restarts_did_not_end_is_a_failure()
    {
        _options.MaxRetries = 1;
        _state = Status(QueryExecutionState.FAILED, category: 3, retryable: true);
        var runner = CreateRunner();

        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(AthenaErrorCodes.QueryFailed, await CodeOf(runner));
        }

        // Two attempts for each of the two queries, and still two failures, not four.
        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
        Assert.Equal(AthenaErrorCodes.QueryFailed, await CodeOf(runner));
        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
    }

    [Fact]
    public async Task A_server_error_of_the_api_and_a_broken_connection_are_failures()
    {
        var runner = CreateRunner();

        _start = () => Task.FromException<StartQueryExecutionResponse>(
            new AmazonAthenaException("unavailable", null, ErrorType.Receiver, "ServiceUnavailable", "r-1", HttpStatusCode.ServiceUnavailable));
        await Fail(runner, 2);

        _start = () => Task.FromException<StartQueryExecutionResponse>(new HttpRequestException("connection reset"));
        await Fail(runner, 1);

        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
    }

    [Fact]
    public async Task A_query_that_did_not_finish_in_time_says_nothing_about_athena()
    {
        _options.QueryTimeout = TimeSpan.FromMilliseconds(30);
        _state = Status(QueryExecutionState.RUNNING);
        var runner = CreateRunner();

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(AthenaErrorCodes.QueryTimeout, await CodeOf(runner));
        }

        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
    }

    [Fact]
    public async Task A_timeout_neither_counts_as_a_failure_nor_starts_the_count_again()
    {
        var runner = CreateRunner();

        Down();
        await Fail(runner, 2);

        _options.QueryTimeout = TimeSpan.FromMilliseconds(30);
        Up();
        _state = Status(QueryExecutionState.RUNNING);
        Assert.Equal(AthenaErrorCodes.QueryTimeout, await CodeOf(runner));
        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);

        Down();
        await Fail(runner, 1);

        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
    }

    // ---- the refusal

    [Fact]
    public async Task The_refusal_tells_how_long_the_circuit_stays_open()
    {
        Down();
        var runner = CreateRunner();
        await Fail(runner, 3);
        _clock.Advance(TimeSpan.FromMilliseconds(10_500));

        var error = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.CircuitOpen, error.Errors[0].Code);
        Assert.Equal(20, error.Errors[0].Extensions!["retryAfterSeconds"]);
    }

    [Fact]
    public async Task The_refused_query_takes_no_place_in_the_queue()
    {
        _options.MaxConcurrentQueries = 1;
        _options.MaxQueuedQueries = 0;
        Down();
        var runner = CreateRunner();
        await Fail(runner, 3);
        _clock.Advance(s_break);

        // The probe holds the only place; a query that came to the queue would be refused as ATHENA_BUSY.
        var release = new TaskCompletionSource<StartQueryExecutionResponse>();
        _start = () => release.Task;
        var probe = runner.ExecuteAsync("SELECT 1");

        Assert.Equal(AthenaErrorCodes.CircuitOpen, await CodeOf(runner));

        release.SetResult(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        await probe;
    }

    [Fact]
    public async Task The_refused_query_is_counted_as_rejected()
    {
        var counted = new List<string>();
        s_current.Value = counted;
        using var listener = Listen(counted);
        Down();
        var runner = CreateRunner();
        await Fail(runner, 3);

        await CodeOf(runner);
        await CodeOf(runner);

        Assert.Equal(["failed", "failed", "failed", "rejected", "rejected"], counted);
    }

    [Fact]
    public async Task The_refused_query_is_completed_without_an_attempt()
    {
        Down();
        var runner = CreateRunner();
        await Fail(runner, 3);

        await CodeOf(runner);

        var completed = _events.OfType<AthenaQueryCompletedEvent>().Last();
        Assert.Equal(AthenaErrorCodes.CircuitOpen, completed.ErrorCode);
        Assert.Equal(0, completed.Attempts);
        Assert.Equal(AthenaQueryOutcome.Failed, completed.Outcome);
    }

    // ---- recovery

    [Fact]
    public async Task One_query_is_let_through_after_the_break_and_closes_the_circuit_when_it_succeeds()
    {
        Down();
        var runner = CreateRunner();
        await Fail(runner, 3);

        _clock.Advance(s_break - TimeSpan.FromSeconds(1));
        Assert.Equal(AthenaErrorCodes.CircuitOpen, await CodeOf(runner));

        _clock.Advance(TimeSpan.FromSeconds(1));
        Up();

        Assert.Null(await CodeOf(runner));
        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
        Assert.Null(await CodeOf(runner));
    }

    [Fact]
    public async Task A_probe_that_fails_opens_the_circuit_for_another_break()
    {
        Down();
        var runner = CreateRunner();
        await Fail(runner, 3);

        _clock.Advance(s_break);
        Assert.Equal(AthenaErrorCodes.RequestFailed, await CodeOf(runner));
        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);

        _clock.Advance(s_break - TimeSpan.FromSeconds(1));
        Assert.Equal(AthenaErrorCodes.CircuitOpen, await CodeOf(runner));

        _clock.Advance(TimeSpan.FromSeconds(1));
        Up();
        Assert.Null(await CodeOf(runner));
        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
    }

    [Fact]
    public async Task Only_one_query_probes_at_a_time()
    {
        Down();
        var runner = CreateRunner();
        await Fail(runner, 3);
        _clock.Advance(s_break);

        var release = new TaskCompletionSource<StartQueryExecutionResponse>();
        _start = () => release.Task;
        var probe = runner.ExecuteAsync("SELECT 1");

        Assert.Equal(AthenaCircuitState.HalfOpen, runner.CircuitState);
        Assert.Equal(AthenaErrorCodes.CircuitOpen, await CodeOf(runner));

        release.SetResult(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        await probe;

        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
    }

    [Fact]
    public async Task A_probe_that_is_cancelled_leaves_the_place_to_the_next_query()
    {
        Down();
        var runner = CreateRunner();
        await Fail(runner, 3);
        _clock.Advance(s_break);

        using var cancel = new CancellationTokenSource();
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());

                return new StartQueryExecutionResponse();
            });

        var probe = runner.ExecuteAsync(new AthenaStatement("SELECT 1", []), cancel.Token);
        Assert.Equal(AthenaCircuitState.HalfOpen, runner.CircuitState);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);

        Assert.Equal(AthenaCircuitState.HalfOpen, runner.CircuitState);

        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Started());

        Assert.Null(await CodeOf(runner));
        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
    }

    [Fact]
    public async Task A_query_that_began_before_the_circuit_opened_does_not_close_it()
    {
        var release = new TaskCompletionSource<StartQueryExecutionResponse>();
        _start = () => release.Task;
        var runner = CreateRunner();
        var early = runner.ExecuteAsync("SELECT 1");

        Down();
        await Fail(runner, 3);
        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);

        release.SetResult(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        await early;

        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
    }

    [Fact]
    public async Task A_query_that_began_before_the_circuit_opened_does_not_take_the_place_of_the_probe()
    {
        var early = new TaskCompletionSource<StartQueryExecutionResponse>();
        _start = () => early.Task;
        var runner = CreateRunner();
        var first = runner.ExecuteAsync("SELECT 1");

        Down();
        await Fail(runner, 3);
        _clock.Advance(s_break);

        var probe = new TaskCompletionSource<StartQueryExecutionResponse>();
        _start = () => probe.Task;
        var probing = runner.ExecuteAsync("SELECT 2");
        Assert.Equal(AthenaCircuitState.HalfOpen, runner.CircuitState);

        early.SetResult(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        await first;

        Assert.Equal(AthenaCircuitState.HalfOpen, runner.CircuitState);
        Assert.Equal(AthenaErrorCodes.CircuitOpen, await CodeOf(runner));

        probe.SetResult(new StartQueryExecutionResponse { QueryExecutionId = "q-2" });
        await probing;

        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
    }

    // ---- what is told

    [Fact]
    public async Task The_listeners_hear_every_change_of_the_state()
    {
        Down();
        var runner = CreateRunner();
        await Fail(runner, 3);
        _clock.Advance(s_break);
        Up();
        await CodeOf(runner);

        var changes = _events.OfType<AthenaCircuitStateChangedEvent>().ToList();

        Assert.Equal(
            [AthenaCircuitState.Open, AthenaCircuitState.HalfOpen, AthenaCircuitState.Closed],
            changes.Select(c => c.State));
        Assert.Equal(
            [AthenaCircuitState.Closed, AthenaCircuitState.Open, AthenaCircuitState.HalfOpen],
            changes.Select(c => c.PreviousState));
        Assert.Equal(3, changes[0].Failures);
        Assert.Equal(s_break, changes[0].OpenFor);
        Assert.Null(changes[1].OpenFor);
        Assert.Equal(0, changes[2].Failures);
    }

    // ---- what it does not touch

    [Fact]
    public async Task An_answer_from_the_cache_needs_no_athena_and_comes_while_the_circuit_is_open()
    {
        _options.CacheDuration = TimeSpan.FromMinutes(5);
        var runner = CreateRunner();
        var cached = new CachingAthenaQueryRunner(runner, Options.Create(_options), _clock);

        await cached.ExecuteAsync("SELECT 'warm'");

        Down();
        await Fail(runner, 3);

        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
        await cached.ExecuteAsync("SELECT 'warm'");

        var error = await Assert.ThrowsAnyAsync<GraphQLException>(() => cached.ExecuteAsync("SELECT 'cold'"));
        Assert.Equal(AthenaErrorCodes.CircuitOpen, error.Errors[0].Code);
    }

    [Fact]
    public async Task The_clock_of_the_circuit_breaker_is_the_one_of_the_container()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_athena);
        services.AddSingleton<TimeProvider>(_clock);
        services.AddAthenaGateway(o =>
        {
            o.MaxRetries = 0;
            o.CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = 2, BreakDuration = s_break };
        });
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<AthenaQueryRunner>();

        Down();
        await Fail(runner, 2);
        Assert.Equal(AthenaErrorCodes.CircuitOpen, await CodeOf(runner));

        _clock.Advance(s_break);
        Up();

        Assert.Null(await CodeOf(runner));
        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
    }

    // ---- the options

    [Theory]
    [InlineData(0, 30)]
    [InlineData(-1, 30)]
    [InlineData(3, 0)]
    [InlineData(3, -5)]
    public void A_threshold_or_a_break_that_cannot_work_is_refused(int threshold, int seconds)
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions
        {
            CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = threshold, BreakDuration = TimeSpan.FromSeconds(seconds) }
        });

        Assert.True(result.Failed);
        Assert.Contains("CircuitBreaker", result.FailureMessage);
    }

    [Fact]
    public void The_defaults_of_the_circuit_breaker_are_valid()
    {
        var breaker = new AthenaCircuitBreakerOptions();

        Assert.Equal(5, breaker.FailureThreshold);
        Assert.Equal(TimeSpan.FromSeconds(30), breaker.BreakDuration);
        Assert.True(new AthenaOptionsValidator().Validate(null, new AthenaOptions { CircuitBreaker = breaker }).Succeeded);
        Assert.True(new AthenaOptionsValidator().Validate(null, new AthenaOptions()).Succeeded);
    }

    // ---- helpers

    private AthenaQueryRunner CreateRunner()
        => new(
            _athena,
            Options.Create(_options),
            NullLogger<AthenaQueryRunner>.Instance,
            listeners: [new Recorder(_events)],
            timeProvider: _clock);

    private static async Task<string?> CodeOf(AthenaQueryRunner runner)
    {
        try
        {
            await runner.ExecuteAsync("SELECT 1");

            return null;
        }
        catch (GraphQLException ex)
        {
            return ex.Errors[0].Code;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.GetType().Name;
        }
    }

    private static async Task Fail(AthenaQueryRunner runner, int times)
    {
        for (var i = 0; i < times; i++)
        {
            Assert.NotNull(await CodeOf(runner));
        }
    }

    private void Down()
        => _start = () => Task.FromException<StartQueryExecutionResponse>(new InternalServerException("Athena is down"));

    private void Up() => _start = Started;

    private static Task<StartQueryExecutionResponse> Started()
        => Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });

    private static GetQueryExecutionResponse Status(QueryExecutionState state, int? category = null, bool? retryable = null)
        => new()
        {
            QueryExecution = new QueryExecution
            {
                Status = new QueryExecutionStatus
                {
                    State = state,
                    StateChangeReason = "reason",
                    AthenaError = category is null && retryable is null
                        ? null
                        : new AthenaError { ErrorCategory = category, Retryable = retryable }
                },
                Statistics = new QueryExecutionStatistics { DataScannedInBytes = 0 }
            }
        };

    private static MeterListener Listen(List<string> counted)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == AthenaDiagnostics.Name && instrument.Name == "athena.queries")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (!ReferenceEquals(s_current.Value, counted))
            {
                return;
            }

            foreach (var tag in tags)
            {
                if (tag.Key == "outcome")
                {
                    lock (counted)
                    {
                        counted.Add((string)tag.Value!);
                    }
                }
            }
        });
        listener.Start();

        return listener;
    }

    private sealed class Recorder(List<object> events) : AthenaDiagnosticEventListener
    {
        public override void QueryCompleted(AthenaQueryCompletedEvent e)
        {
            lock (events)
            {
                events.Add(e);
            }
        }

        public override void CircuitStateChanged(AthenaCircuitStateChangedEvent e)
        {
            lock (events)
            {
                events.Add(e);
            }
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

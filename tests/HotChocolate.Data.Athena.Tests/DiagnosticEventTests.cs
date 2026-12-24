using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// HC-09: IAthenaDiagnosticEventListener tells what happens to a query
public class DiagnosticEventTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly Recorder _events = new();

    private readonly AthenaOptions _options = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2),
        RetryDelay = TimeSpan.FromMilliseconds(1),
        Jitter = 0
    };

    public DiagnosticEventTests()
    {
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
    }

    // ---- start and completion

    [Fact]
    public async Task A_query_that_succeeds_is_started_and_completed_once()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner().ExecuteAsync(new AthenaStatement("SELECT 1", []) { WorkGroup = "wg" });

        Assert.Equal(["started", "completed"], _events.Names);

        var started = Assert.IsType<AthenaQueryStartedEvent>(_events.All[0]);
        Assert.Equal("q-1", started.QueryExecutionId);
        Assert.Equal(0, started.Attempt);
        Assert.Equal("wg", started.WorkGroup);
        Assert.Null(started.Principal);

        var completed = Assert.IsType<AthenaQueryCompletedEvent>(_events.All[1]);
        Assert.Equal(AthenaQueryOutcome.Succeeded, completed.Outcome);
        Assert.Equal("q-1", completed.QueryExecutionId);
        Assert.Equal(1, completed.Attempts);
        Assert.Equal(1_048_576, completed.DataScannedInBytes);
        Assert.True(completed.ReusedPreviousResult);
        Assert.Null(completed.ErrorCode);
        Assert.True(completed.Duration >= TimeSpan.Zero);
    }

    [Fact]
    public async Task The_workgroup_of_the_gateway_is_told_when_the_statement_has_none()
    {
        _options.WorkGroup = "gateway-group";
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner().ExecuteAsync("SELECT 1");

        Assert.Equal("gateway-group", _events.Of<AthenaQueryStartedEvent>().Single().WorkGroup);
    }

    [Fact]
    public async Task The_principal_of_the_statement_is_told()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner().ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "tenant-7" });

        Assert.Equal("tenant-7", _events.Of<AthenaQueryStartedEvent>().Single().Principal);
        Assert.Equal("tenant-7", _events.Of<AthenaQueryCompletedEvent>().Single().Principal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_statement_has_its_values_replaced_unless_the_server_wants_them(bool includeValues)
    {
        _options.IncludeValuesInDiagnostics = includeValues;
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner().ExecuteAsync("SELECT * FROM t WHERE a = 'secret'");

        foreach (var sql in new[] { _events.Of<AthenaQueryStartedEvent>().Single().Sql, _events.Of<AthenaQueryCompletedEvent>().Single().Sql })
        {
            Assert.Equal(includeValues, sql.Contains("secret"));
            Assert.Contains("FROM t", sql);
        }
    }

    [Fact]
    public async Task A_query_that_fails_for_good_completes_with_its_error_code()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.FAILED, retryable: false));

        await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(["started", "completed"], _events.Names);

        var completed = _events.Of<AthenaQueryCompletedEvent>().Single();
        Assert.Equal(AthenaQueryOutcome.Failed, completed.Outcome);
        Assert.Equal(AthenaErrorCodes.QueryFailed, completed.ErrorCode);
        Assert.Equal("q-1", completed.QueryExecutionId);
        Assert.Equal(1, completed.Attempts);
        Assert.Equal(0, completed.DataScannedInBytes);
    }

    [Fact]
    public async Task A_query_that_does_not_fit_the_limit_completes_without_having_started()
    {
        _options.MaxQueryLength = 10;

        await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1 FROM a_table"));

        var completed = Assert.Single(_events.All.OfType<AthenaQueryCompletedEvent>());
        Assert.Empty(_events.Of<AthenaQueryStartedEvent>());
        Assert.Equal(AthenaQueryOutcome.Failed, completed.Outcome);
        Assert.Equal(AthenaErrorCodes.QueryTooLarge, completed.ErrorCode);
        Assert.Equal(0, completed.Attempts);
        Assert.Null(completed.QueryExecutionId);
    }

    [Fact]
    public async Task A_stored_result_is_started_with_the_events_but_a_job_and_the_reading_of_a_page_are_not()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));
        var runner = CreateRunner();

        await runner.StartAsync(new AthenaStatement("SELECT 1", []));
        Assert.Equal(["started", "completed"], _events.Names);

        await runner.BeginAsync(new AthenaStatement("SELECT 2", []));
        await runner.ReadAsync("q-1", null, 10);

        Assert.Equal(["started", "completed"], _events.Names);
    }

    [Fact]
    public async Task A_query_that_runs_out_of_time_completes_as_timed_out()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.RUNNING));

        await Assert.ThrowsAnyAsync<GraphQLException>(
            () => CreateRunner().ExecuteAsync(new AthenaStatement("SELECT 1", []) { Timeout = TimeSpan.FromMilliseconds(100) }));

        var completed = _events.Of<AthenaQueryCompletedEvent>().Single();
        Assert.Equal(AthenaQueryOutcome.TimedOut, completed.Outcome);
        Assert.Equal(AthenaErrorCodes.QueryTimeout, completed.ErrorCode);
    }

    [Fact]
    public async Task A_query_the_caller_gives_up_on_completes_as_cancelled()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.RUNNING));
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateRunner().ExecuteAsync("SELECT 1", caller.Token));

        var completed = _events.Of<AthenaQueryCompletedEvent>().Single();
        Assert.Equal(AthenaQueryOutcome.Cancelled, completed.Outcome);
        Assert.Null(completed.ErrorCode);
    }

    // ---- retry

    [Fact]
    public async Task A_restart_is_a_retry_and_another_start_but_one_completion()
    {
        SetStarts(Started("q-1"), Started("q-2"));
        SetStates(
            Status(QueryExecutionState.FAILED, retryable: true),
            Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner().ExecuteAsync("SELECT 1");

        Assert.Equal(["started", "retried", "started", "completed"], _events.Names);

        var retried = _events.Of<AthenaQueryRetriedEvent>().Single();
        Assert.Equal("q-1", retried.QueryExecutionId);
        Assert.Equal(0, retried.Attempt);
        Assert.Equal(_options.RetryDelay, retried.Delay);
        Assert.False(string.IsNullOrEmpty(retried.Reason));

        var started = _events.Of<AthenaQueryStartedEvent>();
        Assert.Equal([0, 1], started.Select(s => s.Attempt));
        Assert.Equal(["q-1", "q-2"], started.Select(s => s.QueryExecutionId));

        var completed = _events.Of<AthenaQueryCompletedEvent>().Single();
        Assert.Equal(2, completed.Attempts);
        Assert.Equal("q-2", completed.QueryExecutionId);
        Assert.Equal(AthenaQueryOutcome.Succeeded, completed.Outcome);
    }

    [Fact]
    public async Task The_pause_before_a_retry_doubles_as_the_gateway_does()
    {
        _options.MaxRetries = 2;
        _options.RetryDelay = TimeSpan.FromMilliseconds(3);
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.FAILED, retryable: true));

        await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        var retries = _events.Of<AthenaQueryRetriedEvent>();
        Assert.Equal([0, 1], retries.Select(r => r.Attempt));
        Assert.Equal([TimeSpan.FromMilliseconds(3), TimeSpan.FromMilliseconds(6)], retries.Select(r => r.Delay));
        Assert.Equal(3, _events.Of<AthenaQueryStartedEvent>().Count);
        Assert.Equal(3, _events.Of<AthenaQueryCompletedEvent>().Single().Attempts);
    }

    // ---- throttling

    [Fact]
    public async Task A_call_that_athena_throttles_is_told_with_its_pause()
    {
        SetStarts(Throttled, Throttled, Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await CreateRunner().ExecuteAsync("SELECT 1");

        var throttled = _events.Of<AthenaApiThrottledEvent>();
        Assert.Equal([0, 1], throttled.Select(t => t.Attempt));
        Assert.Equal([TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2)], throttled.Select(t => t.Delay));
        Assert.All(throttled, t =>
        {
            Assert.Equal("start", t.Call);
            Assert.Equal(AthenaThrottleSource.Athena, t.Source);
            Assert.False(t.GaveUp);
        });
        Assert.Equal(["throttled", "throttled", "started", "completed"], _events.Names);
    }

    [Fact]
    public async Task The_call_that_the_gateway_stops_repeating_says_that_it_gave_up()
    {
        _options.MaxRetries = 2;
        SetStarts(Throttled);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.Throttled, exception.Errors[0].Code);
        Assert.Equal([false, false, true], _events.Of<AthenaApiThrottledEvent>().Select(t => t.GaveUp));
        Assert.Equal(TimeSpan.Zero, _events.Of<AthenaApiThrottledEvent>().Last().Delay);

        var completed = _events.Of<AthenaQueryCompletedEvent>().Single();
        Assert.Equal(AthenaErrorCodes.Throttled, completed.ErrorCode);
        Assert.Equal(0, completed.Attempts);
    }

    [Fact]
    public async Task The_status_poll_that_is_throttled_is_told_with_its_kind()
    {
        SetStarts(Started("q-1"));
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => throw new AmazonAthenaException("Rate exceeded") { ErrorCode = "ThrottlingException" },
                _ => Task.FromResult(Status(QueryExecutionState.SUCCEEDED)));

        await CreateRunner().ExecuteAsync("SELECT 1");

        Assert.Equal("status", _events.Of<AthenaApiThrottledEvent>().Single().Call);
    }

    [Fact]
    public async Task A_call_that_waits_for_the_rate_limit_of_the_gateway_is_told_as_a_throttle_of_the_gateway()
    {
        _options.ApiRateLimits.Start = new AthenaApiRate { CallsPerSecond = 20, Burst = 1 };
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));
        var runner = CreateRunner().WithStoppedRateClock(_options.ApiRateLimits);

        await runner.ExecuteAsync("SELECT 1");
        Assert.Empty(_events.Of<AthenaApiThrottledEvent>());

        await runner.ExecuteAsync("SELECT 2");

        var throttled = _events.Of<AthenaApiThrottledEvent>().Single();
        Assert.Equal(AthenaThrottleSource.Gateway, throttled.Source);
        Assert.Equal("start", throttled.Call);
        Assert.False(throttled.GaveUp);
        Assert.True(throttled.Delay > TimeSpan.Zero);
    }

    // ---- the cache

    [Fact]
    public async Task A_result_from_the_cache_is_told_with_its_age()
    {
        var time = new FakeTime(DateTimeOffset.Parse("2025-01-01T10:00:00Z"));
        var inner = new CountingRunner();
        var runner = CreateCaching(inner, o => o.CacheDuration = TimeSpan.FromMinutes(5), time);

        await runner.ExecuteAsync("SELECT * FROM t WHERE a = 'secret'");
        time.Advance(TimeSpan.FromSeconds(30));
        await runner.ExecuteAsync("SELECT * FROM t WHERE a = 'secret'");

        Assert.Equal(1, inner.Calls);

        var hit = _events.Of<AthenaCacheHitEvent>().Single();
        Assert.Equal(TimeSpan.FromSeconds(30), hit.Age);
        Assert.Equal(DateTimeOffset.Parse("2025-01-01T10:00:00Z"), hit.CachedAt);
        Assert.DoesNotContain("secret", hit.Sql);
        Assert.Empty(_events.Of<AthenaFlightJoinedEvent>());
    }

    [Fact]
    public async Task A_statement_that_joins_a_running_one_is_told_with_the_number_of_waiters()
    {
        var inner = new CountingRunner { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var runner = CreateCaching(inner, _ => { });

        var first = runner.ExecuteAsync("SELECT 1");
        await WaitUntilAsync(() => inner.Calls == 1);
        var second = runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = null });
        var third = runner.ExecuteAsync("SELECT 1");

        Assert.Equal([2, 3], _events.Of<AthenaFlightJoinedEvent>().Select(j => j.Waiters));

        inner.Gate.SetResult();
        await Task.WhenAll(first, second, third);

        Assert.Equal(1, inner.Calls);
        Assert.Empty(_events.Of<AthenaCacheHitEvent>());
    }

    [Fact]
    public async Task A_different_statement_neither_hits_nor_joins()
    {
        var inner = new CountingRunner();
        var runner = CreateCaching(inner, o => o.CacheDuration = TimeSpan.FromMinutes(5));

        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 2");

        Assert.Empty(_events.All);
    }

    // ---- the listeners

    [Fact]
    public async Task A_listener_that_throws_does_not_touch_the_query_or_the_others()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));
        var logger = new ListLogger();
        var other = new Recorder();
        var runner = new AthenaQueryRunner(
            _athena,
            Options.Create(_options),
            logger,
            listeners: [new Throwing(), other]);

        var result = await runner.ExecuteAsync("SELECT 1");

        Assert.Equal("q-1", result.Statistics!.QueryExecutionId);
        Assert.Equal(["started", "completed"], other.Names);
        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("Throwing")));
    }

    [Fact]
    public async Task Every_listener_gets_every_event()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));
        var second = new Recorder();
        var runner = new AthenaQueryRunner(_athena, Options.Create(_options), NullLogger<AthenaQueryRunner>.Instance, listeners: [_events, second]);

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(["started", "completed"], _events.Names);
        Assert.Equal(["started", "completed"], second.Names);
    }

    [Fact]
    public async Task A_base_listener_needs_only_the_events_it_overrides()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));
        var only = new OnlyCompleted();
        var runner = new AthenaQueryRunner(_athena, Options.Create(_options), NullLogger<AthenaQueryRunner>.Instance, listeners: [only]);

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(1, only.Completed);
    }

    [Fact]
    public async Task The_listeners_of_the_container_serve_the_runner_and_the_cache()
    {
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        var services = new ServiceCollection()
            .AddSingleton(_athena)
            .AddAthenaGateway(o => o.CacheDuration = TimeSpan.FromMinutes(1))
            .AddAthenaDiagnosticListener(_events)
            .AddAthenaDiagnosticListener<OnlyCompleted>()
            .AddAthenaDiagnosticListener<OnlyCompleted>();
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IAthenaQueryRunner>();

        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(["started", "completed", "hit"], _events.Names);

        // The same type is added once, however often it is registered.
        Assert.Single(provider.GetServices<IAthenaDiagnosticEventListener>().OfType<OnlyCompleted>());
    }

    [Fact]
    public void The_event_is_built_once_for_all_listeners_and_not_at_all_without_them()
    {
        var built = 0;
        AthenaFlightJoinedEvent Build()
        {
            built++;

            return new AthenaFlightJoinedEvent("SELECT 1", null, 2);
        }

        new AthenaDiagnosticEvents(null, NullLogger.Instance).Raise(Build, static (listener, e) => listener.FlightJoined(e));
        Assert.Equal(0, built);

        var second = new Recorder();
        new AthenaDiagnosticEvents([_events, second], NullLogger.Instance).Raise(Build, static (listener, e) => listener.FlightJoined(e));
        Assert.Equal(1, built);
        Assert.Equal(["joined"], _events.Names);
        Assert.Equal(["joined"], second.Names);
    }

    [Fact]
    public void A_listener_that_is_null_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddAthenaDiagnosticListener(null!));
    }

    // ---- support

    private AthenaQueryRunner CreateRunner()
        => new(_athena, Options.Create(_options), NullLogger<AthenaQueryRunner>.Instance, listeners: [_events]);

    private CachingAthenaQueryRunner CreateCaching(IAthenaQueryRunner inner, Action<AthenaOptions> configure, TimeProvider? time = null)
    {
        configure(_options);

        return new CachingAthenaQueryRunner(inner, Options.Create(_options), time, [_events]);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private static Task<StartQueryExecutionResponse> Throttled()
        => throw new TooManyRequestsException("Too many queries");

    private static Func<Task<StartQueryExecutionResponse>> Started(string id)
        => () => Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = id });

    // The last response repeats.
    private void SetStarts(params Func<Task<StartQueryExecutionResponse>>[] responses)
    {
        var index = 0;

        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => responses[Math.Min(index++, responses.Length - 1)]());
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

    // Remembers the events in the order they came.
    private sealed class Recorder : IAthenaDiagnosticEventListener
    {
        private readonly object _sync = new();
        private readonly List<object> _all = [];

        public IReadOnlyList<object> All
        {
            get
            {
                lock (_sync)
                {
                    return [.. _all];
                }
            }
        }

        public IReadOnlyList<string> Names => All.Select(e => e switch
        {
            AthenaQueryStartedEvent => "started",
            AthenaQueryCompletedEvent => "completed",
            AthenaQueryRetriedEvent => "retried",
            AthenaApiThrottledEvent => "throttled",
            AthenaCacheHitEvent => "hit",
            AthenaFlightJoinedEvent => "joined",
            _ => "?"
        }).ToArray();

        public IReadOnlyList<T> Of<T>() => All.OfType<T>().ToArray();

        public void QueryStarted(AthenaQueryStartedEvent e) => Add(e);

        public void QueryCompleted(AthenaQueryCompletedEvent e) => Add(e);

        public void QueryRetried(AthenaQueryRetriedEvent e) => Add(e);

        public void ApiThrottled(AthenaApiThrottledEvent e) => Add(e);

        public void CacheHit(AthenaCacheHitEvent e) => Add(e);

        public void FlightJoined(AthenaFlightJoinedEvent e) => Add(e);

        public void CircuitStateChanged(AthenaCircuitStateChangedEvent e) => Add(e);

        public void CacheInvalidated(AthenaCacheInvalidatedEvent e) => Add(e);

        public void CacheRevalidated(AthenaCacheRevalidatedEvent e) => Add(e);

        public void CacheWarmed(AthenaCacheWarmedEvent e) => Add(e);

        private void Add(object e)
        {
            lock (_sync)
            {
                _all.Add(e);
            }
        }
    }

    private sealed class Throwing : AthenaDiagnosticEventListener
    {
        public override void QueryStarted(AthenaQueryStartedEvent e) => throw new InvalidOperationException("the listener is broken");

        public override void QueryCompleted(AthenaQueryCompletedEvent e) => throw new InvalidOperationException("the listener is broken");
    }

    private sealed class OnlyCompleted : AthenaDiagnosticEventListener
    {
        public int Completed { get; private set; }

        public override void QueryCompleted(AthenaQueryCompletedEvent e) => Completed++;
    }

    private sealed class CountingRunner : IAthenaQueryRunner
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

            return new AthenaResultSet(["a"], [["1"]]);
        }
    }

    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class ListLogger : ILogger<AthenaQueryRunner>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}

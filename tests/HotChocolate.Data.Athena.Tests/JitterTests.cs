using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// PERF-04: the pauses before a retry and between status polls are part left to chance
public class JitterTests
{
    private static readonly TimeSpan s_hour = TimeSpan.FromHours(1);

    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly List<AthenaQueryRetriedEvent> _retries = [];
    private readonly List<AthenaApiThrottledEvent> _throttles = [];

    public JitterTests()
    {
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
    }

    // ---- the helper

    [Fact]
    public void Without_jitter_the_pause_is_the_one_asked_for()
        => Assert.Equal(TimeSpan.FromSeconds(2), AthenaJitter.Apply(TimeSpan.FromSeconds(2), 0, () => 1));

    [Theory]
    [InlineData(0.0, 0.25, 1000)]
    [InlineData(0.5, 0.25, 875)]
    [InlineData(1.0, 0.25, 750)]
    [InlineData(1.0, 0.5, 500)]
    [InlineData(0.5, 1.0, 500)]
    [InlineData(1.0, 1.0, 0)]
    public void The_pause_loses_a_random_share_of_its_jitter(double random, double jitter, int expectedMilliseconds)
        => Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds), AthenaJitter.Apply(TimeSpan.FromSeconds(1), jitter, () => random));

    [Fact]
    public void The_pause_is_never_longer_than_the_one_asked_for()
    {
        var pause = TimeSpan.FromMilliseconds(400);

        for (var i = 0; i < 1000; i++)
        {
            var jittered = AthenaJitter.Apply(pause, 0.25);

            Assert.InRange(jittered, TimeSpan.FromMilliseconds(300), pause);
        }
    }

    [Fact]
    public void The_pauses_differ()
    {
        var pauses = Enumerable.Range(0, 50).Select(_ => AthenaJitter.Apply(TimeSpan.FromSeconds(1), 0.25)).Distinct();

        Assert.True(pauses.Count() > 10);
    }

    [Fact]
    public void A_jitter_above_one_never_makes_the_pause_negative()
        => Assert.Equal(TimeSpan.Zero, AthenaJitter.Apply(TimeSpan.FromSeconds(1), 5, () => 1));

    [Theory]
    [InlineData(1.7)]
    [InlineData(-0.4)]
    public void A_random_number_outside_zero_to_one_is_kept_inside(double random)
        => Assert.InRange(AthenaJitter.Apply(TimeSpan.FromSeconds(1), 0.5, () => random), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));

    [Fact]
    public void A_pause_of_nothing_stays_nothing()
        => Assert.Equal(TimeSpan.Zero, AthenaJitter.Apply(TimeSpan.Zero, 1, () => 0.3));

    // ---- the options

    [Fact]
    public void A_quarter_of_the_pause_is_left_to_chance_by_default()
        => Assert.Equal(0.25, new AthenaOptions().Jitter);

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void A_jitter_outside_zero_to_one_is_refused(double jitter)
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions { Jitter = jitter });

        Assert.True(result.Failed);
        Assert.Contains("Jitter", result.FailureMessage);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.25)]
    [InlineData(1)]
    public void A_jitter_from_zero_to_one_is_taken(double jitter)
        => Assert.True(new AthenaOptionsValidator().Validate(null, new AthenaOptions { Jitter = jitter }).Succeeded);

    // ---- the runner

    [Fact]
    public async Task The_pause_before_a_retry_is_jittered_and_the_event_tells_the_real_pause()
    {
        // The pauses double: 400, 800 ms; the random numbers 0.5 and 1 take 12.5 % and 25 % off.
        var numbers = new Queue<double>([0.5, 1.0]);
        var runner = CreateRunner(
            new AthenaOptions { MaxRetries = 2, RetryDelay = TimeSpan.FromMilliseconds(400), Jitter = 0.25, PollInterval = TimeSpan.FromMilliseconds(1), MaxPollInterval = TimeSpan.FromMilliseconds(2) },
            () => numbers.Dequeue());
        SetStarts(Started("q-1"), Started("q-2"), Started("q-3"));
        SetStates(Status(QueryExecutionState.FAILED, retryable: true), Status(QueryExecutionState.FAILED, retryable: true), Status(QueryExecutionState.SUCCEEDED));

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal([TimeSpan.FromMilliseconds(350), TimeSpan.FromMilliseconds(600)], _retries.Select(r => r.Delay));
    }

    [Fact]
    public async Task The_pause_after_a_throttle_is_jittered_too()
    {
        var numbers = new Queue<double>([1.0, 0.0]);
        var runner = CreateRunner(
            new AthenaOptions { MaxRetries = 3, RetryDelay = TimeSpan.FromMilliseconds(100), Jitter = 0.5, PollInterval = TimeSpan.FromMilliseconds(1), MaxPollInterval = TimeSpan.FromMilliseconds(2) },
            () => numbers.Dequeue());
        SetStarts(Throttled, Throttled, Started("q-1"));
        SetStates(Status(QueryExecutionState.SUCCEEDED));

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal([TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200)], _throttles.Select(t => t.Delay));
    }

    [Fact]
    public async Task The_pause_between_status_polls_is_jittered()
    {
        // An hour between the polls would hang the test; a full jitter with the highest random number takes it all off.
        var runner = CreateRunner(
            new AthenaOptions { PollInterval = s_hour, MaxPollInterval = s_hour, Jitter = 1 },
            () => 1.0);
        SetStarts(Started("q-1"));
        SetStates(Status(QueryExecutionState.RUNNING), Status(QueryExecutionState.RUNNING), Status(QueryExecutionState.SUCCEEDED));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []), timeout.Token);

        await _athena.Received(3).GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Without_jitter_the_pauses_are_kept_exactly()
    {
        var runner = CreateRunner(
            new AthenaOptions { MaxRetries = 2, RetryDelay = TimeSpan.FromMilliseconds(3), Jitter = 0, PollInterval = TimeSpan.FromMilliseconds(1), MaxPollInterval = TimeSpan.FromMilliseconds(2) },
            () => throw new InvalidOperationException("no random number is needed without jitter"));
        SetStarts(Started("q-1"), Started("q-2"), Started("q-3"));
        SetStates(Status(QueryExecutionState.FAILED, retryable: true), Status(QueryExecutionState.FAILED, retryable: true), Status(QueryExecutionState.SUCCEEDED));

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal([TimeSpan.FromMilliseconds(3), TimeSpan.FromMilliseconds(6)], _retries.Select(r => r.Delay));
    }

    [Fact]
    public async Task The_pauses_of_retries_differ_with_the_default_jitter()
    {
        var options = new AthenaOptions { MaxRetries = 8, RetryDelay = TimeSpan.FromTicks(500), PollInterval = TimeSpan.FromMilliseconds(1), MaxPollInterval = TimeSpan.FromMilliseconds(2) };
        var runner = CreateRunner(options, null);
        SetStarts(Started("q-1"));
        SetStates(
            [.. Enumerable.Repeat(Status(QueryExecutionState.FAILED, retryable: true), 8), Status(QueryExecutionState.SUCCEEDED)]);

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(8, _retries.Count);

        for (var attempt = 0; attempt < _retries.Count; attempt++)
        {
            var asked = TimeSpan.FromTicks(500L << attempt);

            Assert.InRange(_retries[attempt].Delay, TimeSpan.FromTicks((long)(asked.Ticks * 0.75)), asked);
        }

        Assert.NotEqual(
            _retries.Select(r => r.Delay),
            Enumerable.Range(0, 8).Select(attempt => TimeSpan.FromTicks(500L << attempt)));
    }

    // ---- helpers

    private AthenaQueryRunner CreateRunner(AthenaOptions options, Func<double>? random)
        => new(_athena, Options.Create(options), NullLogger<AthenaQueryRunner>.Instance, listeners: [new Recorder(_retries, _throttles)])
        {
            JitterSource = random
        };

    private static readonly Func<Task<StartQueryExecutionResponse>> Throttled
        = () => Task.FromException<StartQueryExecutionResponse>(new TooManyRequestsException("slow down"));

    private static Func<Task<StartQueryExecutionResponse>> Started(string id)
        => () => Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = id });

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
                    DataScannedInBytes = 0
                }
            }
        };

    private sealed class Recorder(List<AthenaQueryRetriedEvent> retries, List<AthenaApiThrottledEvent> throttles) : AthenaDiagnosticEventListener
    {
        public override void QueryRetried(AthenaQueryRetriedEvent e) => retries.Add(e);

        public override void ApiThrottled(AthenaApiThrottledEvent e) => throttles.Add(e);
    }
}

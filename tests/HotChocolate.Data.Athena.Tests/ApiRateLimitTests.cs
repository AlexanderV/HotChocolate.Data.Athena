using System.Diagnostics;
using System.Diagnostics.Metrics;
using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-25: the calls to the Athena API leave the gateway no faster than its own limit.
public class ApiRateLimitTests
{
    // The tests that count the calls which waited use a slow rate (one call a second): with a fast one the gap between two
    // calls of a busy machine is longer than the interval, the second call does not wait, and nothing is counted.
    // The meter is shared by every test of the process: only what this test counts is kept.
    private static readonly AsyncLocal<List<string>?> s_current = new();

    // ---- the token bucket

    [Fact]
    public void A_burst_goes_through_and_then_the_calls_are_spaced_by_the_rate()
    {
        var clock = new Clock();
        var limiter = new AthenaApiRateLimiter(new AthenaApiRate { CallsPerSecond = 10, Burst = 2 }, clock.Now);

        Assert.Equal(TimeSpan.Zero, limiter.Reserve());
        Assert.Equal(TimeSpan.Zero, limiter.Reserve());
        Assert.Equal(TimeSpan.FromMilliseconds(100), limiter.Reserve());
        Assert.Equal(TimeSpan.FromMilliseconds(200), limiter.Reserve());
    }

    [Fact]
    public void The_bucket_fills_while_nobody_calls_up_to_its_size()
    {
        var clock = new Clock();
        var limiter = new AthenaApiRateLimiter(new AthenaApiRate { CallsPerSecond = 10, Burst = 3 }, clock.Now);

        for (var i = 0; i < 3; i++)
        {
            limiter.Reserve();
        }

        clock.Advance(TimeSpan.FromSeconds(60));

        // A minute is long enough to fill it and no more than that.
        Assert.Equal(TimeSpan.Zero, limiter.Reserve());
        Assert.Equal(TimeSpan.Zero, limiter.Reserve());
        Assert.Equal(TimeSpan.Zero, limiter.Reserve());
        Assert.Equal(TimeSpan.FromMilliseconds(100), limiter.Reserve());
    }

    [Fact]
    public void A_call_that_waits_gets_its_turn_in_the_order_it_came()
    {
        var clock = new Clock();
        var limiter = new AthenaApiRateLimiter(new AthenaApiRate { CallsPerSecond = 4, Burst = 1 }, clock.Now);

        limiter.Reserve();
        var first = limiter.Reserve();
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var second = limiter.Reserve();

        Assert.Equal(TimeSpan.FromMilliseconds(250), first);
        Assert.Equal(TimeSpan.FromMilliseconds(400), second);
    }

    [Fact]
    public void A_call_that_gave_up_returns_its_place()
    {
        var clock = new Clock();
        var limiter = new AthenaApiRateLimiter(new AthenaApiRate { CallsPerSecond = 10, Burst = 1 }, clock.Now);

        limiter.Reserve();
        limiter.Reserve();
        limiter.Release();

        Assert.Equal(TimeSpan.FromMilliseconds(100), limiter.Reserve());
    }

    [Fact]
    public async Task A_cancelled_wait_ends_at_once()
    {
        var limiter = new AthenaApiRateLimiter(new AthenaApiRate { CallsPerSecond = 0.01, Burst = 1 }, () => Stopwatch.GetTimestamp());
        await limiter.WaitAsync(CancellationToken.None);
        using var cancel = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => limiter.WaitAsync(cancel.Token));
    }

    // ---- the options

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    [InlineData(double.NaN, 1)]
    [InlineData(double.PositiveInfinity, 1)]
    [InlineData(10, 0)]
    [InlineData(10, -3)]
    public void A_rate_that_cannot_be_kept_stops_the_start_of_the_host(double rate, int burst)
    {
        var options = new AthenaOptions { ApiRateLimits = { Start = new AthenaApiRate { CallsPerSecond = rate, Burst = burst } } };

        var result = new AthenaOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("ApiRateLimits.Start", result.FailureMessage);
    }

    [Fact]
    public void The_defaults_limit_nothing_and_a_valid_rate_is_accepted()
    {
        var limits = new AthenaOptions().ApiRateLimits;

        Assert.Null(limits.Start);
        Assert.Null(limits.Status);
        Assert.Null(limits.Results);
        Assert.Null(limits.Other);
        Assert.True(new AthenaOptionsValidator().Validate(null, new AthenaOptions
        {
            ApiRateLimits = { Results = new AthenaApiRate { CallsPerSecond = 50, Burst = 100 }, Other = new AthenaApiRate { CallsPerSecond = 0.5 } }
        }).Succeeded);
    }

    // ---- the runner

    [Fact]
    public async Task The_starts_are_spaced_and_the_other_calls_are_not_held_back()
    {
        var (runner, athena) = Runner(o => o.ApiRateLimits.Start = new AthenaApiRate { CallsPerSecond = 20, Burst = 1 });
        var watch = Stopwatch.StartNew();

        for (var i = 0; i < 4; i++)
        {
            await runner.ExecuteAsync($"SELECT {i}");
        }

        // Three of the four starts wait for 50 ms each.
        Assert.True(watch.ElapsedMilliseconds >= 130, $"The four queries took {watch.ElapsedMilliseconds} ms.");
        await athena.Received(4).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Without_a_limit_nothing_waits()
    {
        var counted = new List<string>();
        s_current.Value = counted;
        using var listener = Listen(counted);
        var (runner, _) = Runner(_ => { });

        for (var i = 0; i < 10; i++)
        {
            await runner.ExecuteAsync($"SELECT {i}");
        }

        Assert.Empty(counted);
    }

    [Fact]
    public async Task Every_call_that_waited_is_counted_by_its_kind()
    {
        var counted = new List<string>();
        s_current.Value = counted;
        using var listener = Listen(counted);
        var (runner, _) = RunnerWithStoppedClock(o =>
        {
            o.ApiRateLimits.Start = new AthenaApiRate { CallsPerSecond = 100, Burst = 1 };
            o.ApiRateLimits.Results = new AthenaApiRate { CallsPerSecond = 100, Burst = 1 };
        });

        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 2");

        Assert.Equal(["results", "start"], counted.Distinct().Order().ToArray());
    }

    [Fact]
    public async Task A_call_that_Athena_throttled_passes_the_limit_again()
    {
        var counted = new List<string>();
        s_current.Value = counted;
        using var listener = Listen(counted);
        var (runner, athena) = RunnerWithStoppedClock(o => o.ApiRateLimits.Start = new AthenaApiRate { CallsPerSecond = 100, Burst = 1 });
        var starts = 0;
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++starts == 1
                ? throw new TooManyRequestsException("slow down")
                : Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = "q-1" }));

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(2, starts);
        Assert.Contains("start", counted);
    }

    [Fact]
    public async Task The_calls_of_the_history_are_limited_with_the_others()
    {
        var counted = new List<string>();
        s_current.Value = counted;
        using var listener = Listen(counted);
        var (runner, athena) = RunnerWithStoppedClock(o => o.ApiRateLimits.Other = new AthenaApiRate { CallsPerSecond = 100, Burst = 1 });
        athena.ListQueryExecutionsAsync(Arg.Any<ListQueryExecutionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListQueryExecutionsResponse { QueryExecutionIds = [] });

        await runner.ListAsync(new AthenaHistoryQuery(), null);
        await runner.ListAsync(new AthenaHistoryQuery(), null);

        Assert.Contains("other", counted);
    }

    // ---- support

    private static MeterListener Listen(List<string> counted)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == AthenaDiagnostics.Name && instrument.Name == "athena.api.rate_limited")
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
                if (tag.Key == "call")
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

    // The buckets of the runner get nothing back as time passes: whether a call has to wait then depends on the calls before
    // it alone, not on how long the machine took between them.
    private static (AthenaQueryRunner Runner, IAmazonAthena Athena) RunnerWithStoppedClock(Action<AthenaOptions> configure)
    {
        AthenaApiRateLimits? limits = null;
        var (runner, athena) = Runner(o =>
        {
            configure(o);
            limits = o.ApiRateLimits;
        });

        var buckets = (AthenaApiRateLimiter?[])typeof(AthenaQueryRunner)
            .GetField("_limiters", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(runner)!;

        foreach (var (kind, rate) in new[]
        {
            (AthenaApiCall.Start, limits!.Start),
            (AthenaApiCall.Status, limits.Status),
            (AthenaApiCall.Results, limits.Results),
            (AthenaApiCall.Other, limits.Other)
        })
        {
            buckets[(int)kind] = rate is null ? null : new AthenaApiRateLimiter(rate, () => 0);
        }

        return (runner, athena);
    }

    private static (AthenaQueryRunner Runner, IAmazonAthena Athena) Runner(Action<AthenaOptions> configure)
    {
        var athena = Substitute.For<IAmazonAthena>();

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution { Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED } }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());

        var options = new AthenaOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(1),
            MaxPollInterval = TimeSpan.FromMilliseconds(2),
            RetryDelay = TimeSpan.FromMilliseconds(1)
        };
        configure(options);

        return (new AthenaQueryRunner(athena, Options.Create(options), NullLogger<AthenaQueryRunner>.Instance), athena);
    }

    private sealed class Clock
    {
        private long _ticks;

        public long Now() => _ticks;

        public void Advance(TimeSpan time) => _ticks += (long)(time.TotalSeconds * Stopwatch.Frequency);
    }
}

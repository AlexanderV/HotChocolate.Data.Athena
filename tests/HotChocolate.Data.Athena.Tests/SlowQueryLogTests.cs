using System.Diagnostics;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// OBS-08: a query that reached a threshold of the server leaves a log entry, an event for the listeners and a count.
// The time is the one of a manual clock that the answers of the substituted Athena advance, so no test depends on the speed of the machine.
public class SlowQueryLogTests
{
    private const long Gib = 1L << 30;
    private const long Tib = 1L << 40;

    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly Clock _clock = new();
    private readonly Listener _events = new();
    private readonly Logs _logs = new();
    private readonly List<string> _statements = [];
    private string[] _columns = ["id", "kind"];
    private string?[][] _rows = [["e-1", "click"], ["e-2", "view"]];
    private int _started;

    private readonly AthenaOptions _options = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2),
        RetryDelay = TimeSpan.FromMilliseconds(1),
        Jitter = 0,
        MaxRetries = 0
    };

    public SlowQueryLogTests()
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (_statements)
                {
                    _statements.Add(call.Arg<StartQueryExecutionRequest>().QueryString);
                }

                return new StartQueryExecutionResponse { QueryExecutionId = $"q-{Interlocked.Increment(ref _started)}" };
            });
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Results(_columns, _rows));
        Answer(QueryExecutionState.SUCCEEDED);
    }

    // ---- nothing without thresholds

    [Fact]
    public async Task Nothing_is_logged_told_or_counted_without_thresholds()
    {
        using var probe = MetricsProbe.Start();
        Answer(QueryExecutionState.SUCCEEDED, scanned: 100 * Tib, takes: TimeSpan.FromHours(3));

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Empty(_events.Slow);
        Assert.Empty(_logs.Slow);
        Assert.Empty(probe.Of("athena.queries.slow"));
    }

    [Fact]
    public void The_defaults_set_no_threshold_and_the_level_of_a_warning()
    {
        var slow = new AthenaOptions().SlowQueries;

        Assert.Null(slow.SlowThreshold);
        Assert.Null(slow.ExpensiveThresholdBytes);
        Assert.Null(slow.ExpensiveThresholdPrice);
        Assert.Null(slow.Level);
        Assert.Equal(LogLevel.Warning, slow.EffectiveLevel);
    }

    [Fact]
    public void The_category_and_the_event_id_of_the_log_are_stable()
    {
        Assert.Equal("HotChocolate.Data.Athena.SlowQueries", AthenaSlowQueryLog.Category);
        Assert.Equal(8101, AthenaSlowQueryLog.EventId.Id);
        Assert.Equal("AthenaSlowQuery", AthenaSlowQueryLog.EventId.Name);
    }

    // ---- the time

    [Fact]
    public async Task A_query_that_took_the_threshold_is_logged_told_and_counted()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30);
        Answer(QueryExecutionState.SUCCEEDED, scanned: 1000, takes: TimeSpan.FromSeconds(31));
        using var probe = MetricsProbe.Start();

        await Runner().ExecuteAsync(new AthenaStatement("SELECT a FROM t", []) { WorkGroup = "wg", Principal = "acme" });

        var slow = Assert.Single(_events.Slow);
        Assert.Equal(AthenaQueryThreshold.Duration, slow.Exceeded);
        Assert.Equal(AthenaQueryOutcome.Succeeded, slow.Outcome);
        Assert.Null(slow.ErrorCode);
        Assert.Equal("q-1", slow.QueryExecutionId);
        Assert.Equal("wg", slow.WorkGroup);
        Assert.Equal("acme", slow.Principal);
        Assert.Equal(TimeSpan.FromSeconds(31), slow.Elapsed);
        Assert.Equal(TimeSpan.FromMilliseconds(400), slow.EngineExecutionTime);
        Assert.Equal(1000, slow.DataScannedInBytes);
        Assert.Equal(2, slow.Rows);
        Assert.Equal(1, slow.Attempts);
        Assert.False(slow.ReusedPreviousResult);
        Assert.Equal(TimeSpan.FromSeconds(30), slow.SlowThreshold);
        Assert.Null(slow.ExpensiveThresholdBytes);
        Assert.Null(slow.ExpensiveThresholdPrice);
        Assert.Null(slow.EstimatedPrice);
        Assert.Null(slow.Currency);
        Assert.Contains("FROM t", slow.Sql);

        var entry = Assert.Single(_logs.Slow);
        Assert.Equal(AthenaSlowQueryLog.Category, entry.Category);
        Assert.Equal(AthenaSlowQueryLog.EventId, entry.Id);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(AthenaQueryThreshold.Duration, entry.Values["Exceeded"]);
        Assert.Equal(AthenaQueryOutcome.Succeeded, entry.Values["Outcome"]);
        Assert.Equal("q-1", entry.Values["QueryExecutionId"]);
        Assert.Equal("wg", entry.Values["WorkGroup"]);
        Assert.Equal("acme", entry.Values["Principal"]);
        Assert.Equal(31_000L, entry.Values["ElapsedMs"]);
        Assert.Equal(30_000L, entry.Values["SlowThresholdMs"]);
        Assert.Equal(1000L, entry.Values["DataScannedInBytes"]);
        Assert.Equal(2, entry.Values["Rows"]);
        Assert.Equal(1, entry.Values["Attempts"]);
        Assert.Contains("31000 ms", entry.Message);

        var counted = Assert.Single(probe.Of("athena.queries.slow"));
        Assert.Equal(1, counted.Value);
        Assert.Equal("duration", counted.Tags["reason"]);
    }

    [Fact]
    public async Task The_counter_carries_the_dimensions_of_the_metrics_the_server_switched_on()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30);
        _options.MetricDimensions = AthenaMetricDimensions.WorkGroup | AthenaMetricDimensions.Table | AthenaMetricDimensions.Tenant;
        Answer(QueryExecutionState.SUCCEEDED, scanned: 1000, takes: TimeSpan.FromSeconds(31));
        using var probe = MetricsProbe.Start();

        await Runner().ExecuteAsync(new AthenaStatement("SELECT a FROM t", []) { WorkGroup = "wg", Principal = "acme", Table = "sales.t" });

        var counted = Assert.Single(probe.Of("athena.queries.slow"));
        Assert.Equal("duration", counted.Tags["reason"]);
        Assert.Equal("wg", counted.Tags["athena.workgroup"]);
        Assert.Equal("sales.t", counted.Tags["athena.table"]);
        Assert.Equal("acme", counted.Tags["athena.tenant"]);
        Assert.False(counted.Tags.ContainsKey("athena.field"));
    }

    [Theory]
    [InlineData(29_999, false)]
    [InlineData(30_000, true)]
    [InlineData(30_001, true)]
    public async Task A_query_is_slow_when_it_took_at_least_the_threshold(int milliseconds, bool reported)
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30);
        Answer(QueryExecutionState.SUCCEEDED, takes: TimeSpan.FromMilliseconds(milliseconds));

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal(reported, _events.Slow.Count == 1);
        Assert.Equal(reported, _logs.Slow.Count == 1);
    }

    [Fact]
    public async Task A_threshold_of_zero_reports_every_query()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        var runner = Runner();

        await runner.ExecuteAsync("SELECT 1");
        await runner.ExecuteAsync("SELECT 2");

        Assert.Equal(2, _events.Slow.Count);
        Assert.All(_events.Slow, slow => Assert.Equal(TimeSpan.Zero, slow.Elapsed));
    }

    [Fact]
    public async Task The_wait_in_the_queue_of_the_gateway_is_a_part_of_the_time()
    {
        // The statement enters the gateway at the start of the clock; the first query holds the only place until the clock has moved.
        _options.MaxConcurrentQueries = 1;
        _options.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Status(release.Task.IsCompleted ? QueryExecutionState.SUCCEEDED : QueryExecutionState.RUNNING, 0, false, null)));
        using var probe = MetricsProbe.Start();
        var runner = Runner();

        var first = runner.ExecuteAsync("SELECT 1");
        await WaitUntilAsync(() => probe.Sum("athena.polls") >= 1);
        var second = runner.ExecuteAsync("SELECT 2");
        await WaitUntilAsync(() => probe.Sum("athena.queries.waiting") >= 1);

        _clock.Advance(TimeSpan.FromSeconds(40));
        release.SetResult();
        await Task.WhenAll(first, second);

        // Both took 40 seconds by the clock: the second waited for its place and ran at once.
        Assert.Equal(2, _events.Slow.Count);
        Assert.All(_events.Slow, slow => Assert.Equal(TimeSpan.FromSeconds(40), slow.Elapsed));
    }

    // ---- the bytes and the price

    [Fact]
    public async Task A_query_that_scanned_the_threshold_is_expensive_and_not_slow()
    {
        _options.SlowQueries.ExpensiveThresholdBytes = Gib;
        _options.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30);
        Answer(QueryExecutionState.SUCCEEDED, scanned: Gib, takes: TimeSpan.FromSeconds(1));
        using var probe = MetricsProbe.Start();

        await Runner().ExecuteAsync("SELECT 1");

        var slow = Assert.Single(_events.Slow);
        Assert.Equal(AthenaQueryThreshold.ScannedBytes, slow.Exceeded);
        Assert.Equal(Gib, slow.DataScannedInBytes);
        Assert.Equal(Gib, slow.ExpensiveThresholdBytes);
        Assert.Equal(TimeSpan.FromSeconds(30), slow.SlowThreshold);
        Assert.Equal("scanned_bytes", Assert.Single(probe.Of("athena.queries.slow")).Tags["reason"]);
        Assert.Equal(Gib, _logs.Slow.Single().Values["DataScannedInBytes"]);
        Assert.Equal(Gib, _logs.Slow.Single().Values["ExpensiveThresholdBytes"]);
    }

    [Fact]
    public async Task A_query_that_scanned_less_than_the_threshold_is_not_reported()
    {
        _options.SlowQueries.ExpensiveThresholdBytes = Gib;
        Answer(QueryExecutionState.SUCCEEDED, scanned: Gib - 1);

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Empty(_events.Slow);
        Assert.Empty(_logs.Slow);
    }

    [Theory]
    [InlineData("5", true)]
    [InlineData("5.01", false)]
    [InlineData("4.99", true)]
    public async Task A_query_is_expensive_when_its_price_is_at_least_the_threshold(string threshold, bool reported)
    {
        _options.PricePerTerabyte = 5m;
        _options.PriceCurrency = "EUR";
        _options.SlowQueries.ExpensiveThresholdPrice = decimal.Parse(threshold, System.Globalization.CultureInfo.InvariantCulture);
        Answer(QueryExecutionState.SUCCEEDED, scanned: Tib);
        using var probe = MetricsProbe.Start();

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal(reported, _events.Slow.Count == 1);

        if (reported)
        {
            var slow = _events.Slow.Single();
            Assert.Equal(AthenaQueryThreshold.Price, slow.Exceeded);
            Assert.Equal(5m, slow.EstimatedPrice);
            Assert.Equal("EUR", slow.Currency);
            Assert.Equal(decimal.Parse(threshold, System.Globalization.CultureInfo.InvariantCulture), slow.ExpensiveThresholdPrice);
            Assert.Equal("price", Assert.Single(probe.Of("athena.queries.slow")).Tags["reason"]);
            Assert.Equal(5m, _logs.Slow.Single().Values["EstimatedPrice"]);
            Assert.Equal("EUR", _logs.Slow.Single().Values["Currency"]);
        }
        else
        {
            Assert.Empty(probe.Of("athena.queries.slow"));
        }
    }

    [Fact]
    public async Task The_price_is_that_of_the_billed_bytes_which_have_a_minimum()
    {
        // One byte is billed as 10 MB: 10 485 760 bytes at 5 a terabyte.
        _options.PricePerTerabyte = 5m;
        _options.SlowQueries.ExpensiveThresholdPrice = 0.00004m;
        Answer(QueryExecutionState.SUCCEEDED, scanned: 1);

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal(AthenaQueryThreshold.Price, _events.Slow.Single().Exceeded);
        Assert.Equal(10_485_760m * 5m / 1_099_511_627_776m, _events.Slow.Single().EstimatedPrice);
    }

    [Fact]
    public async Task Without_the_minimum_the_bytes_are_rounded_up_to_a_megabyte()
    {
        _options.PricePerTerabyte = 5m;
        _options.MinBilledBytesPerQuery = 0;
        _options.SlowQueries.ExpensiveThresholdPrice = 0.00004m;
        Answer(QueryExecutionState.SUCCEEDED, scanned: 1);

        await Runner().ExecuteAsync("SELECT 1");

        // 1 MB at 5 a terabyte is below the threshold.
        Assert.Empty(_events.Slow);
    }

    [Fact]
    public async Task The_price_is_told_with_the_event_whenever_the_gateway_has_a_price()
    {
        _options.PricePerTerabyte = 5m;
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        Answer(QueryExecutionState.SUCCEEDED, scanned: Tib / 2);

        await Runner().ExecuteAsync("SELECT 1");

        var slow = _events.Slow.Single();
        Assert.Equal(AthenaQueryThreshold.Duration, slow.Exceeded);
        Assert.Equal(2.5m, slow.EstimatedPrice);
        Assert.Equal("USD", slow.Currency);
    }

    [Fact]
    public async Task A_query_over_several_thresholds_is_one_entry_and_one_event_and_counts_for_each_reason()
    {
        _options.PricePerTerabyte = 5m;
        _options.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30);
        _options.SlowQueries.ExpensiveThresholdBytes = Gib;
        _options.SlowQueries.ExpensiveThresholdPrice = 1m;
        Answer(QueryExecutionState.SUCCEEDED, scanned: Tib, takes: TimeSpan.FromSeconds(31));
        using var probe = MetricsProbe.Start();

        await Runner().ExecuteAsync("SELECT 1");

        var slow = Assert.Single(_events.Slow);
        Assert.Equal(AthenaQueryThreshold.Duration | AthenaQueryThreshold.ScannedBytes | AthenaQueryThreshold.Price, slow.Exceeded);
        Assert.Single(_logs.Slow);
        Assert.Equal(["duration", "price", "scanned_bytes"], probe.Of("athena.queries.slow").Select(m => (string)m.Tags["reason"]!).Order(StringComparer.Ordinal));
        Assert.All(probe.Of("athena.queries.slow"), m => Assert.Equal(1, m.Value));
        Assert.Equal(1, probe.Sum("athena.queries"));
    }

    [Fact]
    public async Task A_result_Athena_reused_scanned_and_cost_nothing_but_still_took_its_time()
    {
        _options.PricePerTerabyte = 5m;
        _options.SlowQueries.ExpensiveThresholdBytes = 1;
        _options.SlowQueries.ExpensiveThresholdPrice = 0.0001m;
        Answer(QueryExecutionState.SUCCEEDED, scanned: 5 * Gib, reused: true);

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Empty(_events.Slow);

        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        await Runner().ExecuteAsync("SELECT 1");

        var slow = Assert.Single(_events.Slow);
        Assert.Equal(AthenaQueryThreshold.Duration, slow.Exceeded);
        Assert.True(slow.ReusedPreviousResult);
        Assert.Equal(0, slow.DataScannedInBytes);
        Assert.Equal(0m, slow.EstimatedPrice);
    }

    // ---- the log

    [Theory]
    [InlineData(LogLevel.Information)]
    [InlineData(LogLevel.Error)]
    [InlineData(LogLevel.Debug)]
    public async Task The_entry_has_the_level_of_the_options(LogLevel level)
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        _options.SlowQueries.Level = level;

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal(level, _logs.Slow.Single().Level);
    }

    [Fact]
    public async Task A_level_of_None_writes_no_entry_but_the_listeners_and_the_counter_still_hear()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        _options.SlowQueries.Level = LogLevel.None;
        using var probe = MetricsProbe.Start();

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Empty(_logs.Slow);
        Assert.Single(_events.Slow);
        Assert.Single(probe.Of("athena.queries.slow"));
    }

    [Fact]
    public async Task Without_a_logger_factory_the_entry_goes_to_the_logger_of_the_runner()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        var logger = new ListLogger();

        await Runner(logger, withFactory: false).ExecuteAsync("SELECT 1");

        var entry = Assert.Single(logger.Entries, e => e.Id == AthenaSlowQueryLog.EventId);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Empty(_logs.Slow);
    }

    // ---- which queries count

    [Fact]
    public async Task A_query_that_failed_is_reported_with_its_error_and_without_the_bytes_nobody_told()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30);
        Answer(QueryExecutionState.FAILED, scanned: 777, takes: TimeSpan.FromSeconds(40), error: new AthenaError { ErrorCategory = 2, ErrorType = 1006, Retryable = false });

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"));

        var slow = Assert.Single(_events.Slow);
        Assert.Equal(AthenaQueryOutcome.Failed, slow.Outcome);
        Assert.Equal(AthenaErrorCodes.QueryFailed, slow.ErrorCode);
        Assert.Equal("q-1", slow.QueryExecutionId);
        Assert.Equal(TimeSpan.FromSeconds(40), slow.Elapsed);
        Assert.Null(slow.DataScannedInBytes);
        Assert.Null(slow.Rows);
        Assert.Null(slow.EngineExecutionTime);
        Assert.Equal(AthenaErrorCodes.QueryFailed, _logs.Slow.Single().Values["ErrorCode"]);
        Assert.Equal(AthenaQueryOutcome.Failed, _logs.Slow.Single().Values["Outcome"]);
    }

    [Fact]
    public async Task A_query_that_failed_is_not_expensive_by_bytes_that_nobody_knows()
    {
        _options.SlowQueries.ExpensiveThresholdBytes = 0;
        _options.PricePerTerabyte = 5m;
        _options.SlowQueries.ExpensiveThresholdPrice = 0;
        Answer(QueryExecutionState.FAILED, scanned: 777, error: new AthenaError { ErrorCategory = 2, Retryable = false });

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"));

        Assert.Empty(_events.Slow);
    }

    [Fact]
    public async Task A_query_stopped_over_its_budget_is_reported_with_the_bytes_it_had_scanned()
    {
        _options.MaxScannedBytesPerQuery = 1000;
        _options.SlowQueries.ExpensiveThresholdBytes = 2000;
        Answer(QueryExecutionState.RUNNING, scanned: 5000);

        var error = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, error.Errors[0].Code);

        var slow = Assert.Single(_events.Slow);
        Assert.Equal(AthenaQueryThreshold.ScannedBytes, slow.Exceeded);
        Assert.Equal(AthenaQueryOutcome.Failed, slow.Outcome);
        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, slow.ErrorCode);
        Assert.Equal(5000, slow.DataScannedInBytes);
        Assert.Equal("q-1", slow.QueryExecutionId);
    }

    [Fact]
    public async Task A_query_the_caller_cancelled_is_reported_when_it_had_run_long()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30);
        Answer(QueryExecutionState.RUNNING, takes: TimeSpan.FromSeconds(40));
        using var probe = MetricsProbe.Start();
        using var caller = new CancellationTokenSource();

        var running = Runner().ExecuteAsync("SELECT 1", caller.Token);
        await WaitUntilAsync(() => probe.Sum("athena.polls") >= 1);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        var slow = Assert.Single(_events.Slow);
        Assert.Equal(AthenaQueryOutcome.Cancelled, slow.Outcome);
        Assert.Equal(AthenaQueryThreshold.Duration, slow.Exceeded);
        Assert.True(slow.Elapsed >= TimeSpan.FromSeconds(40));
        Assert.Null(slow.DataScannedInBytes);
        Assert.Equal("q-1", slow.QueryExecutionId);
    }

    [Fact]
    public async Task A_query_that_ran_out_of_its_time_is_reported()
    {
        _options.QueryTimeout = TimeSpan.FromMilliseconds(50);
        _options.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30);
        Answer(QueryExecutionState.RUNNING, takes: TimeSpan.FromSeconds(40));

        var error = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.QueryTimeout, error.Errors[0].Code);

        var slow = Assert.Single(_events.Slow);
        Assert.Equal(AthenaQueryOutcome.TimedOut, slow.Outcome);
        Assert.Equal(AthenaErrorCodes.QueryTimeout, slow.ErrorCode);
    }

    [Fact]
    public async Task A_query_that_was_started_again_is_reported_once_with_all_its_attempts()
    {
        _options.MaxRetries = 1;
        _options.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30);
        var asked = 0;
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _clock.Advance(TimeSpan.FromSeconds(20));

                return Status(
                    Interlocked.Increment(ref asked) == 1 ? QueryExecutionState.FAILED : QueryExecutionState.SUCCEEDED,
                    10,
                    false,
                    new AthenaError { ErrorCategory = 1, Retryable = true });
            });

        await Runner().ExecuteAsync("SELECT 1");

        var slow = Assert.Single(_events.Slow);
        Assert.Equal(2, slow.Attempts);
        Assert.Equal("q-2", slow.QueryExecutionId);
        Assert.Equal(TimeSpan.FromSeconds(40), slow.Elapsed);
        Assert.Equal(AthenaQueryOutcome.Succeeded, slow.Outcome);
        Assert.Single(_logs.Slow);
    }

    [Fact]
    public async Task A_statement_that_never_reached_Athena_is_not_reported()
    {
        _options.MaxQueryLength = 10;
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        _options.SlowQueries.ExpensiveThresholdBytes = 0;
        using var probe = MetricsProbe.Start();

        var error = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT a, b, c FROM a_table_with_a_long_name"));

        Assert.Equal(AthenaErrorCodes.QueryTooLarge, error.Errors[0].Code);
        Assert.Empty(_events.Slow);
        Assert.Empty(_logs.Slow);
        Assert.Empty(probe.Of("athena.queries.slow"));
    }

    [Fact]
    public async Task A_query_whose_result_is_read_later_is_reported_without_rows()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;

        await Runner().StartAsync("SELECT 1");

        var slow = Assert.Single(_events.Slow);
        Assert.Null(slow.Rows);
        Assert.Equal("q-1", slow.QueryExecutionId);
        Assert.Null(_logs.Slow.Single().Values["Rows"]);
    }

    [Fact]
    public async Task A_query_that_runs_in_the_background_is_not_watched()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        _options.SlowQueries.ExpensiveThresholdBytes = 0;

        var id = await Runner().BeginAsync("SELECT 1");

        Assert.Equal("q-1", id);
        Assert.Empty(_events.Slow);
        Assert.Empty(_logs.Slow);
    }

    [Fact]
    public async Task A_result_served_from_the_cache_is_not_reported()
    {
        _options.CacheDuration = TimeSpan.FromMinutes(1);
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        var runner = new CachingAthenaQueryRunner(Runner(), Options.Create(_options), _clock);

        await runner.ExecuteAsync("SELECT 1");
        var again = await runner.ExecuteAsync("SELECT 1");

        Assert.True(again.FromCache);
        Assert.Single(_events.Slow);
        Assert.Single(_logs.Slow);
    }

    [Fact]
    public async Task Statements_that_join_a_run_are_reported_once()
    {
        _options.CacheDuration = TimeSpan.FromMinutes(1);
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        using var probe = MetricsProbe.Start();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Status(release.Task.IsCompleted ? QueryExecutionState.SUCCEEDED : QueryExecutionState.RUNNING, 0, false, null)));
        var runner = new CachingAthenaQueryRunner(Runner(), Options.Create(_options), _clock);

        var all = Enumerable.Range(0, 3).Select(_ => runner.ExecuteAsync("SELECT 1")).ToArray();
        await WaitUntilAsync(() => probe.Sum("athena.flight.joined") >= 2);
        release.SetResult();
        await Task.WhenAll(all);

        Assert.Single(_events.Slow);
        Assert.Single(_logs.Slow);
        Assert.Single(probe.Of("athena.queries.slow"));
    }

    // ---- what must not break a query

    [Fact]
    public async Task A_listener_that_throws_stops_neither_the_others_nor_the_log_nor_the_query()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        var logger = new ListLogger();
        var runner = new AthenaQueryRunner(
            _athena,
            Options.Create(_options),
            logger,
            listeners: [new Throwing(), _events],
            timeProvider: _clock,
            loggerFactory: _logs.Factory());

        var result = await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(2, result.Rows.Count);
        Assert.Single(_events.Slow);
        Assert.Single(_logs.Slow);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Throwing"));
    }

    [Fact]
    public async Task A_logger_that_throws_does_not_fail_the_query_and_does_not_keep_the_event_from_the_listeners()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        _logs.Throws = true;
        var logger = new ListLogger();
        using var probe = MetricsProbe.Start();

        var result = await Runner(logger).ExecuteAsync("SELECT 1");

        Assert.Equal(2, result.Rows.Count);
        Assert.Single(_events.Slow);
        Assert.Single(probe.Of("athena.queries.slow"));
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("slow"));
    }

    // ---- the text of the statement: the rules of the audit

    [Fact]
    public async Task The_statement_is_written_with_its_values_replaced()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        var executor = await CreateAsync();

        var json = await RunAsync(executor, "{ events(where: { kind: { eq: \"top-secret\" } }) { id kind } }");

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Contains("top-secret", _statements.Single());

        var slow = Assert.Single(_events.Slow);
        Assert.Contains("\"kind\"", slow.Sql);
        Assert.DoesNotContain("top-secret", slow.Sql);

        var entry = Assert.Single(_logs.Slow);
        Assert.DoesNotContain("top-secret", entry.Message);
        Assert.DoesNotContain("top-secret", string.Join(' ', entry.Values.Values.Select(v => v?.ToString())));
        Assert.Contains("\"kind\"", entry.Message);
    }

    [Fact]
    public async Task The_redacted_detail_shows_no_values_even_when_the_diagnostics_of_the_server_do()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        var executor = await CreateAsync(configure: o => o.IncludeValuesInDiagnostics = true);

        await RunAsync(executor, "{ events(where: { kind: { eq: \"top-secret\" } }) { id kind } }");

        Assert.Contains("top-secret", _statements.Single());

        var slow = Assert.Single(_events.Slow);
        Assert.DoesNotContain("top-secret", slow.Sql);
        Assert.DoesNotContain("top-secret", Assert.Single(_logs.Slow).Message);
    }

    [Fact]
    public async Task A_statement_the_audit_keeps_out_of_its_entries_is_kept_out_of_the_log_too()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        _columns = ["id", "kind", "text"];
        var executor = await CreateAsync();

        // `notes` has an entity with AuditDetail.Basic, `quiet` has a query with AuditDetail.Off.
        await RunAsync(executor, "{ notes { id text } }");
        await RunAsync(executor, "{ quiet { id } }");

        Assert.Equal(2, _events.Slow.Count);
        Assert.All(_events.Slow, slow => Assert.Null(slow.Sql));
        Assert.Equal(2, _logs.Slow.Count);
        Assert.All(_logs.Slow, entry =>
        {
            Assert.Null(entry.Values["Sql"]);
            Assert.DoesNotContain("SELECT", entry.Message, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal(["Query.notes", "Query.quiet"], _events.Slow.Select(s => s.Field).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_full_detail_shows_values_only_when_the_diagnostics_of_the_server_do(bool includeValues)
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        var executor = await CreateAsync(configure: o => o.IncludeValuesInDiagnostics = includeValues);

        await RunAsync(executor, "{ described { id kind } }");

        var slow = Assert.Single(_events.Slow);
        Assert.Contains("\"kind\"", slow.Sql);
        Assert.Equal(includeValues, slow.Sql!.Contains("click"));
        Assert.Equal(includeValues, _logs.Slow.Single().Message.Contains("click"));
    }

    [Fact]
    public async Task The_values_of_execution_parameters_are_never_written()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        var executor = await CreateAsync(configure: o =>
        {
            o.UseExecutionParameters = true;
            o.IncludeValuesInDiagnostics = true;
        });

        await RunAsync(executor, "{ described { id kind } }");

        var slow = Assert.Single(_events.Slow);
        Assert.Contains("?", slow.Sql);
        Assert.DoesNotContain("click", slow.Sql);
        Assert.DoesNotContain("click", _logs.Slow.Single().Message);
        Assert.DoesNotContain("click", string.Join(' ', _logs.Slow.Single().Values.Values.Select(v => v?.ToString())));
    }

    [Fact]
    public async Task The_entry_of_the_audit_has_the_same_query_execution_id()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        var audit = new AuditTests.Recorder();
        var executor = await CreateAsync(s => s.AddAthenaAudit(audit.WriteAsync));

        await RunAsync(executor, "{ events { id kind } }");

        Assert.Equal(audit.Single().QueryExecutionId, Assert.Single(_events.Slow).QueryExecutionId);
        Assert.Equal(audit.Single().DataScannedInBytes, _events.Slow.Single().DataScannedInBytes);
    }

    // ---- where in the request the query came from

    [Fact]
    public async Task A_request_tells_the_operation_the_field_the_path_the_table_and_the_principal()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        _columns = ["id", "kind"];
        var executor = await CreateAsync(s => s.AddAthenaPrincipal(_ => "acme"), o => o.WorkGroup = "analytics");

        var json = await RunAsync(executor, "query Overview { events { id kind } }");

        Assert.DoesNotContain("\"errors\"", json);

        var slow = Assert.Single(_events.Slow);
        Assert.Equal("Overview", slow.Operation);
        Assert.Equal("query", slow.OperationType);
        Assert.Equal("Query.events", slow.Field);
        Assert.Equal("events", slow.Path);
        Assert.Equal("\"events\"", slow.Table);
        Assert.Equal("acme", slow.Principal);
        Assert.Equal("analytics", slow.WorkGroup);
        Assert.Equal(TimeSpan.FromSeconds(31), slow.Elapsed);

        var entry = Assert.Single(_logs.Slow);
        Assert.Equal("Overview", entry.Values["Operation"]);
        Assert.Equal("Query.events", entry.Values["Field"]);
        Assert.Equal("acme", entry.Values["Principal"]);
        Assert.Equal("\"events\"", entry.Values["Table"]);
        Assert.Equal("analytics", entry.Values["WorkGroup"]);
    }

    [Fact]
    public async Task A_statement_that_comes_from_no_request_has_no_field_and_no_operation()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;

        await Runner().ExecuteAsync("SELECT 1");

        var slow = Assert.Single(_events.Slow);
        Assert.Null(slow.Operation);
        Assert.Null(slow.OperationType);
        Assert.Null(slow.Field);
        Assert.Null(slow.Path);
        Assert.Null(slow.Table);
        Assert.Null(slow.TraceId);
    }

    [Fact]
    public async Task The_trace_of_the_request_is_told_so_that_the_span_can_be_found()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        using var activity = new Activity("request").Start();

        await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal(activity.TraceId.ToString(), Assert.Single(_events.Slow).TraceId);
        Assert.Equal(activity.TraceId.ToString(), _logs.Slow.Single().Values["TraceId"]);
    }

    [Fact]
    public async Task The_gateway_of_the_container_writes_to_the_log_and_tells_the_listeners()
    {
        Answer(QueryExecutionState.SUCCEEDED, scanned: 5, takes: TimeSpan.FromSeconds(3));
        using var provider = new ServiceCollection()
            .AddSingleton(_athena)
            .AddSingleton<TimeProvider>(_clock)
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs))
            .AddAthenaDiagnosticListener(_events)
            .AddAthenaGateway(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(1);
                o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
                o.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(2);
            })
            .BuildServiceProvider();

        await provider.GetRequiredService<IAthenaQueryRunner>().ExecuteAsync("SELECT 1");

        Assert.Equal(TimeSpan.FromSeconds(3), Assert.Single(_events.Slow).Elapsed);
        Assert.Equal(AthenaSlowQueryLog.Category, Assert.Single(_logs.Slow).Category);
    }

    [Fact]
    public async Task A_filter_of_the_application_on_the_category_silences_the_log_and_leaves_the_event_and_the_counter()
    {
        using var provider = new ServiceCollection()
            .AddSingleton(_athena)
            .AddSingleton<TimeProvider>(_clock)
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs).AddFilter(AthenaSlowQueryLog.Category, LogLevel.None))
            .AddAthenaDiagnosticListener(_events)
            .AddAthenaGateway(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(1);
                o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
                o.SlowQueries.SlowThreshold = TimeSpan.Zero;
            })
            .BuildServiceProvider();
        using var probe = MetricsProbe.Start();

        await provider.GetRequiredService<IAthenaQueryRunner>().ExecuteAsync("SELECT 1");

        Assert.Empty(_logs.Slow);
        Assert.Single(_events.Slow);
        Assert.Single(probe.Of("athena.queries.slow"));
    }

    // ---- thresholds per entity, per field and by attribute

    [Fact]
    public async Task An_entity_can_lower_the_threshold_of_the_options()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.FromHours(1);
        _columns = ["id", "kind", "text"];
        var executor = await CreateAsync(s => s.ConfigureAthenaEntity<AuditTests.Event>(e => e.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30)));

        await RunAsync(executor, "{ events { id } }");
        await RunAsync(executor, "{ notes { id } }");

        // Both took 31 seconds; the notes keep the threshold of the options, so the layer of the events did not leak into the options.
        var slow = Assert.Single(_events.Slow);
        Assert.Equal("Query.events", slow.Field);
        Assert.Equal(TimeSpan.FromSeconds(30), slow.SlowThreshold);
    }

    [Fact]
    public async Task An_entity_can_lift_the_thresholds_of_the_options()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        _options.SlowQueries.ExpensiveThresholdBytes = 0;
        _options.PricePerTerabyte = 5m;
        _options.SlowQueries.ExpensiveThresholdPrice = 0;
        _columns = ["id", "kind", "text"];
        var executor = await CreateAsync(s => s.ConfigureAthenaEntity<AuditTests.Event>(e =>
        {
            e.SlowQueries.SlowThreshold = Timeout.InfiniteTimeSpan;
            e.SlowQueries.ExpensiveThresholdBytes = long.MaxValue;
            e.SlowQueries.ExpensiveThresholdPrice = decimal.MaxValue;
        }));

        await RunAsync(executor, "{ events { id } }");
        await RunAsync(executor, "{ notes { id } }");

        var slow = Assert.Single(_events.Slow);
        Assert.Equal("Query.notes", slow.Field);
        Assert.Equal(AthenaQueryThreshold.Duration | AthenaQueryThreshold.ScannedBytes | AthenaQueryThreshold.Price, slow.Exceeded);
    }

    [Fact]
    public async Task A_field_can_set_its_own_thresholds_and_its_own_level()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.FromHours(1);
        _columns = ["id", "kind", "text"];
        var executor = await CreateAsync(s => s.ConfigureAthenaField("Query.notes", f =>
        {
            f.SlowQueries.SlowThreshold = TimeSpan.Zero;
            f.SlowQueries.Level = LogLevel.Critical;
        }));

        await RunAsync(executor, "{ events { id } }");
        await RunAsync(executor, "{ notes { id } }");

        var slow = Assert.Single(_events.Slow);
        Assert.Equal("Query.notes", slow.Field);
        Assert.Equal(LogLevel.Critical, Assert.Single(_logs.Slow).Level);
    }

    [Fact]
    public async Task The_attribute_on_an_entity_sets_its_thresholds()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.FromHours(1);
        _columns = ["id"];
        var executor = await CreateAsync(configure: null, query: typeof(OwnQuery));

        await RunAsync(executor, "{ plain { id } }");
        await RunAsync(executor, "{ watched { id } }");

        var slow = Assert.Single(_events.Slow);
        Assert.Equal("OwnQuery.watched", slow.Field);
        Assert.Equal(TimeSpan.FromSeconds(30), slow.SlowThreshold);
        Assert.Equal(LogLevel.Error, Assert.Single(_logs.Slow).Level);
    }

    [Fact]
    public async Task A_user_can_have_thresholds_of_its_own()
    {
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        var principal = "free";
        var executor = await CreateAsync(s => s
            .AddAthenaPrincipal(_ => principal)
            .AddAthenaUserSettings(c => c.Principal == "vip" ? new AthenaUserSettings { Query = { SlowQueries = { SlowThreshold = TimeSpan.FromHours(1) } } } : null));

        await RunAsync(executor, "{ events { id } }");
        principal = "vip";
        await RunAsync(executor, "{ events { id } }");

        Assert.Equal(["free"], _events.Slow.Select(s => s.Principal));
    }

    [Fact]
    public async Task A_threshold_set_on_the_query_in_code_works_but_the_entry_does_not_know_the_field()
    {
        _columns = ["id"];
        // The scopes of the log (OBS-09) ask for the place of the request too, so they are off here.
        var executor = await CreateAsync(configure: o => o.LogScopes = false, query: typeof(OwnQuery));

        await RunAsync(executor, "{ late { id } }");

        // The place of the request is copied out of the context when the query is made, and only a query that is watched by then has it.
        var slow = Assert.Single(_events.Slow);
        Assert.Equal(AthenaQueryThreshold.Duration, slow.Exceeded);
        Assert.Null(slow.Field);
        Assert.Equal("\"plain\"", slow.Table);
    }

    [Fact]
    public async Task A_threshold_set_on_the_query_in_code_gives_the_entry_the_field_when_the_scopes_of_the_log_ask_for_it()
    {
        _columns = ["id"];
        var executor = await CreateAsync(configure: null, query: typeof(OwnQuery));

        await RunAsync(executor, "{ late { id } }");

        var slow = Assert.Single(_events.Slow);
        Assert.Equal("OwnQuery.late", slow.Field);
    }

    [Fact]
    public void The_attribute_properties_fill_the_settings()
    {
        var attribute = new AthenaSettingsAttribute
        {
            SlowQuerySeconds = 2.5,
            ExpensiveQueryBytes = 100,
            ExpensiveQueryPrice = 0.25,
            SlowQueryLogLevel = LogLevel.Error
        };

        var slow = attribute.Settings.SlowQueries;

        Assert.Equal(TimeSpan.FromSeconds(2.5), slow.SlowThreshold);
        Assert.Equal(100, slow.ExpensiveThresholdBytes);
        Assert.Equal(0.25m, slow.ExpensiveThresholdPrice);
        Assert.Equal(LogLevel.Error, slow.Level);
        Assert.Equal(2.5, attribute.SlowQuerySeconds);
        Assert.Equal(100, attribute.ExpensiveQueryBytes);
        Assert.Equal(0.25, attribute.ExpensiveQueryPrice);
        Assert.Equal(LogLevel.Error, attribute.SlowQueryLogLevel);
        Assert.Null(new AthenaSettingsAttribute().Settings.SlowQueries.SlowThreshold);
    }

    [Fact]
    public void A_negative_value_of_the_attribute_lifts_the_threshold_of_the_layer_before()
    {
        var slow = new AthenaSettingsAttribute { SlowQuerySeconds = -1, ExpensiveQueryBytes = -1, ExpensiveQueryPrice = -1 }.Settings.SlowQueries;

        Assert.Equal(Timeout.InfiniteTimeSpan, slow.SlowThreshold);
        Assert.Equal(long.MaxValue, slow.ExpensiveThresholdBytes);
        Assert.Equal(decimal.MaxValue, slow.ExpensiveThresholdPrice);
        Assert.False(slow.IsActive);
    }

    [Fact]
    public async Task A_threshold_a_layer_lifted_is_told_as_none_by_the_event_of_another_threshold()
    {
        _options.SlowQueries.ExpensiveThresholdBytes = 0;
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;
        var executor = await CreateAsync(s => s.ConfigureAthenaEntity<AuditTests.Event>(e => e.SlowQueries.ExpensiveThresholdBytes = long.MaxValue));

        await RunAsync(executor, "{ events { id } }");

        var slow = Assert.Single(_events.Slow);
        Assert.Equal(AthenaQueryThreshold.Duration, slow.Exceeded);
        Assert.Null(slow.ExpensiveThresholdBytes);
        Assert.Null(_logs.Slow.Single().Values["ExpensiveThresholdBytes"]);
    }

    [Fact]
    public async Task A_statement_no_executable_made_has_the_workgroup_and_the_audit_detail_of_the_options()
    {
        _options.WorkGroup = "gateway-group";
        _options.AuditDetail = AthenaAuditDetail.Basic;
        _options.SlowQueries.SlowThreshold = TimeSpan.Zero;

        await Runner().ExecuteAsync("SELECT 1");

        var slow = Assert.Single(_events.Slow);
        Assert.Equal("gateway-group", slow.WorkGroup);
        Assert.Null(slow.Sql);
        Assert.Null(_logs.Slow.Single().Values["Sql"]);
    }

    [Fact]
    public void A_layer_changes_only_what_it_sets_and_leaves_the_options_as_they_were()
    {
        var global = new AthenaOptions();
        global.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(30);
        global.SlowQueries.ExpensiveThresholdBytes = Gib;
        global.SlowQueries.Level = LogLevel.Information;
        global.Entities["Order"] = new AthenaSettings { SlowQueries = { ExpensiveThresholdBytes = 5 * Gib } };

        var resolved = AthenaSettings.Resolve(global, typeof(Order));

        Assert.Equal(TimeSpan.FromSeconds(30), resolved.SlowQueries.SlowThreshold);
        Assert.Equal(5 * Gib, resolved.SlowQueries.ExpensiveThresholdBytes);
        Assert.Equal(LogLevel.Information, resolved.SlowQueries.Level);
        Assert.Equal(Gib, global.SlowQueries.ExpensiveThresholdBytes);
        Assert.NotSame(global.SlowQueries, resolved.SlowQueries);
    }

    [Fact]
    public void The_thresholds_are_read_from_the_configuration_of_the_application()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Athena:SlowQueries:SlowThreshold"] = "00:00:30",
                ["Athena:SlowQueries:ExpensiveThresholdBytes"] = "1073741824",
                ["Athena:SlowQueries:ExpensiveThresholdPrice"] = "0.5",
                ["Athena:SlowQueries:Level"] = "Error",
                ["Athena:PricePerTerabyte"] = "5",
                ["Athena:Entities:Order:SlowQueries:SlowThreshold"] = "00:05:00"
            })
            .Build();
        using var provider = new ServiceCollection()
            .AddAthenaGateway()
            .Configure<AthenaOptions>(configuration.GetSection("Athena"))
            .BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<AthenaOptions>>().Value;

        Assert.Equal(TimeSpan.FromSeconds(30), options.SlowQueries.SlowThreshold);
        Assert.Equal(Gib, options.SlowQueries.ExpensiveThresholdBytes);
        Assert.Equal(0.5m, options.SlowQueries.ExpensiveThresholdPrice);
        Assert.Equal(LogLevel.Error, options.SlowQueries.Level);
        Assert.Equal(TimeSpan.FromMinutes(5), options.Entities["Order"].SlowQueries.SlowThreshold);
    }

    // ---- the check of the options at the start

    [Fact]
    public void Thresholds_that_mean_something_special_pass()
    {
        Assert.NotNull(Read(o =>
        {
            o.PricePerTerabyte = 5m;
            o.SlowQueries.SlowThreshold = TimeSpan.Zero;
            o.SlowQueries.ExpensiveThresholdBytes = 0;
            o.SlowQueries.ExpensiveThresholdPrice = 0;
            o.SlowQueries.Level = LogLevel.None;
            o.Entities["Order"] = new AthenaSettings
            {
                SlowQueries =
                {
                    SlowThreshold = Timeout.InfiniteTimeSpan,
                    ExpensiveThresholdBytes = long.MaxValue,
                    ExpensiveThresholdPrice = decimal.MaxValue
                }
            };
        }));
    }

    [Fact]
    public void A_lifted_price_needs_no_price_per_terabyte()
        => Assert.NotNull(Read(o => o.Fields["Query.orders"] = new AthenaSettings { SlowQueries = { ExpensiveThresholdPrice = decimal.MaxValue } }));

    [Fact]
    public void Thresholds_below_nothing_are_refused()
    {
        AssertFails(o => o.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(-5), "SlowQueries.SlowThreshold (-00:00:05) must not be negative");
        AssertFails(o => o.SlowQueries.ExpensiveThresholdBytes = -1, "SlowQueries.ExpensiveThresholdBytes (-1) must not be negative");
        AssertFails(o => o.SlowQueries.ExpensiveThresholdPrice = -1m, "SlowQueries.ExpensiveThresholdPrice (-1) must not be negative");
        AssertFails(o => o.SlowQueries.Level = (LogLevel)42, "SlowQueries.Level (42) is not a log level");
        AssertFails(
            o => o.Entities["Order"] = new AthenaSettings { SlowQueries = { SlowThreshold = TimeSpan.FromSeconds(-5) } },
            "Entities[\"Order\"].SlowQueries.SlowThreshold (-00:00:05) must not be negative");
        AssertFails(
            o => o.Fields["Query.orders"] = new AthenaSettings { SlowQueries = { ExpensiveThresholdBytes = -1 } },
            "Fields[\"Query.orders\"].SlowQueries.ExpensiveThresholdBytes (-1) must not be negative");
    }

    [Fact]
    public void A_threshold_in_money_needs_a_price_per_terabyte_wherever_it_is_set()
    {
        AssertFails(o => o.SlowQueries.ExpensiveThresholdPrice = 1m, "SlowQueries.ExpensiveThresholdPrice (1) needs PricePerTerabyte");
        AssertFails(
            o => o.Entities["Order"] = new AthenaSettings { SlowQueries = { ExpensiveThresholdPrice = 1m } },
            "Entities[\"Order\"].SlowQueries.ExpensiveThresholdPrice (1) needs PricePerTerabyte");
        AssertFails(
            o => o.Fields["Query.orders"] = new AthenaSettings { SlowQueries = { ExpensiveThresholdPrice = 1m } },
            "Fields[\"Query.orders\"].SlowQueries.ExpensiveThresholdPrice (1) needs PricePerTerabyte");
        AssertFails(
            o => o.Operations["abc"] = new AthenaOperationSettings { Query = { SlowQueries = { ExpensiveThresholdPrice = 1m } } },
            "Operations[\"abc\"].Query.SlowQueries.ExpensiveThresholdPrice (1) needs PricePerTerabyte");
        Assert.NotNull(Read(o =>
        {
            o.PricePerTerabyte = 5m;
            o.Entities["Order"] = new AthenaSettings { SlowQueries = { ExpensiveThresholdPrice = 1m } };
        }));
    }

    [Fact]
    public void The_thresholds_of_a_user_are_checked_like_those_of_a_layer_of_the_options()
    {
        var options = new AthenaOptions();
        var settings = new AthenaUserSettings { Query = { SlowQueries = { ExpensiveThresholdPrice = 1m, Level = (LogLevel)42 } } };

        var failures = AthenaOptionsValidator.Check(settings, options);

        Assert.Contains(failures, f => f.Contains("Query.SlowQueries.ExpensiveThresholdPrice (1) needs PricePerTerabyte"));
        Assert.Contains(failures, f => f.Contains("Query.SlowQueries.Level (42) is not a log level"));

        options.PricePerTerabyte = 5m;

        Assert.DoesNotContain(AthenaOptionsValidator.Check(settings, options), f => f.Contains("needs PricePerTerabyte"));
    }

    // ---- support

    private AthenaQueryRunner Runner(ILogger<AthenaQueryRunner>? logger = null, bool withFactory = true)
        => new(
            _athena,
            Options.Create(_options),
            logger ?? NullLogger<AthenaQueryRunner>.Instance,
            listeners: [_events],
            timeProvider: _clock,
            loggerFactory: withFactory ? _logs.Factory() : null);

    private async Task<IRequestExecutor> CreateAsync(Action<IServiceCollection>? services = null, Action<AthenaOptions>? configure = null, Type? query = null)
    {
        var collection = new ServiceCollection()
            .AddSingleton(_athena)
            .AddSingleton<TimeProvider>(_clock)
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs))
            .AddAthenaDiagnosticListener(_events);

        services?.Invoke(collection);

        // The statement of the options of the test carries its own copy of the thresholds, so what the test set is applied to the gateway.
        var thresholds = _options.SlowQueries;

        Answer(QueryExecutionState.SUCCEEDED, scanned: 4096, takes: TimeSpan.FromSeconds(31));

        var builder = collection
            .AddAthenaGateway(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(1);
                o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
                o.MaxRetries = 0;
                o.RequirePartitionFilter = false;
                o.PricePerTerabyte = _options.PricePerTerabyte;
                o.SlowQueries = thresholds;
                configure?.Invoke(o);
            })
            .AddGraphQLServer();

        builder = query is null ? builder.AddQueryType<AuditTests.Query>() : builder.AddQueryType(query);

        return await TestGateway.BuildAsync(builder.AddFiltering().AddSorting().ModifyCostOptions(o => o.EnforceCostLimits = false));
    }

    private static async Task<string> RunAsync(IRequestExecutor executor, string query)
        => (await executor.ExecuteAsync(query)).ToJson();

    private void Answer(QueryExecutionState state, long scanned = 0, TimeSpan? takes = null, bool reused = false, AthenaError? error = null)
        => _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _clock.Advance(takes ?? TimeSpan.Zero);

                return Status(state, scanned, reused, error);
            });

    private static GetQueryExecutionResponse Status(QueryExecutionState state, long scanned, bool reused, AthenaError? error)
        => new()
        {
            QueryExecution = new QueryExecution
            {
                StatementType = StatementType.DML,
                Status = new QueryExecutionStatus { State = state, StateChangeReason = "reason", AthenaError = error },
                Statistics = new QueryExecutionStatistics
                {
                    DataScannedInBytes = scanned,
                    EngineExecutionTimeInMillis = 400,
                    TotalExecutionTimeInMillis = 500,
                    ResultReuseInformation = new ResultReuseInformation { ReusedPreviousResult = reused }
                }
            }
        };

    private static GetQueryResultsResponse Results(string[] columns, params string?[][] rows)
        => new()
        {
            ResultSet = new ResultSet
            {
                ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [.. columns.Select(c => new ColumnInfo { Name = c })] },
                Rows =
                [
                    new Row { Data = [.. columns.Select(c => new Datum { VarCharValue = c })] },
                    // A row has a value for every column: the rows of the tests are cut or padded to fit the columns of the query.
                    .. rows.Select(row => new Row { Data = [.. columns.Select((_, i) => new Datum { VarCharValue = i < row.Length ? row[i] : null })] })
                ]
            }
        };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(30);

        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The condition did not come true in 30 seconds.");
            await Task.Delay(5);
        }
    }

    private static AthenaOptions Read(Action<AthenaOptions> configure)
    {
        using var provider = new ServiceCollection().AddAthenaGateway(configure).BuildServiceProvider();

        return provider.GetRequiredService<IOptions<AthenaOptions>>().Value;
    }

    private static void AssertFails(Action<AthenaOptions> configure, string message)
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Read(configure));

        Assert.Contains("AthenaOptions." + message, exception.Message);
    }

    // The clock the answers of Athena advance. The time of a query is what the clock says, whatever the machine does.
    private sealed class Clock : TimeProvider
    {
        private static readonly DateTimeOffset s_start = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override DateTimeOffset GetUtcNow() => s_start.AddTicks(Interlocked.Read(ref _ticks));

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class Listener : AthenaDiagnosticEventListener
    {
        private readonly List<AthenaSlowQueryEvent> _slow = [];

        public IReadOnlyList<AthenaSlowQueryEvent> Slow
        {
            get
            {
                lock (_slow)
                {
                    return [.. _slow];
                }
            }
        }

        public override void SlowQuery(AthenaSlowQueryEvent e)
        {
            lock (_slow)
            {
                _slow.Add(e);
            }
        }
    }

    private sealed class Throwing : AthenaDiagnosticEventListener
    {
        public override void SlowQuery(AthenaSlowQueryEvent e) => throw new InvalidOperationException("The listener is broken.");
    }

    // Takes what every logger of the factory writes; the entries of the slow query log are told apart by their category.
    private sealed class Logs : ILoggerProvider
    {
        private readonly List<Entry> _entries = [];

        public bool Throws { get; set; }

        public IReadOnlyList<Entry> Slow
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries.Where(e => e.Category == AthenaSlowQueryLog.Category)];
                }
            }
        }

        public ILoggerFactory Factory() => LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(this));

        public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

        public void Dispose()
        {
        }

        public sealed record Entry(string Category, LogLevel Level, EventId Id, string Message, IReadOnlyDictionary<string, object?> Values);

        private sealed class Sink(Logs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (owner.Throws && category == AthenaSlowQueryLog.Category)
                {
                    throw new InvalidOperationException("The log is broken.");
                }

                var values = new Dictionary<string, object?>();

                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var (key, value) in pairs)
                    {
                        values[key] = value;
                    }
                }

                lock (owner._entries)
                {
                    owner._entries.Add(new Entry(category, logLevel, eventId, formatter(state, exception), values));
                }
            }
        }
    }

    private sealed class ListLogger : ILogger<AthenaQueryRunner>
    {
        public List<(LogLevel Level, EventId Id, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, eventId, formatter(state, exception)));
            }
        }
    }

    private sealed class Order
    {
        public string Id { get; set; } = string.Empty;
    }

    [AthenaSettings(SlowQuerySeconds = 30, SlowQueryLogLevel = LogLevel.Error)]
    public class Watched
    {
        public string Id { get; set; } = string.Empty;
    }

    public class Plain
    {
        public string Id { get; set; } = string.Empty;
    }

    public class OwnQuery
    {
        public IExecutable<Plain> GetPlain(IResolverContext context) => context.AthenaQuery<Plain>("plain");

        public IExecutable<Watched> GetWatched(IResolverContext context) => context.AthenaQuery<Watched>("watched");

        public IExecutable<Plain> GetLate(IResolverContext context)
            => context.AthenaQuery<Plain>("plain").WithSettings(s => s.SlowQueries.SlowThreshold = TimeSpan.Zero);
    }
}

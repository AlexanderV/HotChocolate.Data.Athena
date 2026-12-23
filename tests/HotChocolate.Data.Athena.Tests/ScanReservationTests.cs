using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// COST-13
public class ScanReservationTests
{
    private const string TwoReads = "{ a: estimated { id } b: estimated { id } }";

    // ---- queries that run side by side

    [Fact]
    public async Task Queries_without_an_estimate_start_side_by_side()
    {
        var runner = new GatedRunner(scanned: 100, waitFor: 2) { Patience = TimeSpan.FromSeconds(20) };

        var json = await ExecuteAsync("{ a: events { id } b: events { id } }", runner, o => o.MaxScannedBytesPerRequest = 1000);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(2, runner.MaxRunning);
    }

    [Fact]
    public async Task A_query_that_does_not_fit_beside_a_running_one_waits_for_it()
    {
        // Each holds 600 of 1000: the second starts when the first has scanned its 100 and given its 600 back.
        var runner = new GatedRunner(scanned: 100, waitFor: 2);

        var json = await ExecuteAsync(TwoReads, runner, o => o.MaxScannedBytesPerRequest = 1000);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(1, runner.MaxRunning);
        Assert.Equal([1000L, 900L], runner.Budgets);
        Assert.Equal([600L, 600L], runner.Estimates);
    }

    [Fact]
    public async Task Queries_whose_estimates_fit_run_side_by_side_and_each_may_scan_what_the_others_do_not_hold()
    {
        var runner = new GatedRunner(scanned: 100, waitFor: 2) { Patience = TimeSpan.FromSeconds(20) };

        var json = await ExecuteAsync(TwoReads, runner, o => o.MaxScannedBytesPerRequest = 2000);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(2, runner.MaxRunning);
        Assert.Equal([1400L, 2000L], runner.Budgets.Order());
    }

    [Fact]
    public async Task A_query_that_failed_gives_its_bytes_back()
    {
        var runner = new GatedRunner(scanned: 100, waitFor: 2) { FailFirst = true };

        var result = await ExecuteResultAsync(TwoReads, runner, o => o.MaxScannedBytesPerRequest = 1000);

        // The first failed, the second ran after it instead of waiting for bytes that are never given back.
        Assert.Equal("failed", Assert.Single(result.Errors!).Message);
        Assert.Equal(2, runner.Calls);
        Assert.Equal(1, runner.MaxRunning);
    }

    [Fact]
    public async Task A_query_whose_estimate_exceeds_what_is_left_is_refused_before_it_starts()
    {
        var runner = new GatedRunner(scanned: 100);

        var result = await ExecuteResultAsync("{ estimated { id } }", runner, o => o.MaxScannedBytesPerRequest = 500);
        var error = Assert.Single(result.Errors!);

        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, error.Code);
        Assert.Equal("The query is expected to scan 600 bytes, the request has 500 bytes of its budget of 500 bytes left.", error.Message);
        Assert.Equal(600L, error.Extensions!["estimatedBytes"]);
        Assert.Equal(500L, error.Extensions["remainingBytes"]);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task What_the_earlier_queries_scanned_is_not_left_for_an_estimate()
    {
        // The first scans 500 of 1000; the second, expected at 600, does not start.
        var runner = new GatedRunner(scanned: 500);

        var json = await ExecuteAsync("{ serial { first { id } second { id } } }", runner, o => o.MaxScannedBytesPerRequest = 1000);

        Assert.Contains("The query is expected to scan 600 bytes, the request has 500 bytes of its budget of 1000 bytes left.", json);
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task Without_a_budget_an_estimate_holds_nothing()
    {
        var runner = new GatedRunner(scanned: 100, waitFor: 2);

        var json = await ExecuteAsync(TwoReads, runner, o => o.MaxScannedBytesPerRequest = null);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(2, runner.MaxRunning);
        Assert.Equal([null, null], runner.Budgets);
    }

    [Fact]
    public async Task The_budget_the_client_asks_for_is_what_the_estimates_divide()
    {
        var runner = new GatedRunner(scanned: 100);

        var json = await ExecuteAsync(
            "query @athena(maxScannedBytes: 500) { estimated { id } }",
            runner,
            o => o.MaxScannedBytesPerRequest = 10_000,
            builder => builder.AddAthenaDirective());

        Assert.Contains("The query is expected to scan 600 bytes, the request has 500 bytes of its budget of 500 bytes left.", json);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task A_query_waits_for_the_budget_no_longer_than_the_request_may_take()
    {
        // The first query runs for 8 s; the request may take 1 s, so the second gives up waiting. The second has to ask for
        // its bytes while the first still holds them, also on a slow machine.
        var runner = new GatedRunner(scanned: 100) { Delay = TimeSpan.FromSeconds(8) };

        var json = await ExecuteAsync(
            "query @athena(timeout: 1) { a: estimated { id } b: estimated { id } }",
            runner,
            o => o.MaxScannedBytesPerRequest = 1000,
            builder => builder.AddAthenaDirective());

        Assert.Contains(AthenaErrorCodes.QueryTimeout, json);
        Assert.Contains("the query waited for running ones to give back the scan budget they hold", json);
        Assert.Equal(1, runner.Calls);
    }

    // ---- the estimate of a query

    [Theory]
    [InlineData("{ day: { eq: \"2024-01-01\" } }", 100L)]
    [InlineData("{ day: { in: [\"2024-01-01\", \"2024-01-02\", \"2024-01-01\"] } }", 200L)]
    [InlineData("{ day: { gte: \"2024-01-01\", lte: \"2024-01-07\" } }", 700L)]
    [InlineData("{ day: { gte: \"2024-01-01\", lt: \"2024-01-08\" } }", 800L)]
    [InlineData("{ and: [{ day: { in: [\"2024-01-01\", \"2024-01-02\", \"2024-01-03\"] } }, { day: { eq: \"2024-01-02\" } }] }", 100L)]
    [InlineData("{ region: { eq: \"eu\" } }", 1000L)]
    [InlineData("{ region: { in: [\"eu\", \"us\"] }, day: { gte: \"2024-01-01\", lte: \"2024-01-30\" } }", 2000L)]
    [InlineData("{ day: { gte: \"2024-01-01\" } }", 50_000L)]
    [InlineData("{ id: { eq: \"x\" } }", 50_000L)]
    // COST-19: the values of every branch count.
    [InlineData("{ or: [{ day: { eq: \"2024-01-01\" } }, { day: { eq: \"2024-01-02\" } }] }", 200L)]
    [InlineData("{ or: [{ day: { eq: \"2024-01-01\" } }, { id: { eq: \"x\" } }] }", 50_000L)]
    public async Task The_estimate_follows_the_partitions_the_filter_leaves(string where, long expected)
        => Assert.Equal(expected, await EstimateAsync($"{{ logs(where: {where}) {{ id }} }}"));

    [Fact]
    public async Task Hidden_partitions_count_hours_and_months()
    {
        Assert.Equal(60L, await EstimateAsync(
            "{ hits(where: { at: { gte: \"2024-01-01T00:00:00Z\", lt: \"2024-01-01T05:00:00Z\" } }) { id } }"));
        Assert.Equal(3_000L, await EstimateAsync(
            "{ hits(where: { month: { gte: \"2024-01-15\", lte: \"2024-03-10\" } }) { id } }"));

        // A range of a hash goes through every bucket.
        Assert.Null(await EstimateAsync("{ hits(where: { shard: { gte: 1, lte: 2 } }) { id } }"));
        Assert.Equal(7L, await EstimateAsync("{ hits(where: { shard: { in: [1, 2, 3, 4, 5, 6, 7] } }) { id } }"));
    }

    [Fact]
    public async Task A_list_of_the_server_counts_its_values()
        => Assert.Equal(300L, await EstimateAsync("{ lastDays { id } }"));

    [Fact]
    public async Task The_layers_change_and_remove_estimates()
    {
        // The configuration replaces the attribute of the column; zero removes it, and the table estimate is left.
        Assert.Equal(70L, await EstimateAsync(
            "{ logs(where: { day: { eq: \"2024-01-01\" } }) { id } }",
            o => o.Entities["Log"] = new AthenaSettings { PartitionScanEstimates = { ["day"] = 70 } }));
        Assert.Equal(50_000L, await EstimateAsync(
            "{ logs(where: { day: { eq: \"2024-01-01\" } }) { id } }",
            o => o.Entities["Log"] = new AthenaSettings { PartitionScanEstimates = { ["day"] = 0 } }));

        // A field sets its own estimate or removes the one of the entity.
        Assert.Equal(400L, await EstimateAsync("{ estimated { id } }", o => o.Fields["Query.estimated"] = new AthenaSettings { ScanEstimate = 400 }));
        Assert.Null(await EstimateAsync("{ unestimated { id } }"));

        // The global estimate covers the entities that have none.
        Assert.Equal(900L, await EstimateAsync("{ events { id } }", o => o.ScanEstimate = 900));
        Assert.Null(await EstimateAsync("{ events { id } }"));
    }

    [Fact]
    public void The_estimates_come_from_the_configuration()
    {
        var options = new AthenaOptions();

        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Athena:ScanEstimate"] = "1000",
                ["Athena:PartitionScanEstimates:day"] = "20",
                ["Athena:Entities:Log:ScanEstimate"] = "3000",
                ["Athena:Entities:Log:PartitionScanEstimates:region"] = "40"
            })
            .Build()
            .GetSection("Athena")
            .Bind(options);

        Assert.Equal(1000, options.ScanEstimate);
        Assert.Equal(20, options.PartitionScanEstimates["day"]);
        Assert.Equal(3000, options.Entities["Log"].ScanEstimate);
        Assert.Equal(40, options.Entities["Log"].PartitionScanEstimates["region"]);
    }

    [Fact]
    public void A_part_of_a_split_list_is_expected_to_scan_its_own_values()
    {
        var map = AthenaEntityMap.For<Log>();
        var day = map.Columns.Single(c => c.Property.Name == nameof(Log.Day));
        var days = Enumerable.Range(1, 4).Select(d => (object?)new DateOnly(2024, 1, d)).ToArray();
        var query = AthenaQueryDefinition.Create(new AthenaTable("logs"), map).WhereIn(day, days);

        Assert.Equal(400L, AthenaScanEstimate.For(query, new AthenaOptions()));
        Assert.Equal(200L, AthenaScanEstimate.For(query.WithValues(query.InLists[0], days[..2]), new AthenaOptions()));
    }

    [Fact]
    public void The_partitions_of_a_range()
    {
        Assert.Equal(1, new AthenaRangeBounds(new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 1)).Partitions(AthenaPartitionTransform.Identity));
        Assert.Equal(1, new AthenaRangeBounds(new DateTime(2024, 1, 1), new DateTime(2024, 1, 1, 6, 0, 0)).Partitions(AthenaPartitionTransform.Day));
        Assert.Equal(7, new AthenaRangeBounds(new DateTime(2024, 1, 1), new DateTime(2024, 1, 1, 6, 0, 0)).Partitions(AthenaPartitionTransform.Hour));
        Assert.Equal(2, new AthenaRangeBounds(new DateOnly(2023, 12, 31), new DateOnly(2024, 1, 1)).Partitions(AthenaPartitionTransform.Year));
        Assert.Equal(11, new AthenaRangeBounds(10, 20).Partitions(AthenaPartitionTransform.Identity));
        Assert.Equal(1, new AthenaRangeBounds(20, 10).Partitions(AthenaPartitionTransform.Identity));
        Assert.Null(new AthenaRangeBounds(10, null).Partitions(AthenaPartitionTransform.Identity));
        Assert.Null(new AthenaRangeBounds("a", "z").Partitions(AthenaPartitionTransform.Truncate));
    }

    private static async Task<long?> EstimateAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var runner = new GatedRunner(scanned: 0);

        var json = await ExecuteAsync(query, runner, o =>
        {
            o.MaxScannedBytesPerRequest = null;
            configure?.Invoke(o);
        });

        Assert.DoesNotContain("errors", json);

        return Assert.Single(runner.Estimates);
    }

    private static async Task<string> ExecuteAsync(
        string query,
        IAthenaQueryRunner runner,
        Action<AthenaOptions> configure,
        Action<IRequestExecutorBuilder>? configureSchema = null)
        => (await ExecuteResultAsync(query, runner, configure, configureSchema)).ToJson();

    private static async Task<OperationResult> ExecuteResultAsync(
        string query,
        IAthenaQueryRunner runner,
        Action<AthenaOptions> configure,
        Action<IRequestExecutorBuilder>? configureSchema = null)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(runner, configure, configureSchema);

        // A reservation that is never given back would make the request wait forever.
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        return (await executor.ExecuteAsync(query, cancellation.Token)).ExpectOperationResult();
    }

    // Counts the queries that run at once. A query waits for the others to arrive, so that queries that may run side by
    // side do: for a second where the others must not come, and longer (Patience) where the test expects them, which a
    // slow machine can take its time over.
    private sealed class GatedRunner(long scanned, int waitFor = 1) : IAthenaQueryRunner
    {
        private readonly object _sync = new();
        private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _running;

        public int Calls { get; private set; }

        public int MaxRunning { get; private set; }

        public List<long?> Budgets { get; } = [];

        public List<long?> Estimates { get; } = [];

        public bool FailFirst { get; init; }

        public TimeSpan Delay { get; init; }

        public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(1);

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            int call;

            lock (_sync)
            {
                call = ++Calls;
                MaxRunning = Math.Max(MaxRunning, ++_running);
                Budgets.Add(statement.MaxScannedBytes);
                Estimates.Add(statement.ScanEstimate);

                if (Calls >= waitFor)
                {
                    _arrived.TrySetResult();
                }
            }

            try
            {
                if (waitFor > 1)
                {
                    await Task.WhenAny(_arrived.Task, Task.Delay(Patience, cancellationToken));
                }

                if (Delay > TimeSpan.Zero)
                {
                    await Task.Delay(Delay, cancellationToken);
                }

                if (FailFirst && call == 1)
                {
                    throw new GraphQLException(ErrorBuilder.New().SetMessage("failed").SetCode(AthenaErrorCodes.ServiceError).Build());
                }

                return new AthenaResultSet(["id"], [["e-1"]], new AthenaQueryStatistics($"q-{call}", scanned, default, default, default, false));
            }
            finally
            {
                lock (_sync)
                {
                    _running--;
                }
            }
        }
    }

    public class Query
    {
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        public IExecutable<Estimated> GetEstimated(IResolverContext context) => context.AthenaQuery<Estimated>("estimated");

        [AthenaSettings(ScanEstimate = 0)]
        public IExecutable<Estimated> GetUnestimated(IResolverContext context) => context.AthenaQuery<Estimated>("estimated");

        [UseFiltering]
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");

        [UseFiltering]
        public IExecutable<Hit> GetHits(IResolverContext context) => context.AthenaQuery<Hit>("hits");

        public IExecutable<Log> GetLastDays(IResolverContext context)
            => context.AthenaQuery<Log>("logs").WhereIn(l => l.Day, [new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3)]);

        public Serial GetSerial() => new();
    }

    // The second field starts after the first one has finished.
    public class Serial
    {
        public async Task<List<Estimated>> GetFirst(IResolverContext context, CancellationToken ct)
        {
            try
            {
                return await context.AthenaQuery<Estimated>("estimated").ToListAsync(ct);
            }
            finally
            {
                FirstDone.TrySetResult();
            }
        }

        public async Task<List<Estimated>> GetSecond([Parent] Serial parent, IResolverContext context, CancellationToken ct)
        {
            await parent.FirstDone.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return await context.AthenaQuery<Estimated>("estimated").ToListAsync(ct);
        }

        internal TaskCompletionSource FirstDone { get; } = new();
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }

    [AthenaSettings(ScanEstimate = 600)]
    public class Estimated
    {
        public string Id { get; set; } = string.Empty;
    }

    [AthenaSettings(ScanEstimate = 50_000, RequirePartitionFilter = false)]
    public class Log
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(ScanEstimatePerValue = 100)]
        public DateOnly? Day { get; set; }

        [AthenaPartition(ScanEstimatePerValue = 1000)]
        public string? Region { get; set; }
    }

    [AthenaSettings(RequirePartitionFilter = false)]
    public class Hit
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Transform = AthenaPartitionTransform.Hour, ScanEstimatePerValue = 10)]
        public DateTimeOffset? At { get; set; }

        [AthenaPartition(Transform = AthenaPartitionTransform.Month, ScanEstimatePerValue = 1000)]
        public DateOnly? Month { get; set; }

        [AthenaPartition(Transform = AthenaPartitionTransform.Bucket, ScanEstimatePerValue = 1)]
        public int? Shard { get; set; }
    }
}

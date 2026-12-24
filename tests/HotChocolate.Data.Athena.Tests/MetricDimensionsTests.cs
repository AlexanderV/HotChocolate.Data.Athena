using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// OBS-05: the metrics can be told apart by the workgroup, the table, the field, the operation and the tenant, within a limit of values
public class MetricDimensionsTests
{
    private static readonly string[] s_keys =
        ["athena.workgroup", "athena.table", "athena.field", "athena.operation", "athena.tenant", "athena.priority"];

    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private int _started;

    private readonly AthenaOptions _options = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2),
        RetryDelay = TimeSpan.FromMilliseconds(1),
        MaxRetries = 0,
        MetricDimensions = AllDimensions,
        PriorityClasses = { ["REPORT"] = new AthenaPriorityClass { Rank = 10 } }
    };

    public MetricDimensionsTests()
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new StartQueryExecutionResponse { QueryExecutionId = $"q-{Interlocked.Increment(ref _started)}" });
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(Results(["id"], ["1"], ["2"]));
        State(QueryExecutionState.SUCCEEDED);
    }

    private static AthenaMetricDimensions AllDimensions => AthenaMetricDimensions.All;

    // ---- the tags of a statement

    [Fact]
    public void Without_a_dimension_there_are_no_tags()
    {
        var tags = new AthenaMetricTags(new AthenaOptions()).For(Full());

        Assert.Equal(0, tags.Count);
        Assert.Equal(AthenaMetricDimensions.None, new AthenaOptions().MetricDimensions);
    }

    [Theory]
    [InlineData(AthenaMetricDimensions.WorkGroup, "athena.workgroup", "reports")]
    [InlineData(AthenaMetricDimensions.Table, "athena.table", "sales.orders")]
    [InlineData(AthenaMetricDimensions.Field, "athena.field", "Query.orders")]
    [InlineData(AthenaMetricDimensions.Operation, "athena.operation", "Orders")]
    [InlineData(AthenaMetricDimensions.Tenant, "athena.tenant", "acme")]
    [InlineData(AthenaMetricDimensions.Priority, "athena.priority", "REPORT")]
    public void A_dimension_gives_its_own_tag_and_nothing_else(AthenaMetricDimensions dimension, string key, string value)
    {
        var tags = new AthenaMetricTags(new AthenaOptions { MetricDimensions = dimension }).For(Full());

        var tag = Assert.Single(tags);
        Assert.Equal(key, tag.Key);
        Assert.Equal(value, tag.Value);
    }

    [Fact]
    public void The_dimensions_come_in_a_fixed_order()
    {
        var tags = new AthenaMetricTags(_options).For(Full());

        Assert.Equal(s_keys, tags.Select(t => t.Key));
        Assert.Equal(["reports", "sales.orders", "Query.orders", "Orders", "acme", "REPORT"], tags.Select(t => t.Value));
    }

    [Fact]
    public void The_workgroup_is_the_one_of_the_statement_then_the_one_of_the_options_then_primary()
    {
        var onlyWorkGroup = new AthenaOptions { MetricDimensions = AthenaMetricDimensions.WorkGroup };

        Assert.Equal("reports", WorkGroupOf(onlyWorkGroup, new AthenaStatement("SELECT 1", []) { WorkGroup = "reports" }));

        onlyWorkGroup.WorkGroup = "analytics";
        Assert.Equal("reports", WorkGroupOf(onlyWorkGroup, new AthenaStatement("SELECT 1", []) { WorkGroup = "reports" }));
        Assert.Equal("analytics", WorkGroupOf(onlyWorkGroup, "SELECT 1"));

        onlyWorkGroup.WorkGroup = null;
        Assert.Equal("primary", WorkGroupOf(onlyWorkGroup, "SELECT 1"));
    }

    [Theory]
    [InlineData(AthenaMetricDimensions.Table, "athena.table")]
    [InlineData(AthenaMetricDimensions.Field, "athena.field")]
    [InlineData(AthenaMetricDimensions.Operation, "athena.operation")]
    [InlineData(AthenaMetricDimensions.Tenant, "athena.tenant")]
    [InlineData(AthenaMetricDimensions.Priority, "athena.priority")]
    public void A_dimension_the_statement_has_nothing_for_is_none(AthenaMetricDimensions dimension, string key)
    {
        var tags = new AthenaMetricTags(new AthenaOptions { MetricDimensions = dimension });

        Assert.Equal(AthenaMetricTags.None, Assert.Single(tags.For("SELECT 1")).Value);
        Assert.Equal(key, Assert.Single(tags.For("SELECT 1")).Key);
        Assert.Equal(AthenaMetricTags.None, Assert.Single(tags.For(Empty(dimension))).Value);
    }

    // ---- the limit of the values

    [Fact]
    public void The_values_after_the_limit_are_other_and_the_admitted_ones_stay_what_they_are()
    {
        var tags = new AthenaMetricTags(new AthenaOptions { MetricDimensions = AthenaMetricDimensions.Operation, MetricDimensionLimit = 2 });

        Assert.Equal("A", OperationOf(tags, "A"));
        Assert.Equal("B", OperationOf(tags, "B"));
        Assert.Equal(AthenaMetricTags.Other, OperationOf(tags, "C"));
        Assert.Equal(AthenaMetricTags.Other, OperationOf(tags, "D"));
        Assert.Equal("A", OperationOf(tags, "A"));
        Assert.Equal("B", OperationOf(tags, "B"));
    }

    [Fact]
    public void A_dimension_with_nothing_to_tell_takes_no_place_of_the_limit()
    {
        var tags = new AthenaMetricTags(new AthenaOptions { MetricDimensions = AthenaMetricDimensions.Operation, MetricDimensionLimit = 1 });

        Assert.Equal(AthenaMetricTags.None, OperationOf(tags, null));
        Assert.Equal(AthenaMetricTags.None, OperationOf(tags, ""));
        Assert.Equal("A", OperationOf(tags, "A"));
    }

    [Fact]
    public void Every_dimension_has_a_limit_of_its_own()
    {
        var tags = new AthenaMetricTags(new AthenaOptions { MetricDimensions = AllDimensions, MetricDimensionLimit = 1 });

        tags.For(new AthenaStatement("SELECT 1", []) { Operation = "A", Table = "t1", Field = "f1", Principal = "p1", WorkGroup = "w1", Priority = "c1" });
        var second = tags.For(new AthenaStatement("SELECT 1", []) { Operation = "B", Table = "t2", Field = "f2", Principal = "p2", WorkGroup = "w2", Priority = "c2" });
        var again = tags.For(new AthenaStatement("SELECT 1", []) { Operation = "A", Table = "t1", Field = "f1", Principal = "p1", WorkGroup = "w1", Priority = "c1" });

        Assert.All(second, tag => Assert.Equal(AthenaMetricTags.Other, tag.Value));
        Assert.Equal(["w1", "t1", "f1", "A", "p1", "c1"], again.Select(t => t.Value));
    }

    [Fact]
    public async Task The_limit_is_exact_when_many_statements_bring_new_values_at_once()
    {
        var tags = new AthenaMetricTags(new AthenaOptions { MetricDimensions = AthenaMetricDimensions.Operation, MetricDimensionLimit = 10 });

        var values = await Task.WhenAll(Enumerable.Range(0, 400)
            .Select(i => Task.Run(() => OperationOf(tags, $"operation-{i}"))));

        Assert.Equal(11, values.Distinct().Count());
        Assert.Contains(AthenaMetricTags.Other, values);
        Assert.Equal(390, values.Count(v => v == AthenaMetricTags.Other));
    }

    [Fact]
    public void A_long_value_is_cut_and_the_cut_value_is_one_value_of_the_limit()
    {
        var tags = new AthenaMetricTags(new AthenaOptions { MetricDimensions = AthenaMetricDimensions.Operation, MetricDimensionLimit = 1 });
        var prefix = new string('x', AthenaMetricTags.MaxLength);

        var first = OperationOf(tags, prefix + "-first");
        var second = OperationOf(tags, prefix + "-second");

        Assert.Equal(prefix, first);
        Assert.Equal(128, first.Length);
        Assert.Equal(prefix, second);
        Assert.Equal(prefix, OperationOf(tags, prefix));
    }

    [Fact]
    public void A_value_of_exactly_the_longest_length_is_kept_as_it_is()
    {
        var tags = new AthenaMetricTags(new AthenaOptions { MetricDimensions = AthenaMetricDimensions.Operation });
        var value = new string('y', AthenaMetricTags.MaxLength);

        Assert.Equal(value, OperationOf(tags, value));
    }

    [Fact]
    public void The_dimensions_and_the_limit_are_read_from_the_options_for_every_statement()
    {
        var options = new AthenaOptions { MetricDimensions = AthenaMetricDimensions.Operation, MetricDimensionLimit = 1 };
        var tags = new AthenaMetricTags(options);

        Assert.Equal("A", OperationOf(tags, "A"));
        Assert.Equal(AthenaMetricTags.Other, OperationOf(tags, "B"));

        options.MetricDimensionLimit = 2;
        Assert.Equal("B", OperationOf(tags, "B"));

        options.MetricDimensions = AthenaMetricDimensions.None;
        Assert.Equal(0, tags.For(Full()).Count);
    }

    // ---- what the runner measures

    [Fact]
    public async Task Every_measure_of_a_query_carries_the_dimensions()
    {
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.SUCCEEDED, scanned: 4096);

        await Runner().ExecuteAsync(Full());

        Assert.Equal(["succeeded"], probe.Of("athena.queries").Select(m => m.Tags["outcome"]));

        foreach (var name in new[]
        {
            "athena.queries", "athena.data_scanned", "athena.query.duration", "athena.polls", "athena.queue.duration", "athena.result.rows",
            "athena.result.bytes"
        })
        {
            var measured = probe.Of(name);

            Assert.NotEmpty(measured);
            Assert.All(measured, AssertFull);
        }

        Assert.Equal(4096, probe.Sum("athena.data_scanned"));
    }

    [Fact]
    public async Task The_own_tags_of_a_measure_stay_next_to_the_dimensions()
    {
        using var probe = MetricsProbe.Start();

        await Runner().ExecuteAsync(Full());

        Assert.Equal(true, Assert.Single(probe.Of("athena.queue.duration")).Tags["entered"]);
        Assert.Equal(["succeeded"], probe.Of("athena.queries").Select(m => m.Tags["outcome"]));
    }

    [Fact]
    public async Task A_query_that_failed_is_counted_with_the_dimensions_and_with_its_error()
    {
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.FAILED, retryable: false);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync(Full()));

        var failure = Assert.Single(probe.Of("athena.query.failures"));

        AssertFull(failure);
        Assert.Equal("failed", failure.Tags["outcome"]);
        Assert.Equal("unknown", failure.Tags["error.category"]);
        Assert.Equal(false, failure.Tags["retryable"]);
        Assert.Equal(["failed"], probe.Of("athena.queries").Select(m => m.Tags["outcome"]));
        Assert.All(probe.Of("athena.queries"), AssertFull);
    }

    [Fact]
    public async Task A_query_that_exceeded_its_scan_budget_counts_the_bytes_with_the_dimensions()
    {
        _options.MaxScannedBytesPerQuery = 1000;
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.RUNNING, scanned: 5000);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync(Full()));

        var scanned = probe.Of("athena.data_scanned");

        Assert.NotEmpty(scanned);
        Assert.All(scanned, AssertFull);
        Assert.Equal(5000, probe.Sum("athena.data_scanned"));
    }

    [Fact]
    public async Task A_restart_of_a_query_is_counted_with_the_dimensions()
    {
        _options.MaxRetries = 1;
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.FAILED, retryable: true);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync(Full()));

        var restart = Assert.Single(probe.Of("athena.query.retries"));

        AssertFull(restart);
        Assert.All(probe.Of("athena.query.failures"), AssertFull);
        Assert.All(probe.Of("athena.queries"), AssertFull);
    }

    [Fact]
    public async Task A_query_the_caller_cancelled_is_counted_with_the_dimensions()
    {
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.RUNNING);
        using var caller = new CancellationTokenSource();

        var running = Runner().ExecuteAsync(Full(), caller.Token);
        await WaitUntilAsync(() => probe.Sum("athena.polls") >= 1);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        Assert.Equal(["cancelled"], probe.Of("athena.queries").Select(m => m.Tags["outcome"]));
        Assert.All(probe.Of("athena.queries"), AssertFull);
        Assert.All(probe.Of("athena.query.duration"), AssertFull);
    }

    [Fact]
    public async Task The_time_in_the_queue_is_told_by_the_dimensions_of_the_waiting_query()
    {
        _options.MaxConcurrentQueries = 1;
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.RUNNING);
        using var holder = new CancellationTokenSource();
        using var waiter = new CancellationTokenSource();
        var runner = Runner();

        var first = runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Operation = "Holder", Principal = "holder" }, holder.Token);
        await WaitUntilAsync(() => probe.Sum("athena.polls") >= 1);
        var second = runner.ExecuteAsync(Full(), waiter.Token);
        await WaitUntilAsync(() => probe.Sum("athena.queries.waiting") >= 1);

        await waiter.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        var left = Assert.Single(probe.Of("athena.queue.duration"), m => m.Tags["entered"] is false);

        AssertFull(left);
        Assert.Equal("acme", left.Tags["athena.tenant"]);
        AssertFull(Assert.Single(probe.Of("athena.queries"), m => (string?)m.Tags["outcome"] == "cancelled"));

        await holder.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    [Fact]
    public async Task A_query_that_ran_out_of_time_while_it_ran_is_told_by_the_dimensions()
    {
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.RUNNING);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => Runner().ExecuteAsync(Full() with { Timeout = TimeSpan.FromMilliseconds(100) }));

        Assert.Equal(AthenaErrorCodes.QueryTimeout, exception.Errors[0].Code);

        var failed = Assert.Single(probe.Of("athena.queries"));

        Assert.Equal("failed", failed.Tags["outcome"]);
        AssertFull(failed);
        AssertFull(Assert.Single(probe.Of("athena.query.duration")));
    }

    [Fact]
    public async Task A_query_that_ran_out_of_time_in_the_queue_is_told_by_the_dimensions()
    {
        _options.MaxConcurrentQueries = 1;
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.RUNNING);
        using var holder = new CancellationTokenSource();
        var runner = Runner();

        var first = runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Operation = "Holder" }, holder.Token);
        await WaitUntilAsync(() => probe.Sum("athena.polls") >= 1);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync(Full() with { Timeout = TimeSpan.FromMilliseconds(100) }));

        var failed = Assert.Single(probe.Of("athena.queries"));
        var left = Assert.Single(probe.Of("athena.queue.duration"), m => m.Tags["entered"] is false);

        Assert.Equal("failed", failed.Tags["outcome"]);
        AssertFull(failed);
        AssertFull(left);

        await holder.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    [Fact]
    public async Task A_query_the_queue_refused_is_told_by_the_dimensions()
    {
        _options.MaxConcurrentQueries = 1;
        _options.QueueTimeout = TimeSpan.FromMilliseconds(100);
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.RUNNING);
        using var holder = new CancellationTokenSource();
        var runner = Runner();

        var first = runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Operation = "Holder" }, holder.Token);
        await WaitUntilAsync(() => probe.Sum("athena.polls") >= 1);

        var busy = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync(Full()));

        Assert.Equal(AthenaErrorCodes.Busy, busy.Errors[0].Code);
        AssertFull(Assert.Single(probe.Of("athena.queue.duration"), m => m.Tags["entered"] is false));

        await holder.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    [Fact]
    public async Task A_query_the_circuit_breaker_refused_is_counted_as_rejected_with_the_dimensions()
    {
        _options.CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = 1, BreakDuration = TimeSpan.FromMinutes(1) };
        using var probe = MetricsProbe.Start();
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns<StartQueryExecutionResponse>(_ => throw new InternalServerException("Athena is down"));
        var runner = Runner();

        await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync(Full()));
        var refused = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync(Full()));

        Assert.Equal(AthenaErrorCodes.CircuitOpen, refused.Errors[0].Code);

        var rejected = Assert.Single(probe.Of("athena.queries"), m => (string?)m.Tags["outcome"] == "rejected");

        AssertFull(rejected);
    }

    [Fact]
    public async Task A_query_that_was_only_started_is_counted_with_the_dimensions()
    {
        using var probe = MetricsProbe.Start();

        await Runner().BeginAsync(Full());

        var started = Assert.Single(probe.Of("athena.queries"));

        Assert.Equal("started", started.Tags["outcome"]);
        AssertFull(started);
    }

    [Fact]
    public async Task What_belongs_to_no_single_query_has_no_dimensions()
    {
        _options.MaxRetries = 2;
        _options.ApiRateLimits.Start = new AthenaApiRate { CallsPerSecond = 50, Burst = 1 };
        using var probe = MetricsProbe.Start();
        var starts = 0;
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref starts) <= 1
                ? throw new AmazonAthenaException("Rate exceeded") { ErrorCode = "ThrottlingException" }
                : Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = "q-1" }));
        var runner = Runner().WithStoppedRateClock(_options.ApiRateLimits);

        await runner.ExecuteAsync(Full());
        await runner.ExecuteAsync(Full());

        Assert.NotEmpty(probe.Of("athena.api.throttled"));
        Assert.All(probe.Of("athena.api.throttled"), m => Assert.Equal(["call"], m.Tags.Keys));
        Assert.NotEmpty(probe.Of("athena.api.rate_limited"));
        Assert.All(probe.Of("athena.api.rate_limited"), m => Assert.Equal(["call"], m.Tags.Keys));
        Assert.All(probe.Of("athena.queries.waiting"), m => Assert.Empty(m.Tags));
    }

    [Fact]
    public async Task Without_dimensions_every_measure_has_the_tags_it_has_always_had()
    {
        _options.MetricDimensions = AthenaMetricDimensions.None;
        using var probe = MetricsProbe.Start();

        await Runner().ExecuteAsync(Full());

        Assert.All(probe.Of("athena.queries"), m => Assert.Equal(["outcome"], m.Tags.Keys));
        Assert.Empty(Assert.Single(probe.Of("athena.query.duration")).Tags);
        Assert.Equal(["entered"], Assert.Single(probe.Of("athena.queue.duration")).Tags.Keys);
        Assert.All(probe.Of("athena.polls"), m => Assert.Empty(m.Tags));
        Assert.Empty(Assert.Single(probe.Of("athena.result.rows")).Tags);
        Assert.Empty(Assert.Single(probe.Of("athena.result.bytes")).Tags);
        Assert.DoesNotContain(probe.All, m => m.Tags.Keys.Any(k => k.StartsWith("athena.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_failures_of_a_query_have_no_dimensions_without_them()
    {
        _options.MetricDimensions = AthenaMetricDimensions.None;
        using var probe = MetricsProbe.Start();
        State(QueryExecutionState.FAILED, retryable: false);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync(Full()));

        Assert.Equal(
            ["error.category", "error.type", "outcome", "retryable"],
            Assert.Single(probe.Of("athena.query.failures")).Tags.Keys.Order());
    }

    // ---- what the cache measures

    [Fact]
    public async Task The_misses_the_hits_and_the_joined_runs_of_the_cache_carry_the_dimensions()
    {
        _options.CacheDuration = TimeSpan.FromMinutes(1);
        using var probe = MetricsProbe.Start();
        var inner = new Gated(open: false);
        var runner = Cache(inner, _options);

        var all = Enumerable.Range(0, 3).Select(_ => runner.ExecuteAsync(Full())).ToArray();
        await WaitUntilAsync(() => probe.Sum("athena.flight.joined") >= 2);
        inner.Gate.SetResult();
        await Task.WhenAll(all);
        await runner.ExecuteAsync(Full());

        Assert.Equal(1, probe.Sum("athena.cache.misses"));
        Assert.Equal(2, probe.Sum("athena.flight.joined"));
        Assert.All(probe.Of("athena.cache.misses"), AssertFull);
        Assert.All(probe.Of("athena.flight.joined"), AssertFull);

        var hit = Assert.Single(probe.Of("athena.cache.hits"));

        AssertFull(hit);
        Assert.Equal("memory", hit.Tags["source"]);
        Assert.Equal(false, hit.Tags["stale"]);
    }

    [Fact]
    public async Task A_hit_of_the_shared_cache_carries_the_dimensions()
    {
        using var probe = MetricsProbe.Start();
        var shared = new DistributedCacheTests.FakeDistributedCache(_clock);
        var options = new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1), MetricDimensions = AllDimensions };
        var first = Cache(new Gated(), options, store: new DistributedAthenaResultStore(shared, Options.Create(options)));
        var second = Cache(new Gated(), options, store: new DistributedAthenaResultStore(shared, Options.Create(options)));

        await first.ExecuteAsync(Full());
        await second.ExecuteAsync(Full());

        var hit = Assert.Single(probe.Of("athena.cache.hits"));

        Assert.Equal("shared", hit.Tags["source"]);
        AssertFull(hit);
    }

    [Fact]
    public async Task A_hit_of_the_index_carries_the_dimensions()
    {
        using var probe = MetricsProbe.Start();
        var index = new DistributedCacheTests.FakeDistributedCache(_clock);
        var options = new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1), MetricDimensions = AllDimensions };
        var first = Cache(new Stored(), options, index: new DistributedAthenaExecutionIndex(index, Options.Create(options)));
        var second = Cache(new Stored(), options, index: new DistributedAthenaExecutionIndex(index, Options.Create(options)));

        await first.ExecuteAsync(Full());
        await second.ExecuteAsync(Full());

        var hit = Assert.Single(probe.Of("athena.cache.hits"));

        Assert.Equal("index", hit.Tags["source"]);
        AssertFull(hit);
    }

    [Fact]
    public async Task A_stale_hit_carries_the_dimensions_and_says_it_is_stale()
    {
        using var probe = MetricsProbe.Start();
        var runner = Cache(new Gated(), new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1), MetricDimensions = AllDimensions });
        var statement = Full() with { StaleWhileRevalidate = TimeSpan.FromMinutes(2) };

        await runner.ExecuteAsync(statement);
        _clock.Now += TimeSpan.FromSeconds(90);
        await runner.ExecuteAsync(statement);

        var hit = Assert.Single(probe.Of("athena.cache.hits"));

        AssertFull(hit);
        Assert.Equal(true, hit.Tags["stale"]);
    }

    [Fact]
    public async Task The_cache_and_the_runner_keep_to_one_limit_of_values_when_they_share_the_tags()
    {
        _options.MetricDimensions = AthenaMetricDimensions.Operation;
        _options.MetricDimensionLimit = 1;
        _options.CacheDuration = TimeSpan.Zero;
        using var probe = MetricsProbe.Start();
        var tags = new AthenaMetricTags(_options);
        var runner = new AthenaQueryRunner(_athena, Options.Create(_options), metricTags: tags);
        var cache = new CachingAthenaQueryRunner(runner, Options.Create(_options), _clock, metricTags: tags);

        // The first operation is not cached: only the runner sees it.
        await cache.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Operation = "First" });
        // The second one is cached: the cache is the first to see it, and the place of the limit is gone.
        await cache.ExecuteAsync(new AthenaStatement("SELECT 2", []) { Operation = "Second", CacheDuration = TimeSpan.FromMinutes(1) });

        Assert.Equal(AthenaMetricTags.Other, Assert.Single(probe.Of("athena.cache.misses")).Tags["athena.operation"]);
        Assert.Equal(
            ["First", AthenaMetricTags.Other],
            probe.Of("athena.queries").Select(m => (string?)m.Tags["athena.operation"]));
    }

    [Fact]
    public async Task The_gateway_gives_one_set_of_tags_to_the_cache_and_to_the_runner()
    {
        var services = new ServiceCollection()
            .AddSingleton(_athena)
            .AddAthenaGateway(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(1);
                o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
                o.CacheDuration = TimeSpan.Zero;
                o.MetricDimensions = AthenaMetricDimensions.Operation;
                o.MetricDimensionLimit = 1;
            })
            .BuildServiceProvider();
        using var probe = MetricsProbe.Start();
        var cache = services.GetRequiredService<IAthenaQueryRunner>();

        await cache.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Operation = "First" });
        await cache.ExecuteAsync(new AthenaStatement("SELECT 2", []) { Operation = "Second", CacheDuration = TimeSpan.FromMinutes(1) });

        Assert.Same(services.GetRequiredService<AthenaMetricTags>(), services.GetRequiredService<AthenaMetricTags>());
        Assert.Equal(AthenaMetricTags.Other, Assert.Single(probe.Of("athena.cache.misses")).Tags["athena.operation"]);
    }

    // ---- what the executable tells about its statement

    [Fact]
    public async Task A_statement_of_a_field_tells_its_table_its_field_and_its_operation()
    {
        var runner = new FakeRunner();
        var executor = await ExecutorAsync(runner);

        var json = (await executor.ExecuteAsync("query Orders { orders { id } }")).ToJson();

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal("sales.orders", runner.LastStatement?.Table);
        Assert.Equal("Query.orders", runner.LastStatement?.Field);
        Assert.Equal("Orders", runner.LastStatement?.Operation);
    }

    // Where the statement came from is read when either of the two is wanted: the origin tells both.
    [Theory]
    [InlineData(AthenaMetricDimensions.Field)]
    [InlineData(AthenaMetricDimensions.Operation)]
    public async Task The_field_and_the_operation_are_told_when_either_of_them_is_wanted(AthenaMetricDimensions dimension)
    {
        var runner = new FakeRunner();
        var executor = await ExecutorAsync(runner, dimension);

        await executor.ExecuteAsync("query Orders { orders { id } }");

        Assert.Equal("Query.orders", runner.LastStatement?.Field);
        Assert.Equal("Orders", runner.LastStatement?.Operation);
    }

    [Theory]
    [InlineData(AthenaMetricDimensions.None)]
    [InlineData(AthenaMetricDimensions.WorkGroup | AthenaMetricDimensions.Table | AthenaMetricDimensions.Tenant)]
    public async Task Without_the_field_and_the_operation_wanted_the_statement_does_not_know_where_it_came_from(AthenaMetricDimensions dimensions)
    {
        var runner = new FakeRunner();
        var executor = await ExecutorAsync(runner, dimensions);

        await executor.ExecuteAsync("query Orders { orders { id } }");

        Assert.Null(runner.LastStatement?.Field);
        Assert.Null(runner.LastStatement?.Operation);
        Assert.Equal("sales.orders", runner.LastStatement?.Table);
    }

    [Fact]
    public async Task A_request_without_a_name_has_no_operation()
    {
        var runner = new FakeRunner();
        var executor = await ExecutorAsync(runner);

        await executor.ExecuteAsync("{ orders { id } }");

        Assert.Null(runner.LastStatement?.Operation);
        Assert.Equal("sales.orders", runner.LastStatement?.Table);
    }

    [Fact]
    public async Task A_request_to_the_real_runner_is_measured_by_what_the_server_chose()
    {
        using var probe = MetricsProbe.Start();
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton(_athena)
            .AddAthenaPrincipal(_ => "acme")
            .AddAthenaGateway(o =>
            {
                o.PollInterval = _options.PollInterval;
                o.MaxPollInterval = _options.MaxPollInterval;
                o.MaxRetries = 0;
                o.RequirePartitionFilter = false;
                o.WorkGroup = "analytics";
                o.Priority = "REPORT";
                o.PriorityClasses["REPORT"] = new AthenaPriorityClass { Rank = 10 };
                o.MetricDimensions = AllDimensions;
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        var json = (await executor.ExecuteAsync("query Orders { orders { id } }")).ToJson();

        Assert.DoesNotContain("\"errors\"", json);

        var succeeded = Assert.Single(probe.Of("athena.queries"), m => (string?)m.Tags["outcome"] == "succeeded");

        Assert.Equal("analytics", succeeded.Tags["athena.workgroup"]);
        Assert.Equal("sales.orders", succeeded.Tags["athena.table"]);
        Assert.Equal("Query.orders", succeeded.Tags["athena.field"]);
        Assert.Equal("Orders", succeeded.Tags["athena.operation"]);
        Assert.Equal("acme", succeeded.Tags["athena.tenant"]);
        Assert.Equal("REPORT", succeeded.Tags["athena.priority"]);
    }

    // ---- the options

    [Fact]
    public void The_defaults_switch_nothing_on_and_the_limit_is_a_hundred_values()
    {
        var options = new AthenaOptions();

        Assert.Equal(AthenaMetricDimensions.None, options.MetricDimensions);
        Assert.Equal(100, options.MetricDimensionLimit);
    }

    [Fact]
    public void Every_combination_of_the_dimensions_is_valid()
    {
        for (var bits = 0; bits < 64; bits++)
        {
            Assert.NotNull(Validated(o => o.MetricDimensions = (AthenaMetricDimensions)bits));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_limit_below_one_is_refused(int limit)
        => AssertFails(o => o.MetricDimensionLimit = limit, $"MetricDimensionLimit ({limit}) has to be at least 1");

    [Fact]
    public void A_limit_of_one_is_valid()
        => Assert.NotNull(Validated(o => o.MetricDimensionLimit = 1));

    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    [InlineData(65)]
    public void A_dimension_that_does_not_exist_is_refused(int bits)
        => AssertFails(o => o.MetricDimensions = (AthenaMetricDimensions)bits, "names a dimension that does not exist");

    // ---- helpers

    private AthenaQueryRunner Runner() => new(_athena, Options.Create(_options));

    private CachingAthenaQueryRunner Cache(
        IAthenaQueryRunner inner,
        AthenaOptions options,
        IAthenaResultStore? store = null,
        IAthenaExecutionIndex? index = null)
        => new(inner, Options.Create(options), _clock, null, null, store, index);

    private static AthenaStatement Full()
        => new("SELECT 1", [])
        {
            WorkGroup = "reports",
            Table = "sales.orders",
            Field = "Query.orders",
            Operation = "Orders",
            Principal = "acme",
            Priority = "REPORT"
        };

    // The statement that has an empty text for the dimension and the values of the others.
    private static AthenaStatement Empty(AthenaMetricDimensions dimension)
        => Full() with
        {
            Table = dimension == AthenaMetricDimensions.Table ? "" : "t",
            Field = dimension == AthenaMetricDimensions.Field ? "" : "f",
            Operation = dimension == AthenaMetricDimensions.Operation ? "" : "o",
            Principal = dimension == AthenaMetricDimensions.Tenant ? "" : "p",
            Priority = dimension == AthenaMetricDimensions.Priority ? "" : "c"
        };

    private static void AssertFull(MetricsProbe.Measurement measurement)
    {
        Assert.Equal("reports", measurement.Tags["athena.workgroup"]);
        Assert.Equal("sales.orders", measurement.Tags["athena.table"]);
        Assert.Equal("Query.orders", measurement.Tags["athena.field"]);
        Assert.Equal("Orders", measurement.Tags["athena.operation"]);
        Assert.Equal("acme", measurement.Tags["athena.tenant"]);
        Assert.Equal("REPORT", measurement.Tags["athena.priority"]);
    }

    private static string WorkGroupOf(AthenaOptions options, AthenaStatement statement)
        => (string)Assert.Single(new AthenaMetricTags(options).For(statement)).Value!;

    private static string OperationOf(AthenaMetricTags tags, string? operation)
        => (string)Assert.Single(tags.For(new AthenaStatement("SELECT 1", []) { Operation = operation })).Value!;

    private void State(QueryExecutionState state, bool? retryable = null, long scanned = 0)
        => _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus
                    {
                        State = state,
                        StateChangeReason = "INTERNAL_ERROR",
                        AthenaError = retryable is null ? null : new AthenaError { Retryable = retryable }
                    },
                    Statistics = new QueryExecutionStatistics { DataScannedInBytes = scanned }
                }
            });

    private static GetQueryResultsResponse Results(string[] columns, params string?[][] rows)
        => new()
        {
            ResultSet = new ResultSet
            {
                ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [.. columns.Select(c => new ColumnInfo { Name = c })] },
                Rows =
                [
                    // Athena sends the names of the columns as the first row.
                    new Row { Data = [.. columns.Select(c => new Datum { VarCharValue = c })] },
                    .. rows.Select(row => new Row { Data = [.. row.Select(v => new Datum { VarCharValue = v })] })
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

    private static Task<IRequestExecutor> ExecutorAsync(FakeRunner runner, AthenaMetricDimensions? dimensions = null)
        => TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                o.MetricDimensions = dimensions ?? AllDimensions;
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

    private static AthenaOptions Validated(Action<AthenaOptions> configure)
    {
        var services = new ServiceCollection()
            .AddOptions<AthenaOptions>()
            .Configure(configure)
            .Services
            .AddSingleton<IValidateOptions<AthenaOptions>, AthenaOptionsValidator>()
            .BuildServiceProvider();

        return services.GetRequiredService<IOptions<AthenaOptions>>().Value;
    }

    private static void AssertFails(Action<AthenaOptions> configure, string message)
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Validated(configure));

        Assert.Contains(message, string.Join(" ", exception.Failures));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Answers at once, or when the gate is opened.
    private class Gated : IAthenaQueryRunner
    {
        public Gated(bool open = true)
        {
            if (open)
            {
                Gate.SetResult();
            }
        }

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            await Gate.Task.WaitAsync(cancellationToken);

            return new AthenaResultSet(["a"], [["1"]], new AthenaQueryStatistics("q-1", 1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false));
        }
    }

    // A runner whose queries hold their rows, as the index of the instances needs.
    private sealed class Stored : Gated, IAthenaStoredResultRunner
    {
        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<AthenaResultPage> ReadAsync(string queryExecutionId, string? pageToken, int maxRows, string? principal = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaResultPage(new AthenaResultSet(["a"], [["1"]]), null));
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;
    }

    public class Query
    {
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("\"Sales\".\"Orders\"");
    }
}

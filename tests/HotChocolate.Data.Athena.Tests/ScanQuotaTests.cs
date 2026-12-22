using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// TEN-02
public class ScanQuotaTests
{
    private const long Megabyte = 1024 * 1024;

    private readonly Clock _clock = new(new DateTimeOffset(2026, 10, 7, 21, 0, 0, TimeSpan.Zero));
    private readonly Tenant _tenant = new() { Value = "acme" };
    private readonly Runner _runner = new();

    // ---- the quota of a day

    [Fact]
    public async Task Queries_are_refused_once_the_daily_quota_is_used_up()
    {
        var executor = await ExecutorAsync(o => o.DailyScanQuota = 10 * Megabyte);

        // 4 MB each: 0, 4 and 8 MB are below the quota, 12 MB is not.
        for (var i = 0; i < 3; i++)
        {
            Assert.DoesNotContain("errors", await RunAsync(executor));
        }

        var refused = JsonDocument.Parse(await RunAsync(executor)).RootElement.GetProperty("errors")[0];
        var extensions = refused.GetProperty("extensions");

        Assert.Equal(3, _runner.Started);
        Assert.Equal(AthenaErrorCodes.QuotaExceeded, extensions.GetProperty("code").GetString());
        Assert.Equal("DAY", extensions.GetProperty("period").GetString());
        Assert.Equal(10 * Megabyte, extensions.GetProperty("limitBytes").GetInt64());
        Assert.Equal(12 * Megabyte, extensions.GetProperty("usedBytes").GetInt64());
        Assert.Equal("2026-10-08T00:00:00Z", extensions.GetProperty("resetsAt").GetString());
        Assert.Equal(
            $"The daily scan quota of {10 * Megabyte} bytes is used up. It resets at 2026-10-08T00:00:00Z.",
            refused.GetProperty("message").GetString());
    }

    [Fact]
    public async Task The_quota_of_a_principal_is_its_own()
    {
        var executor = await ExecutorAsync(o => o.DailyScanQuota = 4 * Megabyte);

        await RunAsync(executor);
        Assert.Contains(AthenaErrorCodes.QuotaExceeded, await RunAsync(executor));

        _tenant.Value = "globex";

        Assert.DoesNotContain("errors", await RunAsync(executor));
    }

    [Fact]
    public async Task The_daily_quota_starts_again_the_next_day()
    {
        var executor = await ExecutorAsync(o => o.DailyScanQuota = 4 * Megabyte);

        await RunAsync(executor);
        Assert.Contains(AthenaErrorCodes.QuotaExceeded, await RunAsync(executor));

        _clock.Now = _clock.Now.AddHours(3);

        Assert.DoesNotContain("errors", await RunAsync(executor));
    }

    [Fact]
    public async Task Requests_without_a_principal_share_one_counter()
    {
        _tenant.Value = null;
        var executor = await ExecutorAsync(o => o.DailyScanQuota = 4 * Megabyte);

        await RunAsync(executor);

        Assert.Contains(AthenaErrorCodes.QuotaExceeded, await RunAsync(executor));
    }

    // ---- the quota of a month

    [Fact]
    public async Task The_monthly_quota_lasts_over_the_days_and_starts_again_the_next_month()
    {
        var executor = await ExecutorAsync(o => o.MonthlyScanQuota = 8 * Megabyte);

        await RunAsync(executor);
        _clock.Now = _clock.Now.AddDays(5);
        await RunAsync(executor);
        _clock.Now = _clock.Now.AddDays(5);

        var refused = await RunAsync(executor);

        Assert.Contains(AthenaErrorCodes.QuotaExceeded, refused);
        Assert.Contains("\"period\": \"MONTH\"", refused);
        Assert.Contains("\"resetsAt\": \"2026-11-01T00:00:00Z\"", refused);
        Assert.Contains("The monthly scan quota", refused);

        _clock.Now = new DateTimeOffset(2026, 11, 1, 0, 0, 1, TimeSpan.Zero);

        Assert.DoesNotContain("errors", await RunAsync(executor));
    }

    [Fact]
    public async Task Both_quotas_are_counted_together()
    {
        var executor = await ExecutorAsync(o =>
        {
            o.DailyScanQuota = 4 * Megabyte;
            o.MonthlyScanQuota = 8 * Megabyte;
        });

        await RunAsync(executor);
        Assert.Contains("\"period\": \"DAY\"", await RunAsync(executor));

        _clock.Now = _clock.Now.AddDays(1);
        await RunAsync(executor);
        _clock.Now = _clock.Now.AddDays(1);

        Assert.Contains("\"period\": \"MONTH\"", await RunAsync(executor));
    }

    // ---- what is counted

    [Fact]
    public async Task Cached_and_reused_results_are_not_counted()
    {
        var executor = await ExecutorAsync(o => o.DailyScanQuota = 6 * Megabyte);

        await RunAsync(executor, "cached");
        await RunAsync(executor, "reused");
        await RunAsync(executor);
        // 4 MB so far: the next one starts and brings the counter to 8 MB.
        Assert.DoesNotContain("errors", await RunAsync(executor));
        Assert.Contains(AthenaErrorCodes.QuotaExceeded, await RunAsync(executor));
    }

    [Fact]
    public async Task Callers_that_shared_one_run_count_it_once()
    {
        var executor = await ExecutorAsync(o => o.DailyScanQuota = 8 * Megabyte);

        // Two requests are answered by the same run in Athena.
        _runner.FixedQueryExecutionId = "q-shared";
        await RunAsync(executor);
        await RunAsync(executor);
        _runner.FixedQueryExecutionId = null;

        var usage = await Tracker(executor).GetUsageAsync("acme");

        Assert.Equal(4 * Megabyte, Assert.Single(usage).UsedBytes);
    }

    [Fact]
    public async Task Without_a_quota_nothing_is_counted()
    {
        var store = new CountingStore();
        var executor = await ExecutorAsync(configureServices: s => s.AddSingleton<IAthenaQuotaStore>(store));

        await RunAsync(executor);

        Assert.Equal(0, store.Reads);
        Assert.Equal(0, store.Writes);
    }

    // PERF-12: an expired result is served and the cache asks for a refresh, which is a query of the principal like any other
    [Fact]
    public async Task The_refresh_of_an_expired_result_is_counted_in_the_quota()
    {
        var executor = await ExecutorAsync(o => o.DailyScanQuota = 100 * Megabyte);

        Assert.DoesNotContain("errors", await RunAsync(executor, "stale"));

        IReadOnlyList<AthenaScanQuotaUsage> usage = [];

        for (var i = 0; i < 3000 && usage.Sum(u => u.UsedBytes) == 0; i++)
        {
            await Task.Delay(10);
            usage = await Tracker(executor).GetUsageAsync("acme");
        }

        Assert.Equal(1, _runner.Started);
        Assert.Equal(4 * Megabyte, Assert.Single(usage).UsedBytes);
    }

    // ---- a query that is running

    [Fact]
    public async Task A_query_may_scan_what_is_left_of_the_quota()
    {
        var executor = await ExecutorAsync(o => o.DailyScanQuota = 10 * Megabyte);

        await RunAsync(executor);
        await RunAsync(executor);

        Assert.Equal(6 * Megabyte, _runner.Budgets[1]);
    }

    [Fact]
    public async Task A_smaller_budget_of_the_query_stays()
    {
        var executor = await ExecutorAsync(o =>
        {
            o.DailyScanQuota = 10 * Megabyte;
            o.MaxScannedBytesPerQuery = Megabyte;
        });

        _runner.StopAfter = 2 * Megabyte;
        var stopped = await RunAsync(executor);

        Assert.Equal(Megabyte, _runner.Budgets[0]);
        Assert.Contains(AthenaErrorCodes.ScanBudgetExceeded, stopped);
    }

    [Fact]
    public async Task A_query_stopped_at_the_quota_is_counted_and_reported_as_the_quota()
    {
        var executor = await ExecutorAsync(o => o.DailyScanQuota = 10 * Megabyte);

        _runner.StopAfter = 11 * Megabyte;
        var stopped = await RunAsync(executor);

        Assert.Contains(AthenaErrorCodes.QuotaExceeded, stopped);
        Assert.DoesNotContain(AthenaErrorCodes.ScanBudgetExceeded, stopped);
        Assert.Contains($"\"usedBytes\": {11 * Megabyte}", stopped);
        Assert.Equal(11 * Megabyte, (await Tracker(executor).GetUsageAsync("acme"))[0].UsedBytes);
    }

    // ---- quotas of principals

    [Fact]
    public async Task The_server_gives_a_principal_a_quota_of_its_own()
    {
        var executor = await ExecutorAsync(
            o => o.DailyScanQuota = 4 * Megabyte,
            s => s.AddAthenaScanQuota((principal, _) => principal switch
            {
                "globex" => new AthenaScanQuota(DailyBytes: 12 * Megabyte, MonthlyBytes: null),
                "service" => new AthenaScanQuota(null, null),
                _ => null
            }));

        await RunAsync(executor);
        Assert.Contains(AthenaErrorCodes.QuotaExceeded, await RunAsync(executor));

        _tenant.Value = "globex";

        for (var i = 0; i < 3; i++)
        {
            Assert.DoesNotContain("errors", await RunAsync(executor));
        }

        Assert.Contains($"\"limitBytes\": {12 * Megabyte}", await RunAsync(executor));

        _tenant.Value = "service";

        for (var i = 0; i < 5; i++)
        {
            Assert.DoesNotContain("errors", await RunAsync(executor));
        }
    }

    // ---- the store

    [Fact]
    public async Task Queries_are_refused_when_the_counters_cannot_be_read()
    {
        var executor = await ExecutorAsync(
            o => o.DailyScanQuota = 4 * Megabyte,
            s => s.AddSingleton<IAthenaQuotaStore>(new CountingStore { Fail = true }));

        var json = await RunAsync(executor);

        Assert.Contains(AthenaErrorCodes.RequestFailed, json);
        Assert.Contains("The scan quota cannot be checked, try again later.", json);
        Assert.DoesNotContain("redis-7.internal", json);
        Assert.Equal(0, _runner.Started);
    }

    [Fact]
    public async Task The_server_can_let_queries_run_when_the_counters_cannot_be_read()
    {
        var executor = await ExecutorAsync(
            o =>
            {
                o.DailyScanQuota = 4 * Megabyte;
                o.AllowQueriesWithoutQuotaStore = true;
            },
            s => s.AddSingleton<IAthenaQuotaStore>(new CountingStore { Fail = true }));

        // The addition fails as well and does not fail the request.
        Assert.DoesNotContain("errors", await RunAsync(executor));
    }

    [Fact]
    public async Task The_memory_store_counts_and_forgets_a_counter_after_its_time()
    {
        var store = new MemoryAthenaQuotaStore(_clock);

        Assert.Equal(0, await store.GetAsync("k"));
        Assert.Equal(5, await store.AddAsync("k", 5, _clock.Now.AddHours(1)));
        Assert.Equal(7, await store.AddAsync("k", 2, _clock.Now.AddHours(1)));
        Assert.Equal(7, await store.GetAsync("k"));

        _clock.Now = _clock.Now.AddHours(2);

        Assert.Equal(0, await store.GetAsync("k"));
        Assert.Equal(3, await store.AddAsync("k", 3, _clock.Now.AddHours(1)));
    }

    [Fact]
    public async Task The_distributed_store_counts_in_the_cache()
    {
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var store = new DistributedCacheAthenaQuotaStore(cache);

        Assert.Equal(0, await store.GetAsync("k"));
        Assert.Equal(5, await store.AddAsync("k", 5, DateTimeOffset.UtcNow.AddHours(1)));

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => store.AddAsync("k", 1, DateTimeOffset.UtcNow.AddHours(1)).AsTask()));

        // Another instance of the gateway reads the same counter.
        Assert.Equal(25, await new DistributedCacheAthenaQuotaStore(cache).GetAsync("k"));
        Assert.NotNull(await cache.GetAsync("athena:quota:k"));
    }

    [Fact]
    public async Task The_gateway_counts_in_the_distributed_cache_when_asked_to()
    {
        // The cache forgets its entries by the clock of the machine, not by the clock of the test.
        _clock.Now = DateTimeOffset.UtcNow;

        var executor = await ExecutorAsync(
            o => o.DailyScanQuota = 4 * Megabyte,
            s => s.AddDistributedMemoryCache().AddAthenaDistributedQuotaStore());

        await RunAsync(executor);

        Assert.IsType<DistributedCacheAthenaQuotaStore>(Store(executor));
        Assert.Contains(AthenaErrorCodes.QuotaExceeded, await RunAsync(executor));
    }

    [Fact]
    public async Task Names_of_principals_do_not_run_into_each_other()
    {
        var executor = await ExecutorAsync(o => o.DailyScanQuota = 4 * Megabyte);
        var tracker = Tracker(executor);

        _tenant.Value = "a:d:2026-10-07";
        await RunAsync(executor);

        Assert.Equal(0, (await tracker.GetUsageAsync("a"))[0].UsedBytes);
        Assert.Equal(4 * Megabyte, (await tracker.GetUsageAsync("a:d:2026-10-07"))[0].UsedBytes);
    }

    // ---- what the client sees

    [Fact]
    public async Task The_statistics_of_the_response_show_the_quota()
    {
        var executor = await ExecutorAsync(o =>
        {
            o.DailyScanQuota = 100 * Megabyte;
            o.IncludeStatisticsInExtensions = true;
        });

        await RunAsync(executor);

        var quota = JsonDocument.Parse(await RunAsync(executor)).RootElement
            .GetProperty("extensions").GetProperty("athena").GetProperty("quota")[0];

        Assert.Equal("DAY", quota.GetProperty("period").GetString());
        Assert.Equal(8 * Megabyte, quota.GetProperty("usedBytes").GetInt64());
        Assert.Equal(100 * Megabyte, quota.GetProperty("limitBytes").GetInt64());
        Assert.Equal("2026-10-08T00:00:00Z", quota.GetProperty("resetsAt").GetString());
    }

    [Fact]
    public async Task Server_code_can_read_the_usage_of_a_principal()
    {
        var executor = await ExecutorAsync(o =>
        {
            o.DailyScanQuota = 10 * Megabyte;
            o.MonthlyScanQuota = 100 * Megabyte;
        });

        await RunAsync(executor);

        var usage = await Tracker(executor).GetUsageAsync("acme");

        Assert.Equal(["DAY", "MONTH"], usage.Select(u => u.Period));
        Assert.All(usage, u => Assert.Equal(4 * Megabyte, u.UsedBytes));
        Assert.Equal(6 * Megabyte, usage[0].RemainingBytes);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), usage[1].ResetsAt);
    }

    // ---- a stored result

    [Fact]
    public async Task The_query_of_a_stored_result_is_checked_and_counted()
    {
        var executor = await ExecutorAsync(o =>
        {
            o.DailyScanQuota = 4 * Megabyte;
            o.CursorSigningKey = new byte[32];
        });

        var first = (await executor.ExecuteAsync("{ stored(first: 1) { nodes { id } pageInfo { endCursor } } }")).ToJson();
        var cursor = JsonDocument.Parse(first).RootElement
            .GetProperty("data").GetProperty("stored").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        Assert.Equal(4 * Megabyte, (await Tracker(executor).GetUsageAsync("acme"))[0].UsedBytes);

        // Reading on scans nothing; starting again is a new query.
        Assert.DoesNotContain("errors", (await executor.ExecuteAsync($$"""{ stored(first: 1, after: "{{cursor}}") { nodes { id } } }""")).ToJson());
        Assert.Contains(AthenaErrorCodes.QuotaExceeded, (await executor.ExecuteAsync("{ stored(first: 1) { nodes { id } } }")).ToJson());
    }

    // ---- helpers

    private static AthenaScanQuotaTracker Tracker(IRequestExecutor executor)
        => Application(executor).GetRequiredService<AthenaScanQuotaTracker>();

    private static IAthenaQuotaStore Store(IRequestExecutor executor)
        => Application(executor).GetRequiredService<IAthenaQuotaStore>();

    private static IServiceProvider Application(IRequestExecutor executor)
        => executor.Schema.Services.GetRequiredService<IRootServiceProviderAccessor>().ServiceProvider;

    private static async Task<string> RunAsync(IRequestExecutor executor, string table = "events")
        => (await executor.ExecuteAsync($$"""{ events(table: "{{table}}") { id } }""")).ToJson();

    private Task<IRequestExecutor> ExecutorAsync(Action<AthenaOptions>? configure = null, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddSingleton<TimeProvider>(_clock)
            .AddSingleton(_tenant)
            .AddAthenaPrincipal(sp => sp.GetRequiredService<Tenant>().Value);

        configureServices?.Invoke(services);

        return TestGateway.BuildAsync(services
            .AddAthenaGateway(o =>
            {
                // Only the quota limits the tests.
                o.MaxScannedBytesPerRequest = null;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaStatistics());
    }

    private sealed class Tenant
    {
        public string? Value { get; set; }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Every query scans 4 MB, unless it is stopped at its budget first.</summary>
    private sealed class Runner : IAthenaQueryRunner, IAthenaStoredResultRunner
    {
        public int Started;

        public List<long?> Budgets { get; } = [];

        /// <summary>The query scans this much and is stopped when that is more than its budget.</summary>
        public long? StopAfter { get; set; }

        public string? FixedQueryExecutionId { get; set; }

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            if (statement.Sql.Contains("stale") && !statement.Revalidating)
            {
                return Task.FromResult(new AthenaResultSet(["id"], [["e-1"]], Statistics(reused: false)) { FromCache = true, Stale = true, RefreshWanted = true });
            }

            if (statement.Sql.Contains("cached"))
            {
                return Task.FromResult(new AthenaResultSet(["id"], [["e-1"]], Statistics(reused: false)) { FromCache = true });
            }

            return Task.FromResult(new AthenaResultSet(["id"], [["e-1"]], Start(statement, statement.Sql.Contains("reused"))));
        }

        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => Task.FromResult(Start(statement, reused: false));

        public Task<AthenaResultPage> ReadAsync(
            string queryExecutionId,
            string? pageToken,
            int maxRows,
            string? principal = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaResultPage(new AthenaResultSet(["id"], [["e-1"], ["e-2"]]), "next"));

        private AthenaQueryStatistics Start(AthenaStatement statement, bool reused)
        {
            var id = $"q-{Interlocked.Increment(ref Started)}";

            lock (Budgets)
            {
                Budgets.Add(statement.MaxScannedBytes);
            }

            if (StopAfter is { } scanned && scanned > statement.MaxScannedBytes)
            {
                throw new GraphQLException(ErrorBuilder.New()
                    .SetMessage("The Athena query was stopped.")
                    .SetCode(AthenaErrorCodes.ScanBudgetExceeded)
                    .SetExtension("queryExecutionId", id)
                    .SetExtension("dataScannedInBytes", scanned)
                    .Build());
            }

            return Statistics(reused, FixedQueryExecutionId ?? id);
        }

        private static AthenaQueryStatistics Statistics(bool reused, string id = "q-0")
            => new(id, 4 * Megabyte, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, reused);
    }

    private sealed class CountingStore : IAthenaQuotaStore
    {
        public bool Fail { get; init; }

        public int Reads;

        public int Writes;

        public ValueTask<long> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            return Fail ? throw new InvalidOperationException("redis-7.internal:6379 is not reachable") : new(0);
        }

        public ValueTask<long> AddAsync(string key, long bytes, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Writes);
            return Fail ? throw new InvalidOperationException("redis-7.internal:6379 is not reachable") : new(bytes);
        }
    }

    public class Query
    {
        public IExecutable<Event> GetEvents(IResolverContext context, string table) => context.AthenaQuery<Event>(table);

        [UsePaging]
        public Task<Connection<Event>> GetStored(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToStoredResultConnectionAsync(context, ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }
}

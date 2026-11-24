using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// COST-17: what a request cost in money, field by field, and where each result came from.
public class CostEstimateTests
{
    private const long Terabyte = 1_099_511_627_776;
    private const long Megabyte = 1_048_576;

    // ---- the bill

    [Theory]
    [InlineData(0L, 10 * Megabyte)]
    [InlineData(1L, 10 * Megabyte)]
    [InlineData(10 * Megabyte, 10 * Megabyte)]
    [InlineData(10 * Megabyte + 1, 11 * Megabyte)]
    [InlineData(50 * Megabyte, 50 * Megabyte)]
    [InlineData(50 * Megabyte + 1, 51 * Megabyte)]
    public void A_query_is_billed_by_whole_megabytes_with_a_minimum(long scanned, long billed)
    {
        Assert.Equal(billed, AthenaCost.BilledBytes(scanned, 10 * Megabyte));
    }

    [Fact]
    public void The_minimum_can_be_lifted()
    {
        Assert.Equal(Megabyte, AthenaCost.BilledBytes(1, 0));
        Assert.Equal(0, AthenaCost.BilledBytes(0, 0));
    }

    [Fact]
    public void The_price_is_per_terabyte_of_the_bytes_billed()
    {
        Assert.Equal(5m, AthenaCost.Price(Terabyte, 5m));
        Assert.Equal(2.5m, AthenaCost.Price(Terabyte / 2, 5m));
    }

    // ---- the response

    [Fact]
    public async Task A_price_gives_the_cost_of_the_request_and_of_each_field()
    {
        var json = await RunAsync(
            "{ small: logs { id } big: logs(take: 5) { id } }",
            sql => Result(sql.Contains("LIMIT 5") ? Terabyte : 5 * Megabyte),
            o => o.PricePerTerabyte = 5m);

        Assert.True(json.Contains("\"currency\": \"USD\""), json);
        // The 5 MB of the small query are billed as the 10 MB minimum: the terabyte and 10 MB.
        Assert.True(json.Contains("\"billedBytes\": 1099522113536"), json);
        Assert.Contains("\"path\": \"small\"", json);
        Assert.Contains("\"path\": \"big\"", json);
    }

    [Fact]
    public async Task The_cost_of_a_field_is_the_price_of_the_bytes_it_was_billed()
    {
        var json = await RunAsync("{ logs { id } }", _ => Result(Terabyte), o => o.PricePerTerabyte = 5m);

        Assert.Contains("\"cost\": 5", json);
    }

    [Fact]
    public async Task Without_a_price_there_is_no_cost_but_the_details_are_there()
    {
        var json = await RunAsync("{ logs { id } }", _ => Result(Terabyte), _ => { });

        Assert.DoesNotContain("\"cost\"", json);
        Assert.DoesNotContain("currency", json);
        Assert.Contains("\"source\": \"athena\"", json);
        Assert.Contains("\"scannedBytes\": 1099511627776", json);
    }

    [Fact]
    public async Task A_result_Athena_reused_is_marked_and_costs_nothing()
    {
        var json = await RunAsync(
            "{ logs { id } }",
            _ => Result(Terabyte, reused: true),
            o => o.PricePerTerabyte = 5m);

        Assert.Contains("\"source\": \"reused\"", json);
        Assert.Contains("\"cost\": 0", json);
        Assert.Contains("\"scannedBytes\": 0", json);
    }

    [Fact]
    public async Task A_result_from_the_memory_of_the_gateway_is_marked_with_its_age()
    {
        var stored = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);
        var json = await RunAsync(
            "{ logs { id } }",
            _ => Result(Terabyte) with { FromCache = true, CachedAt = stored },
            o => o.PricePerTerabyte = 5m,
            time: new FixedClock(stored.AddSeconds(42)));

        Assert.Contains("\"source\": \"cache\"", json);
        Assert.Contains("\"ageSeconds\": 42", json);
        Assert.Contains("\"cost\": 0", json);
    }

    [Fact]
    public async Task Every_query_of_a_field_is_in_the_details()
    {
        var json = await RunAsync("{ a: logs { id } b: logs(take: 3) { id } c: logs(take: 4) { id } }", _ => Result(Megabyte), _ => { });

        Assert.Equal(3, json.Split("\"source\"").Length - 1);
    }

    [Fact]
    public async Task The_query_ids_of_the_details_are_the_ones_of_the_statistics()
    {
        var json = await RunAsync("{ logs { id } }", _ => Result(Megabyte), _ => { });

        Assert.Contains("\"queryExecutionId\": \"q-cost\"", json);
    }

    // ---- the cache of the gateway

    [Fact]
    public async Task The_cache_says_when_it_stored_a_result()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero));
        var fake = new FakeRunner { ResultSet = Result(Megabyte) };
        var cache = new CachingAthenaQueryRunner(fake, Options.Create(new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(5) }), clock);

        var first = await cache.ExecuteAsync("SELECT 1");
        var second = await cache.ExecuteAsync("SELECT 1");

        Assert.False(first.FromCache);
        Assert.True(second.FromCache);
        Assert.Equal(clock.GetUtcNow(), second.CachedAt);
    }

    // ---- the options

    [Theory]
    [InlineData(-1)]
    public void A_price_below_zero_stops_the_start_of_the_host(int price)
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions { PricePerTerabyte = price });

        Assert.True(result.Failed);
        Assert.Contains("PricePerTerabyte", result.FailureMessage);
    }

    [Fact]
    public void A_negative_minimum_stops_the_start_of_the_host()
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions { MinBilledBytesPerQuery = -1 });

        Assert.True(result.Failed);
    }

    [Fact]
    public void There_is_no_price_unless_the_server_sets_one()
    {
        var options = new AthenaOptions();

        Assert.Null(options.PricePerTerabyte);
        Assert.Equal("USD", options.PriceCurrency);
        Assert.Equal(10 * Megabyte, options.MinBilledBytesPerQuery);
    }

    // ---- support

    private static AthenaResultSet Result(long scanned, bool reused = false)
        => new(
            ["id"],
            [["a"]],
            new AthenaQueryStatistics("q-cost", scanned, TimeSpan.FromMilliseconds(100), TimeSpan.Zero, TimeSpan.FromMilliseconds(120), reused));

    private static async Task<string> RunAsync(
        string query,
        Func<string, AthenaResultSet> handler,
        Action<AthenaOptions> configure,
        TimeProvider? time = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(new FakeRunner { Handler = handler });

        if (time is not null)
        {
            services.AddSingleton<TimeProvider>(time);
        }

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(o =>
            {
                o.IncludeStatisticsInExtensions = true;
                configure(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaStatistics()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    public class Query
    {
        public async Task<IEnumerable<Log>> GetLogs(IResolverContext context, CancellationToken ct, int? take = null)
        {
            var query = context.AthenaQuery<Log>("logs");

            return await (take is { } n ? query.Take(n) : query).ToListAsync(ct);
        }
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;
    }
}

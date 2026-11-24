using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// COST-14: totalCount that stops counting at a limit and says that there is more.
public class CappedTotalCountTests
{
    // ---- the statement

    [Fact]
    public void A_plain_count_reads_one_row_more_than_the_limit()
    {
        var sql = Definition().AddPredicate("\"kind\" = 'a'") with { CountCap = 1000 };

        Assert.Equal("SELECT count(*) FROM (SELECT 1 FROM \"events\" WHERE \"kind\" = 'a' LIMIT 1001)", sql.ToCountSql());
    }

    [Fact]
    public void A_count_without_a_limit_is_what_it_was()
    {
        Assert.Equal("SELECT count(*) FROM \"events\"", Definition().ToCountSql());
    }

    [Fact]
    public void Distinct_rows_are_counted_up_to_the_limit_as_well()
    {
        var sql = (Definition() with { IsDistinct = true, CountCap = 50 }).ToCountSql();

        Assert.StartsWith("SELECT count(*) FROM (SELECT DISTINCT", sql);
        Assert.EndsWith("LIMIT 51)", sql);
    }

    // ---- the count

    [Theory]
    [InlineData("999", 999, false)]
    [InlineData("1000", 1000, false)]
    [InlineData("1001", 1000, true)]
    public async Task Up_to_the_limit_the_count_is_exact_and_beyond_it_is_the_limit_and_a_flag(string counted, int total, bool capped)
    {
        var json = await ExecuteAsync("{ pages { totalCount totalCountCapped } }", counted, o => o.MaxTotalCount = 1000);

        Assert.True(json.Contains($"\"totalCount\": {total}"), json);
        Assert.Contains($"\"totalCountCapped\": {capped.ToString().ToLowerInvariant()}", json);
    }

    [Fact]
    public async Task A_connection_says_it_too()
    {
        var json = await ExecuteAsync("{ connection { totalCount totalCountCapped } }", "1001", o => o.MaxTotalCount = 1000);

        Assert.Contains("\"totalCount\": 1000", json);
        Assert.Contains("\"totalCountCapped\": true", json);
    }

    [Fact]
    public async Task Without_a_limit_the_count_is_exact_as_before()
    {
        var runner = new FakeRunner { Handler = sql => Reply(sql, "5000") };

        var json = await RunAsync("{ pages { totalCount totalCountCapped } }", runner);

        Assert.Contains("\"totalCount\": 5000", json);
        Assert.Contains("\"totalCountCapped\": false", json);
        Assert.Contains(runner.Statements, s => s == "SELECT count(*) FROM \"events\"");
    }

    [Fact]
    public async Task The_statement_that_counts_carries_the_limit()
    {
        var runner = new FakeRunner { Handler = sql => Reply(sql, "3") };

        await RunAsync("{ pages { totalCount } }", runner, o => o.MaxTotalCount = 20);

        Assert.Contains(runner.Statements, s => s == "SELECT count(*) FROM (SELECT 1 FROM \"events\" LIMIT 21)");
    }

    [Fact]
    public async Task A_field_may_have_a_limit_of_its_own_or_none()
    {
        var runner = new FakeRunner { Handler = sql => Reply(sql, "3") };

        await RunAsync("{ tight { totalCount } exact { totalCount } }", runner, o => o.MaxTotalCount = 20);

        Assert.Contains(runner.Statements, s => s == "SELECT count(*) FROM (SELECT 1 FROM \"events\" LIMIT 6)");
        Assert.Contains(runner.Statements, s => s == "SELECT count(*) FROM \"events\"");
    }

    [Fact]
    public async Task The_factory_counts_up_to_the_limit_too()
    {
        var runner = new FakeRunner { Handler = sql => Reply(sql, "101") };
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddAthenaGateway(o => o.MaxTotalCount = 100)
            .BuildServiceProvider();

        var count = await services.GetRequiredService<IAthenaQueryFactory>().Query<Event>("events").CountAsync();

        Assert.Equal(100, count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_limit_that_is_not_positive_stops_the_start_of_the_host(int limit)
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions { MaxTotalCount = limit });

        Assert.True(result.Failed);
        Assert.Contains("MaxTotalCount", result.FailureMessage);
    }

    // ---- support

    private static AthenaQueryDefinition Definition() => AthenaQueryDefinition.Create("events", AthenaEntityMap.For<Event>());

    private static AthenaResultSet Reply(string sql, string counted)
        => sql.StartsWith("SELECT count(*)") ? new AthenaResultSet(["_col0"], [[counted]]) : new AthenaResultSet(["id"], [["e-1"]]);

    private static Task<string> ExecuteAsync(string query, string counted, Action<AthenaOptions> configure)
        => RunAsync(query, new FakeRunner { Handler = sql => Reply(sql, counted) }, configure);

    // The field totalCountCapped comes with the types of the gateway.
    private static async Task<string> RunAsync(string query, FakeRunner runner, Action<AthenaOptions>? configure = null)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(runner, configure, builder => builder.AddAthenaTypes());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Event>> GetPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, ct);

        [UsePaging(IncludeTotalCount = true)]
        public Task<Connection<Event>> GetConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, ct);

        [AthenaSettings(MaxTotalCount = 5)]
        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Event>> GetTight(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, ct);

        [AthenaSettings(MaxTotalCount = AthenaSettings.Unlimited)]
        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Event>> GetExact(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }
}

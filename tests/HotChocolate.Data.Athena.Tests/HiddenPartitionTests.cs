using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// COST-09
public class HiddenPartitionTests
{
    private readonly FakeRunner _runner = new();

    // PARTITIONED BY (day(ts)): the queries filter by ts itself.
    [Theory]
    [InlineData("""{ clicks(where: { ts: { gte: "2024-01-01T00:00:00Z", lt: "2024-01-02T00:00:00Z" } }) { id } }""")]
    [InlineData("""{ clicks(where: { ts: { gte: "2024-01-01T00:00:00Z" } }) { id } }""")]
    [InlineData("""{ clicks(where: { ts: { eq: "2024-01-01T10:00:00Z" } }) { id } }""")]
    public async Task A_filter_by_the_source_column_of_a_time_transform_is_a_partition_filter(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.DoesNotContain("errors", json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task The_filter_is_written_against_the_source_column()
    {
        await ExecuteAsync("""{ clicks(where: { ts: { gte: "2024-01-01T00:00:00Z", lt: "2024-01-02T00:00:00Z" } }) { id } }""");

        Assert.StartsWith("""SELECT "id" FROM "clicks" WHERE "ts" >= TIMESTAMP '2024-01-01 00:00:00""", _runner.Sql);
        Assert.Contains("""AND "ts" < TIMESTAMP '2024-01-02 00:00:00""", _runner.Sql);
    }

    // PARTITIONED BY (bucket(16, user_id)): a hash keeps no order.
    [Theory]
    [InlineData("{ sessions(where: { userId: { eq: 42 } }) { id } }")]
    [InlineData("{ sessions(where: { userId: { in: [42, 43] } }) { id } }")]
    [InlineData("{ sessionsOfUser { id } }")]
    public async Task An_equality_on_a_bucketed_column_is_a_partition_filter(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.DoesNotContain("errors", json);
        Assert.Single(_runner.Statements);
    }

    [Theory]
    [InlineData("{ sessions(where: { userId: { gte: 42 } }) { id } }")]
    [InlineData("{ sessions(where: { userId: { gte: 42, lt: 50 } }) { id } }")]
    [InlineData("{ sessions(where: { userId: { in: [42, null] } }) { id } }")]
    public async Task A_range_on_a_bucketed_column_is_not(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Contains("A filter does not count: `userid` is spread over buckets, only `eq` and `in` narrow it.", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Another_hidden_partition_can_carry_the_query()
    {
        var json = await ExecuteAsync(
            """{ sessions(where: { userId: { gte: 42 }, started: { gte: "2024-01-01T00:00:00Z" } }) { id } }""");

        Assert.DoesNotContain("errors", json);
    }

    // The policies of COST-06 and COST-07 apply to hidden partitions as to any other.
    [Fact]
    public async Task The_width_of_a_range_over_a_time_transform_can_be_limited()
    {
        const string query = """{ limited(where: { ts: { gte: "2024-01-01T00:00:00Z", lt: "{0}" } }) { id } }""";

        Assert.DoesNotContain("errors", await ExecuteAsync(query.Replace("{0}", "2024-01-08T00:00:00Z")));
        Assert.Contains("the range of `ts` must not be wider than 7", await ExecuteAsync(query.Replace("{0}", "2024-01-08T00:00:01Z")));
    }

    private async Task<string> ExecuteAsync(string query)
    {
        _runner.Statements.Clear();

        return await TestGateway.ExecuteAsync<Query>(query, _runner);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Click> GetClicks(IResolverContext context) => context.AthenaQuery<Click>("clicks");

        [UseFiltering]
        public IExecutable<Session> GetSessions(IResolverContext context) => context.AthenaQuery<Session>("sessions");

        public IExecutable<Session> GetSessionsOfUser(IResolverContext context)
            => context.AthenaQuery<Session>("sessions").Where(s => s.UserId, 42L);

        [UseFiltering]
        public IExecutable<Limited> GetLimited(IResolverContext context) => context.AthenaQuery<Limited>("limited");
    }

    public class Click
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Transform = AthenaPartitionTransform.Day)]
        public DateTime? Ts { get; set; }
    }

    public class Session
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Transform = AthenaPartitionTransform.Bucket)]
        public long? UserId { get; set; }

        [AthenaPartition(Transform = AthenaPartitionTransform.Month)]
        public DateTime? Started { get; set; }
    }

    public class Limited
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Transform = AthenaPartitionTransform.Hour, MaxRange = 7)]
        public DateTime? Ts { get; set; }
    }
}

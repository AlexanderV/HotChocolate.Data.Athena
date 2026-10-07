using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// COST-07
public class PartitionRangeTests
{
    private readonly FakeRunner _runner = new();

    [Theory]
    [InlineData("""{ logs(where: { day: { gte: "2024-01-01", lt: "2024-02-01" } }) { id } }""")]
    [InlineData("""{ logs(where: { day: { gt: "2024-01-01" }, and: [{ day: { lte: "2024-01-10" } }] }) { id } }""")]
    [InlineData("""{ logs(where: { day: { eq: "2024-01-01" } }) { id } }""")]
    [InlineData("""{ logs(where: { day: { in: ["2024-01-01", "2024-06-01"] } }) { id } }""")]
    // An equality next to an open range restricts the column anyway.
    [InlineData("""{ logs(where: { day: { eq: "2024-01-01", gte: "2023-01-01" } }) { id } }""")]
    // The tightest bounds count.
    [InlineData("""{ logs(where: { day: { gte: "2020-01-01", lt: "2024-02-01" }, and: [{ day: { gte: "2024-01-15" } }] }) { id } }""")]
    public async Task A_range_with_both_ends_within_the_limit_is_accepted(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.DoesNotContain("errors", json);
        Assert.Single(_runner.Statements);
    }

    [Theory]
    [InlineData("""{ logs(where: { day: { gte: "2024-01-01" } }) { id } }""", "`day` needs both a lower and an upper bound, or `eq` / `in`")]
    [InlineData("""{ logs(where: { day: { lt: "2024-01-01" } }) { id } }""", "`day` needs both a lower and an upper bound, or `eq` / `in`")]
    [InlineData("""{ logs(where: { day: { gte: "2024-01-01", lt: "2024-03-01" } }) { id } }""", "the range of `day` must not be wider than 31")]
    // The upper bound is inside of an OR: it does not hold for every row.
    [InlineData(
        """{ logs(where: { day: { gte: "2024-01-01" }, or: [{ day: { lt: "2024-01-05" } }, { id: { eq: "x" } }] }) { id } }""",
        "`day` needs both a lower and an upper bound, or `eq` / `in`")]
    public async Task A_range_that_is_open_or_too_wide_does_not_count(string query, string reason)
    {
        var json = await ExecuteAsync(query);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Contains("The query has to filter by a partition column: day. A filter does not count: " + reason, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Without_the_policy_an_open_range_counts_as_before()
    {
        Assert.DoesNotContain("errors", await ExecuteAsync("""{ plain(where: { day: { gte: "2024-01-01" } }) { id } }"""));
        Assert.DoesNotContain("errors", await ExecuteAsync("""{ plain(where: { day: { gte: "2024-01-01", lt: "2030-01-01" } }) { id } }"""));
    }

    [Fact]
    public async Task Both_ends_can_be_required_for_every_partition_column()
    {
        const string open = """{ plain(where: { day: { gte: "2024-01-01" } }) { id } }""";
        const string closed = """{ plain(where: { day: { gte: "2024-01-01", lt: "2030-01-01" } }) { id } }""";

        Assert.Contains("needs both a lower and an upper bound", await ExecuteAsync(open, o => o.RequireBoundedPartitionRanges = true));
        Assert.DoesNotContain("errors", await ExecuteAsync(closed, o => o.RequireBoundedPartitionRanges = true));

        // ... or for an entity.
        Assert.Contains(
            "needs both a lower and an upper bound",
            await ExecuteAsync(open, o => o.Entities["Plain"] = new AthenaSettings { RequireBoundedPartitionRanges = true }));
    }

    [Fact]
    public async Task Both_ends_without_a_width_limit()
    {
        Assert.DoesNotContain("errors", await ExecuteAsync("{ shards(where: { shardId: { gte: 1, lt: 1000000 } }) { id } }"));
        Assert.Contains("`shard` needs both", await ExecuteAsync("{ shards(where: { shardId: { gte: 1 } }) { id } }"));
    }

    [Fact]
    public async Task The_width_of_numbers_and_of_dates_is_measured()
    {
        Assert.DoesNotContain("errors", await ExecuteAsync("{ hours(where: { value: { gte: 3, lte: 9 } }) { id } }"));
        Assert.Contains("the range of `hour` must not be wider than 6", await ExecuteAsync("{ hours(where: { value: { gte: 3, lte: 10 } }) { id } }"));

        Assert.DoesNotContain("errors", await ExecuteAsync("""{ dated(where: { day: { gte: "2024-01-01", lte: "2024-01-08" } }) { id } }"""));
        Assert.Contains(
            "the range of `day` must not be wider than 7",
            await ExecuteAsync("""{ dated(where: { day: { gte: "2024-01-01", lte: "2024-01-09" } }) { id } }"""));
    }

    // Text has no range operators: a bounded text column is restricted by `eq` and `in` only.
    [Fact]
    public async Task A_prefix_is_not_a_bounded_range()
    {
        var json = await ExecuteAsync("""{ texts(where: { day: { startsWith: "2024-01" } }) { id } }""");

        Assert.Contains("`day` needs both a lower and an upper bound", json);
        Assert.DoesNotContain("errors", await ExecuteAsync("""{ texts(where: { day: { eq: "2024-01-15" } }) { id } }"""));
    }

    [Fact]
    public async Task Another_partition_column_can_carry_the_query()
    {
        var json = await ExecuteAsync("""{ regional(where: { region: { eq: "eu" }, day: { gte: "2024-01-01" } }) { id } }""");

        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task A_required_column_with_an_open_range_is_missing()
    {
        var json = await ExecuteAsync("""{ required(where: { day: { gte: "2024-01-01" } }) { id } }""");

        Assert.Contains("The query has to filter by the partition column day. A filter does not count: `day` needs both", json);
    }

    [Theory]
    [InlineData(1, 5, 4d)]
    [InlineData(1L, 5L, 4d)]
    [InlineData(1.5, 2.0, 0.5)]
    [InlineData("2024-01-01", "2024-01-31", 30d)]
    [InlineData("2024/01/01", "2024/01/02", 1d)]
    [InlineData("a", "b", null)]
    [InlineData(1, null, null)]
    public void The_width_of_a_range(object? lower, object? upper, double? expected)
        => Assert.Equal(expected, new AthenaRangeBounds(lower, upper).Width);

    [Fact]
    public void The_width_of_date_types()
    {
        Assert.Equal(31, new AthenaRangeBounds(new DateOnly(2024, 1, 1), new DateOnly(2024, 2, 1)).Width);
        Assert.Equal(0.5, new AthenaRangeBounds(new DateTime(2024, 1, 1), new DateTime(2024, 1, 1, 12, 0, 0)).Width);
        Assert.Equal(2, new AthenaRangeBounds(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(2)).Width);
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        _runner.Statements.Clear();

        return await TestGateway.ExecuteAsync<Query>(query, _runner, configure);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");

        [UseFiltering]
        public IExecutable<Text> GetTexts(IResolverContext context) => context.AthenaQuery<Text>("texts");

        [UseFiltering]
        public IExecutable<Plain> GetPlain(IResolverContext context) => context.AthenaQuery<Plain>("plain");

        [UseFiltering]
        public IExecutable<Shard> GetShards(IResolverContext context) => context.AthenaQuery<Shard>("shards");

        [UseFiltering]
        public IExecutable<Hour> GetHours(IResolverContext context) => context.AthenaQuery<Hour>("hours");

        [UseFiltering]
        public IExecutable<Dated> GetDated(IResolverContext context) => context.AthenaQuery<Dated>("dated");

        [UseFiltering]
        public IExecutable<Regional> GetRegional(IResolverContext context) => context.AthenaQuery<Regional>("regional");

        [UseFiltering]
        public IExecutable<Required> GetRequired(IResolverContext context) => context.AthenaQuery<Required>("required");
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(MaxRange = 31)]
        public DateOnly? Day { get; set; }
    }

    public class Text
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(BoundedRange = true)]
        public string? Day { get; set; }
    }

    public class Plain
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public DateOnly? Day { get; set; }
    }

    public class Shard
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(BoundedRange = true)]
        [AthenaColumn("shard")]
        public int? ShardId { get; set; }
    }

    public class Hour
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(MaxRange = 6)]
        [AthenaColumn("hour")]
        public int? Value { get; set; }
    }

    public class Dated
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(MaxRange = 7)]
        public DateOnly? Day { get; set; }
    }

    public class Regional
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Region { get; set; }

        [AthenaPartition(BoundedRange = true)]
        public DateOnly? Day { get; set; }
    }

    public class Required
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Required = true, BoundedRange = true)]
        public DateOnly? Day { get; set; }
    }
}

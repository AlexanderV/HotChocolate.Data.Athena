using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena.Tests;

// COST-03
public class OffsetLimitTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["57"]])
            : new AthenaResultSet(["id"], [["e-1"]])
    };

    [Theory]
    [InlineData("{ events(skip: 10001) { id } }")]
    [InlineData("{ skipped { id } }")]
    [InlineData("{ pages(skip: 10001) { items { id } } }")]
    [InlineData("{ pages(skip: 10001) { items { id } totalCount } }")]
    [InlineData("{ eventsAggregate(groupBy: [KIND], skip: 10001) { count } }")]
    public async Task A_deep_offset_is_rejected_before_athena_sees_it(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.Contains(AthenaErrorCodes.OffsetTooLarge, json);
        Assert.Contains("must not exceed 10000", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("{ events(skip: 10000) { id } }", """SELECT "id" FROM "events" ORDER BY "id" ASC OFFSET 10000 LIMIT 100""")]
    [InlineData("{ pages(skip: 10000, take: 5) { items { id } } }", """SELECT "id" FROM "events" ORDER BY "id" ASC OFFSET 10000 LIMIT 6""")]
    [InlineData("{ eventsAggregate(groupBy: [KIND], skip: 10000) { count } }", """SELECT "kind" AS "k_kind", count(*) AS "count" FROM "events" GROUP BY "kind" ORDER BY "kind" ASC OFFSET 10000 LIMIT 100""")]
    // The field replaces the limit of the gateway, in both directions.
    [InlineData("{ deep(skip: 5000000) { id } }", """SELECT "id" FROM "events" ORDER BY "id" ASC OFFSET 5000000 LIMIT 100""")]
    [InlineData("{ shallow(skip: 500) { id } }", """SELECT "id" FROM "events" ORDER BY "id" ASC OFFSET 500 LIMIT 100""")]
    [InlineData("{ shallowAggregate(groupBy: [KIND], skip: 500) { count } }", """SELECT "kind" AS "k_kind", count(*) AS "count" FROM "events" GROUP BY "kind" ORDER BY "kind" ASC OFFSET 500 LIMIT 100""")]
    public async Task An_offset_within_the_limit_runs(string query, string expected)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(expected, _runner.Sql);
    }

    [Theory]
    [InlineData("{ shallow(skip: 501) { id } }")]
    [InlineData("{ shallowAggregate(groupBy: [KIND], skip: 501) { count } }")]
    public async Task A_field_narrows_the_limit(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.Contains(AthenaErrorCodes.OffsetTooLarge, json);
        Assert.Contains("must not exceed 500", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData(20, "{ events(skip: 21) { id } }", false)]
    [InlineData(20, "{ events(skip: 20) { id } }", true)]
    [InlineData(null, "{ events(skip: 2000000000) { id } }", true)]
    public async Task The_gateway_sets_the_limit(int? maxOffset, string query, bool runs)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner, o => o.MaxOffset = maxOffset);

        Assert.Equal(runs, !json.Contains(AthenaErrorCodes.OffsetTooLarge));
        Assert.Equal(runs ? 1 : 0, _runner.Statements.Count);
    }

    // Counting does not skip rows.
    [Fact]
    public async Task The_total_count_alone_is_not_limited()
    {
        var json = await TestGateway.ExecuteAsync<Query>("{ pages(skip: 10001) { totalCount } }", _runner);

        Assert.Contains("\"totalCount\": 57", json);
    }

    [Fact]
    public void The_limit_of_a_field_is_not_negative()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new AthenaPrestoExecutable<Event>(_runner, new AthenaOptions(), Sql.AthenaQueryDefinition.Create(
                "events", Metadata.AthenaEntityMap.For<Event>())).WithMaxOffset(-1));

    public class Query
    {
        [UseAthenaArguments]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        public IExecutable<Event> GetSkipped(IResolverContext context) => context.AthenaQuery<Event>("events").Skip(10_001);

        [UseAthenaArguments]
        public IExecutable<Event> GetDeep(IResolverContext context)
            => context.AthenaQuery<Event>("events").WithMaxOffset(int.MaxValue);

        [UseAthenaArguments]
        public IExecutable<Event> GetShallow(IResolverContext context)
            => context.AthenaQuery<Event>("events").WithMaxOffset(500);

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Event>> GetPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, cancellationToken);

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(ct);

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetShallowAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("events").WithMaxOffset(500).ExecuteAsync(ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }
}

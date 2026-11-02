using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena.Tests;

public class OffsetPagingTests
{
    private int _rows = 11;
    private readonly FakeRunner _runner;

    public OffsetPagingTests()
    {
        _runner = new FakeRunner
        {
            Handler = sql => sql.StartsWith("SELECT count(*)")
                ? new AthenaResultSet(["_col0"], [["57"]])
                : new AthenaResultSet(["id"], Enumerable.Range(0, _rows).Select(i => new string?[] { $"e-{i}" }).ToArray())
        };
    }

    [Fact]
    public async Task Returns_a_page_with_total_count()
    {
        var json = await ExecuteAsync(
            """
            {
              events(skip: 20, take: 10, where: { kind: { eq: "click" } }, order: [{ id: ASC }]) {
                items { id }
                pageInfo { hasNextPage hasPreviousPage }
                totalCount
              }
            }
            """);

        Assert.Equal(
            [
                """SELECT "id" FROM "events" WHERE "kind" = 'click' ORDER BY "id" ASC OFFSET 20 LIMIT 11""",
                """SELECT count(*) FROM "events" WHERE "kind" = 'click'"""
            ],
            _runner.Statements.Order());

        Assert.Contains("\"e-9\"", json);
        Assert.DoesNotContain("\"e-10\"", json);
        Assert.Contains("\"hasNextPage\": true", json);
        Assert.Contains("\"hasPreviousPage\": true", json);
        Assert.Contains("\"totalCount\": 57", json);
    }

    [Fact]
    public async Task Does_not_count_when_total_count_is_not_requested()
    {
        _rows = 3;

        var json = await ExecuteAsync("{ events(take: 10) { items { id kind } pageInfo { hasNextPage hasPreviousPage } } }");

        Assert.Equal(["""SELECT "id", "kind" FROM "events" ORDER BY "id" ASC LIMIT 11"""], _runner.Statements);
        Assert.Contains("\"hasNextPage\": false", json);
        Assert.Contains("\"hasPreviousPage\": false", json);
    }

    [Fact]
    public async Task Does_not_read_a_page_when_only_total_count_is_requested()
    {
        var json = await ExecuteAsync("""{ events(where: { kind: { eq: "click" } }) { totalCount } }""");

        Assert.Equal(["""SELECT count(*) FROM "events" WHERE "kind" = 'click'"""], _runner.Statements);
        Assert.Contains("\"totalCount\": 57", json);
    }

    [Fact]
    public async Task Page_size_is_clamped()
    {
        await ExecuteAsync("{ events(take: 300) { items { id } } }", o => o.MaxLimit = 200);

        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 201""", _runner.Sql);
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner, configure);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    public class Query
    {
        [UseOffsetPaging(IncludeTotalCount = true, MaxPageSize = 10_000)]
        [UseFiltering]
        [UseSorting]
        public Task<CollectionSegment<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, cancellationToken);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }
}

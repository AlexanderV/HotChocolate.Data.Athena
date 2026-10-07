using System.Text;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena.Tests;

public class CursorPagingTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["57"]])
            : new AthenaResultSet(["id", "kind"], [["e-1", "view"], ["e-2", "click"], ["e-3", "click"]])
    };

    [Fact]
    public async Task First_page_orders_by_the_sort_and_the_key()
    {
        var json = await ExecuteAsync(
            """
            {
              events(first: 2, order: [{ kind: DESC }]) {
                edges { cursor node { id } }
                pageInfo { hasNextPage hasPreviousPage startCursor endCursor }
              }
            }
            """);

        Assert.Equal(
            """SELECT "id", "kind" FROM "events" ORDER BY "kind" DESC, "id" ASC LIMIT 3""",
            _runner.Sql);

        Assert.Contains("\"e-2\"", json);
        Assert.DoesNotContain("\"e-3\"", json);
        Assert.Contains("\"hasNextPage\": true", json);
        Assert.Contains("\"hasPreviousPage\": false", json);
        Assert.Contains($"\"startCursor\": \"{Cursor("""["view","e-1"]""")}\"", json);
        Assert.Contains($"\"endCursor\": \"{Cursor("""["click","e-2"]""")}\"", json);
    }

    [Fact]
    public async Task Next_page_continues_after_the_cursor()
    {
        var json = await ExecuteAsync(
            $$"""
            {
              events(first: 5, after: "{{Cursor("""["click","e-2"]""")}}", where: { kind: { neq: "x" } }, order: [{ kind: DESC }]) {
                nodes { id }
                pageInfo { hasNextPage hasPreviousPage }
                totalCount
              }
            }
            """);

        Assert.Equal(
            [
                """
                SELECT "id", "kind" FROM "events" WHERE "kind" <> 'x' AND (("kind" < 'click' OR "kind" IS NULL) OR ("kind" = 'click' AND "id" > 'e-2')) ORDER BY "kind" DESC, "id" ASC LIMIT 6
                """.Trim(),
                """SELECT count(*) FROM "events" WHERE "kind" <> 'x'"""
            ],
            _runner.Statements.Order(StringComparer.Ordinal));

        Assert.Contains("\"hasNextPage\": false", json);
        Assert.Contains("\"hasPreviousPage\": true", json);
        Assert.Contains("\"totalCount\": 57", json);
    }

    [Fact]
    public async Task Null_in_the_cursor_continues_within_the_nulls()
    {
        await ExecuteAsync(
            $$"""{ events(after: "{{Cursor("""[null,"e-5"]""")}}", order: [{ kind: ASC }]) { nodes { id } } }""");

        Assert.Equal(
            """SELECT "id", "kind" FROM "events" WHERE ("kind" IS NULL AND "id" > 'e-5') ORDER BY "kind" ASC, "id" ASC LIMIT 101""",
            _runner.Sql);
    }

    [Fact]
    public async Task Without_sorting_the_key_alone_defines_the_order()
    {
        await ExecuteAsync($$"""{ events(first: 1, after: "{{Cursor("""["e'1"]""")}}") { nodes { kind } } }""");

        Assert.Equal(
            """SELECT "kind", "id" FROM "events" WHERE ("id" > 'e''1') ORDER BY "id" ASC LIMIT 2""",
            _runner.Sql);
    }

    [Theory]
    [InlineData("not-base64!")]
    [InlineData("WyJvbmx5LW9uZSJd")] // ["only-one"], but two sort keys
    [InlineData("eyJhIjoxfQ==")] // {"a":1}
    public async Task Rejects_an_invalid_cursor(string cursor)
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            $$"""{ events(after: "{{cursor}}", order: [{ kind: ASC }]) { nodes { id } } }""",
            _runner);

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Empty(_runner.Statements);
    }

    private static string Cursor(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    public class Query
    {
        [UsePaging(IncludeTotalCount = true, AllowBackwardPagination = false)]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, cancellationToken);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }
}

using System.Text;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Filters;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

public class BackwardPagingAndOperatorTests
{
    private readonly FakeRunner _runner = new()
    {
        // The rows come back in the reversed order of a backward query.
        ResultSet = new AthenaResultSet(["id", "kind"], [["e-3", "click"], ["e-2", "click"], ["e-1", "view"]])
    };

    [Fact]
    public async Task Last_page_is_read_in_reverse_and_returned_in_order()
    {
        var json = await ExecuteAsync(
            "{ events(last: 2, order: [{ kind: DESC }]) { nodes { id } pageInfo { hasNextPage hasPreviousPage startCursor endCursor } } }");

        Assert.Equal(
            """SELECT "id", "kind" FROM "events" ORDER BY "kind" ASC NULLS FIRST, "id" DESC LIMIT 3""",
            _runner.Sql);

        Assert.True(json.IndexOf("\"e-2\"", StringComparison.Ordinal) < json.IndexOf("\"e-3\"", StringComparison.Ordinal), json);
        Assert.DoesNotContain("\"e-1\"", json);
        Assert.Contains("\"hasPreviousPage\": true", json);
        Assert.Contains("\"hasNextPage\": false", json);
        Assert.Contains($"\"startCursor\": \"{Cursor("""["click","e-2"]""")}\"", json);
        Assert.Contains($"\"endCursor\": \"{Cursor("""["click","e-3"]""")}\"", json);
    }

    [Fact]
    public async Task Before_selects_the_rows_that_precede_the_cursor()
    {
        var json = await ExecuteAsync(
            $$"""{ events(last: 5, before: "{{Cursor("""["click","e-3"]""")}}", order: [{ kind: DESC }]) { nodes { id } pageInfo { hasNextPage hasPreviousPage } } }""");

        Assert.Equal(
            """
            SELECT "id", "kind" FROM "events" WHERE ("kind" > 'click' OR ("kind" = 'click' AND "id" < 'e-3')) ORDER BY "kind" ASC NULLS FIRST, "id" DESC LIMIT 6
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"hasNextPage\": true", json);
        Assert.Contains("\"hasPreviousPage\": false", json);
    }

    [Fact]
    public async Task Before_a_null_selects_the_non_null_rows_too()
    {
        await ExecuteAsync(
            $$"""{ events(last: 5, before: "{{Cursor("""[null,"e-3"]""")}}", order: [{ kind: ASC }]) { nodes { id } } }""");

        Assert.Equal(
            """
            SELECT "id", "kind" FROM "events" WHERE ("kind" IS NOT NULL OR ("kind" IS NULL AND "id" < 'e-3')) ORDER BY "kind" DESC NULLS FIRST, "id" DESC LIMIT 6
            """.Trim(),
            _runner.Sql);
    }

    [Theory]
    [InlineData("first: 1, last: 1")]
    [InlineData("after: \"WyJhIl0=\", before: \"WyJhIl0=\"")]
    public async Task Rejects_both_directions_at_once(string arguments)
    {
        var json = await TestGateway.ExecuteAsync<Query>($"{{ events({arguments}) {{ nodes {{ id }} }} }}", _runner);

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("""kind: { matches: "^cl.ck$" }""", """regexp_like("kind", '^cl.ck$')""")]
    [InlineData("""kind: { ieq: "Cli'ck" }""", """lower("kind") = lower('Cli''ck')""")]
    [InlineData("""kind: { icontains: "LI_" }""", """lower("kind") LIKE lower('%LI\_%') ESCAPE '\'""")]
    [InlineData("""kind: { istartsWith: "CL" }""", """lower("kind") LIKE lower('CL%') ESCAPE '\'""")]
    [InlineData("""kind: { iendsWith: "CK" }""", """lower("kind") LIKE lower('%CK') ESCAPE '\'""")]
    [InlineData("""tags: { some: { matches: "^v" } }""", """any_match("tags", x -> regexp_like(x, '^v'))""")]
    [InlineData("""kind: { soundsLike: "klik" }""", """soundex("kind") = soundex('klik')""")]
    public async Task Athena_operators_are_translated(string where, string expected)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddSingleton<PrestoFilterVisitor, SoundexVisitor>()
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering(c =>
            {
                c.Operation(SoundexVisitor.SoundsLike).Name("soundsLike");
                c.Configure<StringOperationFilterInputType>(t => t.Operation(SoundexVisitor.SoundsLike).Type<StringType>());
            })
            .AddSorting());

        var json = (await executor.ExecuteAsync($"{{ filtered(where: {{ {where} }}) {{ id }} }}")).ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal($"""SELECT "id" FROM "events" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    private static string Cursor(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    public sealed class SoundexVisitor : PrestoFilterVisitor
    {
        public const int SoundsLike = 2001;

        protected override string VisitOperation(string column, IFilterOperationInfo operation)
            => operation.Field.Id == SoundsLike
                ? $"soundex({column}) = soundex({PrestoSqlFormatter.FormatValue(((IFilterValue)operation.Value!).Value)})"
                : base.VisitOperation(column, operation);
    }

    public class Query
    {
        [UsePaging]
        [UseSorting]
        public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, cancellationToken);

        [UseFiltering]
        public IExecutable<Event> GetFiltered(IResolverContext context) => context.AthenaQuery<Event>("events");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        public List<string>? Tags { get; set; }
    }
}

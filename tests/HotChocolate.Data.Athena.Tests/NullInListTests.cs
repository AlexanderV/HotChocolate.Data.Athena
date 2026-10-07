using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// BUG-01
public class NullInListTests
{
    private readonly FakeRunner _runner = new();

    [Theory]
    [InlineData(
        """zone: { in: ["A", null] }""",
        """
        ("zone" IN ('A') OR "zone" IS NULL)
        """)]
    [InlineData(
        "zone: { in: [null] }",
        """
        "zone" IS NULL
        """)]
    [InlineData(
        """zone: { nin: ["A", null, "B"] }""",
        """
        "zone" NOT IN ('A', 'B')
        """)]
    [InlineData(
        "zone: { nin: [null] }",
        """
        "zone" IS NOT NULL
        """)]
    [InlineData(
        "floor: { in: [1, null] }",
        """
        ("floor" IN (1) OR "floor" IS NULL)
        """)]
    [InlineData(
        """tags: { some: { in: ["a", null] } }""",
        """
        any_match("tags", x -> (x IN ('a') OR x IS NULL))
        """)]
    [InlineData(
        """or: [{ zone: { in: [null] } }, { zone: { nin: [null, "A"] } }]""",
        """
        ("zone" IS NULL OR "zone" NOT IN ('A'))
        """)]
    public async Task Null_in_a_list_becomes_a_null_check(string where, string expected)
    {
        var json = await TestGateway.ExecuteAsync<Query>($"{{ logs(where: {{ {where} }}) {{ id }} }}", _runner);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal($"""SELECT "id" FROM "logs" WHERE {expected.Trim()} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Server_predicate_with_null_becomes_a_null_check()
    {
        await TestGateway.ExecuteAsync<Query>("{ serverLogs { id } }", _runner);

        Assert.Equal(
            """SELECT "id" FROM "logs" WHERE ("zone" IN ('A') OR "zone" IS NULL) AND "floor" IS NULL LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Null_check_stays_in_the_text_of_a_parameterized_query()
    {
        await TestGateway.ExecuteAsync<Query>(
            """{ logs(where: { zone: { in: ["A", null] } }) { id } }""",
            _runner,
            o => o.UseExecutionParameters = true);

        Assert.Equal("""SELECT "id" FROM "logs" WHERE ("zone" IN (?) OR "zone" IS NULL) LIMIT 100""", _runner.Sql);
        Assert.Equal(["'A'"], _runner.Parameters);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");

        public IExecutable<Log> GetServerLogs(IResolverContext context)
            => context.AthenaQuery<Log>("logs")
                .WhereIn(l => l.Zone, ["A", null])
                .WhereIn(l => l.Floor, [null]);
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }

        public int? Floor { get; set; }

        public List<string?> Tags { get; set; } = [];
    }
}

using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

public class GraphQLLanguageTests
{
    private readonly FakeRunner _runner = new()
    {
        ResultSet = new AthenaResultSet(["id"], [["a-1"]])
    };

    private int _maxFieldCost = 1000;

    [Fact]
    public async Task Field_aliases_run_separate_queries()
    {
        await ExecuteAsync("{ old: logs(where: { age: { gt: 10 } }) { id } young: logs(where: { age: { lt: 2 } }) { species } }");

        Assert.Equal(
            [
                """SELECT "id" FROM "logs" WHERE "age" > 10 LIMIT 100""",
                """SELECT "species" FROM "logs" WHERE "age" < 2 LIMIT 100"""
            ],
            _runner.Statements.Order());
    }

    [Fact]
    public async Task Column_aliases_select_the_column_once()
    {
        var json = await ExecuteAsync("{ logs { identifier: id id again: id } }");

        Assert.Equal("""SELECT "id" FROM "logs" LIMIT 100""", _runner.Sql);
        Assert.Contains("\"identifier\": \"a-1\"", json);
        Assert.Contains("\"again\": \"a-1\"", json);
    }

    [Fact]
    public async Task Fragments_contribute_columns()
    {
        await ExecuteAsync(
            """
            { logs { ...Main ... on AnimalLog { zone } } }
            fragment Main on AnimalLog { id species }
            """);

        Assert.Equal("""SELECT "id", "species", "zone" FROM "logs" LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData(true, """SELECT "id", "species" FROM "logs" LIMIT 100""")]
    [InlineData(false, """SELECT "id", "zone" FROM "logs" LIMIT 100""")]
    public async Task Skip_and_include_control_the_columns(bool flag, string expected)
    {
        await ExecuteAsync(
            "query($flag: Boolean!) { logs { id species @include(if: $flag) zone @skip(if: $flag) } }",
            new() { ["flag"] = flag });

        Assert.Equal(expected, _runner.Sql);
    }

    [Fact]
    public async Task Typename_alone_selects_a_single_column()
    {
        var json = await ExecuteAsync("{ logs { __typename } }");

        Assert.Equal("""SELECT "id" FROM "logs" LIMIT 100""", _runner.Sql);
        Assert.Contains("\"__typename\": \"AnimalLog\"", json);
    }

    [Fact]
    public async Task Variables_with_defaults_are_translated()
    {
        await ExecuteAsync(
            "query($min: Int = 3, $take: Int = 7) { logs(where: { age: { gte: $min } }, take: $take) { id } }");

        Assert.Equal("""SELECT "id" FROM "logs" WHERE "age" >= 3 LIMIT 7""", _runner.Sql);
    }

    // The cost analysis of Hot Chocolate assumes the worst case for a filter it cannot see.
    [Fact]
    public async Task A_whole_filter_as_a_variable_exceeds_the_default_cost_limit()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("query($where: AnimalLogFilterInput) { logs(where: $where) { id } }")
                .SetVariableValues(new Dictionary<string, object?> { ["where"] = null })
                .Build());

        Assert.Contains("The maximum allowed field cost was exceeded.", result.ToJson());
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_whole_filter_can_be_a_variable()
    {
        _maxFieldCost = 100_000;

        await ExecuteAsync(
            "query($where: AnimalLogFilterInput) { logs(where: $where) { id } }",
            new()
            {
                ["where"] = new Dictionary<string, object?>
                {
                    ["or"] = new object[]
                    {
                        new Dictionary<string, object?> { ["species"] = new Dictionary<string, object?> { ["eq"] = "o'hara" } },
                        new Dictionary<string, object?> { ["age"] = new Dictionary<string, object?> { ["in"] = new object[] { 1, 2 } } }
                    }
                }
            });

        Assert.Equal(
            """SELECT "id" FROM "logs" WHERE ("species" = 'o''hara' OR "age" IN (1, 2)) LIMIT 100""",
            _runner.Sql);
    }

    private async Task<string> ExecuteAsync(string query, Dictionary<string, object?>? variables = null)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.ModifyCostOptions(o => o.MaxFieldCost = _maxFieldCost));
        var request = OperationRequestBuilder.New().SetDocument(query);

        if (variables is not null)
        {
            request.SetVariableValues(variables);
        }

        var json = (await executor.ExecuteAsync(request.Build())).ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<AnimalLog> GetLogs(IResolverContext context, int? take)
            => context.AthenaQuery<AnimalLog>("logs").Take(take);
    }

    public class AnimalLog
    {
        public string Id { get; set; } = string.Empty;

        public string? Species { get; set; }

        public string? Zone { get; set; }

        public int Age { get; set; }
    }
}

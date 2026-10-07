using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

public class GatewayTests
{
    [Fact]
    public async Task Selects_only_the_requested_columns()
    {
        var (sql, _) = await ExecuteAsync("{ zooLogs { id species } }");

        Assert.Equal("""SELECT "id", "species" FROM "zoo_db"."analytics_logs" LIMIT 100""", sql);
    }

    [Fact]
    public async Task Maps_rows_to_the_response()
    {
        var (_, json) = await ExecuteAsync(
            "{ zooLogs { id age loggedAt } }",
            new AthenaResultSet(["id", "age", "logged_at"], [["a-1", "7", "2024-01-15 10:30:00.000"], ["a-2", "3", null]]));

        Assert.Contains("\"id\": \"a-1\"", json);
        Assert.Contains("\"age\": 7", json);
        Assert.Contains("2024-01-15T10:30:00", json);
        Assert.Contains("\"loggedAt\": null", json);
    }

    [Fact]
    public async Task Translates_nested_filters()
    {
        var (sql, _) = await ExecuteAsync(
            """
            {
              zooLogs(where: {
                age: { gt: 3, lte: 10 }
                or: [
                  { species: { eq: "lion" } }
                  { and: [{ zone: { in: ["A", "B"] } }, { species: { contains: "cat" } }] }
                ]
              }) { id }
            }
            """);

        Assert.Equal(
            """
            SELECT "id" FROM "zoo_db"."analytics_logs" WHERE "age" > 3 AND "age" <= 10 AND ("species" = 'lion' OR ("zone" IN ('A', 'B') AND "species" LIKE '%cat%' ESCAPE '\')) LIMIT 100
            """.Trim(),
            sql);
    }

    [Fact]
    public async Task Translates_null_and_date_filters()
    {
        var (sql, _) = await ExecuteAsync(
            """{ zooLogs(where: { species: { neq: null }, loggedAt: { gte: "2024-01-15T10:30:00Z" } }) { id } }""");

        Assert.Equal(
            """
            SELECT "id" FROM "zoo_db"."analytics_logs" WHERE "species" IS NOT NULL AND "logged_at" >= TIMESTAMP '2024-01-15 10:30:00 UTC' LIMIT 100
            """.Trim(),
            sql);
    }

    [Fact]
    public async Task Filter_values_cannot_break_out_of_the_literal()
    {
        var (sql, _) = await ExecuteAsync(
            """{ zooLogs(where: { species: { eq: "x' OR 1=1 --" }, zone: { startsWith: "50%_" } }) { id } }""");

        Assert.Equal(
            """
            SELECT "id" FROM "zoo_db"."analytics_logs" WHERE "species" = 'x'' OR 1=1 --' AND "zone" LIKE '50\%\_%' ESCAPE '\' LIMIT 100
            """.Trim(),
            sql);
    }

    [Fact]
    public async Task Filter_values_from_variables_are_translated()
    {
        var runner = new FakeRunner();
        var executor = await CreateExecutorAsync(runner);

        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("query($age: Int!) { zooLogs(where: { age: { eq: $age } }) { id } }")
                .SetVariableValues(new Dictionary<string, object?> { ["age"] = 5 })
                .Build());

        Assert.DoesNotContain("errors", result.ToJson());
        Assert.Equal("""SELECT "id" FROM "zoo_db"."analytics_logs" WHERE "age" = 5 LIMIT 100""", runner.Sql);
    }

    [Fact]
    public async Task Translates_sorting_and_paging()
    {
        var (sql, _) = await ExecuteAsync(
            "{ zooLogs(order: [{ age: DESC }, { species: ASC }], skip: 20, take: 10) { id } }");

        Assert.Equal(
            """SELECT "id" FROM "zoo_db"."analytics_logs" ORDER BY "age" DESC, "species" ASC OFFSET 20 LIMIT 10""",
            sql);
    }

    [Fact]
    public async Task Clamps_the_limit()
    {
        var (sql, _) = await ExecuteAsync("{ zooLogs(take: 100000) { id } }");

        Assert.EndsWith("LIMIT 500", sql);
    }

    [Fact]
    public async Task Selects_all_columns_when_a_field_has_its_own_resolver()
    {
        var (sql, _) = await ExecuteAsync("{ zooLogs { label } }");

        Assert.StartsWith("""SELECT "id", "species", "zone", "age", "logged_at" FROM""", sql);
    }

    private static async Task<(string? Sql, string Json)> ExecuteAsync(string query, AthenaResultSet? resultSet = null)
    {
        var runner = new FakeRunner { ResultSet = resultSet ?? new AthenaResultSet([], []) };
        var executor = await CreateExecutorAsync(runner);
        var json = (await executor.ExecuteAsync(query)).ToJson();

        Assert.DoesNotContain("errors", json);
        return (runner.Sql, json);
    }

    private static async Task<IRequestExecutor> CreateExecutorAsync(IAthenaQueryRunner runner)
        => await new ServiceCollection()
            .AddSingleton(runner)
            .AddAthenaGateway(o => o.MaxLimit = 500)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .BuildRequestExecutorAsync();

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<AnimalLog> GetZooLogs(IResolverContext context, int? skip, int? take)
            => context.AthenaQuery<AnimalLog>("zoo_db.analytics_logs").Skip(skip).Take(take);
    }

    public class AnimalLog
    {
        public string Id { get; set; } = string.Empty;

        public string? Species { get; set; }

        public string Zone { get; set; } = string.Empty;

        public int Age { get; set; }

        [AthenaColumn("logged_at")]
        public DateTimeOffset? LoggedAt { get; set; }

        public string GetLabel() => $"{Species} ({Zone})";
    }
}

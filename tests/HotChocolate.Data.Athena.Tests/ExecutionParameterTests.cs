using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Resolvers;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

public class ExecutionParameterTests
{
    [Fact]
    public void Literals_become_parameters()
    {
        var statement = PrestoSqlAntlrProcessor.ValidateAndParameterize(
            """
            SELECT a FROM t WHERE b = 'x''y' AND c > -3 AND d LIKE '%z%' ESCAPE '\' AND e = DATE '2024-01-01' AND f IN (1, 2.5) AND g = true OFFSET 5 LIMIT 10
            """);

        Assert.Equal(
            """
            SELECT a FROM t WHERE b = ? AND c > ? AND d LIKE ? ESCAPE '\' AND e = DATE '2024-01-01' AND f IN (?, ?) AND g = true OFFSET 5 LIMIT 10
            """.Trim(),
            statement.Sql);
        Assert.Equal(["'x''y'", "-3", "'%z%'", "1", "2.5"], statement.Parameters);
    }

    [Fact]
    public async Task Gateway_sends_filter_values_as_parameters()
    {
        var runner = new FakeRunner();

        var json = await TestGateway.ExecuteAsync<Query>(
            """{ logs(where: { species: { eq: "li'on" }, age: { gt: 3 }, zone: { startsWith: "A" } }) { id } }""",
            runner,
            o => o.UseExecutionParameters = true);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            """SELECT "id" FROM "logs" WHERE "species" = ? AND "age" > ? AND "zone" LIKE ? ESCAPE '\' LIMIT 100""",
            runner.Sql);
        Assert.Equal(["'li''on'", "3", "'A%'"], runner.Parameters);
    }

    [Fact]
    public async Task Gateway_inlines_values_by_default()
    {
        var runner = new FakeRunner();

        await TestGateway.ExecuteAsync<Query>("""{ logs(where: { age: { gt: 3 } }) { id } }""", runner);

        Assert.Equal("""SELECT "id" FROM "logs" WHERE "age" > 3 LIMIT 100""", runner.Sql);
        Assert.Empty(runner.Parameters);
    }

    [Fact]
    public async Task Runner_passes_the_parameters_to_athena()
    {
        var athena = Substitute.For<IAmazonAthena>();
        var starts = new List<StartQueryExecutionRequest>();

        athena.StartQueryExecutionAsync(Arg.Do<StartQueryExecutionRequest>(starts.Add), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED }
                }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());

        var runner = new AthenaQueryRunner(athena, Options.Create(new AthenaOptions()));

        await runner.ExecuteAsync(new AthenaStatement("SELECT a FROM t WHERE b = ?", ["'x'"]));
        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(["'x'"], starts[0].ExecutionParameters);
        Assert.Null(starts[1].ExecutionParameters);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<AnimalLog> GetLogs(IResolverContext context) => context.AthenaQuery<AnimalLog>("logs");
    }

    public class AnimalLog
    {
        public string Id { get; set; } = string.Empty;

        public string? Species { get; set; }

        public string? Zone { get; set; }

        public int Age { get; set; }
    }
}

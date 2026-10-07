using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

public class QueryOptionTests
{
    // BUG-12
    [Fact]
    public async Task A_field_sets_its_own_total_timeout()
    {
        var runner = new FakeRunner();

        await TestGateway.ExecuteAsync<TimeoutQuery>("{ slow { id } slowAggregate { count } }", runner);

        Assert.Equal(2, runner.Statements.Count);
        Assert.Equal(TimeSpan.FromSeconds(5), runner.LastStatement!.Timeout);
    }

    public class TimeoutQuery
    {
        public IExecutable<TimeoutItem> GetSlow(HotChocolate.Resolvers.IResolverContext context)
            => context.AthenaQuery<TimeoutItem>("items").WithTimeout(TimeSpan.FromSeconds(5));

        [UseAthenaAggregation<TimeoutItem>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetSlowAggregate(
            HotChocolate.Resolvers.IResolverContext context,
            CancellationToken ct)
            => context.AthenaAggregation<TimeoutItem>("items").WithTimeout(TimeSpan.FromSeconds(5)).ExecuteAsync(ct);
    }

    public class TimeoutItem
    {
        public string Id { get; set; } = string.Empty;
    }

    private readonly FakeRunner _runner = new();

    [Theory]
    [InlineData("asOf", """FROM "events" FOR TIMESTAMP AS OF TIMESTAMP '2024-01-15 10:30:00.000 UTC' LIMIT 100""")]
    [InlineData("asOfVersion", """FROM "events" FOR VERSION AS OF 4218657654876543210 LIMIT 100""")]
    [InlineData("sampled", """FROM "events" TABLESAMPLE BERNOULLI (10) LIMIT 100""")]
    [InlineData("sampledSystem", """FROM "events" TABLESAMPLE SYSTEM (2.5) LIMIT 100""")]
    [InlineData("qualified", """FROM "AwsDataCatalog"."analytics"."events" LIMIT 100""")]
    public async Task Table_options_are_rendered(string field, string expected)
    {
        await ExecuteAsync($"{{ {field} {{ id }} }}", o => o.UseExecutionParameters = true);

        Assert.Equal($"""SELECT "id" {expected}""", _runner.Sql);
        Assert.Empty(_runner.Parameters);
    }

    [Fact]
    public async Task Time_travel_applies_to_the_count_too()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["_col0"], [["3"]]) };

        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddAthenaGateway()
            .BuildServiceProvider();

        var count = await services.GetRequiredService<IAthenaQueryFactory>()
            .Query<Event>("events")
            .AsOfVersion(7)
            .CountAsync();

        Assert.Equal(3, count);
        Assert.Equal("""SELECT count(*) FROM "events" FOR VERSION AS OF 7""", runner.Sql);
    }

    [Fact]
    public async Task Work_group_is_passed_to_the_runner()
    {
        await ExecuteAsync("{ reports { id } }");

        Assert.Equal("reports", _runner.LastStatement!.WorkGroup);
    }

    [Fact]
    public async Task Runner_overrides_the_default_work_group()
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

        var runner = new AthenaQueryRunner(athena, Options.Create(new AthenaOptions { WorkGroup = "primary" }));

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { WorkGroup = "reports" });
        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal("reports", starts[0].WorkGroup);
        Assert.Equal("primary", starts[1].WorkGroup);
    }

    [Fact]
    public async Task Computed_columns_are_selected_filtered_and_sorted()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(["id", "speciesupper", "$path"], [["l-1", "LION", "s3://b/k"]])
        };

        var json = await TestGateway.ExecuteAsync<Query>(
            """
            { logs(where: { speciesUpper: { eq: "LION" } }, order: [{ speciesUpper: ASC }]) { id speciesUpper path } }
            """,
            runner);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            """
            SELECT "id", upper("species") AS "speciesupper", "$path" FROM "logs" WHERE (upper("species")) = 'LION' ORDER BY (upper("species")) ASC LIMIT 100
            """.Trim(),
            runner.Sql);
        Assert.Contains("\"speciesUpper\": \"LION\"", json);
        Assert.Contains("\"path\": \"s3://b/k\"", json);
    }

    private async Task ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner, configure);

        Assert.False(json.Contains("\"errors\""), json);
    }

    public class Query
    {
        public IExecutable<Event> GetAsOf(IResolverContext context)
            => context.AthenaQuery<Event>("events").AsOf(DateTimeOffset.Parse("2024-01-15T12:30:00+02:00"));

        public IExecutable<Event> GetAsOfVersion(IResolverContext context)
            => context.AthenaQuery<Event>("events").AsOfVersion(4218657654876543210);

        public IExecutable<Event> GetSampled(IResolverContext context)
            => context.AthenaQuery<Event>("events").Sample(10);

        public IExecutable<Event> GetSampledSystem(IResolverContext context)
            => context.AthenaQuery<Event>("events").Sample(2.5, AthenaSampleMethod.System);

        public IExecutable<Event> GetQualified(IResolverContext context)
            => context.AthenaQuery<Event>("AwsDataCatalog.analytics.events");

        public IExecutable<Event> GetReports(IResolverContext context)
            => context.AthenaQuery<Event>("events").WithWorkGroup("reports");

        [UseFiltering]
        [UseSorting]
        public IExecutable<AnimalLog> GetLogs(IResolverContext context) => context.AthenaQuery<AnimalLog>("logs");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }

    public class AnimalLog
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("upper(\"species\")")]
        public string? SpeciesUpper { get; set; }

        [AthenaColumn("$path")]
        public string? Path { get; set; }
    }
}

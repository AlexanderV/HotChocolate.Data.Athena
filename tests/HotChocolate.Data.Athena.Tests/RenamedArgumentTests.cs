using HotChocolate.Data.Filters;
using HotChocolate.Data.Sorting;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// BUG-24
public class RenamedArgumentTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("\"zones\"")
            ? new AthenaResultSet(["id"], [["A"]])
            : new AthenaResultSet(["species", "zone"], [["lion", "A"]])
    };

    [Fact]
    public async Task Renamed_filter_and_sort_arguments_reach_the_query()
    {
        var json = await ExecuteAsync("""{ logs(filter: { species: { eq: "lion" } }, sort: [{ species: DESC }]) { species } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "species" FROM "logs" WHERE "species" = 'lion' ORDER BY "species" DESC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Renamed_arguments_reach_the_query_of_a_relation()
    {
        var json = await ExecuteAsync(
            """{ zones { id logs(filter: { species: { neq: "x" } }, sort: [{ species: ASC }]) { species } } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Contains(
            """SELECT "species", "zone" FROM "logs" WHERE "species" <> 'x' AND "zone" IN ('A') ORDER BY "species" ASC LIMIT 1001""",
            _runner.Statements);
    }

    [Fact]
    public async Task Renamed_filter_reaches_an_aggregation()
    {
        var json = await ExecuteAsync("""{ logsAggregate(filter: { species: { eq: "lion" } }) { count } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT count(*) AS "count" FROM "logs" WHERE "species" = 'lion' LIMIT 100""", _runner.Sql);
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var executor = await TestGateway.BuildAsync(
            new ServiceCollection()
                .AddSingleton<IAthenaQueryRunner>(_runner)
                .AddAthenaGateway()
                .AddGraphQLServer()
                .AddQueryType<Query>()
                .AddAthenaFiltering(convention => convention.ArgumentName("filter"))
                .AddSorting(convention => convention.AddDefaults().ArgumentName("sort")));

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");

        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");

        [UseAthenaAggregation<Log>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetLogsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Log>("logs").ExecuteAsync(ct);
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        [UseFiltering]
        [UseSorting]
        public List<Log> Logs { get; set; } = [];
    }

    public class Log
    {
        public string? Species { get; set; }

        public string? Zone { get; set; }
    }
}

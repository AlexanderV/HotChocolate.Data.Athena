using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// BUG-23
public class RelationArgumentTests
{
    [Fact]
    public async Task Skip_and_take_on_a_relation_are_rejected_when_the_schema_is_built()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => TestGateway.CreateExecutorAsync<PagedQuery>(new FakeRunner()));

        Assert.Contains("`PagedZone.Logs`", exception.Message);
        Assert.Contains("`skip` and `take`", exception.Message);
    }

    [Fact]
    public async Task Other_arguments_of_a_relation_apply_to_its_batch_query()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"")
                ? new AthenaResultSet(["id"], [["A"], ["B"]])
                : new AthenaResultSet(["species", "zone"], [["lion", "A"]])
        };

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ zones { id logs(distinct: true, sample: 50, asOfVersion: 7) { species } } }",
            runner);

        Assert.DoesNotContain("errors", json);
        Assert.Contains(
            """SELECT DISTINCT "species", "zone" FROM "logs" FOR VERSION AS OF 7 TABLESAMPLE BERNOULLI (50) WHERE "zone" IN ('A', 'B') LIMIT 1001""",
            runner.Statements);
    }

    public class Query
    {
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class PagedQuery
    {
        public IExecutable<PagedZone> GetZones(IResolverContext context) => context.AthenaQuery<PagedZone>("zones");
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        [UseAthenaArguments(AthenaArguments.Distinct | AthenaArguments.Sample | AthenaArguments.TimeTravel)]
        public List<Log> Logs { get; set; } = [];
    }

    [GraphQLName("Zone")]
    public class PagedZone
    {
        public string Id { get; set; } = string.Empty;

        [UseAthenaArguments(AthenaArguments.Paging)]
        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        public List<Log> Logs { get; set; } = [];
    }

    public class Log
    {
        public string? Species { get; set; }

        public string? Zone { get; set; }
    }
}

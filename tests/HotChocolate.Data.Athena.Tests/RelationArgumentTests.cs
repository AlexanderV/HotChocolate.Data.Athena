using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// BUG-23
public class RelationArgumentTests
{
    // Since SRC-03 they count the rows of each parent instead of the whole batch.
    [Fact]
    public async Task Skip_and_take_on_a_relation_no_longer_cut_the_batch()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"") ? new AthenaResultSet(["id"], [["A"], ["B"]]) : new AthenaResultSet([], [])
        };

        var json = await TestGateway.ExecuteAsync<PagedQuery>("{ zones { logs(skip: 5, take: 2) { species } } }", runner);

        Assert.DoesNotContain("errors", json);

        var sql = Assert.Single(runner.Statements, s => s.Contains("\"logs\""));

        Assert.Contains("""WHERE "athena_rn" > 5 AND "athena_rn" <= 7 ORDER BY "athena_rn" LIMIT 1001""", sql);
        Assert.DoesNotContain("OFFSET", sql);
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

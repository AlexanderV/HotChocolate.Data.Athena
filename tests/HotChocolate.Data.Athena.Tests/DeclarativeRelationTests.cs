using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

public class DeclarativeRelationTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("\"zones\"")
            ? new AthenaResultSet(
                ["name", "id", "keeperid"],
                [["Savanna", "A", "k-1"], ["Jungle", "B", null], ["Empty", "C", "k-1"]])
            : sql.Contains("\"keepers\"")
                ? new AthenaResultSet(["name", "id"], [["Olena", "k-1"]])
                : new AthenaResultSet(
                    ["id", "species", "zone"],
                    [["l-1", "lion", "A"], ["l-2", "tiger", "B"], ["l-3", "zebra", "A"]])
    };

    [Fact]
    public async Task Relations_are_loaded_with_one_query_each()
    {
        var json = await ExecuteAsync(
            """
            {
              zones {
                name
                logs(where: { species: { neq: "x" } }, order: [{ id: ASC }]) { id species }
                keeper { name }
              }
            }
            """);

        Assert.Equal(
            [
                """SELECT "id", "species", "zone" FROM "logs" WHERE "species" <> 'x' AND "zone" IN ('A', 'B', 'C') ORDER BY "id" ASC LIMIT 1001""",
                """SELECT "name", "id" FROM "keepers" WHERE "id" IN ('k-1') LIMIT 1001""",
                """SELECT "name", "id", "keeperid" FROM "zones" LIMIT 100"""
            ],
            _runner.Statements.Order(StringComparer.Ordinal));

        Assert.Contains("\"zebra\"", json);
        Assert.Contains("\"logs\": []", json);
        Assert.Contains("\"keeper\": null", json);
        Assert.Equal(2, json.Split("\"Olena\"").Length - 1);
    }

    [Fact]
    public async Task Only_the_key_of_an_unused_relation_side_is_read()
    {
        await ExecuteAsync("{ zones { keeper { id } } }");

        Assert.Contains("""SELECT "keeperid" FROM "zones" LIMIT 100""", _runner.Statements);
        Assert.Contains("""SELECT "id" FROM "keepers" WHERE "id" IN ('k-1') LIMIT 1001""", _runner.Statements);
    }

    [Fact]
    public async Task A_relation_that_is_not_selected_costs_nothing()
    {
        await ExecuteAsync("{ zones { name } }");

        Assert.Equal(["""SELECT "name" FROM "zones" LIMIT 100"""], _runner.Statements);
    }

    [Fact]
    public async Task A_truncated_batch_is_an_error()
    {
        var json = await TestGateway.ExecuteAsync<Query>("{ zones { logs { id } } }", _runner, o => { o.MaxLimit = 2; o.DefaultLimit = 2; });

        Assert.Contains(AthenaErrorCodes.ResultTruncated, json);
    }

    [Fact]
    public async Task The_partition_check_applies_to_the_child_table()
    {
        var json = await TestGateway.ExecuteAsync<Query>("{ zones { visits { id } } }", _runner);
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);

        _runner.Statements.Clear();
        json = await ExecuteAsync("""{ zones { visits(where: { day: { eq: "2024-01-15" } }) { id } openVisits { id } } }""");

        Assert.Contains(
            """SELECT "id", "zone" FROM "visits" WHERE "day" = '2024-01-15' AND "zone" IN ('A', 'B', 'C') LIMIT 1001""",
            _runner.Statements);
        Assert.Contains(
            """SELECT "id", "zone" FROM "visits" WHERE "zone" IN ('A', 'B', 'C') LIMIT 1001""",
            _runner.Statements);
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    public class Query
    {
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public string? KeeperId { get; set; }

        [AthenaRelation("logs", nameof(Id), nameof(AnimalLog.Zone))]
        [UseFiltering]
        [UseSorting]
        public List<AnimalLog> Logs { get; set; } = [];

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Tests.DeclarativeRelationTests.Keeper.Id))]
        public Keeper? Keeper { get; set; }

        [AthenaRelation("visits", nameof(Id), nameof(Visit.Zone))]
        [UseFiltering]
        public List<Visit> Visits { get; set; } = [];

        [AthenaRelation("visits", nameof(Id), nameof(Visit.Zone), AllowFullScan = true)]
        public List<Visit> OpenVisits { get; set; } = [];
    }

    public class AnimalLog
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;

        public string? Species { get; set; }
    }

    public class Keeper
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }
    }
}

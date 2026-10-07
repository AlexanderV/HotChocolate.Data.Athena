using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// BUG-28
public class RelationKeyTypeTests
{
    private const string Id = "12151fd2-7586-11e9-8f9e-2a86e4085a59";

    [Fact]
    public async Task Keys_of_compatible_types_are_converted()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"owners\"")
                ? new AthenaResultSet(["name", "id", "level"], [["Olena", Id, "7"]])
                : sql.Contains("\"levels\"")
                    ? new AthenaResultSet(["title", "id"], [["senior", "7"]])
                    : new AthenaResultSet(["id", "ownerid"], [["p-1", Id]])
        };

        var json = await TestGateway.ExecuteAsync<Query>("{ pets { id owner { name level { title } } } }", runner);

        Assert.False(json.Contains("errors"), json + string.Join(" | ", runner.Statements));
        Assert.Contains("\"name\": \"Olena\"", json);
        Assert.Contains("\"title\": \"senior\"", json);
        Assert.Contains($"""SELECT "name", "level", "id" FROM "owners" WHERE "id" IN ('{Id}') LIMIT 1001""", runner.Statements);
        Assert.Contains("""SELECT "title", "id" FROM "levels" WHERE "id" IN (7) LIMIT 1001""", runner.Statements);
    }

    [Fact]
    public async Task A_key_that_cannot_be_converted_is_reported_with_a_code()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "ownerid"], [["p-1", "not-a-guid"]]) };

        var json = await TestGateway.ExecuteAsync<Query>("{ pets { id owner { name } } }", runner);

        Assert.Contains(AthenaErrorCodes.InvalidValue, json);
        Assert.Single(runner.Statements);
    }

    [Fact]
    public async Task Keys_of_incompatible_types_are_rejected_when_the_schema_is_built()
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => TestGateway.CreateExecutorAsync<BrokenQuery>(new FakeRunner()));

        Assert.Contains("`Visit.Day` (DateOnly)", exception.ToString());
        Assert.Contains("`Owner.Id` (Guid)", exception.ToString());
    }

    public class Query
    {
        public IExecutable<Pet> GetPets(IResolverContext context) => context.AthenaQuery<Pet>("pets");
    }

    public class BrokenQuery
    {
        public IExecutable<Visit> GetVisits(IResolverContext context) => context.AthenaQuery<Visit>("visits");
    }

    public class Pet
    {
        public string Id { get; set; } = string.Empty;

        // A text column that refers to a uuid.
        public string? OwnerId { get; set; }

        [AthenaRelation("owners", nameof(OwnerId), nameof(Tests.RelationKeyTypeTests.Owner.Id))]
        public Owner? Owner { get; set; }
    }

    public class Owner
    {
        public Guid Id { get; set; }

        public string? Name { get; set; }

        // An int that refers to a bigint.
        [AthenaColumn("level")]
        public int? LevelId { get; set; }

        [AthenaRelation("levels", nameof(LevelId), nameof(Tests.RelationKeyTypeTests.Level.Id))]
        public Level? Level { get; set; }
    }

    public class Level
    {
        public long Id { get; set; }

        public string? Title { get; set; }
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        public DateOnly? Day { get; set; }

        [AthenaRelation("owners", nameof(Day), nameof(Tests.RelationKeyTypeTests.Owner.Id))]
        public Owner? Owner { get; set; }
    }
}

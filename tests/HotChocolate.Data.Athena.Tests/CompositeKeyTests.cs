using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-12
public class CompositeKeyTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("FROM \"shipments\"")
            ? new AthenaResultSet(
                ["name", "region", "number"],
                [["First", "eu", "1"], ["Second", "eu", "2"], ["Third", "us", "1"], ["Fourth", null, "7"]])
            : sql.Contains("FROM \"depots\"")
                ? new AthenaResultSet(["name", "region", "number"], [["Depot eu-1", "eu", "1"]])
                : sql.Contains("FROM \"dailies\"")
                    ? new AthenaResultSet(["id", "day"], [["d-1", "2024-01-01"], ["d-2", "2024-01-02"]])
                : sql.Contains("FROM \"pshipments\"")
                    ? new AthenaResultSet(["region", "number", "day"], [["eu", "1", "2024-01-01"], ["eu", "1", "2024-01-02"]])
                : sql.Contains("FROM \"events\"")
                    ? new AthenaResultSet(
                        ["id", "day", "event", "region", "number"],
                        [["e-1", "2024-01-01", "a", "eu", "1"], ["e-2", "2024-01-02", "b", "eu", "1"], ["e-3", "2024-01-02", "c", "eu", "1"]])
                    : new AthenaResultSet(
                        ["id", "region", "number"],
                        [["p-1", "eu", "1"], ["p-2", "us", "1"], ["p-3", "eu", "1"], ["p-4", "eu", "9"]])
    };

    [Fact]
    public async Task The_related_rows_of_a_composite_key_are_read_with_one_query_on_tuples()
    {
        var json = await ExecuteAsync("{ shipments { name parcels { id } } }");

        Assert.Equal(
            """SELECT "id", "region", "number" FROM "parcels" WHERE ("region", "number") IN (('eu', 1), ('eu', 2), ('us', 1)) LIMIT 1001""",
            _runner.Statements.Single(sql => sql.Contains("FROM \"parcels\"")));

        // A row belongs to the parent with all the parts of the key: `p-2` is of (us, 1), not of (eu, 1).
        var shipments = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("shipments");

        string[] Ids(int shipment) => shipments[shipment].GetProperty("parcels").EnumerateArray().Select(p => p.GetProperty("id").GetString()!).ToArray();

        Assert.Equal(["p-1", "p-3"], Ids(0));
        Assert.Empty(Ids(1));
        Assert.Equal(["p-2"], Ids(2));

        // The parent whose key is not whole has no related rows and asks for none.
        Assert.Empty(Ids(3));
        Assert.DoesNotContain("7", _runner.Statements.Single(sql => sql.Contains("FROM \"parcels\"")));
    }

    [Fact]
    public async Task A_row_that_has_only_a_part_of_the_key_in_common_is_not_a_relation()
    {
        var json = await ExecuteAsync("{ shipments { parcels { id region number } } }");

        Assert.DoesNotContain("p-4", json);
    }

    [Fact]
    public async Task The_rows_of_each_parent_are_counted_by_all_the_parts_of_the_key()
    {
        await ExecuteAsync("{ shipments { limitedParcels(take: 1) { id } } }");

        Assert.Contains(
            "row_number() OVER (PARTITION BY \"region\", \"number\"",
            _runner.Statements.Single(sql => sql.Contains("FROM \"parcels\"")));
    }

    [Fact]
    public async Task A_long_batch_of_tuples_is_read_in_parts_which_keep_the_answer_whole()
    {
        var json = await ExecuteAsync("{ shipments { parcels { id } } }", o => o.MaxQueryLength = 120);

        var parts = _runner.Statements.Where(sql => sql.Contains("FROM \"parcels\"")).ToArray();

        Assert.True(parts.Length > 1, string.Join("\n", parts));
        Assert.All(parts, part => Assert.Contains("IN ((", part));
        Assert.Contains("p-1", json);
        Assert.Contains("p-2", json);
    }

    [Fact]
    public async Task A_partition_in_the_key_is_narrowed_by_a_condition_of_its_own()
    {
        var json = await ExecuteAsync("{ dailies { id events { event } } }");

        Assert.DoesNotContain(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Contains(
            """SELECT "event", "day", "id" FROM "events" WHERE ("day", "id") IN (('2024-01-01', 'd-1'), ('2024-01-02', 'd-2')) AND "day" IN ('2024-01-01', '2024-01-02') LIMIT 1001""",
            _runner.Statements);
    }

    [Fact]
    public async Task A_composite_key_goes_with_the_partitions_of_the_parents()
    {
        var json = await ExecuteAsync("{ pshipments { day events { id } } }");

        Assert.Contains(
            """FROM "events" WHERE "day" IN ('2024-01-01', '2024-01-02') AND ("region", "number") IN (('eu', 1))""",
            _runner.Statements.Single(sql => sql.Contains("FROM \"events\"")));

        // A row belongs to the parent with the key and with its partition: e-3 is of the second day only.
        var shipments = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("pshipments");

        string[] Ids(int i) => shipments[i].GetProperty("events").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();

        Assert.Equal(["e-1"], Ids(0));
        Assert.Equal(["e-2", "e-3"], Ids(1));
    }

    [Fact]
    public async Task The_parents_are_chosen_by_all_the_parts_of_the_key()
    {
        await ExecuteAsync("""{ shipments(where: { parcels: { some: { id: { eq: "p-1" } } } }) { name } }""");

        Assert.Contains(
            """EXISTS (SELECT 1 FROM "parcels" AS "athena_r" WHERE "region" = "shipments"."region" AND "number" = "shipments"."number" AND ("id" = 'p-1'))""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_key_of_other_types_is_compared_as_text_part_by_part()
    {
        await ExecuteAsync("{ shipments(where: { textParcels: { any: true } }) { name } }");

        Assert.Contains("""WHERE "region" = "shipments"."region" AND "number" = CAST("shipments"."number" AS varchar))""", _runner.Sql);
    }

    [Fact]
    public async Task A_to_one_relation_is_joined_by_all_the_parts_of_the_key()
    {
        var json = await ExecuteAsync("{ shipments { name depot { name } } }");

        var sql = Assert.Single(_runner.Statements);

        Assert.Contains("row_number() OVER (PARTITION BY \"region\", \"number\") AS \"athena_jr\"", sql);
        Assert.Contains("""ON "athena_j1_region" = "region" AND "athena_j1_number" = "number" """.Trim(), sql);
        Assert.Contains("name", json);
    }

    [Fact]
    public async Task The_server_asks_for_related_rows_by_a_composite_key_in_code()
    {
        await ExecuteAsync("{ shipmentsWithParcels { name } }");

        Assert.Contains(
            """WHERE EXISTS (SELECT 1 FROM "parcels" AS "athena_r" WHERE "region" = "shipments"."region" AND "number" = "shipments"."number")""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_key_whose_parts_do_not_match_is_a_schema_error()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<WrongQuery>(_runner));

        Assert.Contains("have to name the same number of properties", ex.Message);
    }

    [Fact]
    public async Task A_part_of_the_key_that_does_not_exist_is_an_error()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<MissingQuery>(_runner));

        Assert.Contains("`Nope`", ex.ToString());
    }

    // ---- support

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o =>
            {
                o.RelationBatchWindow = TimeSpan.FromMilliseconds(150);
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());

        var json = (await executor.ExecuteAsync(query)).ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Shipment> GetShipments(IResolverContext context) => context.AthenaQuery<Shipment>("shipments");

        public IExecutable<Shipment> GetShipmentsWithParcels(IResolverContext context)
            => context.AthenaQuery<Shipment>("shipments").WhereRelated(context, s => s.Parcels);

        public IExecutable<Daily> GetDailies(IResolverContext context) => context.AthenaQuery<Daily>("dailies");

        public IExecutable<PartitionedShipment> GetPshipments(IResolverContext context)
            => context.AthenaQuery<PartitionedShipment>("pshipments");
    }

    public class WrongQuery
    {
        public IExecutable<Wrong> GetWrong(IResolverContext context) => context.AthenaQuery<Wrong>("wrong");
    }

    public class MissingQuery
    {
        public IExecutable<Missing> GetMissing(IResolverContext context) => context.AthenaQuery<Missing>("missing");
    }

    public class Shipment
    {
        public string Name { get; set; } = string.Empty;

        public string? Region { get; set; }

        public long Number { get; set; }

        [AthenaRelation("parcels", "Region,Number", "Region,Number")]
        public List<Parcel> Parcels { get; set; } = [];

        [AthenaRelation("parcels", "Region, Number", "Region, Number")]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public List<Parcel> LimitedParcels { get; set; } = [];

        [AthenaRelation("depots", "Region,Number", "Region,Number", Join = true)]
        public Depot? Depot { get; set; }

        [AthenaRelation("text_parcels", "Region,Number", "Region,Number")]
        public List<TextParcel> TextParcels { get; set; } = [];
    }

    public class Parcel
    {
        public string Id { get; set; } = string.Empty;

        public string? Region { get; set; }

        public long Number { get; set; }
    }

    public class TextParcel
    {
        public string Id { get; set; } = string.Empty;

        public string? Region { get; set; }

        public string? Number { get; set; }
    }

    public class Depot
    {
        public string Name { get; set; } = string.Empty;

        public string? Region { get; set; }

        public long Number { get; set; }
    }

    public class Daily
    {
        public string Id { get; set; } = string.Empty;

        public string Day { get; set; } = string.Empty;

        [AthenaRelation("events", "Day,Id", "Day,Id")]
        public List<DayEvent> Events { get; set; } = [];
    }

    public class PartitionedShipment
    {
        public string? Region { get; set; }

        public long Number { get; set; }

        public string? Day { get; set; }

        [AthenaRelation("events", "Region,Number", "Region,Number", ParentPartition = nameof(Day), ChildPartition = nameof(DayEvent.Day))]
        public List<DayEvent> Events { get; set; } = [];
    }

    public class DayEvent
    {
        public string Id { get; set; } = string.Empty;

        public string? Region { get; set; }

        public long Number { get; set; }

        [AthenaPartition(Required = true)]
        public string Day { get; set; } = string.Empty;

        public string? Event { get; set; }
    }

    public class Wrong
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("parcels", "Id,Id", "Id")]
        public List<Parcel> Parcels { get; set; } = [];
    }

    public class Missing
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("parcels", "Id,Nope", "Id,Id")]
        public List<Parcel> Parcels { get; set; } = [];
    }
}

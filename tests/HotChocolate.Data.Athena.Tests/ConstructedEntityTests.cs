using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// TYPE-08
public class ConstructedEntityTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("LEFT JOIN")
            ? new AthenaResultSet(
                ["id", "name", "count", "keeperid", "athena_j1_id", "athena_j1_name"],
                [["z-1", "Savanna", "3", "k-1", "k-1", "Olena"], ["z-2", null, "5", null, null, null]])
            : new AthenaResultSet(
                ["id", "name", "count", "price", "keeperid"],
                [["z-1", "Savanna", "3", "9.50", "k-1"], ["z-2", null, "5", null, null]])
    };

    // ---- reading

    [Fact]
    public void A_positional_record_is_made_by_its_constructor()
    {
        var result = new AthenaResultSet(["id", "name", "count", "price"], [["z-1", "Savanna", "3", "9.50"], ["z-2", null, "5", null]]);

        var zones = AthenaRowMapper.Map<ZoneRecord>(result);

        Assert.Equal(new ZoneRecord("z-1", "Savanna", 3, 9.50m), zones[0]);
        Assert.Equal(new ZoneRecord("z-2", null, 5, null), zones[1]);
    }

    [Fact]
    public void A_column_the_constructor_does_not_ask_for_is_set_afterwards()
    {
        var result = new AthenaResultSet(["id", "name", "note"], [["z-1", "Savanna", "kept"]]);

        var zone = AthenaRowMapper.Map<MixedZone>(result).Single();

        Assert.Equal("z-1", zone.Id);
        Assert.Equal("Savanna", zone.Name);
        Assert.Equal("kept", zone.Note);
    }

    [Fact]
    public void A_required_property_is_set_and_a_missing_column_leaves_the_default()
    {
        var result = new AthenaResultSet(["id"], [["z-1"]]);

        var zone = AthenaRowMapper.Map<RequiredZone>(result).Single();

        Assert.Equal("z-1", zone.Id);
        Assert.Null(zone.Name);
    }

    [Fact]
    public void A_missing_column_gives_the_parameter_its_default()
    {
        var result = new AthenaResultSet(["id"], [["z-1"]]);

        var zone = AthenaRowMapper.Map<ZoneRecord>(result).Single();

        Assert.Equal("z-1", zone.Id);
        Assert.Equal(0, zone.Count);
        Assert.Null(zone.Name);
    }

    [Fact]
    public void A_null_in_a_parameter_that_cannot_hold_it_is_the_error_it_always_was()
    {
        var result = new AthenaResultSet(["id", "count"], [["z-1", null]]);

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<ZoneRecord>(result));

        Assert.Contains("`count` is NULL in row 1", error.Message);
    }

    [Fact]
    public void A_null_may_leave_the_default_when_the_options_say_so()
    {
        var result = new AthenaResultSet(["id", "count"], [["z-1", null]]);

        var zone = AthenaRowMapper.Map<ZoneRecord>(result, new AthenaOptions { NullHandling = AthenaNullHandling.UseDefault }).Single();

        Assert.Equal(0, zone.Count);
    }

    [Fact]
    public void The_parameters_of_the_constructor_are_matched_by_name_without_regard_to_case()
    {
        var factory = AthenaEntityFactory.For(typeof(ZoneRecord));

        Assert.True(factory.HasParameters);
        Assert.Equal(0, factory.SlotOf(AthenaEntityMap.For<ZoneRecord>().FindByColumn("id")!));
        Assert.Equal(2, factory.SlotOf(AthenaEntityMap.For<ZoneRecord>().FindByColumn("count")!));
    }

    [Fact]
    public void A_type_with_a_default_constructor_is_made_as_before()
    {
        Assert.False(AthenaEntityFactory.For(typeof(PlainZone)).HasParameters);
        Assert.False(AthenaEntityFactory.For(typeof(RequiredZone)).HasParameters);
    }

    // ---- rows inside a column

    [Fact]
    public void A_row_may_be_a_record_with_renamed_fields()
    {
        var result = new AthenaResultSet(["id", "price", "history"], [["a", """{"unit_price":12.5,"currency":"UAH"}""", """[{"unit_price":1,"currency":"USD"}]"""]]);

        var item = AthenaRowMapper.Map<Holder>(result).Single();

        Assert.Equal(new PriceRecord(12.5m, "UAH"), item.Price);
        Assert.Equal(new PriceRecord(1m, "USD"), item.History![0]);
    }

    [Fact]
    public void A_row_with_a_required_property_is_read_when_the_field_was_not_asked_for()
    {
        var result = new AthenaResultSet(["id", "price"], [["a", """{"currency":"UAH"}"""]]);

        var item = AthenaRowMapper.Map<RequiredHolder>(result).Single();

        Assert.Equal("UAH", item.Price!.Currency);
        Assert.Equal(0m, item.Price.Amount);
    }

    // ---- refused declarations

    [Fact]
    public void A_parameter_with_no_property_cannot_be_matched()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AthenaEntityFactory.For(typeof(Stranger)));

        Assert.Contains("parameter `other`", ex.Message);
    }

    [Fact]
    public void Two_constructors_of_the_same_length_need_a_choice()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AthenaEntityFactory.For(typeof(Undecided)));

        Assert.Contains("[AthenaConstructor]", ex.Message);
    }

    [Fact]
    public void The_marked_constructor_is_the_one_used()
    {
        var factory = AthenaEntityFactory.For(typeof(Decided));

        Assert.Equal(2, factory.Parameters.Count);
        Assert.Equal("name", factory.Parameters[0].Name);
    }

    [Fact]
    public void A_type_that_cannot_be_made_is_found_when_it_is_first_used()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AthenaEntityFactory.For(typeof(NoConstructor)));

        Assert.Contains("no public constructor", ex.Message);
    }

    // ---- through a query

    [Fact]
    public async Task A_query_returns_records_and_a_joined_record()
    {
        var json = await ExecuteAsync("{ zones { id name count keeper { name } } }");

        Assert.DoesNotContain("errors", json);
        Assert.Contains("\"name\": \"Savanna\"", json);
        Assert.Contains("\"count\": 3", json);
        Assert.Contains("\"name\": \"Olena\"", json);
    }

    [Fact]
    public async Task A_filter_over_a_record_is_translated_as_for_a_class()
    {
        await ExecuteAsync("""{ zones(where: { count: { gt: 2 } }) { id } }""");

        Assert.Equal("""SELECT "id" FROM "zones" WHERE "count" > 2 LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_condition_in_code_works_over_a_record_too()
    {
        await ExecuteAsync("{ big { id } }");

        Assert.Equal("""SELECT "id" FROM "zones" WHERE "count" >= 3 LIMIT 100""", _runner.Sql);
    }

    // ---- support

    private async Task<string> ExecuteAsync(string query)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<ZoneRecord> GetZones(IResolverContext context) => context.AthenaQuery<ZoneRecord>("zones");

        public IExecutable<ZoneRecord> GetBig(IResolverContext context) => context.AthenaQuery<ZoneRecord>("zones").Where(z => z.Count >= 3);
    }

    public record ZoneRecord(
        string Id,
        string? Name,
        int Count,
        decimal? Price = null,
        [property: AthenaColumn("keeperid")] string? KeeperId = null)
    {
        [AthenaRelation("keepers", nameof(KeeperId), nameof(KeeperRecord.Id), Join = true)]
        public KeeperRecord? Keeper { get; init; }
    }

    public record KeeperRecord(string Id, string? Name);

    public record PriceRecord([property: AthenaColumn("unit_price")] decimal UnitPrice, string? Currency);

    public class Holder
    {
        public string Id { get; set; } = string.Empty;

        public PriceRecord? Price { get; set; }

        public List<PriceRecord>? History { get; set; }
    }

    public class RequiredHolder
    {
        public string Id { get; set; } = string.Empty;

        public RequiredPrice? Price { get; set; }
    }

    public class RequiredPrice
    {
        public required decimal Amount { get; set; }

        public string? Currency { get; set; }
    }

    public class MixedZone
    {
        public MixedZone(string id, string? name)
        {
            Id = id;
            Name = name;
        }

        public string Id { get; }

        public string? Name { get; }

        public string? Note { get; set; }
    }

    public class RequiredZone
    {
        public required string Id { get; set; }

        public string? Name { get; set; }
    }

    public class PlainZone
    {
        public string Id { get; set; } = string.Empty;
    }

    public class Stranger
    {
        public Stranger(string id, string other)
        {
            Id = id;
        }

        public string Id { get; set; }
    }

    public class Undecided
    {
        public Undecided(string id)
        {
            Id = id;
        }

        public Undecided(int name)
        {
            Name = name;
        }

        public string? Id { get; set; }

        public int Name { get; set; }
    }

    public class Decided
    {
        public Decided(string id)
        {
            Id = id;
        }

        [AthenaConstructor]
        public Decided(string name, int extra = 0)
        {
            Name = name;
        }

        public string? Id { get; set; }

        public string? Name { get; set; }

        public int Extra { get; set; }
    }

    public class NoConstructor
    {
        private NoConstructor()
        {
        }

        public string? Id { get; set; }
    }
}

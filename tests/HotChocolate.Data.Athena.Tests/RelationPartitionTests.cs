using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// COST-10
public class RelationPartitionTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("\"orders\"")
            ? new AthenaResultSet(
                ["id", "day"],
                [["o-1", "2024-01-01"], ["o-2", "2024-01-02"], ["o-3", "2024-01-02"], ["o-4", null]])
            : sql.Contains("\"shipments\"")
                ? new AthenaResultSet(["id", "day"], [["s-1", "2024-01-15"], ["s-2", "2024-01-16"]])
            : sql.Contains("\"parcels\"")
                ? new AthenaResultSet(["id", "shipmentid", "day"], [["p-1", "s-1", "2024-01-15"], ["p-2", "s-2", "2024-01-16"]])
            : sql.Contains("\"customers\"")
                ? new AthenaResultSet(["name", "id", "day"], [["Olena", "o-1", "2024-01-01"]])
                : new AthenaResultSet(
                    ["sku", "orderid", "day"],
                    [
                        ["a", "o-1", "2024-01-01"],
                        ["b", "o-2", "2024-01-02"],
                        ["c", "o-2", "2024-01-02"],
                        // The key of one parent in the partition of another: it belongs to nobody.
                        ["x", "o-1", "2024-01-02"]
                    ])
    };

    [Fact]
    public async Task The_child_query_is_limited_to_the_partitions_of_the_parents()
    {
        var json = await ExecuteAsync("{ orders { id items { sku } } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            [
                """SELECT "id", "day" FROM "orders" LIMIT 100""",
                """SELECT "sku", "orderid", "day" FROM "items" WHERE "day" IN ('2024-01-01', '2024-01-02') AND "orderid" IN ('o-1', 'o-2', 'o-3') LIMIT 1001"""
            ],
            _runner.Statements.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_row_belongs_to_the_parent_with_its_key_and_its_partition()
    {
        var json = await ExecuteAsync("{ orders { id items { sku } } }");
        var orders = JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("orders");

        string[] Skus(int order) => orders[order].GetProperty("items").EnumerateArray().Select(i => i.GetProperty("sku").GetString()!).ToArray();

        Assert.Equal(["a"], Skus(0));
        Assert.Equal(["b", "c"], Skus(1));
        Assert.Empty(Skus(2));

        // The parent without a partition value has no rows and asks for none.
        Assert.Empty(Skus(3));
        Assert.DoesNotContain("'o-4'", _runner.Statements.Single(sql => sql.Contains("\"items\"")));
    }

    [Fact]
    public async Task The_partition_filter_of_the_child_table_is_satisfied()
    {
        // Item.Day is a partition column: without the partitions of the parents the relation would be refused.
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, await ExecuteAsync("{ orders { id itemsByKeyOnly { sku } } }"));
        Assert.DoesNotContain("errors", await ExecuteAsync("{ orders { id items { sku } } }"));
    }

    [Fact]
    public async Task The_arguments_of_the_field_shape_the_child_query()
    {
        await ExecuteAsync("""{ orders { items(where: { sku: { neq: "z" } }, order: [{ sku: DESC }]) { sku } } }""");

        Assert.Contains(
            """SELECT "sku", "orderid", "day" FROM "items" WHERE "sku" <> 'z' AND "day" IN ('2024-01-01', '2024-01-02') AND "orderid" IN ('o-1', 'o-2', 'o-3') ORDER BY "sku" DESC LIMIT 1001""",
            _runner.Statements);
    }

    [Fact]
    public async Task A_relation_to_one_uses_the_partition_too()
    {
        var json = await ExecuteAsync("{ orders { id customer { name } } }");

        Assert.Contains(
            """SELECT "name", "id", "day" FROM "customers" WHERE "day" IN ('2024-01-01', '2024-01-02') AND "id" IN ('o-1', 'o-2', 'o-3') LIMIT 1001""",
            _runner.Statements);
        Assert.Equal(1, json.Split("\"Olena\"").Length - 1);
    }

    // COST-08: the partition of the child holds the date as text.
    [Fact]
    public async Task A_partition_date_in_another_form_is_compared_in_that_form()
    {
        var json = await ExecuteAsync("{ shipments { id parcels { id } } }");

        Assert.DoesNotContain("errors", json);
        Assert.Contains(
            """SELECT "id", "shipmentid", CAST(parse_datetime("day", 'yyyy/MM/dd') AS date) AS "day" FROM "parcels" WHERE ("day" = '2024/01/15' OR "day" = '2024/01/16') AND "shipmentid" IN ('s-1', 's-2') LIMIT 1001""",
            _runner.Statements);

        var shipments = JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("shipments");

        Assert.Equal("p-1", shipments[0].GetProperty("parcels")[0].GetProperty("id").GetString());
        Assert.Equal("p-2", shipments[1].GetProperty("parcels")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Long_lists_are_still_split()
    {
        var json = await ExecuteAsync("{ orders { id items { sku } } }", o => o.MaxQueryLength = 125);
        var children = _runner.Statements.Where(sql => sql.Contains("\"items\"")).ToArray();

        Assert.DoesNotContain("errors", json);
        Assert.True(children.Length > 1);
        Assert.All(children, sql => Assert.Contains("""WHERE "day" IN ('2024-01-01', '2024-01-02') AND "orderid" IN (""", sql));
    }

    [Theory]
    [InlineData(typeof(OnlyParentPartition), "needs both ParentPartition and ChildPartition")]
    [InlineData(typeof(UnknownPartition), "`UnknownPartition` has no property `Nope`")]
    [InlineData(typeof(UnknownChildPartition), "`Item` has no mapped property `Nope`")]
    [InlineData(typeof(IncomparablePartitions), "cannot be compared")]
    public async Task A_wrong_declaration_fails_the_schema(Type parent, string message)
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(async () => await new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType(d => d.Name("Query").Field("x").Type(typeof(HotChocolate.Types.ObjectType<>).MakeGenericType(parent)).Resolve(_ => null))
            .AddFiltering()
            .AddSorting()
            .BuildRequestExecutorAsync());

        Assert.Contains(message, exception.ToString());
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        _runner.Statements.Clear();

        return await TestGateway.ExecuteAsync<Query>(query, _runner, configure);
    }

    public class Query
    {
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

        public IExecutable<Shipment> GetShipments(IResolverContext context) => context.AthenaQuery<Shipment>("shipments");
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public string? Day { get; set; }

        [AthenaRelation("items", nameof(Id), nameof(Item.OrderId), ParentPartition = nameof(Day), ChildPartition = nameof(Item.Day))]
        [UseFiltering]
        [UseSorting]
        public List<Item> Items { get; set; } = [];

        [AthenaRelation("items", nameof(Id), nameof(Item.OrderId))]
        public List<Item> ItemsByKeyOnly { get; set; } = [];

        [AthenaRelation("customers", nameof(Id), nameof(Tests.RelationPartitionTests.Customer.Id), ParentPartition = nameof(Day), ChildPartition = nameof(Tests.RelationPartitionTests.Customer.Day))]
        public Customer? Customer { get; set; }
    }

    public class Item
    {
        public string Sku { get; set; } = string.Empty;

        public string? OrderId { get; set; }

        [AthenaPartition]
        public string? Day { get; set; }
    }

    public class Customer
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        [AthenaPartition]
        public string? Day { get; set; }
    }

    public class Shipment
    {
        public string Id { get; set; } = string.Empty;

        public DateOnly? Day { get; set; }

        [AthenaRelation("parcels", nameof(Id), nameof(Parcel.ShipmentId), ParentPartition = nameof(Day), ChildPartition = nameof(Parcel.Day))]
        public List<Parcel> Parcels { get; set; } = [];
    }

    public class Parcel
    {
        public string Id { get; set; } = string.Empty;

        public string? ShipmentId { get; set; }

        [AthenaPartition(Format = "yyyy/MM/dd")]
        public DateOnly? Day { get; set; }
    }

    public class OnlyParentPartition
    {
        public string Id { get; set; } = string.Empty;

        public string? Day { get; set; }

        [AthenaRelation("items", nameof(Id), nameof(Item.OrderId), ParentPartition = nameof(Day))]
        public List<Item> Items { get; set; } = [];
    }

    public class UnknownPartition
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("items", nameof(Id), nameof(Item.OrderId), ParentPartition = "Nope", ChildPartition = nameof(Item.Day))]
        public List<Item> Items { get; set; } = [];
    }

    public class UnknownChildPartition
    {
        public string Id { get; set; } = string.Empty;

        public string? Day { get; set; }

        [AthenaRelation("items", nameof(Id), nameof(Item.OrderId), ParentPartition = nameof(Day), ChildPartition = "Nope")]
        public List<Item> Items { get; set; } = [];
    }

    public class IncomparablePartitions
    {
        public string Id { get; set; } = string.Empty;

        public bool Day { get; set; }

        [AthenaRelation("items", nameof(Id), nameof(Tests.RelationPartitionTests.Dated.Id), ParentPartition = nameof(Day), ChildPartition = nameof(Tests.RelationPartitionTests.Dated.Day))]
        public List<Dated> Items { get; set; } = [];
    }

    public class Dated
    {
        public string Id { get; set; } = string.Empty;

        public DateOnly Day { get; set; }
    }
}

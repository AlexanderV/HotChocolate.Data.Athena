using System.Text.Json;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

public class ComplexTypeTests
{
    [Fact]
    public void Maps_arrays_maps_rows_json_and_binary()
    {
        var resultSet = new AthenaResultSet(
            ["id", "tags", "scores", "address", "attributes", "raw", "payload", "amount"],
            [
                [
                    "o-1",
                    """["a","b"]""",
                    "[1.5,2]",
                    """{"city":"Kyiv","zip":1001,"geo":{"lat":50.45}}""",
                    """{"color":"red"}""",
                    """{"any":[1,2]}""",
                    "68 65 6c 6c 6f",
                    "12.50"
                ],
                ["o-2", null, "[]", "null", null, null, null, null]
            ]);

        var orders = AthenaRowMapper.Map<Order>(resultSet);

        Assert.Equal(["a", "b"], orders[0].Tags);
        Assert.Equal([1.5, 2], orders[0].Scores!);
        Assert.Equal("Kyiv", orders[0].Address!.City);
        Assert.Equal(1001, orders[0].Address!.Zip);
        Assert.Equal(50.45, orders[0].Address!.Geo!.Lat);
        Assert.Equal("red", orders[0].Attributes!["color"]);
        Assert.Equal(2, orders[0].Raw!.Value.GetProperty("any").GetArrayLength());
        Assert.Equal("hello"u8.ToArray(), orders[0].Payload);
        Assert.Equal(12.50m, orders[0].Amount);

        Assert.Empty(orders[1].Tags);
        Assert.Empty(orders[1].Scores!);
        Assert.Null(orders[1].Address);
        Assert.Null(orders[1].Payload);
    }

    [Fact]
    public async Task Selects_complex_columns_as_json()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(
                ["id", "tags", "address"],
                [["o-1", """["a","b"]""", """{"city":"Kyiv","zip":1001}"""]])
        };

        var json = await TestGateway.ExecuteAsync<Query>("{ orders { id tags address { city } } }", runner);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            // Of the row only the field the query selects is read (TYPE-03).
            """SELECT "id", CAST("tags" AS JSON) AS "tags", CAST(IF("address" IS NULL, NULL, map_from_entries(ARRAY[ROW('city', CAST("address"."city" AS JSON))])) AS JSON) AS "address" FROM "orders" LIMIT 100""",
            runner.Sql);
        Assert.Contains("\"city\": \"Kyiv\"", json);
        Assert.Contains("\"b\"", json);
    }

    [Fact]
    public async Task Ignored_properties_are_not_columns()
    {
        var runner = new FakeRunner();

        await TestGateway.ExecuteAsync<Query>("{ orders { label } }", runner);

        Assert.DoesNotContain("computed", runner.Sql);
        Assert.Contains("""CAST("raw" AS JSON) AS "raw", "payload", "amount" FROM""", runner.Sql);
    }

    public class Query
    {
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn(NullHandling = AthenaNullHandling.UseDefault)]
        public List<string> Tags { get; set; } = [];

        public double[]? Scores { get; set; }

        public Address? Address { get; set; }

        [GraphQLIgnore]
        public Dictionary<string, string>? Attributes { get; set; }

        [GraphQLIgnore]
        public JsonElement? Raw { get; set; }

        public byte[]? Payload { get; set; }

        public decimal? Amount { get; set; }

        [AthenaIgnore]
        public string? Computed { get; set; }

        public string GetLabel() => $"{Id} {Computed}";
    }

    public class Address
    {
        public string? City { get; set; }

        public int Zip { get; set; }

        public Geo? Geo { get; set; }
    }

    public class Geo
    {
        public double Lat { get; set; }
    }
}

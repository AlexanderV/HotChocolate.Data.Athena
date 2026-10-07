using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// BUG-14
public class NestedRowNameTests
{
    private readonly FakeRunner _runner = new();

    [Fact]
    public void Nested_fields_are_read_by_their_column_names()
    {
        var result = new AthenaResultSet(
            ["id", "price", "history"],
            [["a", """{"unit_price":12.5,"currency":"UAH","note":"x"}""", """[{"unit_price":1,"currency":"USD"}]"""]]);

        var item = AthenaRowMapper.Map<Item>(result).Single();

        Assert.Equal(12.5m, item.Price!.UnitPrice);
        Assert.Equal("UAH", item.Price.Currency);
        Assert.Null(item.Price.Ignored);
        Assert.Equal(1m, item.History![0].UnitPrice);
    }

    [Fact]
    public async Task A_row_without_field_names_is_addressed_by_position()
    {
        await TestGateway.ExecuteAsync<Query>("{ items { id point { x y } } }", _runner);

        Assert.Equal(
            """
            SELECT "id", CAST(IF("point" IS NULL, NULL, map_from_entries(ARRAY[ROW('x', CAST("point"[1] AS JSON)), ROW('y', CAST("point"[2] AS JSON))])) AS JSON) AS "point" FROM "items" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Theory]
    [InlineData("point: { y: { gt: 5 } }", "\"point\"[2] > 5")]
    [InlineData("price: { unitPrice: { gte: 10 } }", "\"price\".\"unit_price\" >= 10")]
    [InlineData("track: { some: { x: { lt: 1 } } }", "any_match(\"track\", x -> x[1] < 1)")]
    public async Task Filters_address_nested_fields_the_same_way(string where, string expected)
    {
        var json = await TestGateway.ExecuteAsync<Query>($"{{ items(where: {{ {where} }}) {{ id }} }}", _runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "items" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Rows_without_names_inside_an_array_are_rebuilt_too()
    {
        await TestGateway.ExecuteAsync<Query>("{ items { track { x y } } }", _runner);

        Assert.Equal(
            """
            SELECT CAST(transform("track", x0 -> IF(x0 IS NULL, NULL, map_from_entries(ARRAY[ROW('x', CAST(x0[1] AS JSON)), ROW('y', CAST(x0[2] AS JSON))]))) AS JSON) AS "track" FROM "items" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Item> GetItems(IResolverContext context) => context.AthenaQuery<Item>("items");
    }

    public class Item
    {
        public string Id { get; set; } = string.Empty;

        public Price? Price { get; set; }

        public List<Price>? History { get; set; }

        public Point? Point { get; set; }

        public List<Point>? Track { get; set; }
    }

    public class Price
    {
        [AthenaColumn("unit_price")]
        public decimal UnitPrice { get; set; }

        public string? Currency { get; set; }

        [AthenaIgnore]
        [AthenaColumn("note")]
        public string? Ignored { get; set; }
    }

    // row(double, double)
    [AthenaRow(Positional = true)]
    public class Point
    {
        public double X { get; set; }

        public double Y { get; set; }
    }
}

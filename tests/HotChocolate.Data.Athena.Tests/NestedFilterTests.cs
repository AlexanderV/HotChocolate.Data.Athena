using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

public class NestedFilterTests
{
    private readonly FakeRunner _runner = new();

    [Theory]
    [InlineData(
        """address: { city: { eq: "Kyiv" }, geo: { lat: { gt: 50 } } }""",
        """
        "address"."city" = 'Kyiv' AND "address"."geo"."lat" > 50
        """)]
    [InlineData(
        """tags: { some: { eq: "a" } }""",
        """
        any_match("tags", x -> x = 'a')
        """)]
    [InlineData(
        """tags: { all: { startsWith: "a" } }""",
        """
        all_match("tags", x -> x LIKE 'a%' ESCAPE '\')
        """)]
    [InlineData(
        """tags: { none: { in: ["a", "b"] } }""",
        """
        none_match("tags", x -> x IN ('a', 'b'))
        """)]
    [InlineData(
        "tags: { any: true }",
        """
        cardinality("tags") > 0
        """)]
    [InlineData(
        "tags: { any: false }",
        """
        cardinality("tags") = 0
        """)]
    [InlineData(
        """lines: { some: { sku: { eq: "s" }, qty: { gt: 1 } } }""",
        """
        any_match("lines", x -> x."sku" = 's' AND x."qty" > 1)
        """)]
    [InlineData(
        """lines: { some: { labels: { some: { eq: "x'y" } } } }""",
        """
        any_match("lines", x -> any_match(x."labels", y -> y = 'x''y'))
        """)]
    [InlineData(
        """or: [{ tags: { some: { eq: "a" } } }, { address: { zip: { eq: 1 } } }]""",
        """
        (any_match("tags", x -> x = 'a') OR "address"."zip" = 1)
        """)]
    public async Task Translates_nested_filters(string where, string expected)
    {
        var json = await TestGateway.ExecuteAsync<Query>($"{{ orders(where: {{ {where} }}) {{ id }} }}", _runner);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal($"""SELECT "id" FROM "orders" WHERE {expected.Trim()} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Nested_conditions_do_not_satisfy_the_partition_check()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            """{ partitioned(where: { address: { city: { eq: "Kyiv" } } }) { id } }""",
            _runner);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseFiltering]
        public IExecutable<PartitionedOrder> GetPartitioned(IResolverContext context)
            => context.AthenaQuery<PartitionedOrder>("orders");
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public List<string> Tags { get; set; } = [];

        public Address? Address { get; set; }

        public List<Line> Lines { get; set; } = [];
    }

    public class PartitionedOrder
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }

        public Address? Address { get; set; }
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

    public class Line
    {
        public string? Sku { get; set; }

        public int Qty { get; set; }

        public List<string> Labels { get; set; } = [];
    }
}

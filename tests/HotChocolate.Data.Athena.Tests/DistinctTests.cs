using System.Text;
using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena.Tests;

// BUG-09, BUG-10, BUG-11, SRC-05
public class DistinctTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["4"]])
            : new AthenaResultSet(["customer", "day"], [["acme", "d-2"], ["globex", "d-2"], [null, "d-1"]])
    };

    [Fact]
    public async Task Pages_of_distinct_rows_are_ordered_by_the_selected_fields()
    {
        var json = await ExecuteAsync(
            """
            {
              customers(first: 2, order: [{ day: DESC }]) {
                nodes { customer day }
                pageInfo { hasNextPage endCursor }
                totalCount
              }
            }
            """);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            [
                """SELECT DISTINCT "customer", "day" FROM "orders" ORDER BY "day" DESC, "customer" ASC LIMIT 3""",
                """SELECT count(*) FROM (SELECT DISTINCT "customer", "day" FROM "orders")"""
            ],
            _runner.Statements.Order(StringComparer.Ordinal));
        Assert.Contains("\"hasNextPage\": true", json);
        Assert.Contains($"\"endCursor\": \"{Cursor("""["d-2","globex"]""")}\"", json);
        Assert.Contains("\"totalCount\": 4", json);
    }

    [Fact]
    public async Task The_next_page_of_distinct_rows_continues_after_the_cursor()
    {
        await ExecuteAsync(
            $$"""{ customers(first: 2, after: "{{Cursor("""["d-2","globex"]""")}}", order: [{ day: DESC }]) { nodes { customer day } } }""");

        Assert.Equal(
            """
            SELECT DISTINCT "customer", "day" FROM "orders" WHERE (("day" < 'd-2' OR "day" IS NULL) OR ("day" = 'd-2' AND ("customer" > 'globex' OR "customer" IS NULL))) ORDER BY "day" DESC, "customer" ASC LIMIT 3
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Pages_of_distinct_rows_need_plain_fields()
    {
        var json = await ExecuteAsync("{ customers(first: 2) { nodes { customer tags } } }");

        Assert.Contains(AthenaErrorCodes.InvalidDistinct, json);
        Assert.Contains("`Tags` is an array, an object or a binary value", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("{ orders(distinct: true, order: [{ amount: ASC }]) { customer } }")]
    [InlineData("{ customers(first: 2, order: [{ amount: ASC }]) { nodes { customer } } }")]
    [InlineData("{ pages(order: [{ amount: ASC }]) { items { customer } totalCount } }")]
    public async Task Distinct_rows_are_sorted_by_selected_fields_only(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.Contains(AthenaErrorCodes.InvalidDistinct, json);
        Assert.Contains("select `Amount` or remove it from `order`", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Distinct_rows_can_be_sorted_by_a_selected_field()
    {
        var json = await ExecuteAsync("{ orders(distinct: true, order: [{ amount: ASC }]) { customer amount } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT DISTINCT "customer", "amount" FROM "orders" ORDER BY "amount" ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Distinct_rejects_a_resolver_field_without_declared_columns()
    {
        var json = await ExecuteAsync("{ orders(distinct: true) { customer label } }");

        Assert.Contains(AthenaErrorCodes.InvalidDistinct, json);
        Assert.Contains("With `distinct` the field `label` cannot be selected", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("{ orders(distinct: true) { customer tagged } }", """SELECT DISTINCT "customer", "day" FROM "orders" LIMIT 100""")]
    [InlineData("{ orders { id tagged } }", """SELECT "id", "customer", "day" FROM "orders" LIMIT 100""")]
    [InlineData("{ orders { tagged link } }", """SELECT "customer", "day", "id" FROM "orders" LIMIT 100""")]
    [InlineData("{ orders { amount constant } }", """SELECT "amount" FROM "orders" LIMIT 100""")]
    [InlineData("{ orders { constant } }", """SELECT "id" FROM "orders" LIMIT 100""")]
    public async Task A_resolver_field_selects_the_columns_it_declares(string query, string expected)
    {
        var json = await ExecuteAsync(query);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(expected, _runner.Sql);
    }

    [Fact]
    public async Task A_resolver_field_without_a_declaration_selects_every_column()
    {
        await ExecuteAsync("{ orders { label } }");

        Assert.Equal(
            """SELECT "id", "customer", "day", "amount", CAST("tags" AS JSON) AS "tags" FROM "orders" LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_declaration_with_an_unknown_property_is_reported()
    {
        var json = await ExecuteAsync("{ orders { broken } }");

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: builder => builder.AddTypeExtension<OrderExtensions>());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    private static string Cursor(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    public class Query
    {
        [UseAthenaArguments(AthenaArguments.Distinct)]
        [UseSorting]
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UsePaging(IncludeTotalCount = true)]
        [UseSorting]
        public Task<Connection<Order>> GetCustomers(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Order>("orders").Distinct().ToConnectionAsync(context, o => o.Id, ct);

        [UseOffsetPaging(IncludeTotalCount = true)]
        [UseSorting]
        public Task<CollectionSegment<Order>> GetPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Order>("orders").Distinct().ToCollectionSegmentAsync(context, ct);
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public string? Customer { get; set; }

        public string? Day { get; set; }

        public decimal? Amount { get; set; }

        public List<string>? Tags { get; set; }

        public string GetLabel() => $"{Id} {Customer}";

        [AthenaRequires(nameof(Customer), nameof(Day))]
        public string GetTagged() => $"{Customer}@{Day}";

        [AthenaRequires]
        public string GetConstant() => "x";

        [AthenaRequires("Missing")]
        public string GetBroken() => "x";
    }

    [ExtendObjectType<Order>]
    public class OrderExtensions
    {
        [AthenaRequires(nameof(Order.Id))]
        public string GetLink([Parent] Order order) => $"/orders/{order.Id}";
    }
}

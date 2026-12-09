using System.Text.Json;
using GreenDonut;
using GreenDonut.Data;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// HC-05: QueryContext<T>, PagingArguments and Page<T> over the table memory.default.orders (five rows)
[Collection(TrinoCollection.Name)]
public class GreenDonutTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_pages_follow_the_filter_and_the_order_and_the_cursor_leads_to_the_next()
    {
        const string arguments = "where: { qty: { gte: 2 } }, order: [{ amount: DESC }]";

        var first = await QueryAsync($"{{ contextOrders(first: 2, {arguments}) {{ nodes {{ id amount }} pageInfo {{ hasNextPage endCursor }} }} }}");
        var page = first.GetProperty("contextOrders");

        // qty >= 2: o-2 (20.00), o-3 (7.25), o-4 (99.99) and o-5 (1.00).
        Assert.Equal(["o-4", "o-2"], Ids(page));
        Assert.True(page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());

        var cursor = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        var second = (await QueryAsync($"{{ contextOrders(first: 2, after: \"{cursor}\", {arguments}) {{ nodes {{ id }} pageInfo {{ hasNextPage }} }} }}"))
            .GetProperty("contextOrders");

        Assert.Equal(["o-3", "o-5"], Ids(second));
        Assert.False(second.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
    }

    [Fact]
    public async Task The_page_is_read_from_its_end_when_the_client_asks_for_the_last_rows()
    {
        var data = await QueryAsync("{ contextOrders(last: 2, order: [{ id: ASC }]) { nodes { id } pageInfo { hasPreviousPage } } }");
        var page = data.GetProperty("contextOrders");

        Assert.Equal(["o-4", "o-5"], Ids(page));
        Assert.True(page.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
    }

    // The condition of the client reaches the loader as an expression; the engine has to give the same rows as for the filter
    // the library translates from the `where` itself.
    [Theory]
    [InlineData("{ qty: { gt: 2 } }")]
    [InlineData("{ qty: { lte: 2 } }")]
    [InlineData("{ qty: { in: [1, 5, 9] } }")]
    [InlineData("{ qty: { nin: [1, 5, 9] } }")]
    [InlineData("{ customer: { eq: \"acme\" } }")]
    [InlineData("{ customer: { neq: \"acme\" } }")]
    [InlineData("{ customer: { eq: null } }")]
    [InlineData("{ customer: { contains: \"c\" } }")]
    [InlineData("{ customer: { startsWith: \"gl\" } }")]
    [InlineData("{ customer: { endsWith: \"me\" } }")]
    [InlineData("{ customer: { in: [\"acme\", \"it's\"] } }")]
    [InlineData("{ id: { in: [\"o-1\", \"o-3\"] } }")]
    [InlineData("{ amount: { gte: 10.5, lt: 99 } }")]
    [InlineData("{ or: [{ id: { eq: \"o-1\" } }, { qty: { eq: 9 } }] }")]
    [InlineData("{ and: [{ qty: { gte: 2 } }, { or: [{ customer: { eq: \"acme\" } }, { day: { eq: \"2024-01-17\" } }] }] }")]
    [InlineData("{ day: { eq: \"2024-01-16\" }, qty: { gt: 2 } }")]
    public async Task The_predicate_selects_the_rows_the_filter_of_the_library_does(string where)
    {
        var own = await QueryAsync($"{{ orders(where: {where}, order: [{{ id: ASC }}]) {{ id }} }}");
        var context = await QueryAsync($"{{ contextOrders(first: 10, where: {where}, order: [{{ id: ASC }}]) {{ nodes {{ id }} }} }}");

        var expected = own.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("id").GetString()).ToArray();

        Assert.Equal(expected, Ids(context.GetProperty("contextOrders")));
        Assert.NotEmpty(expected);
    }

    [Fact]
    public async Task A_loader_reads_the_rows_with_the_columns_of_its_field()
    {
        var data = await QueryAsync("{ contextOrder(id: \"o-2\") { id qty } }");

        Assert.Equal("o-2", data.GetProperty("contextOrder").GetProperty("id").GetString());
        Assert.Equal(5, data.GetProperty("contextOrder").GetProperty("qty").GetInt32());
        Assert.Contains(
            trino.Runner.Statements,
            sql => sql.Contains("SELECT \"id\", \"qty\" FROM \"memory\".\"default\".\"orders\" WHERE \"id\" IN ('o-2')"));
    }

    private static string?[] Ids(JsonElement page)
        => page.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetString()).ToArray();

    private async Task<JsonElement> QueryAsync(string query)
        => await trino.ExecuteAsync(
            query,
            configureSchema: b => b
                .AddPagingArguments()
                .AddDataLoader<OrderLoader>()
                .AddTypeExtension<ContextQuery>());

    [ExtendObjectType(OperationTypeNames.Query)]
    public class ContextQuery
    {
        [UsePaging(AllowBackwardPagination = true)]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<Order>> GetContextOrders(
            QueryContext<Order> query,
            PagingArguments paging,
            IAthenaQueryFactory factory,
            CancellationToken cancellationToken)
            => factory.Query<Order>("memory.default.orders").With(query).ToPageAsync(paging, cancellationToken).ToConnectionAsync();

        public Task<Order?> GetContextOrder(string id, QueryContext<Order> query, OrderLoader loader, CancellationToken cancellationToken)
            => loader.With(query).LoadAsync(id, cancellationToken);
    }

    public class OrderLoader(IAthenaQueryFactory factory, IBatchScheduler scheduler, DataLoaderOptions options)
        : DataLoaderBase<string, Order>(scheduler, options)
    {
        protected override async ValueTask FetchAsync(
            IReadOnlyList<string> keys,
            Memory<Result<Order>> results,
            DataLoaderFetchContext<Order> context,
            CancellationToken cancellationToken)
        {
            var rows = await factory.Query<Order>("memory.default.orders")
                .WhereIn(o => o.Id, keys)
                .With(context.GetQueryContext())
                .Include(o => o.Id)
                .ToListAsync(cancellationToken);

            var byId = rows.ToDictionary(o => o.Id);

            for (var i = 0; i < keys.Count; i++)
            {
                results.Span[i] = byId.TryGetValue(keys[i], out var row) ? row : null!;
            }
        }
    }
}

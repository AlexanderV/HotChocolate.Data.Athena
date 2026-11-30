using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// GQL-15: where the rows without a value stand in the order is the choice of the client.
public class NullPlacementTests
{
    public class Order
    {
        public int Id { get; set; }

        public string? Customer { get; set; }

        public double? Score { get; set; }

        public int? KeeperId { get; set; }

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id), Join = true)]
        public Keeper? Keeper { get; set; }
    }

    public class Keeper
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }

    public class Query
    {
        [UseSorting]
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UsePaging]
        [UseSorting]
        public Task<Connection<Order>> GetPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Order>("orders").ToConnectionAsync(context, cancellationToken);

        [UseSorting]
        public IExecutable<Order> GetNewest(IResolverContext context)
            => context.AthenaQuery<Order>("orders").OrderByDefault(o => o.Customer, descending: true, nullsFirst: true);

        [UseSorting]
        [AthenaSettings(ForcedOrder = "Customer asc nulls first, Id DESC NULLS LAST")]
        public IExecutable<Order> GetForced(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseSorting]
        [AthenaSettings(ForcedOrder = "Customer NULLS SOMEWHERE")]
        public IExecutable<Order> GetBroken(IResolverContext context) => context.AthenaQuery<Order>("orders");
    }

    private readonly FakeRunner _runner = new()
    {
        Handler = _ => new AthenaResultSet(["id", "customer", "score"], [["1", null, "1.5"], ["2", "b", null]])
    };

    private async Task<string> RunAsync(string query, bool athena = true)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .ModifyRequestOptions(o => o.IncludeExceptionDetails = true);

        _ = athena ? builder.AddAthenaSorting() : builder.AddSorting();

        return (await (await TestGateway.BuildAsync(builder)).ExecuteAsync(query)).ToJson();
    }

    [Theory]
    [InlineData("ASC", "\"customer\" ASC")]
    [InlineData("DESC", "\"customer\" DESC")]
    [InlineData("ASC_NULLS_FIRST", "\"customer\" ASC NULLS FIRST")]
    [InlineData("ASC_NULLS_LAST", "\"customer\" ASC")]
    [InlineData("DESC_NULLS_FIRST", "\"customer\" DESC NULLS FIRST")]
    [InlineData("DESC_NULLS_LAST", "\"customer\" DESC")]
    public async Task The_client_says_where_the_nulls_stand(string value, string expected)
    {
        var json = await RunAsync($"{{ orders(order: [{{ customer: {value} }}]) {{ id }} }}");

        Assert.False(json.Contains("errors"), json);
        Assert.Equal($"SELECT \"id\" FROM \"orders\" ORDER BY {expected} LIMIT 100", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task Without_the_call_the_sort_type_is_that_of_Hot_Chocolate()
    {
        var json = await RunAsync("{ orders(order: [{ customer: ASC_NULLS_FIRST }]) { id } }", athena: false);

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    // A column that may hold NaN sorts NULL by an expression of its own: the engine would move NaN too.
    [Fact]
    public async Task Nulls_first_of_a_floating_point_column_leaves_the_place_of_NaN()
    {
        await RunAsync("{ orders(order: [{ score: ASC_NULLS_FIRST }]) { id } }");

        Assert.Equal("SELECT \"id\" FROM \"orders\" ORDER BY \"score\" IS NULL DESC, \"score\" ASC LIMIT 100", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_column_of_a_joined_row_can_have_its_nulls_first_although_it_is_never_null_itself()
    {
        await RunAsync("{ orders(order: [{ keeper: { name: ASC_NULLS_FIRST } }]) { id } }");

        Assert.Contains("ORDER BY (\"athena_j1_name\") ASC NULLS FIRST", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_server_places_the_nulls_of_its_order()
    {
        await RunAsync("{ newest { id } }");
        await RunAsync("{ forced { id } }");

        Assert.Equal("SELECT \"id\" FROM \"orders\" ORDER BY \"customer\" DESC NULLS FIRST LIMIT 100", _runner.Statements[0]);
        Assert.Equal("SELECT \"id\" FROM \"orders\" ORDER BY \"customer\" ASC NULLS FIRST, \"id\" DESC LIMIT 100", _runner.Statements[1]);
    }

    [Fact]
    public async Task A_wrong_order_of_the_server_is_told()
    {
        var json = await RunAsync("{ broken { id } }");

        Assert.Contains("NULLS FIRST", json);
        Assert.Empty(_runner.Statements);
    }

    // The rows after the cursor, in an order that has NULL first or last, and before it for the previous page.
    [Theory]
    [InlineData(false, false, null, "(\"customer\" IS NULL AND \"id\" > 7)")]
    [InlineData(false, false, "b", "((\"customer\" > 'b' OR \"customer\" IS NULL) OR (\"customer\" = 'b' AND \"id\" > 7))")]
    [InlineData(false, true, null, "(\"customer\" IS NOT NULL OR (\"customer\" IS NULL AND \"id\" < 7))")]
    [InlineData(false, true, "b", "(\"customer\" < 'b' OR (\"customer\" = 'b' AND \"id\" < 7))")]
    [InlineData(true, false, null, "(\"customer\" IS NOT NULL OR (\"customer\" IS NULL AND \"id\" > 7))")]
    [InlineData(true, false, "b", "(\"customer\" > 'b' OR (\"customer\" = 'b' AND \"id\" > 7))")]
    [InlineData(true, true, null, "(\"customer\" IS NULL AND \"id\" < 7)")]
    [InlineData(true, true, "b", "((\"customer\" < 'b' OR \"customer\" IS NULL) OR (\"customer\" = 'b' AND \"id\" < 7))")]
    public void The_condition_of_a_cursor_follows_the_place_of_the_nulls(bool nullsFirst, bool backward, string? value, string expected)
    {
        var map = AthenaEntityMap.For<Order>();
        AthenaSortItem[] order =
        [
            new(map.FindByColumn("customer")!, Descending: false) { NullsFirst = nullsFirst },
            new(map.FindByColumn("id")!, Descending: false)
        ];

        Assert.Equal(expected, AthenaCursor.CreatePredicate(order, [value, 7], backward));
    }

    [Fact]
    public async Task Pages_of_a_cursor_keep_the_place_the_client_chose()
    {
        var first = await RunAsync("{ pages(first: 1, order: [{ customer: ASC_NULLS_FIRST }]) { pageInfo { endCursor } } }");
        var cursor = System.Text.Json.JsonDocument.Parse(first).RootElement
            .GetProperty("data").GetProperty("pages").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        await RunAsync($"{{ pages(first: 1, after: \"{cursor}\", order: [{{ customer: ASC_NULLS_FIRST }}]) {{ nodes {{ id }} }} }}");
        await RunAsync($"{{ pages(last: 1, before: \"{cursor}\", order: [{{ customer: ASC_NULLS_FIRST }}]) {{ nodes {{ id }} }} }}");

        Assert.Contains("WHERE (\"customer\" IS NOT NULL OR (\"customer\" IS NULL AND \"id\" > 1)) ORDER BY \"customer\" ASC NULLS FIRST, \"id\" ASC", _runner.Statements[1]);
        // The previous page is read from its end: the order turned around has NULL last.
        Assert.Contains("WHERE (\"customer\" IS NULL AND \"id\" < 1) ORDER BY \"customer\" DESC, \"id\" DESC", _runner.Statements[2]);
    }
}

using System.Text.Json;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// MIX-11: the filter and the order of the base type of a hierarchy over one table name the columns of its subtypes.
[Collection(TrinoCollection.Name)]
public class HierarchyColumnTrinoTests(TrinoFixture trino)
{
    private const string Table = "memory.default.activity_log";

    private static readonly Action<AthenaOptions> s_signed = o => o.CursorSigningKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [ExtendObjectType(typeof(Query))]
    public class Fields
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<InterfaceTableTrinoTests.Activity> GetActivities(IResolverContext context)
            => context.AthenaQuery<InterfaceTableTrinoTests.Activity>(Table);

        [UsePaging(IncludeTotalCount = true)]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<InterfaceTableTrinoTests.Activity>> GetActivityPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<InterfaceTableTrinoTests.Activity>(Table).ToConnectionAsync(context, cancellationToken);
    }

    private Task<JsonElement> ExecuteAsync(string query)
        => trino.ExecuteAsync(
            query,
            s_signed,
            configureSchema: (IRequestExecutorBuilder b) => b
                .AddTypeExtension<Fields>()
                .AddType<InterfaceTableTrinoTests.ActivityClick>()
                .AddType<InterfaceTableTrinoTests.ActivityPurchase>());

    private static string Ids(JsonElement list) => string.Join(";", list.EnumerateArray().Select(row => row.GetProperty("id").GetInt32()));

    [Fact]
    public async Task The_client_filters_the_base_type_by_a_column_of_a_subtype()
    {
        var data = await ExecuteAsync("{ activities(where: { url: { contains: \"ho\" } }) { id } }");

        Assert.Equal("1", Ids(data.GetProperty("activities")));
    }

    [Fact]
    public async Task A_condition_on_the_amount_of_the_purchases_keeps_the_rows_that_have_one()
    {
        var data = await ExecuteAsync("{ activities(where: { amount: { gt: 5 } }, order: [{ id: ASC }]) { id } }");

        Assert.Equal("2", Ids(data.GetProperty("activities")));
    }

    [Fact]
    public async Task Conditions_on_columns_of_different_subtypes_combine_with_or_and_the_rows_of_other_kinds_stay_out()
    {
        var data = await ExecuteAsync("{ activities(where: { or: [{ url: { contains: \"ho\" } }, { amount: { lt: 5 } }] }, order: [{ id: ASC }]) { id } }");

        Assert.Equal("1;3", Ids(data.GetProperty("activities")));
    }

    [Fact]
    public async Task The_rows_without_the_column_come_last_in_ascending_order_and_in_descending_order_too()
    {
        var ascending = await ExecuteAsync("{ activities(order: [{ amount: ASC }, { id: ASC }]) { id } }");
        var descending = await ExecuteAsync("{ activities(order: [{ amount: DESC }, { id: ASC }]) { id } }");

        Assert.Equal("3;2;1", Ids(ascending.GetProperty("activities")));
        Assert.Equal("2;3;1", Ids(descending.GetProperty("activities")));
    }

    [Fact]
    public async Task Pages_walk_the_rows_in_the_order_of_a_column_of_a_subtype_up_to_the_rows_without_a_value()
    {
        var seen = new List<string>();
        string? cursor = null;

        for (var step = 0; step < 4; step++)
        {
            var after = cursor is null ? "" : $", after: \"{cursor}\"";
            var page = (await ExecuteAsync($"{{ activityPages(first: 1{after}, order: [{{ amount: ASC }}, {{ id: ASC }}]) {{ totalCount nodes {{ id }} pageInfo {{ hasNextPage endCursor }} }} }}")).GetProperty("activityPages");

            Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
            seen.Add(Ids(page.GetProperty("nodes")));

            if (!page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            cursor = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        Assert.Equal("3|2|1", string.Join("|", seen));
    }

    [Fact]
    public async Task Pages_in_descending_order_end_with_the_rows_without_a_value_too()
    {
        var seen = new List<string>();
        string? cursor = null;

        for (var step = 0; step < 4; step++)
        {
            var after = cursor is null ? "" : $", after: \"{cursor}\"";
            var page = (await ExecuteAsync($"{{ activityPages(first: 1{after}, order: [{{ amount: DESC }}, {{ id: ASC }}]) {{ nodes {{ id }} pageInfo {{ hasNextPage endCursor }} }} }}")).GetProperty("activityPages");

            seen.Add(Ids(page.GetProperty("nodes")));

            if (!page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            cursor = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        Assert.Equal("2|3|1", string.Join("|", seen));
    }
}

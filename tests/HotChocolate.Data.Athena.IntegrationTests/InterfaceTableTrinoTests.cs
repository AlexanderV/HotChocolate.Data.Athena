using System.Text.Json;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// GQL-10
[Collection(TrinoCollection.Name)]
public class InterfaceTableTrinoTests(TrinoFixture trino)
{
    private const string Table = "memory.default.activity_log";

    [InterfaceType("Activity")]
    [AthenaSubtype(typeof(ActivityClick), "click")]
    [AthenaSubtype(typeof(ActivityPurchase), "purchase", "refund")]
    public abstract class Activity
    {
        public int Id { get; set; }

        [AthenaDiscriminator]
        public string? Kind { get; set; }

        public string? Actor { get; set; }
    }

    public class ActivityClick : Activity
    {
        public string Url { get; set; } = "";

        [UseAthenaArrayArguments]
        public List<string>? Tags { get; set; }
    }

    public class ActivityPurchase : Activity
    {
        public decimal Amount { get; set; }
    }

    // Every row, those of an unknown kind or of none too.
    [UnionType("Entry")]
    [AthenaSubtype(typeof(EntryVisit), "click")]
    [AthenaSubtype(typeof(EntryOther))]
    public abstract class Entry
    {
        public int Id { get; set; }

        [AthenaDiscriminator]
        public string? Kind { get; set; }
    }

    public class EntryVisit : Entry
    {
        public string? Url { get; set; }
    }

    public class EntryOther : Entry
    {
        public string? Actor { get; set; }
    }

    [ExtendObjectType(typeof(Query))]
    public class Fields
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Activity> GetActivities(IResolverContext context) => context.AthenaQuery<Activity>(Table);

        public IExecutable<ActivityPurchase> GetPurchases(IResolverContext context) => context.AthenaQuery<ActivityPurchase>(Table);

        [UsePaging(IncludeTotalCount = true)]
        public Task<HotChocolate.Types.Pagination.Connection<Activity>> GetActivityPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Activity>(Table).ToConnectionAsync(context, cancellationToken);

        [UseSorting]
        public IExecutable<Entry> GetEntries(IResolverContext context) => context.AthenaQuery<Entry>(Table);

        public IExecutable<EntryOther> GetOthers(IResolverContext context) => context.AthenaQuery<EntryOther>(Table);
    }

    private Task<JsonElement> ExecuteAsync(string query)
        => trino.ExecuteAsync(
            query,
            configureSchema: (IRequestExecutorBuilder b) => b
                .AddTypeExtension<Fields>()
                .AddType<ActivityClick>()
                .AddType<ActivityPurchase>()
                .AddType<EntryVisit>()
                .AddType<EntryOther>());

    private static string Rows(JsonElement list) => string.Join(";", list.EnumerateArray().Select(row => string.Join(",", row.EnumerateObject().Select(p => string.Concat(p.Value.ToString().Where(c => !char.IsWhiteSpace(c)))))));

    [Fact]
    public async Task Each_row_is_of_the_type_its_kind_says_and_rows_of_other_kinds_are_left_out()
    {
        var data = await ExecuteAsync("{ activities(order: [{ id: ASC }]) { __typename id ... on ActivityClick { url tags(take: 1) } ... on ActivityPurchase { amount } } }");

        Assert.Equal("ActivityClick,1,/home,[\"a\"];ActivityPurchase,2,9.50;ActivityPurchase,3,2.00", Rows(data.GetProperty("activities")));
    }

    [Fact]
    public async Task The_client_filters_by_a_column_of_the_base_type()
    {
        var data = await ExecuteAsync("{ activities(where: { actor: { eq: \"ann\" } }, order: [{ id: ASC }]) { id } }");

        Assert.Equal("1;3", Rows(data.GetProperty("activities")));
    }

    [Fact]
    public async Task A_subtype_reads_its_own_rows()
    {
        var data = await ExecuteAsync("{ purchases { id amount } }");

        Assert.Equal(2, data.GetProperty("purchases").GetArrayLength());
    }

    [Fact]
    public async Task A_connection_walks_the_rows_of_every_type()
    {
        var first = (await ExecuteAsync("{ activityPages(first: 2) { totalCount nodes { id } pageInfo { endCursor } } }")).GetProperty("activityPages");
        var cursor = first.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        var second = (await ExecuteAsync($"{{ activityPages(first: 2, after: \"{cursor}\") {{ nodes {{ id }} }} }}")).GetProperty("activityPages");

        Assert.Equal(3, first.GetProperty("totalCount").GetInt32());
        Assert.Equal("1;2", Rows(first.GetProperty("nodes")));
        Assert.Equal("3", Rows(second.GetProperty("nodes")));
    }

    [Fact]
    public async Task A_fallback_type_takes_unknown_kinds_and_missing_ones()
    {
        var data = await ExecuteAsync("{ entries(order: [{ id: ASC }]) { __typename ... on EntryVisit { id } ... on EntryOther { id } } }");
        var others = await ExecuteAsync("{ others { id } }");

        Assert.Equal("EntryVisit,1;EntryOther,2;EntryOther,3;EntryOther,4;EntryOther,5", Rows(data.GetProperty("entries")));
        Assert.Equal(4, others.GetProperty("others").GetArrayLength());
    }
}

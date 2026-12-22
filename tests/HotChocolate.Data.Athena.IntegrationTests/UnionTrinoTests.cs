using System.Text.Json;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-20: one field over the rows of two tables of one entity.
[Collection(TrinoCollection.Name)]
public class UnionTrinoTests(TrinoFixture trino)
{
    private static readonly Action<AthenaOptions> s_signed = o => o.CursorSigningKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    public class Shard
    {
        public string Id { get; set; } = string.Empty;

        public string? Station { get; set; }

        public double Value { get; set; }
    }

    [ExtendObjectType(typeof(Query))]
    public class Fields
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Shard> GetShards(IResolverContext context, int? take)
            => context.AthenaUnion<Shard>("memory.default.shard_a", "memory.default.shard_b").Take(take);

        [UseOffsetPaging(IncludeTotalCount = true)]
        [UseSorting]
        public Task<CollectionSegment<Shard>> GetShardPages(IResolverContext context, CancellationToken ct)
            => context.AthenaUnion<Shard>("memory.default.shard_a", "memory.default.shard_b").ToCollectionSegmentAsync(context, ct);

        [UsePaging]
        public Task<Connection<Shard>> GetShardConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaUnion<Shard>("memory.default.shard_a", "memory.default.shard_b").ToConnectionAsync(context, ct);
    }

    private Task<JsonElement> ExecuteAsync(string query)
        => trino.ExecuteAsync(query, s_signed, configureSchema: (IRequestExecutorBuilder b) => b.AddTypeExtension<Fields>());

    private static string Ids(JsonElement list) => string.Join(";", list.EnumerateArray().Select(row => row.GetProperty("id").GetString()));

    [Fact]
    public async Task The_rows_of_both_tables_are_read_by_name_whatever_order_a_table_keeps_its_columns_in()
    {
        var data = await ExecuteAsync("{ shards(order: [{ id: ASC }]) { id station value } }");

        Assert.Equal("r-1;r-2;r-3;r-4", Ids(data.GetProperty("shards")));
        Assert.Equal(4.0, data.GetProperty("shards")[2].GetProperty("value").GetDouble());
        Assert.Equal("north", data.GetProperty("shards")[2].GetProperty("station").GetString());
    }

    [Fact]
    public async Task A_condition_and_an_order_of_the_client_are_on_the_whole_union()
    {
        var north = await ExecuteAsync("""{ shards(where: { station: { eq: "north" } }, order: [{ id: ASC }]) { id } }""");
        var biggest = await ExecuteAsync("{ shards(order: [{ value: DESC }], take: 2) { id } }");

        Assert.Equal("r-1;r-3", Ids(north.GetProperty("shards")));
        Assert.Equal("r-3;r-2", Ids(biggest.GetProperty("shards")));
    }

    [Fact]
    public async Task The_count_counts_the_rows_of_both_tables()
    {
        var data = (await ExecuteAsync("{ shardPages(skip: 1, take: 2, order: [{ id: ASC }]) { totalCount items { id } } }")).GetProperty("shardPages");

        Assert.Equal(4, data.GetProperty("totalCount").GetInt32());
        Assert.Equal("r-2;r-3", Ids(data.GetProperty("items")));
    }

    [Fact]
    public async Task A_cursor_walks_through_the_rows_of_both_tables()
    {
        var first = (await ExecuteAsync("{ shardConnection(first: 3) { nodes { id } pageInfo { hasNextPage endCursor } } }")).GetProperty("shardConnection");
        var cursor = first.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        var second = (await ExecuteAsync($"{{ shardConnection(first: 3, after: \"{cursor}\") {{ nodes {{ id }} pageInfo {{ hasNextPage }} }} }}")).GetProperty("shardConnection");

        Assert.Equal("r-1;r-2;r-3", Ids(first.GetProperty("nodes")));
        Assert.True(first.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.Equal("r-4", Ids(second.GetProperty("nodes")));
        Assert.False(second.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
    }
}

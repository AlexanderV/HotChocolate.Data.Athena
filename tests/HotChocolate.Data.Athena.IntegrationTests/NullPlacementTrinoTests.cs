using System.Text.Json;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// GQL-15
[Collection(TrinoCollection.Name)]
public class NullPlacementTrinoTests(TrinoFixture trino)
{
    public class Unranked
    {
        public int Id { get; set; }

        public string? Name { get; set; }

        [AthenaColumn(NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull)]
        public double? Score { get; set; }
    }

    [ExtendObjectType(typeof(Query))]
    public class Fields
    {
        [UsePaging]
        [UseSorting]
        public Task<Connection<Unranked>> GetUnranked(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Unranked>("memory.default.unranked").ToConnectionAsync(context, cancellationToken);
    }

    private Task<JsonElement> ExecuteAsync(string query)
        => trino.ExecuteAsync(query, configureSchema: schema => schema.AddTypeExtension<Fields>());

    private async Task<List<int>> WalkAsync(string order, bool backward)
    {
        var ids = new List<int>();
        string? cursor = null;

        for (var page = 0; page < 10; page++)
        {
            var position = cursor is null ? "" : backward ? $", before: \"{cursor}\"" : $", after: \"{cursor}\"";
            var data = await ExecuteAsync(
                $"{{ unranked({(backward ? "last" : "first")}: 2{position}, order: [{order}]) "
                + "{ nodes { id } pageInfo { hasNextPage hasPreviousPage startCursor endCursor } } }");
            var connection = data.GetProperty("unranked");
            var rows = connection.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetInt32()).ToList();
            var info = connection.GetProperty("pageInfo");

            ids.InsertRange(backward ? 0 : ids.Count, rows);

            if (!info.GetProperty(backward ? "hasPreviousPage" : "hasNextPage").GetBoolean())
            {
                return ids;
            }

            cursor = info.GetProperty(backward ? "startCursor" : "endCursor").GetString();
        }

        throw new InvalidOperationException("The pages do not end.");
    }

    [Theory]
    [InlineData("{ name: ASC_NULLS_FIRST }", "2,5,3,7,1,4,6")]
    [InlineData("{ name: ASC_NULLS_LAST }", "3,7,1,4,6,2,5")]
    [InlineData("{ name: DESC_NULLS_FIRST }", "2,5,6,1,4,3,7")]
    [InlineData("{ name: DESC_NULLS_LAST }", "6,1,4,3,7,2,5")]
    // NaN is read as null, so it stands with the rows without a value.
    [InlineData("{ score: ASC_NULLS_FIRST }", "2,3,5,6,4,1,7")]
    [InlineData("{ score: DESC_NULLS_FIRST }", "2,3,5,6,1,7,4")]
    [InlineData("{ score: ASC_NULLS_FIRST }, { name: DESC_NULLS_LAST }", "6,3,2,5,4,1,7")]
    public async Task Pages_walk_the_rows_in_the_order_the_client_chose_both_ways(string order, string expected)
    {
        Assert.Equal(expected, string.Join(",", await WalkAsync(order, backward: false)));
        Assert.Equal(expected, string.Join(",", await WalkAsync(order, backward: true)));
    }
}

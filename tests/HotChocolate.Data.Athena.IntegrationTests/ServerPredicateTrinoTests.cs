using System.Linq.Expressions;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SEC-09
[Collection(TrinoCollection.Name)]
public class ServerPredicateTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Comparisons_and_boolean_operators_find_the_rows()
    {
        Assert.Equal("o-3,o-5", await IdsAsync(o => o.Qty >= 2 && o.Customer != "acme"));
        Assert.Equal("o-1,o-2,o-4", await IdsAsync(o => o.Customer == "acme" || o.Qty > 8));
        Assert.Equal("o-2,o-4", await IdsAsync(o => (o.Customer == "acme" || o.Customer == null) && o.Qty > 2));
        Assert.Equal("o-1,o-3", await IdsAsync(o => !(o.Qty > 2)));
        Assert.Equal("o-3", await IdsAsync(o => o.Amount < 10m && o.Amount > o.Qty));
    }

    [Fact]
    public async Task Missing_values_are_found()
    {
        Assert.Equal("o-4", await IdsAsync(o => o.Customer == null));
        Assert.Equal("o-1,o-2,o-3,o-5", await IdsAsync(o => o.Customer != null));
        Assert.Equal("o-4", await IdsAsync(o => string.IsNullOrEmpty(o.Customer)));
    }

    [Fact]
    public async Task Text_is_matched_and_ordered()
    {
        Assert.Equal("o-5", await IdsAsync(o => o.Customer!.StartsWith("it'")));
        Assert.Equal("o-1,o-2", await IdsAsync(o => o.Customer!.EndsWith("me")));
        Assert.Equal("o-3", await IdsAsync(o => o.Customer!.Contains("lob")));
        Assert.Equal("o-3,o-4,o-5", await IdsAsync(o => o.Day!.CompareTo("2024-01-16") >= 0));
        Assert.Equal("o-1,o-2", await IdsAsync(o => string.Compare(o.Day, "2024-01-16") < 0));
    }

    [Fact]
    public async Task Lists_arrays_and_rows_are_searched()
    {
        string?[] customers = ["acme", null];
        var known = new List<string?> { "acme" };

        Assert.Equal("o-1,o-2,o-4", await IdsAsync(o => customers.Contains(o.Customer)));
        Assert.Equal("o-3,o-5", await IdsAsync(o => !known.Contains(o.Customer)));
        Assert.Equal("o-1,o-2", await IdsAsync(o => o.Tags!.Contains("new")));
        Assert.Equal("o-1,o-3", await IdsAsync(o => o.Address!.City == "Kyiv"));
        Assert.Equal("o-2,o-5", await IdsAsync(o => o.Address!.Zip > 2000));
    }

    [Fact]
    public async Task Moments_are_compared()
    {
        var moment = new DateTimeOffset(2024, 1, 16, 23, 59, 59, TimeSpan.Zero);

        Assert.Equal("o-4,o-5", await IdsAsync(o => o.Created >= moment));
        Assert.Equal("o-1,o-2,o-3", await IdsAsync(o => o.Created < moment));
    }

    private async Task<string> IdsAsync(Expression<Func<Order, bool>> predicate)
    {
        var query = AthenaQueryDefinition.Create("memory.default.orders", AthenaEntityMap.For<Order>());
        var orders = await new AthenaPrestoExecutable<Order>(trino.Runner, new AthenaOptions(), query)
            .Where(predicate)
            .ToListAsync(CancellationToken.None);

        return string.Join(",", orders.Select(o => o.Id).Order(StringComparer.Ordinal));
    }
}

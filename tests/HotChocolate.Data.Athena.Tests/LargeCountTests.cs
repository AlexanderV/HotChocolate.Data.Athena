using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// BUG-25
public class LargeCountTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["3000000000"]])
            : new AthenaResultSet(["id"], [["e-1"]])
    };

    [Theory]
    [InlineData("{ pages { items { id } totalCount } }")]
    [InlineData("{ connection { nodes { id } totalCount } }")]
    public async Task A_count_beyond_int_is_reported_with_a_code(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.Contains(AthenaErrorCodes.ValueOutOfRange, json);
        Assert.Contains("more rows than `totalCount` can hold", json);
    }

    [Fact]
    public async Task The_factory_reports_it_too()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .BuildServiceProvider();

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            async () => await services.GetRequiredService<IAthenaQueryFactory>().Query<Event>("events").CountAsync());

        Assert.Equal(AthenaErrorCodes.ValueOutOfRange, exception.Errors[0].Code);
    }

    [Fact]
    public async Task The_largest_int_is_still_a_count()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["_col0"], [["2147483647"]]) };

        var json = await TestGateway.ExecuteAsync<Query>("{ pages { totalCount } }", runner);

        Assert.Contains("\"totalCount\": 2147483647", json);
    }

    public class Query
    {
        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Event>> GetPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, ct);

        [UsePaging(IncludeTotalCount = true)]
        public Task<Connection<Event>> GetConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }
}

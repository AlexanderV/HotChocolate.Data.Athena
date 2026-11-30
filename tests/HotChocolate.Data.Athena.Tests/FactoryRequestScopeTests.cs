using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// BUG-35: a query field has a service scope of its own, the limits of Athena belong to the whole request.
public class FactoryRequestScopeTests
{
    public class Order
    {
        public int Id { get; set; }
    }

    public class Query
    {
        public async Task<int> OrderCount([Service] IAthenaQueryFactory factory, CancellationToken cancellationToken)
            => await factory.Query<Order>("orders").CountAsync(cancellationToken);
    }

    private readonly FakeRunner _runner = new()
    {
        Handler = _ => new AthenaResultSet(["_col0"], [["3"]], new AthenaQueryStatistics("q-1", 100, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false))
    };

    private async Task<string> RunAsync(string query, Action<AthenaOptions> configure)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaStatistics()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    [Fact]
    public async Task The_factory_queries_of_the_fields_share_the_query_limit_of_the_request()
    {
        var json = await RunAsync("{ a: orderCount b: orderCount c: orderCount }", o => o.MaxQueriesPerRequest = 1);

        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task The_factory_queries_are_in_the_statistics_of_the_request()
    {
        var json = await RunAsync("{ a: orderCount b: orderCount }", o => o.IncludeStatisticsInExtensions = true);

        Assert.Contains("\"queries\": 2", json);
    }
}

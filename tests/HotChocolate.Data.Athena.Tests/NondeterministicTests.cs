using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// SEC-12
public class NondeterministicTests
{
    private readonly FakeRunner _runner = new() { ResultSet = new AthenaResultSet(["id"], [["e-1"]]) };

    [Theory]
    [InlineData("{ events { id seen } }")]
    [InlineData("{ events { id today } }")]
    [InlineData("{ events { id lucky } }")]
    public async Task A_statement_that_calls_a_changing_function_is_neither_cached_nor_reused(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.False(json.Contains("errors"), json);
        Assert.Equal(TimeSpan.Zero, _runner.LastStatement!.CacheDuration);
        Assert.Equal(TimeSpan.Zero, _runner.LastStatement.ResultReuseMaxAge);
    }

    [Fact]
    public async Task The_same_entity_without_such_a_column_is_cached_as_before()
    {
        await ExecuteAsync("{ events { id } }");

        Assert.Equal(TimeSpan.FromMinutes(5), _runner.LastStatement!.CacheDuration);
        Assert.Equal(TimeSpan.FromMinutes(10), _runner.LastStatement.ResultReuseMaxAge);
    }

    // A filter by a changing column changes the rows, even when the column is not selected.
    [Fact]
    public async Task A_filter_by_a_changing_column_counts_too()
    {
        await ExecuteAsync("""{ events(where: { today: { eq: "2024-06-15" } }) { id } }""");

        Assert.Equal(TimeSpan.Zero, _runner.LastStatement!.CacheDuration);
    }

    [Fact]
    public async Task The_server_names_its_own_functions()
    {
        await ExecuteAsync("{ events { id scored } }");
        Assert.Equal(TimeSpan.FromMinutes(5), _runner.LastStatement!.CacheDuration);

        await ExecuteAsync("{ events { id scored } }", o => o.NondeterministicFunctions.Add("my_udf"));
        Assert.Equal(TimeSpan.Zero, _runner.LastStatement!.CacheDuration);
    }

    [Fact]
    public async Task The_server_lets_a_function_be_cached_anyway()
    {
        await ExecuteAsync("{ events { id seen } }", o => o.NondeterministicFunctions.Remove("now"));

        Assert.Equal(TimeSpan.FromMinutes(5), _runner.LastStatement!.CacheDuration);
    }

    [Fact]
    public async Task Without_a_cache_and_reuse_nothing_changes()
    {
        await ExecuteAsync("{ events { id seen } }", o =>
        {
            o.CacheDuration = null;
            o.ResultReuseMaxAge = null;
        });

        Assert.Null(_runner.LastStatement!.CacheDuration);
        Assert.Null(_runner.LastStatement.ResultReuseMaxAge);
    }

    // The real runners: the second request starts the query again and asks Athena for no reuse.
    [Fact]
    public async Task Athena_runs_such_a_statement_every_time()
    {
        var athena = ResultSizeTests.Athena(scanned: 0);
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton(athena)
            .AddAthenaGateway(o =>
            {
                Configure(o);
                o.PollInterval = TimeSpan.FromMilliseconds(1);
                o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering());

        await executor.ExecuteAsync("{ events { id seen } }");
        await executor.ExecuteAsync("{ events { id seen } }");
        await executor.ExecuteAsync("{ events { id } }");
        await executor.ExecuteAsync("{ events { id } }");

        var starts = athena.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IAmazonAthena.StartQueryExecutionAsync))
            .Select(call => (StartQueryExecutionRequest)call.GetArguments()[0]!)
            .ToArray();

        // Twice with now(), once without: the second plain request came from the cache of the gateway.
        Assert.Equal(3, starts.Length);
        Assert.All(starts.Take(2), start => Assert.Null(start.ResultReuseConfiguration));
        Assert.True(starts[2].ResultReuseConfiguration.ResultReuseByAgeConfiguration.Enabled);
    }

    private static void Configure(AthenaOptions options)
    {
        options.CacheDuration = TimeSpan.FromMinutes(5);
        options.ResultReuseMaxAge = TimeSpan.FromMinutes(10);
        options.RequirePartitionFilter = false;
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o =>
            {
                Configure(o);
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("now()")]
        public DateTimeOffset? Seen { get; set; }

        [AthenaExpression("current_date")]
        public DateOnly? Today { get; set; }

        [AthenaExpression("rand()")]
        public double? Lucky { get; set; }

        [AthenaExpression("my_udf(\"id\")")]
        public string? Scored { get; set; }
    }
}

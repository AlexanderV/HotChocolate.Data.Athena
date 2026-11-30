using System.Net.Http.Json;
using System.Text;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HotChocolate.Data.Athena.Tests;

// GQL-11: the expensive parts of a response come after the rest.
public class DeferTests
{
    public class Customer
    {
        public string Id { get; set; } = "";

        public string? Name { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }

        public string CustomerId { get; set; } = "";

        [AthenaRelation("customers", nameof(CustomerId), nameof(Customer.Id))]
        public Customer? Customer { get; set; }
    }

    public class Query
    {
        [UsePaging(IncludeTotalCount = true)]
        public Task<Connection<Order>> GetOrders(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Order>("orders").ToConnectionAsync(context, cancellationToken);

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Order>> GetOrderPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Order>("orders").ToCollectionSegmentAsync(context, cancellationToken);

        [UsePaging(IncludeTotalCount = true)]
        [AthenaSettings(DeferTotalCount = false)]
        public Task<Connection<Order>> GetEager(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Order>("orders").ToConnectionAsync(context, cancellationToken);

        [UseOffsetPaging(IncludeTotalCount = true)]
        [AthenaSettings(TotalCountWithPage = true)]
        public Task<CollectionSegment<Order>> GetWindowed(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Order>("orders").ToCollectionSegmentAsync(context, cancellationToken);

        public IExecutable<Order> GetOrderList(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaAggregation<Order>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetOrderStats(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(cancellationToken);
    }

    // The statements it is told to hold wait for the gate: what arrives while it is closed did not wait for them.
    private sealed class GatedRunner(Func<string, bool>? held = null) : IAthenaQueryRunner
    {
        private readonly Func<string, bool> _held = held ?? (sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal));

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Statements { get; } = [];

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            var sql = statement.Sql;

            lock (Statements)
            {
                Statements.Add(sql);
            }

            if (_held(sql))
            {
                await Gate.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            if (sql.Contains("FROM \"customers\""))
            {
                return new AthenaResultSet(["name", "id"], [["Ann", "c-1"], ["Bob", "c-2"]]);
            }

            if (sql.Contains("GROUP BY") || sql.StartsWith("SELECT count(*) AS", StringComparison.Ordinal))
            {
                return new AthenaResultSet(["count"], [["2"]]);
            }

            return sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
                ? new AthenaResultSet(["_col0"], [["5"]])
                : new AthenaResultSet(["id", "customerid"], [["1", "c-1"], ["2", "c-2"]]);
        }
    }

    private static Task<IRequestExecutor> CreateAsync(
        IAthenaQueryRunner runner,
        Action<AthenaOptions>? configure = null,
        Action<IRequestExecutorBuilder>? schema = null,
        bool defer = true)
    {
        var builder = new ServiceCollection()
            .AddSingleton(runner)
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false);

        if (defer)
        {
            builder.AddAthenaDefer();
        }

        schema?.Invoke(builder);

        return TestGateway.BuildAsync(builder);
    }

    // The first part of the response, and the rest once the gate is open.
    private static async Task<(string Opening, string Later)> PartsAsync(IRequestExecutor executor, string query, GatedRunner runner)
    {
        await using var result = await executor.ExecuteAsync(query).WaitAsync(TimeSpan.FromSeconds(30));
        var stream = Assert.IsAssignableFrom<IResponseStream>(result);
        await using var parts = stream.ReadResultsAsync().GetAsyncEnumerator();

        Assert.True(await parts.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)));
        var first = parts.Current.ToJson();

        runner.Gate.TrySetResult();
        var rest = new StringBuilder();

        while (await parts.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)))
        {
            rest.AppendLine(parts.Current.ToJson());
        }

        return (first, rest.ToString());
    }

    [Theory]
    [InlineData("{ orders { nodes { id } ... @defer { totalCount } } }", "nodes")]
    [InlineData("{ orderPages { items { id } ... @defer { totalCount } } }", "items")]
    [InlineData("query($later: Boolean!) { orders { nodes { id } ... @defer(if: $later) { total: totalCount totalCountCapped } } }", "nodes")]
    public async Task The_page_comes_before_its_deferred_count(string query, string rows)
    {
        var runner = new GatedRunner();
        var executor = await CreateAsync(runner);
        var request = OperationRequestBuilder.New().SetDocument(query);

        if (query.Contains("$later"))
        {
            request.SetVariableValues(new Dictionary<string, object?> { ["later"] = true });
        }

        await using var result = await executor.ExecuteAsync(request.Build()).WaitAsync(TimeSpan.FromSeconds(30));
        await using var parts = Assert.IsAssignableFrom<IResponseStream>(result).ReadResultsAsync().GetAsyncEnumerator();

        Assert.True(await parts.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)));
        var first = parts.Current.ToJson();
        runner.Gate.SetResult();
        var rest = new StringBuilder();

        while (await parts.MoveNextAsync())
        {
            rest.AppendLine(parts.Current.ToJson());
        }

        Assert.Contains($"\"{rows}\"", first);
        Assert.DoesNotContain("\"totalCount\"", first);
        Assert.DoesNotContain("\"total\"", first);
        Assert.Matches("\"total(Count)?\": 5", rest.ToString());
        Assert.Equal(2, runner.Statements.Count);
        Assert.Equal("SELECT count(*) FROM \"orders\"", runner.Statements[1]);
    }

    [Fact]
    public async Task A_deferred_count_says_whether_it_was_capped()
    {
        var runner = new GatedRunner();
        var executor = await CreateAsync(runner, o => o.MaxTotalCount = 3);

        var (_, rest) = await PartsAsync(executor, "{ orders { nodes { id } ... @defer { totalCount totalCountCapped } } }", runner);

        Assert.Contains("\"totalCount\": 3", rest);
        Assert.Contains("\"totalCountCapped\": true", rest);
        // One count for both fields.
        Assert.Equal(2, runner.Statements.Count);
    }

    [Fact]
    public async Task A_deferred_count_is_not_read_with_the_page_in_one_statement()
    {
        var runner = new GatedRunner();

        var (first, _) = await PartsAsync(await CreateAsync(runner), "{ windowed { items { id } ... @defer { totalCount } } }", runner);

        Assert.Contains("\"items\"", first);
        Assert.DoesNotContain(runner.Statements, s => s.Contains("OVER ()"));
        Assert.Equal(2, runner.Statements.Count);
    }

    [Theory]
    [InlineData("{ orders { nodes { id } totalCount ... @defer { totalCount } } }")]
    [InlineData("{ orders { nodes { id } ... @defer(if: false) { totalCount } } }")]
    public async Task A_count_that_is_not_deferred_is_part_of_the_page(string query)
    {
        var runner = new GatedRunner();
        runner.Gate.SetResult();
        var executor = await CreateAsync(runner);

        var result = await executor.ExecuteAsync(query);

        Assert.Contains("\"totalCount\": 5", Assert.IsAssignableFrom<OperationResult>(result).ToJson());
    }

    [Theory]
    [InlineData("{ eager { nodes { id } ... @defer { totalCount } } }", true)]
    [InlineData("{ orders { nodes { id } ... @defer { totalCount } } }", false)]
    public async Task The_server_can_have_the_count_read_with_the_page(string query, bool perField)
    {
        var runner = new GatedRunner();
        var executor = await CreateAsync(runner, perField ? null : o => o.DeferTotalCount = false);

        var pending = executor.ExecuteAsync(query);

        // The page waits for its count.
        Assert.NotSame(pending, await Task.WhenAny(pending, Task.Delay(500)));
        runner.Gate.SetResult();

        await using var result = await pending.WaitAsync(TimeSpan.FromSeconds(30));
        var json = new StringBuilder();

        await foreach (var part in Assert.IsAssignableFrom<IResponseStream>(result).ReadResultsAsync())
        {
            json.AppendLine(part.ToJson());
        }

        Assert.Contains("\"totalCount\": 5", json.ToString());
    }

    [Fact]
    public async Task Without_the_call_there_is_no_defer()
    {
        var runner = new GatedRunner();
        var executor = await CreateAsync(runner, defer: false);

        var json = (await executor.ExecuteAsync("{ orders { nodes { id } ... @defer { totalCount } } }")).ToJson();

        Assert.Contains("errors", json);
        Assert.Empty(runner.Statements);
    }

    [Fact]
    public async Task Defer_that_Hot_Chocolate_turned_on_alone_still_counts()
    {
        var runner = new GatedRunner();
        runner.Gate.SetResult();
        var executor = await CreateAsync(runner, defer: false, schema: b => b.ModifyOptions(o => o.EnableDefer = true));

        var (first, rest) = await PartsAsync(executor, "{ orders { nodes { id } ... @defer { totalCount } } }", runner);

        // The count was there before the first part left, which then carries both.
        Assert.Contains("\"totalCount\": 5", first + rest);
    }

    [Fact]
    public async Task A_deferred_aggregation_does_not_hold_the_list_back()
    {
        var runner = new GatedRunner(sql => sql.Contains("count(*)"));

        var (first, rest) = await PartsAsync(await CreateAsync(runner), "{ orderList { id } ... @defer { orderStats { count } } }", runner);

        Assert.Contains("\"orderList\"", first);
        Assert.DoesNotContain("\"orderStats\"", first);
        Assert.Contains("\"count\": 2", rest);
    }

    [Fact]
    public async Task A_deferred_relation_is_loaded_in_one_batch_after_its_parents()
    {
        var runner = new GatedRunner(sql => sql.Contains("FROM \"customers\""));

        var (first, rest) = await PartsAsync(await CreateAsync(runner), "{ orderList { id ... @defer { customer { name } } } }", runner);

        Assert.Contains("\"orderList\"", first);
        Assert.DoesNotContain("Ann", first);
        Assert.Contains("Ann", rest);
        Assert.Contains("Bob", rest);
        Assert.Single(runner.Statements, s => s.Contains("FROM \"customers\""));
    }

    [Fact]
    public async Task The_statistics_of_the_whole_request_come_with_the_last_part()
    {
        var runner = new GatedRunner();

        var (first, rest) = await PartsAsync(
            await CreateAsync(runner, o => o.IncludeStatisticsInExtensions = true, b => b.AddAthenaStatistics()),
            "{ orders { nodes { id } ... @defer { totalCount } } }",
            runner);

        Assert.DoesNotContain("\"athena\"", first);
        Assert.Matches("(?s)\"athena\".*\"queries\": 2", rest);
    }

    [Fact]
    public async Task Over_http_the_parts_come_as_a_multipart_response_with_the_statistics()
    {
        var runner = new GatedRunner();
        runner.Gate.SetResult();
        var builder = WebApplication.CreateBuilder();

        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IAthenaQueryRunner>(runner);
        builder.Services.AddAthenaGateway(o => o.IncludeStatisticsInExtensions = true);
        builder.Services
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaDefer()
            .AddAthenaStatistics();

        await using var app = builder.Build();
        app.MapGraphQL();
        await app.StartAsync();

        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
            {
                Content = JsonContent.Create(new { query = "{ orders { nodes { id } ... @defer { totalCount } } }" })
            };
            request.Headers.Add("Accept", "multipart/mixed");

            using var response = await http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(response.IsSuccessStatusCode, body);
            Assert.StartsWith("multipart/mixed", response.Content.Headers.ContentType!.ToString());
            Assert.Contains("\"totalCount\":5", body);
            Assert.Contains("\"athena\"", body);
            Assert.DoesNotContain("\"errors\"", body);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task A_refused_count_is_an_error_of_the_deferred_part()
    {
        var runner = new GatedRunner();

        var (first, rest) = await PartsAsync(
            await CreateAsync(runner, o => o.MaxQueriesPerRequest = 1),
            "{ orders { nodes { id } ... @defer { totalCount } } }",
            runner);

        Assert.Contains("\"nodes\"", first);
        Assert.DoesNotContain("errors", first);
        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, rest);
    }
}

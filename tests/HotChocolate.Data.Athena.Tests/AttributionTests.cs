using System.Diagnostics;
using System.Security.Claims;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-23: who asked, in a comment at the start of the SQL, for CloudTrail and the history of queries.
public class AttributionTests
{
    // ---- the comment

    [Fact]
    public void The_comment_names_what_was_asked_to_be_named()
    {
        var comment = AthenaAttributionComment.Create(
            AthenaAttribution.Application | AthenaAttribution.Operation | AthenaAttribution.Field | AthenaAttribution.Principal | AthenaAttribution.User | AthenaAttribution.TraceId,
            application: "shop-api",
            operation: "GetOrders",
            field: "Query.orders",
            principal: "tenant-a",
            user: "alice",
            traceId: "0af7651916cd43dd8448eb211c80319c");

        Assert.Equal(
            "/* athena-gateway app=shop-api op=GetOrders field=Query.orders principal=tenant-a user=alice trace=0af7651916cd43dd8448eb211c80319c */",
            comment);
    }

    [Fact]
    public void Only_the_chosen_parts_are_written()
    {
        var comment = AthenaAttributionComment.Create(
            AthenaAttribution.Operation | AthenaAttribution.Field,
            application: "shop-api",
            operation: "GetOrders",
            field: "Query.orders",
            principal: "tenant-a",
            user: "alice",
            traceId: "abc");

        Assert.Equal("/* athena-gateway op=GetOrders field=Query.orders */", comment);
    }

    [Fact]
    public void Nothing_is_written_when_nothing_is_chosen_or_known()
    {
        Assert.Null(AthenaAttributionComment.Create(AthenaAttribution.None, "app", "op", "field", "p", "u", "t"));
        Assert.Null(AthenaAttributionComment.Create(AthenaAttribution.Operation | AthenaAttribution.User, null, null, "field", null, null, null));
    }

    [Theory]
    [InlineData("a */ DROP TABLE x; /* b", "a____DROP_TABLE_x_____b")]
    [InlineData("two\nlines\r\nhere", "two_lines__here")]
    [InlineData("it's \"quoted\" ? ;", "it_s__quoted_____")]
    [InlineData("kyiv@example.com", "kyiv@example.com")]
    public void What_a_client_can_choose_cannot_end_the_comment_or_start_a_statement(string operation, string expected)
    {
        var comment = AthenaAttributionComment.Create(AthenaAttribution.Operation, null, operation, null, null, null, null)!;

        Assert.Equal($"/* athena-gateway op={expected} */", comment);
        Assert.Equal(comment.Length - 2, comment.IndexOf("*/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_long_value_is_cut()
    {
        var comment = AthenaAttributionComment.Create(AthenaAttribution.Operation, null, new string('x', 500), null, null, null, null)!;

        Assert.Equal($"/* athena-gateway op={new string('x', AthenaAttributionComment.MaxValueLength)} */", comment);
    }

    // ---- the runner

    [Fact]
    public async Task The_comment_goes_in_front_of_the_query_Athena_gets()
    {
        var (runner, starts) = Runner();

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Attribution = "/* athena-gateway op=A */" });

        Assert.Equal("/* athena-gateway op=A */ SELECT 1", Assert.Single(starts).QueryString);
    }

    [Fact]
    public async Task Without_a_comment_the_query_is_sent_as_it_is()
    {
        var (runner, starts) = Runner();

        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal("SELECT 1", Assert.Single(starts).QueryString);
    }

    [Fact]
    public async Task The_comment_counts_against_the_length_Athena_accepts()
    {
        var (runner, _) = Runner(new AthenaOptions { MaxQueryLength = 30 });
        var statement = new AthenaStatement("SELECT 1 FROM t WHERE x = 1", []) { Attribution = "/* athena-gateway op=A */" };

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync(statement));

        Assert.Equal(AthenaErrorCodes.QueryTooLarge, exception.Errors[0].Code);
    }

    [Fact]
    public async Task A_comment_that_differs_does_not_split_the_cache_or_the_runs_in_flight()
    {
        var fake = new FakeRunner { ResultSet = new AthenaResultSet(["id"], [["1"]]) };
        var cache = new CachingAthenaQueryRunner(fake, Options.Create(new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) }));

        await cache.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Attribution = "/* athena-gateway user=alice trace=1 */" });
        await cache.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Attribution = "/* athena-gateway user=bob trace=2 */" });

        Assert.Single(fake.Statements);
    }

    // ---- the gateway

    [Fact]
    public async Task The_gateway_names_the_operation_and_the_field()
    {
        var runner = await RunAsync(
            "query GetLogs { logs { id } }",
            o =>
            {
                o.Attribution = AthenaAttribution.Application | AthenaAttribution.Operation | AthenaAttribution.Field;
                o.AttributionApplication = "shop-api";
            });

        Assert.Equal("/* athena-gateway app=shop-api op=GetLogs field=Query.logs */", runner.LastStatement!.Attribution);
        Assert.DoesNotContain("athena-gateway", runner.LastStatement.Sql);
    }

    [Fact]
    public async Task The_user_the_principal_and_the_trace_come_from_the_request()
    {
        using var activity = new Activity("test").SetIdFormat(ActivityIdFormat.W3C).Start();

        var runner = await RunAsync(
            "{ logs { id } }",
            o => o.Attribution = AthenaAttribution.Principal | AthenaAttribution.User | AthenaAttribution.TraceId,
            user: new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "test")),
            principal: "tenant-a");

        Assert.Equal(
            $"/* athena-gateway principal=tenant-a user=alice trace={activity.TraceId} */",
            runner.LastStatement!.Attribution);
    }

    [Fact]
    public async Task By_default_nothing_is_written()
    {
        var runner = await RunAsync("{ logs { id } }", _ => { });

        Assert.Null(runner.LastStatement!.Attribution);
        Assert.Equal(AthenaAttribution.None, new AthenaOptions().Attribution);
        Assert.Null(new AthenaSettings().Attribution);
    }

    [Fact]
    public async Task A_field_may_name_more_than_the_rest()
    {
        var runner = await RunAsync("query Q { precise { id } }", _ => { });

        Assert.Equal("/* athena-gateway op=Q field=Query.precise */", runner.LastStatement!.Attribution);
    }

    // ---- support

    private static (AthenaQueryRunner Runner, List<StartQueryExecutionRequest> Starts) Runner(AthenaOptions? options = null)
    {
        var athena = Substitute.For<IAmazonAthena>();
        var starts = new List<StartQueryExecutionRequest>();

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                starts.Add(call.Arg<StartQueryExecutionRequest>());
                return new StartQueryExecutionResponse { QueryExecutionId = "q-1" };
            });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution { Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED } }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());

        var configured = options ?? new AthenaOptions();
        configured.PollInterval = TimeSpan.FromMilliseconds(1);
        configured.MaxPollInterval = TimeSpan.FromMilliseconds(2);

        return (new AthenaQueryRunner(athena, Options.Create(configured), NullLogger<AthenaQueryRunner>.Instance), starts);
    }

    private static async Task<FakeRunner> RunAsync(
        string query,
        Action<AthenaOptions> configure,
        ClaimsPrincipal? user = null,
        string? principal = null)
    {
        var runner = new FakeRunner();
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            runner,
            configure,
            builder =>
            {
                if (principal is not null)
                {
                    builder.Services.AddAthenaPrincipal(_ => principal);
                }
            });

        var request = OperationRequestBuilder.New().SetDocument(query);

        if (user is not null)
        {
            request.SetGlobalState("ClaimsPrincipal", user);
        }

        await executor.ExecuteAsync(request.Build());

        return runner;
    }

    public class Query
    {
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");

        [AthenaSettings(Attribution = AthenaAttribution.Operation | AthenaAttribution.Field)]
        public IExecutable<Log> GetPrecise(IResolverContext context) => context.AthenaQuery<Log>("logs");
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;
    }
}

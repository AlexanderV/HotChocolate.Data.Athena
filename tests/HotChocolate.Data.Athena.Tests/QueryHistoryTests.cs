using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-16: the recent queries of a workgroup and the statistics of the stages of a query.
public class QueryHistoryTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly List<ListQueryExecutionsRequest> _lists = [];
    private readonly List<BatchGetQueryExecutionRequest> _batches = [];

    public QueryHistoryTests()
    {
        _athena.ListQueryExecutionsAsync(Arg.Any<ListQueryExecutionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _lists.Add(call.Arg<ListQueryExecutionsRequest>());
                return new ListQueryExecutionsResponse { QueryExecutionIds = ["q-1", "q-2"], NextToken = "next" };
            });
        _athena.BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<BatchGetQueryExecutionRequest>();
                _batches.Add(request);
                return new BatchGetQueryExecutionResponse
                {
                    QueryExecutions = [.. request.QueryExecutionIds.Select(Execution)],
                    UnprocessedQueryExecutionIds = []
                };
            });
    }

    [Fact]
    public async Task The_recent_queries_come_with_their_state_and_statistics()
    {
        var page = await Runner().ListAsync(new AthenaHistoryQuery(), principal: null);

        Assert.Equal(["q-1", "q-2"], page.Entries.Select(e => e.QueryExecutionId));
        Assert.Equal("next", page.NextToken);

        var first = page.Entries[0];
        Assert.Equal(AthenaJobStatus.Succeeded, first.State.Status);
        Assert.Equal(2048, first.State.Statistics!.DataScannedInBytes);
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero), first.Submitted);
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 10, 0, 5, TimeSpan.Zero), first.Completed);
        Assert.Equal("analytics", first.WorkGroup);
        Assert.Equal(AthenaJobStatus.Failed, page.Entries[1].State.Status);
        Assert.NotNull(page.Entries[1].State.ErrorCode);
    }

    [Fact]
    public async Task The_text_of_the_statements_stays_out_unless_it_is_asked_for()
    {
        var without = await Runner().ListAsync(new AthenaHistoryQuery(), principal: null);
        var with = await Runner().ListAsync(new AthenaHistoryQuery { IncludeStatements = true }, principal: null);

        Assert.All(without.Entries, e => Assert.Null(e.Statement));
        Assert.Equal("SELECT 1 /* q-1 */", with.Entries[0].Statement);
    }

    [Fact]
    public async Task The_workgroup_of_the_options_is_the_default_and_a_query_may_name_another()
    {
        var runner = Runner(new AthenaOptions { WorkGroup = "primary" });

        await runner.ListAsync(new AthenaHistoryQuery(), principal: null);
        await runner.ListAsync(new AthenaHistoryQuery { WorkGroup = "reports" }, principal: null);

        Assert.Equal(["primary", "reports"], _lists.Select(l => l.WorkGroup));
    }

    [Fact]
    public async Task The_page_size_and_the_token_are_sent_and_the_ids_are_asked_for_in_one_call()
    {
        await Runner().ListAsync(new AthenaHistoryQuery { MaxResults = 20, PageToken = "t-1" }, principal: null);

        Assert.Equal(20, Assert.Single(_lists).MaxResults);
        Assert.Equal("t-1", _lists[0].NextToken);
        Assert.Equal(["q-1", "q-2"], Assert.Single(_batches).QueryExecutionIds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public async Task A_page_has_one_to_fifty_entries(int size)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Runner().ListAsync(new AthenaHistoryQuery { MaxResults = size }, principal: null));
    }

    [Fact]
    public async Task A_workgroup_without_queries_asks_for_nothing_more()
    {
        _athena.ListQueryExecutionsAsync(Arg.Any<ListQueryExecutionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListQueryExecutionsResponse { QueryExecutionIds = [] });

        var page = await Runner().ListAsync(new AthenaHistoryQuery(), principal: null);

        Assert.Empty(page.Entries);
        Assert.Null(page.NextToken);
        Assert.Empty(_batches);
    }

    [Fact]
    public async Task A_query_Athena_did_not_describe_is_named_and_the_rest_come_through()
    {
        _athena.BatchGetQueryExecutionAsync(Arg.Any<BatchGetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new BatchGetQueryExecutionResponse
            {
                QueryExecutions = [Execution("q-1")],
                UnprocessedQueryExecutionIds = [new UnprocessedQueryExecutionId { QueryExecutionId = "q-2", ErrorCode = "INTERNAL_FAILURE" }]
            });

        var page = await Runner().ListAsync(new AthenaHistoryQuery(), principal: null);

        Assert.Equal(["q-1"], page.Entries.Select(e => e.QueryExecutionId));
        Assert.Equal(["q-2"], page.Unavailable);
    }

    [Fact]
    public async Task The_client_of_the_principal_is_used()
    {
        var own = Substitute.For<IAmazonAthena>();
        own.ListQueryExecutionsAsync(Arg.Any<ListQueryExecutionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListQueryExecutionsResponse { QueryExecutionIds = [] });
        var runner = new AthenaQueryRunner(_athena, Options.Create(new AthenaOptions()), NullLogger<AthenaQueryRunner>.Instance, new Factory(own));

        await runner.ListAsync(new AthenaHistoryQuery(), principal: "tenant-a");

        await own.Received(1).ListQueryExecutionsAsync(Arg.Any<ListQueryExecutionsRequest>(), Arg.Any<CancellationToken>());
        await _athena.DidNotReceive().ListQueryExecutionsAsync(Arg.Any<ListQueryExecutionsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refusal_of_Athena_becomes_an_error_of_the_gateway()
    {
        _athena.ListQueryExecutionsAsync(Arg.Any<ListQueryExecutionsRequest>(), Arg.Any<CancellationToken>())
            .Returns<ListQueryExecutionsResponse>(_ => throw new AmazonAthenaException("not authorized to perform athena:ListQueryExecutions"));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ListAsync(new AthenaHistoryQuery(), principal: null));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Errors[0].Code);
        Assert.DoesNotContain("ListQueryExecutions", exception.Errors[0].Message);
    }

    // ---- the statistics of the stages

    [Fact]
    public async Task The_statistics_of_the_stages_are_read_as_a_tree()
    {
        _athena.GetQueryRuntimeStatisticsAsync(Arg.Any<GetQueryRuntimeStatisticsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryRuntimeStatisticsResponse
            {
                QueryRuntimeStatistics = new QueryRuntimeStatistics
                {
                    Timeline = new QueryRuntimeStatisticsTimeline
                    {
                        QueryQueueTimeInMillis = 10,
                        QueryPlanningTimeInMillis = 20,
                        EngineExecutionTimeInMillis = 300,
                        ServiceProcessingTimeInMillis = 40,
                        ServicePreProcessingTimeInMillis = 50,
                        TotalExecutionTimeInMillis = 420
                    },
                    Rows = new QueryRuntimeStatisticsRows { InputRows = 1000, InputBytes = 5000, OutputRows = 10, OutputBytes = 100 },
                    OutputStage = new QueryStage
                    {
                        StageId = 1,
                        State = "FINISHED",
                        InputRows = 10,
                        OutputRows = 10,
                        ExecutionTime = 120,
                        QueryStagePlan = new QueryStagePlanNode
                        {
                            Name = "Output",
                            Identifier = "[a]",
                            Children = [new QueryStagePlanNode { Name = "RemoteSource", RemoteSources = ["2"] }]
                        },
                        SubStages =
                        [
                            new QueryStage { StageId = 2, State = "FINISHED", InputRows = 1000, InputBytes = 5000, ExecutionTime = 250 }
                        ]
                    }
                }
            });

        var statistics = await Runner().GetRuntimeStatisticsAsync("q-1", principal: null);

        Assert.Equal(TimeSpan.FromMilliseconds(10), statistics.Timeline!.QueueTime);
        Assert.Equal(TimeSpan.FromMilliseconds(20), statistics.Timeline.PlanningTime);
        Assert.Equal(TimeSpan.FromMilliseconds(300), statistics.Timeline.EngineExecutionTime);
        Assert.Equal(TimeSpan.FromMilliseconds(420), statistics.Timeline.TotalExecutionTime);
        Assert.Equal(1000, statistics.Rows!.InputRows);
        Assert.Equal(100, statistics.Rows.OutputBytes);

        var output = statistics.OutputStage!;
        Assert.Equal(1, output.StageId);
        Assert.Equal("FINISHED", output.State);
        Assert.Equal(TimeSpan.FromMilliseconds(120), output.ExecutionTime);
        Assert.Equal("Output", output.Plan!.Name);
        Assert.Equal("RemoteSource", Assert.Single(output.Plan.Children).Name);
        Assert.Equal(["2"], output.Plan.Children[0].RemoteSources);

        var source = Assert.Single(output.SubStages);
        Assert.Equal(2, source.StageId);
        Assert.Equal(5000, source.InputBytes);
        Assert.Empty(source.SubStages);
        Assert.Null(source.Plan);
    }

    [Fact]
    public async Task What_Athena_does_not_send_stays_empty()
    {
        _athena.GetQueryRuntimeStatisticsAsync(Arg.Any<GetQueryRuntimeStatisticsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryRuntimeStatisticsResponse { QueryRuntimeStatistics = new QueryRuntimeStatistics() });

        var statistics = await Runner().GetRuntimeStatisticsAsync("q-1", principal: null);

        Assert.Null(statistics.Timeline);
        Assert.Null(statistics.Rows);
        Assert.Null(statistics.OutputStage);
    }

    [Fact]
    public async Task A_query_without_statistics_has_its_own_error()
    {
        _athena.GetQueryRuntimeStatisticsAsync(Arg.Any<GetQueryRuntimeStatisticsRequest>(), Arg.Any<CancellationToken>())
            .Returns<GetQueryRuntimeStatisticsResponse>(_ => throw new InvalidRequestException("Query has not finished"));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().GetRuntimeStatisticsAsync("q-1", principal: null));

        Assert.Equal(AthenaErrorCodes.RuntimeStatisticsUnavailable, exception.Errors[0].Code);
        Assert.Equal("q-1", exception.Errors[0].Extensions!["queryExecutionId"]);
    }

    [Fact]
    public async Task The_query_is_named_in_the_request()
    {
        GetQueryRuntimeStatisticsRequest? sent = null;
        _athena.GetQueryRuntimeStatisticsAsync(Arg.Any<GetQueryRuntimeStatisticsRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sent = call.Arg<GetQueryRuntimeStatisticsRequest>();
                return new GetQueryRuntimeStatisticsResponse { QueryRuntimeStatistics = new QueryRuntimeStatistics() };
            });

        await Runner().GetRuntimeStatisticsAsync("q-77", principal: null);

        Assert.Equal("q-77", sent!.QueryExecutionId);
    }

    // ---- the service of the host

    [Fact]
    public async Task The_service_is_registered_with_the_gateway()
    {
        var services = new ServiceCollection()
            .AddSingleton(_athena)
            .AddAthenaGateway(o => o.WorkGroup = "analytics");
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var page = await scope.ServiceProvider.GetRequiredService<IAthenaHistory>().ListAsync();

        Assert.Equal(2, page.Entries.Count);
        Assert.Equal("analytics", _lists[0].WorkGroup);
    }

    // ---- support

    private AthenaQueryRunner Runner(AthenaOptions? options = null)
        => new(_athena, Options.Create(options ?? new AthenaOptions()), NullLogger<AthenaQueryRunner>.Instance);

    private static QueryExecution Execution(string id)
        => new()
        {
            QueryExecutionId = id,
            Query = $"SELECT 1 /* {id} */",
            WorkGroup = "analytics",
            StatementType = StatementType.DML,
            Status = id == "q-1"
                ? new QueryExecutionStatus
                {
                    State = QueryExecutionState.SUCCEEDED,
                    SubmissionDateTime = new DateTime(2026, 11, 24, 10, 0, 0, DateTimeKind.Utc),
                    CompletionDateTime = new DateTime(2026, 11, 24, 10, 0, 5, DateTimeKind.Utc)
                }
                : new QueryExecutionStatus
                {
                    State = QueryExecutionState.FAILED,
                    StateChangeReason = "SYNTAX_ERROR: line 1",
                    AthenaError = new AthenaError { ErrorCategory = 2, ErrorType = 1 }
                },
            Statistics = new QueryExecutionStatistics { DataScannedInBytes = 2048 }
        };

    private sealed class Factory(IAmazonAthena client) : IAthenaClientFactory
    {
        public IAmazonAthena CreateClient(string principal) => client;
    }
}

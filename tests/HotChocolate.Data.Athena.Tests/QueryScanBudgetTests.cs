using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// COST-11
public class QueryScanBudgetTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();

    private readonly AthenaOptions _options = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(1)
    };

    public QueryScanBudgetTests()
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
    }

    [Fact]
    public async Task A_running_query_that_has_scanned_too_much_is_stopped()
    {
        _options.MaxScannedBytesPerQuery = 1000;
        Polls((QueryExecutionState.RUNNING, 0), (QueryExecutionState.RUNNING, 600), (QueryExecutionState.RUNNING, 1001), (QueryExecutionState.SUCCEEDED, 5000));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"));
        var error = exception.Errors[0];

        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, error.Code);
        Assert.Equal("The Athena query was stopped: it has scanned 1001 bytes, its budget is 1000 bytes.", error.Message);
        Assert.Equal("q-1", error.Extensions!["queryExecutionId"]);
        Assert.Equal(1001L, error.Extensions["dataScannedInBytes"]);

        await _athena.Received(1).StopQueryExecutionAsync(
            Arg.Is<StopQueryExecutionRequest>(r => r.QueryExecutionId == "q-1"),
            Arg.Any<CancellationToken>());
        await _athena.Received(3).GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
        await _athena.DidNotReceive().GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_query_within_its_budget_runs_to_its_end()
    {
        _options.MaxScannedBytesPerQuery = 1000;
        Polls((QueryExecutionState.RUNNING, 0), (QueryExecutionState.RUNNING, 1000), (QueryExecutionState.SUCCEEDED, 1000));

        var result = await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal(1000, result.Statistics!.DataScannedInBytes);
        await _athena.DidNotReceive().StopQueryExecutionAsync(Arg.Any<StopQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    // The data is scanned and paid for: throwing the result away would only add a second scan.
    [Fact]
    public async Task A_query_that_finished_beyond_its_budget_keeps_its_result()
    {
        _options.MaxScannedBytesPerQuery = 1000;
        Polls((QueryExecutionState.RUNNING, 10), (QueryExecutionState.SUCCEEDED, 5000));

        var result = await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal(5000, result.Statistics!.DataScannedInBytes);
    }

    [Fact]
    public async Task Without_a_budget_nothing_is_stopped()
    {
        Polls((QueryExecutionState.RUNNING, long.MaxValue / 2), (QueryExecutionState.SUCCEEDED, long.MaxValue / 2));

        await Runner().ExecuteAsync("SELECT 1");

        await _athena.DidNotReceive().StopQueryExecutionAsync(Arg.Any<StopQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_budget_of_the_statement_replaces_the_one_of_the_gateway()
    {
        _options.MaxScannedBytesPerQuery = 1000;
        Polls((QueryExecutionState.RUNNING, 2000), (QueryExecutionState.SUCCEEDED, 2000));

        await Runner().ExecuteAsync(new AthenaStatement("SELECT 1", []) { MaxScannedBytes = 5000 });

        Polls((QueryExecutionState.RUNNING, 200), (QueryExecutionState.SUCCEEDED, 200));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => Runner().ExecuteAsync(new AthenaStatement("SELECT 1", []) { MaxScannedBytes = 100 }));

        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, exception.Errors[0].Code);
    }

    // ---- what the statement is given

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(500L, null, 500L)]
    [InlineData(null, 800L, 800L)]
    [InlineData(500L, 800L, 500L)]
    [InlineData(900L, 800L, 800L)]
    public async Task A_query_may_scan_the_smaller_of_its_own_budget_and_what_the_request_has_left(long? perQuery, long? perRequest, long? expected)
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id"], [["e-1"]]) };

        await TestGateway.ExecuteAsync<Query>("{ events { id } }", runner, o =>
        {
            o.MaxScannedBytesPerQuery = perQuery;
            o.MaxScannedBytesPerRequest = perRequest;
        });

        Assert.Equal(expected, runner.LastStatement!.MaxScannedBytes);
    }

    [Fact]
    public async Task What_the_request_has_left_shrinks_with_every_query()
    {
        var budgets = new List<long?>();
        var runner = Substitute.For<IAthenaQueryRunner>();

        runner.ExecuteAsync(Arg.Any<AthenaStatement>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                budgets.Add(call.Arg<AthenaStatement>().MaxScannedBytes);
                return new AthenaResultSet(["id"], [["e-1"]], new AthenaQueryStatistics("q", 300, default, default, default, false));
            });

        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton(runner)
            .AddAthenaGateway(o => o.MaxScannedBytesPerRequest = 1000)
            .AddGraphQLServer()
            .AddQueryType<Query>());

        await executor.ExecuteAsync("{ first: slowEvents { id } }");
        var json = (await executor.ExecuteAsync("{ a: serial { first { id } second { id } } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal([1000L, 1000L, 700L], budgets);
    }

    [Fact]
    public async Task What_a_stopped_query_has_scanned_counts_against_the_request()
    {
        var runner = Substitute.For<IAthenaQueryRunner>();
        var calls = 0;

        runner.ExecuteAsync(Arg.Any<AthenaStatement>(), Arg.Any<CancellationToken>())
            .Returns<AthenaResultSet>(_ => ++calls == 1
                ? throw new GraphQLException(ErrorBuilder.New()
                    .SetMessage("stopped")
                    .SetCode(AthenaErrorCodes.ScanBudgetExceeded)
                    .SetExtension("dataScannedInBytes", 1200L)
                    .Build())
                : new AthenaResultSet(["id"], [["e-1"]]));

        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton(runner)
            .AddAthenaGateway(o => o.MaxScannedBytesPerRequest = 1000)
            .AddGraphQLServer()
            .AddQueryType<Query>());

        var json = (await executor.ExecuteAsync("{ a: serial { first { id } second { id } } }")).ToJson();

        // The second query does not start: the request has spent its budget on the stopped one.
        Assert.Contains("The request has scanned 1200 bytes, its budget is 1000 bytes.", json);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task The_budget_can_differ_per_entity()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id"], [["e-1"]]) };

        await TestGateway.ExecuteAsync<Query>("{ logs { id } }", runner, o => o.MaxScannedBytesPerQuery = 500);
        Assert.Equal(1_000_000, runner.LastStatement!.MaxScannedBytes);

        // An entity can lift the budget of a query, but not the budget of the whole request.
        await TestGateway.ExecuteAsync<Query>("{ unlimited { id } }", runner, o => o.MaxScannedBytesPerQuery = 500);
        Assert.Equal(new AthenaOptions().MaxScannedBytesPerRequest, runner.LastStatement!.MaxScannedBytes);

        await TestGateway.ExecuteAsync<Query>("{ unlimited { id } }", runner, o =>
        {
            o.MaxScannedBytesPerQuery = 500;
            o.MaxScannedBytesPerRequest = null;
        });
        Assert.Null(runner.LastStatement!.MaxScannedBytes);
    }

    private AthenaQueryRunner Runner() => new(_athena, Options.Create(_options));

    private void Polls(params (QueryExecutionState State, long Scanned)[] polls)
    {
        var responses = polls
            .Select(poll => new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus { State = poll.State },
                    Statistics = new QueryExecutionStatistics { DataScannedInBytes = poll.Scanned }
                }
            })
            .ToArray();

        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(responses[0], responses[1..]);
    }

    public class Query
    {
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        public IExecutable<Event> GetSlowEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");

        public IExecutable<Unlimited> GetUnlimited(IResolverContext context) => context.AthenaQuery<Unlimited>("unlimited");

        public Serial GetSerial() => new();
    }

    // The second field starts after the first one has finished.
    public class Serial
    {
        public async Task<List<Event>> GetFirst(IResolverContext context, CancellationToken ct)
        {
            try
            {
                return await context.AthenaQuery<Event>("events").ToListAsync(ct);
            }
            finally
            {
                FirstDone.TrySetResult();
            }
        }

        public async Task<List<Event>> GetSecond([Parent] Serial parent, IResolverContext context, CancellationToken ct)
        {
            await parent.FirstDone.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return await context.AthenaQuery<Event>("events").ToListAsync(ct);
        }

        internal TaskCompletionSource FirstDone { get; } = new();
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }

    [AthenaSettings(MaxScannedBytesPerQuery = 1_000_000)]
    public class Log
    {
        public string Id { get; set; } = string.Empty;
    }

    [AthenaSettings(MaxScannedBytesPerQuery = long.MaxValue)]
    public class Unlimited
    {
        public string Id { get; set; } = string.Empty;
    }
}

using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// COST-16: the real runner against a substituted client of Athena.
public class ResultSizeTests
{
    // 1000 characters: 2000 bytes as a .NET string.
    private static readonly string s_large = new('x', 1000);

    private readonly AuditTests.Recorder _recorder = new();

    [Fact]
    public async Task A_result_over_the_limit_is_refused_and_its_later_pages_are_not_read()
    {
        var athena = Athena(scanned: 5000);
        var executor = await CreateAsync(athena, o => o.MaxResultBytes = 3000);

        var json = await RunAsync(executor, "{ events { id body } }");

        Assert.Contains(AthenaErrorCodes.ResultTooLarge, json);
        Assert.Contains("larger than the 3000 bytes", json);
        Assert.DoesNotContain(s_large, json);
        await athena.Received(1).GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_result_within_the_limit_is_read_to_its_end()
    {
        var athena = Athena(scanned: 5000);
        var executor = await CreateAsync(athena, o => o.MaxResultBytes = 10_000);

        var json = await RunAsync(executor, "{ events { id body } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Contains("\"e-3\"", json);
        await athena.Received(2).GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_default_limit_lets_ordinary_results_through()
    {
        var athena = Athena(scanned: 5000);
        var executor = await CreateAsync(athena);

        Assert.False((await RunAsync(executor, "{ events { id body } }")).Contains("errors"));
        Assert.Equal(100 * 1024 * 1024, new AthenaOptions().MaxResultBytes);
    }

    // The query ran: what it scanned is paid for, and the next query of the request has less budget left.
    [Fact]
    public async Task What_the_query_scanned_counts_against_the_budget_of_the_request()
    {
        var athena = Athena(scanned: 5000);
        var executor = await CreateAsync(athena, o =>
        {
            o.MaxResultBytes = 3000;
            o.MaxScannedBytesPerRequest = 4000;
        });

        var json = await RunAsync(executor, "mutation { a: read { id body } b: read { id body } }");

        Assert.Contains(AthenaErrorCodes.ResultTooLarge, json);
        Assert.Contains(AthenaErrorCodes.ScanBudgetExceeded, json);
        await athena.Received(1).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());

        var entry = _recorder.All()[0];

        Assert.Equal(AthenaAuditOutcome.Failed, entry.Outcome);
        Assert.Equal(AthenaErrorCodes.ResultTooLarge, entry.ErrorCode);
        Assert.Equal(5000, entry.DataScannedInBytes);
        Assert.Equal("q-real", entry.QueryExecutionId);
    }

    [Fact]
    public async Task A_field_raises_the_limit_and_lifts_it()
    {
        var athena = Athena(scanned: 5000);
        var executor = await CreateAsync(athena, o => o.MaxResultBytes = 3000);

        Assert.False((await RunAsync(executor, "{ roomy { id body } }")).Contains("errors"));
        Assert.False((await RunAsync(executor, "{ unlimited { id body } }")).Contains("errors"));
    }

    [Fact]
    public async Task A_field_lowers_the_limit()
    {
        var athena = Athena(scanned: 5000);
        var executor = await CreateAsync(athena);

        Assert.Contains(AthenaErrorCodes.ResultTooLarge, await RunAsync(executor, "{ tight { id body } }"));
    }

    [Fact]
    public async Task Callers_with_different_limits_do_not_share_a_result()
    {
        var athena = Athena(scanned: 5000);
        var executor = await CreateAsync(athena, o =>
        {
            o.MaxResultBytes = 3000;
            o.CacheDuration = TimeSpan.FromMinutes(1);
        });

        Assert.False((await RunAsync(executor, "{ roomy { id body } }")).Contains("errors"));
        Assert.Contains(AthenaErrorCodes.ResultTooLarge, await RunAsync(executor, "{ events { id body } }"));
    }

    [Fact]
    public async Task A_page_of_a_stored_result_over_the_limit_is_refused()
    {
        var athena = Athena(scanned: 5000);
        var runner = new AthenaQueryRunner(athena, Microsoft.Extensions.Options.Options.Create(new AthenaOptions { MaxResultBytes = 3000 }));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ReadAsync("q-real", null, 10));

        Assert.Equal(AthenaErrorCodes.ResultTooLarge, exception.Errors[0].Code);
        Assert.Equal(0L, exception.Errors[0].Extensions!["dataScannedInBytes"]);
    }

    // ---- support

    private async Task<IRequestExecutor> CreateAsync(IAmazonAthena athena, Action<AthenaOptions>? configure = null)
        => await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton(athena)
            .AddAthenaAudit(_recorder.WriteAsync)
            .AddAthenaGateway(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(1);
                o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
                o.MaxRetries = 0;
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddMutationType<Mutation>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

    private static async Task<string> RunAsync(IRequestExecutor executor, string query)
        => (await executor.ExecuteAsync(query)).ToJson();

    // Two pages of results: the header row and two rows of 2 kB, then one more row.
    internal static IAmazonAthena Athena(long scanned)
    {
        var athena = Substitute.For<IAmazonAthena>();

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-real" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    StatementType = StatementType.DML,
                    Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED },
                    Statistics = new QueryExecutionStatistics
                    {
                        DataScannedInBytes = scanned,
                        ResultReuseInformation = new ResultReuseInformation { ReusedPreviousResult = false }
                    }
                }
            });

        var metadata = new ResultSetMetadata { ColumnInfo = [new ColumnInfo { Name = "id" }, new ColumnInfo { Name = "body" }] };

        athena.GetQueryResultsAsync(Arg.Is<GetQueryResultsRequest>(r => r.NextToken == null), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse
            {
                ResultSet = new ResultSet { ResultSetMetadata = metadata, Rows = [Row("id", "body"), Row("e-1", s_large), Row("e-2", s_large)] },
                NextToken = "t-2"
            });
        athena.GetQueryResultsAsync(Arg.Is<GetQueryResultsRequest>(r => r.NextToken == "t-2"), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse
            {
                ResultSet = new ResultSet { ResultSetMetadata = metadata, Rows = [Row("e-3", "small")] }
            });

        return athena;
    }

    private static Row Row(params string[] values) => new() { Data = [.. values.Select(v => new Datum { VarCharValue = v })] };

    public class Query
    {
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [AthenaSettings(MaxResultBytes = 10_000)]
        public IExecutable<Event> GetRoomy(IResolverContext context) => context.AthenaQuery<Event>("events");

        [AthenaSettings(MaxResultBytes = long.MaxValue)]
        public IExecutable<Event> GetUnlimited(IResolverContext context) => context.AthenaQuery<Event>("events");

        [AthenaSettings(MaxResultBytes = 1000)]
        public IExecutable<Event> GetTight(IResolverContext context) => context.AthenaQuery<Event>("events");
    }

    // Mutation fields run one after the other.
    public class Mutation
    {
        public IExecutable<Event> Read(IResolverContext context) => context.AthenaQuery<Event>("events");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Body { get; set; }
    }
}

using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// OBS-02: the entries made from what the real runner reads from the API of Athena (a substituted client),
// not from errors and statistics written by hand.
public class AuditRunnerTests
{
    private readonly AuditTests.Recorder _recorder = new();

    [Fact]
    public async Task A_succeeded_query_has_the_id_the_bytes_and_the_rows_the_runner_read()
    {
        var athena = Athena(QueryExecutionState.SUCCEEDED, scanned: 2048);
        var executor = await CreateAsync(athena, o => o.WorkGroup = "reports");

        var json = await RunAsync(executor, "query Overview { events { id kind } }");

        Assert.DoesNotContain("\"errors\"", json);

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Succeeded, entry.Outcome);
        Assert.Equal("q-real", entry.QueryExecutionId);
        Assert.Equal(2048, entry.DataScannedInBytes);
        Assert.Equal(2, entry.Rows);
        Assert.Equal(["id", "kind"], entry.Columns);
        Assert.Equal("reports", entry.WorkGroup);
        Assert.False(entry.ReusedPreviousResult);
        Assert.False(entry.FromCache);
        Assert.True(entry.Elapsed > TimeSpan.Zero);
    }

    [Fact]
    public async Task A_result_Athena_reused_is_marked_and_scanned_nothing()
    {
        var athena = Athena(QueryExecutionState.SUCCEEDED, scanned: 2048, reused: true);
        var executor = await CreateAsync(athena, o => o.ResultReuseMaxAge = TimeSpan.FromMinutes(10));

        await RunAsync(executor, "{ events { id kind } }");

        var entry = _recorder.Single();

        Assert.True(entry.ReusedPreviousResult);
        Assert.Equal(0, entry.DataScannedInBytes);
        Assert.Equal("q-real", entry.QueryExecutionId);
    }

    [Fact]
    public async Task A_query_Athena_failed_is_recorded_with_its_id_and_the_code_of_the_runner()
    {
        var athena = Athena(QueryExecutionState.FAILED, scanned: 0, error: new AthenaError { ErrorCategory = 2, ErrorType = 1006, Retryable = false });
        var executor = await CreateAsync(athena);

        var json = await RunAsync(executor, "{ events { id kind } }");

        Assert.Contains(AthenaErrorCodes.QueryFailed, json);

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Failed, entry.Outcome);
        Assert.Equal(AthenaErrorCodes.QueryFailed, entry.ErrorCode);
        Assert.Equal("q-real", entry.QueryExecutionId);
        Assert.Null(entry.Rows);
    }

    [Fact]
    public async Task A_query_the_runner_stopped_over_its_budget_is_recorded_with_what_it_had_scanned()
    {
        var athena = Athena(QueryExecutionState.RUNNING, scanned: 5000);
        var executor = await CreateAsync(athena, o => o.MaxScannedBytesPerQuery = 1000);

        var json = await RunAsync(executor, "{ events { id kind } }");

        Assert.Contains(AthenaErrorCodes.ScanBudgetExceeded, json);

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Failed, entry.Outcome);
        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, entry.ErrorCode);
        Assert.Equal("q-real", entry.QueryExecutionId);
        Assert.Equal(5000, entry.DataScannedInBytes);
        await athena.Received(1).StopQueryExecutionAsync(Arg.Any<StopQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_result_of_the_cache_of_the_gateway_has_the_id_of_the_run_that_made_it()
    {
        var athena = Athena(QueryExecutionState.SUCCEEDED, scanned: 2048);
        var executor = await CreateAsync(athena, o => o.CacheDuration = TimeSpan.FromMinutes(1));

        await RunAsync(executor, "{ events { id kind } }");
        await RunAsync(executor, "{ events { id kind } }");

        var entries = _recorder.All();

        Assert.Equal(2, entries.Count);
        Assert.False(entries[0].FromCache);
        Assert.Equal(2048, entries[0].DataScannedInBytes);
        Assert.True(entries[1].FromCache);
        Assert.Equal(0, entries[1].DataScannedInBytes);
        Assert.Equal("q-real", entries[1].QueryExecutionId);
        await athena.Received(1).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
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
            .AddQueryType<AuditTests.Query>()
            .AddMutationType<AuditTests.Mutation>()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

    private static async Task<string> RunAsync(IRequestExecutor executor, string query)
        => (await executor.ExecuteAsync(query)).ToJson();

    // The API as Athena answers it: the id, the state with its statistics, the rows with the header row first.
    private static IAmazonAthena Athena(QueryExecutionState state, long scanned, bool reused = false, AthenaError? error = null)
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
                    Status = new QueryExecutionStatus { State = state, StateChangeReason = "reason", AthenaError = error },
                    Statistics = new QueryExecutionStatistics
                    {
                        DataScannedInBytes = scanned,
                        EngineExecutionTimeInMillis = 400,
                        TotalExecutionTimeInMillis = 500,
                        ResultReuseInformation = new ResultReuseInformation { ReusedPreviousResult = reused }
                    }
                }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse
            {
                ResultSet = new ResultSet
                {
                    ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [new ColumnInfo { Name = "id" }, new ColumnInfo { Name = "kind" }] },
                    Rows = [Row("id", "kind"), Row("e-1", "click"), Row("e-2", "view")]
                }
            });

        return athena;
    }

    private static Row Row(params string[] values) => new() { Data = [.. values.Select(v => new Datum { VarCharValue = v })] };
}

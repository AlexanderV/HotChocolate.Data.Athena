using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

public class AthenaQueryRunnerTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();

    private readonly AthenaOptions _options = new()
    {
        Database = "zoo_db",
        OutputLocation = "s3://results/",
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2)
    };

    public AthenaQueryRunnerTests()
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
    }

    [Fact]
    public async Task Polls_until_the_query_succeeds_and_reads_all_pages()
    {
        SetStates(QueryExecutionState.QUEUED, QueryExecutionState.RUNNING, QueryExecutionState.SUCCEEDED);

        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                Page("next", ["id", "age"], ["a-1", "7"]),
                Page(null, ["a-2", null]));

        var result = await CreateRunner().ExecuteAsync("SELECT 1");

        Assert.Equal(["id", "age"], result.Columns);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(["a-1", "7"], result.Rows[0]);
        Assert.Equal(["a-2", null], result.Rows[1]);

        await _athena.Received(3).GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
        await _athena.Received(1).StartQueryExecutionAsync(
            Arg.Is<StartQueryExecutionRequest>(r =>
                r.QueryString == "SELECT 1"
                && r.QueryExecutionContext.Database == "zoo_db"
                && r.ResultConfiguration.OutputLocation == "s3://results/"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reports_a_failed_query()
    {
        SetStates(QueryExecutionState.FAILED);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.QueryFailed, exception.Errors[0].Code);
        // SEC-14: the text of Athena stays on the server.
        Assert.Equal("The Athena query failed.", exception.Errors[0].Message);
        Assert.Contains("TABLE_NOT_FOUND", exception.Errors[0].Exception!.Message);
    }

    [Fact]
    public async Task Stops_a_query_that_runs_too_long()
    {
        _options.QueryTimeout = TimeSpan.FromMilliseconds(20);
        SetStates(QueryExecutionState.RUNNING);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.QueryTimeout, exception.Errors[0].Code);
        await _athena.Received(1).StopQueryExecutionAsync(
            Arg.Is<StopQueryExecutionRequest>(r => r.QueryExecutionId == "q-1"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Stops_the_query_when_the_request_is_cancelled()
    {
        SetStates(QueryExecutionState.RUNNING);
        _options.PollInterval = _options.MaxPollInterval = TimeSpan.FromSeconds(30);
        using var cts = new CancellationTokenSource();

        // The request is cancelled once the query runs: a timer could do it before the query has started.
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return new StartQueryExecutionResponse { QueryExecutionId = "q-1" };
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateRunner().ExecuteAsync("SELECT 1", cts.Token));

        await _athena.Received(1).StopQueryExecutionAsync(Arg.Any<StopQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    private AthenaQueryRunner CreateRunner() => new(_athena, Options.Create(_options));

    private void SetStates(params QueryExecutionState[] states)
    {
        var responses = states
            .Select(state => new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus { State = state, StateChangeReason = "TABLE_NOT_FOUND: nope" }
                }
            })
            .ToArray();

        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(responses[0], responses[1..]);
    }

    private static GetQueryResultsResponse Page(string? nextToken, params string?[][] rows)
        => new()
        {
            NextToken = nextToken,
            ResultSet = new ResultSet
            {
                ResultSetMetadata = new ResultSetMetadata
                {
                    ColumnInfo = [new ColumnInfo { Name = "id" }, new ColumnInfo { Name = "age" }]
                },
                Rows = rows
                    .Select(row => new Row { Data = row.Select(value => new Datum { VarCharValue = value }).ToList() })
                    .ToList()
            }
        };
}

using System.Diagnostics.Metrics;
using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-24: the category and the type Athena gives an error are the tags of a counter.
public class FailureMetricsTests
{
    // The meter is shared by every test of the process: only what the call of this test counts is kept.
    private static readonly AsyncLocal<List<Dictionary<string, object?>>?> s_current = new();

    [Theory]
    [InlineData(1, 5, true, "system", "5", true)]
    [InlineData(2, 1, false, "user", "1", false)]
    [InlineData(3, 0, false, "other", "0", false)]
    public async Task A_failed_query_is_counted_with_the_category_and_type_of_its_error(
        int category, int type, bool retryable, string expectedCategory, string expectedType, bool expectedRetryable)
    {
        var tags = await RunAsync(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = category, ErrorType = type, Retryable = retryable });

        var failure = Assert.Single(tags);
        Assert.Equal("failed", failure["outcome"]);
        Assert.Equal(expectedCategory, failure["error.category"]);
        Assert.Equal(expectedType, failure["error.type"]);
        Assert.Equal(expectedRetryable, failure["retryable"]);
    }

    [Fact]
    public async Task A_failure_without_details_is_counted_as_unknown()
    {
        var failure = Assert.Single(await RunAsync(QueryExecutionState.FAILED, error: null));

        Assert.Equal("unknown", failure["error.category"]);
        Assert.Equal("unknown", failure["error.type"]);
        Assert.Equal(false, failure["retryable"]);
    }

    [Fact]
    public async Task A_cancelled_query_is_counted_as_cancelled()
    {
        var failure = Assert.Single(await RunAsync(QueryExecutionState.CANCELLED, error: null));

        Assert.Equal("cancelled", failure["outcome"]);
    }

    [Fact]
    public async Task Every_restart_of_a_retryable_failure_is_counted()
    {
        var tags = await RunAsync(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = 1, ErrorType = 5, Retryable = true }, maxRetries: 2);

        Assert.Equal(3, tags.Count);
    }

    [Fact]
    public async Task A_query_that_succeeded_is_not_counted()
    {
        Assert.Empty(await RunAsync(QueryExecutionState.SUCCEEDED, error: null, expectFailure: false));
    }

    private static async Task<List<Dictionary<string, object?>>> RunAsync(QueryExecutionState state, AthenaError? error, bool expectFailure = true, int maxRetries = 0)
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-fm" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution { Status = new QueryExecutionStatus { State = state, AthenaError = error } }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());

        var counted = new List<Dictionary<string, object?>>();
        s_current.Value = counted;

        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == AthenaDiagnostics.Name && instrument.Name == "athena.query.failures")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (!ReferenceEquals(s_current.Value, counted))
            {
                return;
            }

            var copy = new Dictionary<string, object?>();

            foreach (var tag in tags)
            {
                copy[tag.Key] = tag.Value;
            }

            lock (counted)
            {
                counted.Add(copy);
            }
        });
        listener.Start();

        var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions { MaxRetries = maxRetries, RetryDelay = TimeSpan.FromMilliseconds(1), PollInterval = TimeSpan.FromMilliseconds(1), MaxPollInterval = TimeSpan.FromMilliseconds(2) }),
            NullLogger<AthenaQueryRunner>.Instance);

        if (expectFailure)
        {
            await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 1"));
        }
        else
        {
            await runner.ExecuteAsync("SELECT 1");
        }

        return counted;
    }
}

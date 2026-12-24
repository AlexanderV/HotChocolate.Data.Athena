using System.Diagnostics;
using System.Diagnostics.Metrics;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace HotChocolate.Data.Athena.Tests;

public class RequestScopeTests
{
    private const long Megabyte = 1024 * 1024;

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => new AthenaResultSet(
            ["id"],
            [["a"]],
            new AthenaQueryStatistics(
                $"q-{sql.Length}",
                sql.Contains("reused") ? 0 : 4 * Megabyte,
                TimeSpan.FromMilliseconds(400),
                TimeSpan.Zero,
                TimeSpan.FromMilliseconds(500),
                sql.Contains("reused")))
    };

    [Fact]
    public async Task Queries_beyond_the_budget_do_not_start()
    {
        // Serial execution makes the order deterministic: 4 MB, 8 MB >= 6 MB, then the third is refused.
        var json = await ExecuteAsync(
            "mutation { a: read(table: \"t1\") { id } b: read(table: \"t2\") { id } c: read(table: \"t3\") { id } }",
            o => o.MaxScannedBytesPerRequest = 6 * Megabyte);

        Assert.Equal(2, _runner.Statements.Count);
        Assert.Contains(AthenaErrorCodes.ScanBudgetExceeded, json);
    }

    [Fact]
    public async Task The_budget_is_per_request()
    {
        var executor = await CreateExecutorAsync(o => o.MaxScannedBytesPerRequest = 6 * Megabyte);

        for (var i = 0; i < 3; i++)
        {
            var json = (await executor.ExecuteAsync("{ logs { id } }")).ToJson();
            Assert.False(json.Contains("\"errors\""), json);
        }
    }

    [Fact]
    public async Task Reused_results_do_not_spend_the_budget()
    {
        var json = await ExecuteAsync(
            "mutation { a: read(table: \"reused1\") { id } b: read(table: \"reused2\") { id } c: read(table: \"reused3\") { id } }",
            o => o.MaxScannedBytesPerRequest = 1);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(3, _runner.Statements.Count);
    }

    [Fact]
    public async Task Statistics_are_added_to_the_response_extensions()
    {
        var json = await ExecuteAsync(
            "{ a: logs { id } b: logs(take: 5) { id } }",
            o => o.IncludeStatisticsInExtensions = true);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.True(json.Contains("\"queries\": 2"), json);
        Assert.Contains("\"queries\": 2", json);
        Assert.Contains($"\"dataScannedInBytes\": {8 * Megabyte}", json);
        Assert.Contains("\"engineExecutionTimeMs\": 800", json);
        Assert.Contains("\"queryExecutionIds\"", json);
    }

    [Fact]
    public async Task Statistics_are_not_exposed_by_default()
    {
        var json = await ExecuteAsync("{ logs { id } }");

        Assert.DoesNotContain("extensions", json);
    }

    [Fact]
    public async Task Runner_publishes_a_span_and_metrics()
    {
        var athena = CreateAthena(QueryExecutionState.SUCCEEDED);
        var activities = new System.Collections.Concurrent.ConcurrentBag<Activity>();
        var measurements = new Dictionary<string, double>();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AthenaDiagnostics.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add
        };
        ActivitySource.AddActivityListener(activityListener);

        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == AthenaDiagnostics.Name)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };
        meterListener.SetMeasurementEventCallback<long>((i, value, _, _) => Add(measurements, i.Name, value));
        meterListener.SetMeasurementEventCallback<double>((i, value, _, _) => Add(measurements, i.Name, value));
        meterListener.Start();

        using var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions { IncludeValuesInDiagnostics = true }));
        await runner.ExecuteAsync("SELECT 42");

        var activity = Assert.Single(activities, a => (string?)a.GetTagItem("db.statement") == "SELECT 42");
        Assert.Equal("athena.query", activity.OperationName);
        Assert.Equal("athena", activity.GetTagItem("db.system"));
        Assert.Equal("q-1", activity.GetTagItem("athena.query_execution_id"));
        Assert.Equal(2048L, activity.GetTagItem("athena.data_scanned_bytes"));

        Assert.True(measurements["athena.queries"] >= 1);
        Assert.True(measurements["athena.data_scanned"] >= 2048);
        Assert.True(measurements.ContainsKey("athena.query.duration"));
    }

    [Fact]
    public async Task Runner_marks_the_span_of_a_failed_query()
    {
        var athena = CreateAthena(QueryExecutionState.FAILED);
        var activities = new System.Collections.Concurrent.ConcurrentBag<Activity>();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AthenaDiagnostics.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add
        };
        ActivitySource.AddActivityListener(activityListener);

        using var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions { IncludeValuesInDiagnostics = true }));
        await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 43"));

        var activity = Assert.Single(activities, a => (string?)a.GetTagItem("db.statement") == "SELECT 43");
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
    }

    [Theory]
    [InlineData("ENABLED", HealthStatus.Healthy)]
    [InlineData("DISABLED", HealthStatus.Degraded)]
    [InlineData(null, HealthStatus.Unhealthy)]
    public async Task Health_check_reports_the_work_group(string? state, HealthStatus expected)
    {
        var athena = Substitute.For<IAmazonAthena>();
        var call = athena.GetWorkGroupAsync(
            Arg.Is<GetWorkGroupRequest>(r => r.WorkGroup == "reports"),
            Arg.Any<CancellationToken>());

        if (state is null)
        {
            call.ThrowsAsync(new AmazonAthenaException("denied"));
        }
        else
        {
            call.Returns(new GetWorkGroupResponse { WorkGroup = new WorkGroup { State = WorkGroupState.FindValue(state) } });
        }

        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(athena)
            .AddAthenaGateway(o => o.WorkGroup = "reports")
            .AddHealthChecks()
            .AddAthena()
            .Services
            .BuildServiceProvider();

        var report = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Equal(expected, report.Status);
    }

    private static void Add(Dictionary<string, double> measurements, string name, double value)
    {
        lock (measurements)
        {
            measurements[name] = measurements.GetValueOrDefault(name) + value;
        }
    }

    private static IAmazonAthena CreateAthena(QueryExecutionState state)
    {
        var athena = Substitute.For<IAmazonAthena>();

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus { State = state, StateChangeReason = "nope" },
                    Statistics = new QueryExecutionStatistics { DataScannedInBytes = 2048, TotalExecutionTimeInMillis = 10 }
                }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());

        return athena;
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
        => (await (await CreateExecutorAsync(configure)).ExecuteAsync(query)).ToJson();

    private Task<IRequestExecutor> CreateExecutorAsync(Action<AthenaOptions>? configure)
        => TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configure,
            b => b.AddMutationType<Mutation>().AddAthenaStatistics());

    public class Query
    {
        public IExecutable<Log> GetLogs(IResolverContext context, int? take)
            => context.AthenaQuery<Log>("logs").Take(take);
    }

    // Mutation fields run one after the other.
    public class Mutation
    {
        public IExecutable<Log> Read(IResolverContext context, string table) => context.AthenaQuery<Log>(table);
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;
    }
}

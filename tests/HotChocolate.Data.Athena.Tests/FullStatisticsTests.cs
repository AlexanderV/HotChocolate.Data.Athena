using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-19: everything Athena says about a query.
public class FullStatisticsTests
{
    [Fact]
    public async Task The_runner_reads_all_the_fields_of_the_statistics()
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse { QueryExecution = Execution() });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());

        var statistics = (await new AthenaQueryRunner(athena, Options.Create(new AthenaOptions()), NullLogger<AthenaQueryRunner>.Instance)
            .ExecuteAsync("SELECT 1")).Statistics!;

        Assert.Equal(TimeSpan.FromMilliseconds(30), statistics.QueryPlanningTime);
        Assert.Equal(TimeSpan.FromMilliseconds(40), statistics.ServiceProcessingTime);
        Assert.Equal(TimeSpan.FromMilliseconds(50), statistics.ServicePreProcessingTime);
        Assert.Equal("s3://manifests/q-1.csv", statistics.DataManifestLocation);
        Assert.Equal(4, statistics.DpuCount);
        Assert.Equal("Athena engine version 3", statistics.EngineVersion);
        Assert.Equal("DML", statistics.StatementType);
        Assert.Equal("s3://results/q-1.csv", statistics.OutputLocation);
    }

    [Fact]
    public async Task Fields_Athena_does_not_send_stay_empty()
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution { Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED } }
            });

        var state = await new AthenaQueryRunner(athena, Options.Create(new AthenaOptions()), NullLogger<AthenaQueryRunner>.Instance)
            .GetStateAsync("q-1");

        Assert.Null(state.Statistics!.QueryPlanningTime);
        Assert.Null(state.Statistics.DpuCount);
        Assert.Null(state.Statistics.EngineVersion);
        Assert.Null(state.Statistics.OutputLocation);
    }

    [Fact]
    public async Task The_extensions_sum_the_times_and_list_the_engine_versions()
    {
        var json = await ExecuteAsync("{ a: logs { id } b: logs(take: 5) { id } }", extensions: true);

        Assert.Contains("\"queryPlanningTimeMs\": 60", json);
        Assert.Contains("\"serviceProcessingTimeMs\": 80", json);
        Assert.Contains("\"engineVersions\": [", json);
        Assert.Contains("Athena engine version 3", json);
    }

    [Fact]
    public async Task The_paths_of_S3_stay_out_of_the_response()
    {
        var json = await ExecuteAsync("{ logs { id } }", extensions: true);

        Assert.DoesNotContain("s3://", json);
    }

    [Fact]
    public async Task The_audit_entry_has_all_of_it()
    {
        var entries = new List<AthenaAuditEntry>();

        await ExecuteAsync("{ logs { id } }", configureServices: s => s.AddAthenaAudit((entry, _) =>
        {
            lock (entries)
            {
                entries.Add(entry);
            }

            return ValueTask.CompletedTask;
        }));

        var statistics = Assert.Single(entries).Statistics!;
        Assert.Equal("s3://results/q-1.csv", statistics.OutputLocation);
        Assert.Equal(TimeSpan.FromMilliseconds(30), statistics.QueryPlanningTime);
    }

    private static Task<string> ExecuteAsync(string query, bool extensions = false, Action<IServiceCollection>? configureServices = null)
        => ExecuteCoreAsync(query, extensions, configureServices);

    private static async Task<string> ExecuteCoreAsync(string query, bool extensions, Action<IServiceCollection>? configureServices)
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(
                ["id"],
                [["a"]],
                new AthenaQueryStatistics("q-1", 1024, TimeSpan.FromMilliseconds(400), TimeSpan.Zero, TimeSpan.FromMilliseconds(500), false)
                {
                    QueryPlanningTime = TimeSpan.FromMilliseconds(30),
                    ServiceProcessingTime = TimeSpan.FromMilliseconds(40),
                    EngineVersion = "Athena engine version 3",
                    OutputLocation = "s3://results/q-1.csv"
                })
        };
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(runner);
        configureServices?.Invoke(services);

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(o => o.IncludeStatisticsInExtensions = extensions)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaStatistics()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    private static QueryExecution Execution()
        => new()
        {
            Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED },
            StatementType = StatementType.DML,
            EngineVersion = new EngineVersion { EffectiveEngineVersion = "Athena engine version 3", SelectedEngineVersion = "AUTO" },
            ResultConfiguration = new ResultConfiguration { OutputLocation = "s3://results/q-1.csv" },
            Statistics = new QueryExecutionStatistics
            {
                QueryPlanningTimeInMillis = 30,
                ServiceProcessingTimeInMillis = 40,
                ServicePreProcessingTimeInMillis = 50,
                DataManifestLocation = "s3://manifests/q-1.csv",
                DpuCount = 4
            }
        };

    public class Query
    {
        public async Task<IEnumerable<Log>> GetLogs(IResolverContext context, CancellationToken ct, int? take = null)
        {
            var query = context.AthenaQuery<Log>("logs");

            return await (take is { } n ? query.Take(n) : query).ToListAsync(ct);
        }
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;
    }
}

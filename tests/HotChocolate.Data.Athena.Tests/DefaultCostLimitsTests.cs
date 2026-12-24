using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

public class DefaultCostLimitsTests
{
    private const long Gigabyte = 1024L * 1024 * 1024;

    [Fact]
    public void A_gateway_out_of_the_box_has_limits()
    {
        var options = new AthenaOptions();

        Assert.Equal(10 * Gigabyte, options.MaxScannedBytesPerRequest);
        Assert.Equal(20, options.MaxQueriesPerRequest);
        Assert.Equal(100, options.MaxQueuedQueries);
        Assert.Equal(TimeSpan.FromSeconds(30), options.QueueTimeout);
    }

    [Fact]
    public void A_request_does_not_start_more_queries_than_the_default_allows()
    {
        var scope = new AthenaRequestScope(Options.Create(new AthenaOptions()));

        for (var i = 0; i < 20; i++)
        {
            scope.EnsureBudget();
        }

        var exception = Assert.ThrowsAny<GraphQLException>(scope.EnsureBudget);
        Assert.Equal(AthenaErrorCodes.QueryLimitExceeded, exception.Errors[0].Code);
    }

    [Fact]
    public void A_request_that_scanned_the_default_budget_starts_nothing_more()
    {
        var scope = new AthenaRequestScope(Options.Create(new AthenaOptions()));

        scope.EnsureBudget();
        scope.Record(Scanned(10 * Gigabyte - 1));
        Assert.Equal(1, scope.RemainingScanBudget);

        scope.EnsureBudget();
        scope.Record(Scanned(1));

        var exception = Assert.ThrowsAny<GraphQLException>(scope.EnsureBudget);
        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, exception.Errors[0].Code);
    }

    [Fact]
    public void Null_switches_the_limits_of_a_request_off()
    {
        var scope = new AthenaRequestScope(Options.Create(new AthenaOptions
        {
            MaxScannedBytesPerRequest = null,
            MaxQueriesPerRequest = null
        }));

        for (var i = 0; i < 50; i++)
        {
            scope.EnsureBudget();
            scope.Record(Scanned(10 * Gigabyte));
        }

        Assert.Null(scope.RemainingScanBudget);
    }

    [Fact]
    public async Task The_default_queue_refuses_the_query_that_does_not_fit()
    {
        var athena = CreateRunningAthena();
        using var cts = new CancellationTokenSource();
        using var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions { MaxConcurrentQueries = 1, PollInterval = TimeSpan.FromMilliseconds(20) }));

        var running = runner.ExecuteAsync("SELECT 0", cts.Token);
        await Task.Delay(50);

        var queued = Enumerable.Range(1, 100).Select(i => runner.ExecuteAsync($"SELECT {i}", cts.Token)).ToList();
        await Task.Delay(50);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 101", cts.Token));
        Assert.Equal(AthenaErrorCodes.Busy, exception.Errors[0].Code);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        foreach (var query in queued)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
        }
    }

    [Fact]
    public void Limits_are_read_from_configuration()
    {
        var options = Bind(new Dictionary<string, string?>
        {
            ["Athena:MaxScannedBytesPerRequest"] = "1073741824",
            ["Athena:MaxQueriesPerRequest"] = "5",
            ["Athena:MaxQueuedQueries"] = "7",
            ["Athena:QueueTimeout"] = "00:00:03"
        });

        Assert.Equal(Gigabyte, options.MaxScannedBytesPerRequest);
        Assert.Equal(5, options.MaxQueriesPerRequest);
        Assert.Equal(7, options.MaxQueuedQueries);
        Assert.Equal(TimeSpan.FromSeconds(3), options.QueueTimeout);
    }

    [Fact]
    public void Configuration_that_does_not_name_a_limit_keeps_the_default()
    {
        var options = Bind(new Dictionary<string, string?> { ["Athena:Database"] = "logs" });

        Assert.Equal(10 * Gigabyte, options.MaxScannedBytesPerRequest);
        Assert.Equal(20, options.MaxQueriesPerRequest);
        Assert.Equal(100, options.MaxQueuedQueries);
        Assert.Equal(TimeSpan.FromSeconds(30), options.QueueTimeout);
    }

    [Fact]
    public void An_empty_value_in_configuration_does_not_switch_a_limit_off()
    {
        var options = Bind(new Dictionary<string, string?>
        {
            ["Athena:MaxQueriesPerRequest"] = "",
            ["Athena:MaxScannedBytesPerRequest"] = null
        });

        Assert.Equal(20, options.MaxQueriesPerRequest);
        Assert.Equal(10 * Gigabyte, options.MaxScannedBytesPerRequest);
    }

    [Fact]
    public void Code_after_the_configuration_switches_a_limit_off()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Athena:MaxQueriesPerRequest"] = "5" })
            .Build();

        using var services = new ServiceCollection()
            .Configure<AthenaOptions>(configuration.GetSection("Athena"))
            .AddAthenaGateway(o => o.MaxQueriesPerRequest = null)
            .BuildServiceProvider();

        Assert.Null(services.GetRequiredService<IOptions<AthenaOptions>>().Value.MaxQueriesPerRequest);
    }

    private static AthenaOptions Bind(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        using var services = new ServiceCollection()
            .Configure<AthenaOptions>(configuration.GetSection("Athena"))
            .BuildServiceProvider();

        return services.GetRequiredService<IOptions<AthenaOptions>>().Value;
    }

    private static AthenaResultSet Scanned(long bytes)
        => new(
            ["id"],
            [],
            new AthenaQueryStatistics($"q-{bytes}", bytes, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false));

    private static IAmazonAthena CreateRunningAthena()
    {
        var athena = Substitute.For<IAmazonAthena>();

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    StatementType = StatementType.DML,
                    Status = new QueryExecutionStatus { State = QueryExecutionState.RUNNING }
                }
            });

        return athena;
    }
}

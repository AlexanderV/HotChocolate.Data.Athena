using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace HotChocolate.Data.Athena.Tests;

// SEC-14
public class ErrorPolicyTests
{
    private const string Reason =
        "HIVE_CANNOT_OPEN_SPLIT: Error opening Hive split s3://acme-prod-datalake/zoo/part-0001.parquet: Access Denied";

    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly CollectingLogger _logger = new();

    private readonly AthenaOptions _options = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2),
        MaxRetries = 0
    };

    public ErrorPolicyTests()
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
    }

    // ---- a query that failed in Athena

    [Fact]
    public async Task The_client_does_not_see_why_athena_failed()
    {
        Fails(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = 2, ErrorType = 1100, Retryable = false, ErrorMessage = Reason });

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"))).Errors[0];

        Assert.Equal("The Athena query failed.", error.Message);
        Assert.Equal(AthenaErrorCodes.QueryFailed, error.Code);
        Assert.Equal("q-1", error.Extensions!["queryExecutionId"]);
        Assert.Equal("USER", error.Extensions["errorCategory"]);
        Assert.Equal(1100, error.Extensions["errorType"]);
        Assert.Equal(false, error.Extensions["retryable"]);
    }

    [Fact]
    public async Task The_reason_goes_to_the_log_and_to_the_exception_of_the_error()
    {
        Fails(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = 2, ErrorType = 1100 });

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"))).Errors[0];

        Assert.Contains(_logger.Messages, message => message.Contains("s3://acme-prod-datalake"));

        var exception = Assert.IsType<AthenaQueryException>(error.Exception);

        Assert.Equal(Reason, exception.Message);
        Assert.Equal("q-1", exception.QueryExecutionId);
        Assert.Equal(2, exception.ErrorCategory);
        Assert.Equal(1100, exception.ErrorType);
    }

    [Theory]
    [InlineData(1, AthenaErrorCodes.ServiceError, "SYSTEM", "Athena could not run the query, try again later.")]
    [InlineData(2, AthenaErrorCodes.QueryFailed, "USER", "The Athena query failed.")]
    [InlineData(3, AthenaErrorCodes.QueryFailed, "OTHER", "The Athena query failed.")]
    public async Task The_code_follows_the_category_of_the_error(int category, string code, string name, string message)
    {
        Fails(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = category });

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"))).Errors[0];

        Assert.Equal(code, error.Code);
        Assert.Equal(name, error.Extensions!["errorCategory"]);
        Assert.Equal(message, error.Message);
    }

    [Fact]
    public async Task A_failure_without_an_error_object_is_a_failed_query()
    {
        Fails(QueryExecutionState.FAILED, null);

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"))).Errors[0];

        Assert.Equal(AthenaErrorCodes.QueryFailed, error.Code);
        Assert.Equal("The Athena query failed.", error.Message);
        Assert.False(error.Extensions!.ContainsKey("errorCategory"));
    }

    [Fact]
    public async Task A_query_that_somebody_cancelled_has_a_code_of_its_own()
    {
        Fails(QueryExecutionState.CANCELLED, null);

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"))).Errors[0];

        Assert.Equal(AthenaErrorCodes.QueryCancelled, error.Code);
        Assert.Equal("The Athena query was cancelled.", error.Message);
        Assert.Equal("q-1", error.Extensions!["queryExecutionId"]);
    }

    [Fact]
    public async Task The_server_can_show_the_reason()
    {
        _options.IncludeErrorDetails = true;
        Fails(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = 2 });

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"))).Errors[0];

        Assert.Equal($"The Athena query failed: {Reason}", error.Message);
        Assert.Equal(AthenaErrorCodes.QueryFailed, error.Code);
    }

    [Fact]
    public async Task A_retryable_failure_that_ran_out_of_retries_is_reported_the_same_way()
    {
        Fails(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = 1, Retryable = true });

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"))).Errors[0];

        Assert.Equal(AthenaErrorCodes.ServiceError, error.Code);
        Assert.Equal(true, error.Extensions!["retryable"]);
        Assert.DoesNotContain("s3://", error.Message);
    }

    // ---- a request that Athena rejected

    [Fact]
    public async Task An_exception_of_the_api_becomes_an_error_with_a_code()
    {
        const string denied = "User: arn:aws:iam::123456789012:user/gateway is not authorized to perform: athena:StartQueryExecution";

        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonAthenaException(denied) { ErrorCode = "AccessDeniedException" });

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"))).Errors[0];

        Assert.Equal("Athena rejected the request.", error.Message);
        Assert.Equal(AthenaErrorCodes.RequestFailed, error.Code);
        Assert.Equal("AccessDeniedException", error.Extensions!["awsErrorCode"]);
        Assert.Equal(denied, Assert.IsType<AthenaQueryException>(error.Exception).Message);
        Assert.Contains(_logger.Messages, message => message.Contains("arn:aws:iam"));
    }

    [Fact]
    public async Task The_server_can_show_what_the_api_said()
    {
        _options.IncludeErrorDetails = true;
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidRequestException("line 1:8: mismatched input"));

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().ExecuteAsync("SELECT 1"))).Errors[0];

        Assert.Equal("Athena rejected the request: line 1:8: mismatched input", error.Message);
    }

    // ---- the response of GraphQL

    [Fact]
    public async Task The_response_has_the_code_and_the_id_but_not_the_reason()
    {
        Fails(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = 2, ErrorType = 1100 });

        var json = await ExecuteAsync("{ logs { id } }");

        Assert.Contains("\"message\": \"The Athena query failed.\"", json);
        Assert.Contains("\"code\": \"ATHENA_QUERY_FAILED\"", json);
        Assert.Contains("\"queryExecutionId\": \"q-1\"", json);
        Assert.DoesNotContain("s3://", json);
        Assert.DoesNotContain("HIVE_CANNOT_OPEN_SPLIT", json);
    }

    // The development switch of Hot Chocolate prints the exception of every error, this one included.
    [Fact]
    public async Task Exception_details_of_hot_chocolate_show_the_reason_too()
    {
        Fails(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = 2, ErrorType = 1100 });

        var json = await ExecuteAsync("{ logs { id } }", builder => builder.ModifyRequestOptions(o => o.IncludeExceptionDetails = true));

        Assert.Contains("\"message\": \"The Athena query failed.\"", json);
        Assert.Contains("s3://acme-prod-datalake", json);

        json = await ExecuteAsync("{ logs { id } }", builder => builder.ModifyRequestOptions(o => o.IncludeExceptionDetails = false));

        Assert.DoesNotContain("s3://", json);
    }

    [Fact]
    public async Task An_error_filter_of_the_server_sees_the_reason()
    {
        Fails(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = 2, ErrorType = 1100 });

        var json = await ExecuteAsync("{ logs { id } }", builder => builder.AddErrorFilter(error
            => error.Exception is AthenaQueryException { ErrorType: 1100 } failure && failure.Message.Contains("Access Denied")
                ? error.WithMessage("The data of this report is not available to the gateway.")
                : error));

        Assert.Contains("The data of this report is not available to the gateway.", json);
        Assert.DoesNotContain("s3://", json);
    }

    // ---- SQL the gateway refuses itself

    [Fact]
    public async Task The_text_of_a_refused_statement_is_hidden()
    {
        var json = await ExecuteAsync("{ broken { id foreign } }");

        Assert.Contains("\"code\": \"ATHENA_INVALID_SQL\"", json);
        Assert.Contains("\"message\": \"The generated SQL was refused before it reached Athena.\"", json);
        Assert.DoesNotContain("other_db", json);
    }

    [Fact]
    public async Task The_server_can_show_why_a_statement_was_refused()
    {
        var json = await ExecuteAsync("{ broken { id foreign } }", configure: o => o.IncludeErrorDetails = true);

        Assert.Contains("it reads the table `other_db.species`", json);
    }

    // ---- the health check

    [Fact]
    public async Task The_health_check_does_not_tell_what_went_wrong()
    {
        _athena.GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonAthenaException("User: arn:aws:iam::123456789012:user/gateway is not authorized"));

        var result = await CheckHealthAsync();

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("Athena is not reachable.", result.Description);
        Assert.NotNull(result.Exception);

        _options.IncludeErrorDetails = true;
        result = await CheckHealthAsync();

        Assert.Equal("Athena is not reachable: User: arn:aws:iam::123456789012:user/gateway is not authorized", result.Description);
    }

    [Fact]
    public async Task The_health_check_names_the_workgroup_only_with_details()
    {
        _options.WorkGroup = "finance-prod";
        _athena.GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetWorkGroupResponse { WorkGroup = new WorkGroup { State = WorkGroupState.DISABLED } });

        var result = await CheckHealthAsync();

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal("The workgroup is DISABLED.", result.Description);

        _options.IncludeErrorDetails = true;
        result = await CheckHealthAsync();

        Assert.Equal("The workgroup `finance-prod` is DISABLED.", result.Description);
    }

    private void Fails(QueryExecutionState state, AthenaError? error)
        => _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus { State = state, StateChangeReason = Reason, AthenaError = error }
                }
            });

    private AthenaQueryRunner Runner() => new(_athena, Options.Create(_options), _logger);

    private async Task<HealthCheckResult> CheckHealthAsync()
    {
        using var services = new ServiceCollection()
            .AddSingleton(_athena)
            .AddSingleton(Options.Create(_options))
            .AddLogging()
            .AddHealthChecks()
            .AddAthena()
            .Services
            .BuildServiceProvider();

        var report = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        var entry = report.Entries["athena"];

        return new HealthCheckResult(entry.Status, entry.Description, entry.Exception);
    }

    private async Task<string> ExecuteAsync(
        string query,
        Action<HotChocolate.Execution.Configuration.IRequestExecutorBuilder>? configureSchema = null,
        Action<AthenaOptions>? configure = null)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(Runner())
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>();

        // The default of Hot Chocolate is on while a debugger is attached.
        builder.ModifyRequestOptions(o => o.IncludeExceptionDetails = false);
        configureSchema?.Invoke(builder);

        return (await (await TestGateway.BuildAsync(builder)).ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");

        public IExecutable<Broken> GetBroken(IResolverContext context) => context.AthenaQuery<Broken>("logs");
    }

    public class Log
    {
        public string Id { get; set; } = "";
    }

    public class Broken
    {
        public string Id { get; set; } = "";

        [AthenaExpression("(SELECT max(\"name\") FROM \"other_db\".\"species\")")]
        public string? Foreign { get; set; }
    }

    private sealed class CollectingLogger : ILogger<AthenaQueryRunner>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Messages)
            {
                Messages.Add(formatter(state, exception) + exception?.Message);
            }
        }
    }
}

using System.Reflection;
using System.Text.Json;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// DX-02: what the gateway throws is an AthenaException of the type the group of the code asks for; for Hot Chocolate it is still a GraphQLException
public class AthenaExceptionTests
{
    // Every code and the type it must give. A new code has to be put here on purpose: the test below fails for one that is missing.
    private static readonly Dictionary<string, Type> s_types = new()
    {
        [AthenaErrorCodes.ArgumentNotAllowed] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.ArgumentOutOfRange] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.AuditFailed] = typeof(AthenaException),
        [AthenaErrorCodes.Busy] = typeof(AthenaLimitException),
        [AthenaErrorCodes.CircuitOpen] = typeof(AthenaFailureException),
        [AthenaErrorCodes.ColumnForbidden] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.DatasetNotAvailable] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.FilterOperatorDisabled] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.FilterTooComplex] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.Forbidden] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.InvalidCursor] = typeof(AthenaRequestException),
        [AthenaErrorCodes.InvalidDistinct] = typeof(AthenaRequestException),
        [AthenaErrorCodes.InvalidJob] = typeof(AthenaRequestException),
        [AthenaErrorCodes.InvalidSort] = typeof(AthenaRequestException),
        [AthenaErrorCodes.InvalidSql] = typeof(AthenaException),
        [AthenaErrorCodes.InvalidValue] = typeof(AthenaException),
        [AthenaErrorCodes.JobNotFinished] = typeof(AthenaRequestException),
        [AthenaErrorCodes.LimitTooLarge] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.NamedQueryChanged] = typeof(AthenaException),
        [AthenaErrorCodes.NamedQueryNotFound] = typeof(AthenaException),
        [AthenaErrorCodes.NullValue] = typeof(AthenaException),
        [AthenaErrorCodes.OffsetTooLarge] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.PartitionFilterRequired] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.PartitionsUnsupported] = typeof(AthenaRequestException),
        [AthenaErrorCodes.QueryCancelled] = typeof(AthenaFailureException),
        [AthenaErrorCodes.QueryFailed] = typeof(AthenaFailureException),
        [AthenaErrorCodes.QueryLimitExceeded] = typeof(AthenaLimitException),
        [AthenaErrorCodes.QueryRefused] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.QueryTimeout] = typeof(AthenaLimitException),
        [AthenaErrorCodes.QueryTooLarge] = typeof(AthenaLimitException),
        [AthenaErrorCodes.QuotaExceeded] = typeof(AthenaLimitException),
        [AthenaErrorCodes.RequestFailed] = typeof(AthenaFailureException),
        [AthenaErrorCodes.ResultTooLarge] = typeof(AthenaLimitException),
        [AthenaErrorCodes.ResultTruncated] = typeof(AthenaLimitException),
        [AthenaErrorCodes.RuntimeStatisticsUnavailable] = typeof(AthenaRequestException),
        [AthenaErrorCodes.ScanBudgetExceeded] = typeof(AthenaLimitException),
        [AthenaErrorCodes.ServiceError] = typeof(AthenaFailureException),
        [AthenaErrorCodes.SortIgnoreCaseDisabled] = typeof(AthenaPolicyException),
        [AthenaErrorCodes.Throttled] = typeof(AthenaFailureException),
        [AthenaErrorCodes.ValueOutOfRange] = typeof(AthenaException)
    };

    // The codes a later attempt may help with, as the column "Повторити" of the reference says; ATHENA_QUERY_FAILED depends on what Athena says.
    private static readonly HashSet<string> s_transient =
    [
        AthenaErrorCodes.AuditFailed,
        AthenaErrorCodes.Busy,
        AthenaErrorCodes.CircuitOpen,
        AthenaErrorCodes.JobNotFinished,
        AthenaErrorCodes.QueryTimeout,
        AthenaErrorCodes.QuotaExceeded,
        AthenaErrorCodes.ServiceError,
        AthenaErrorCodes.Throttled
    ];

    private static IEnumerable<string> AllCodes()
        => typeof(AthenaErrorCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!);

    public static TheoryData<string> Codes()
    {
        var data = new TheoryData<string>();

        foreach (var code in AllCodes().Order(StringComparer.Ordinal))
        {
            data.Add(code);
        }

        return data;
    }

    private static IError ErrorOf(string? code, string message = "A message.", Action<ErrorBuilder>? configure = null)
    {
        var builder = ErrorBuilder.New().SetMessage(message);

        if (code is not null)
        {
            builder.SetCode(code);
        }

        configure?.Invoke(builder);

        return builder.Build();
    }

    // ---- the type of an exception

    [Fact]
    public void The_table_of_the_test_names_every_code_and_only_those()
    {
        Assert.Equal(AllCodes().Order(StringComparer.Ordinal), s_types.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void An_error_gets_the_type_the_group_of_its_code_asks_for(string code)
    {
        var exception = AthenaException.Create(ErrorOf(code));

        Assert.Equal(s_types[code], exception.GetType());
        Assert.Equal(code, exception.Code);
        Assert.NotEqual(AthenaErrorGroup.None, exception.Group);
        Assert.Equal(AthenaErrorCodes.GroupOf(code), exception.Group);
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void The_constructors_of_the_subtypes_do_not_change_what_an_error_says(string code)
    {
        var error = ErrorOf(code);
        var type = s_types[code];

        var exception = (AthenaException)Activator.CreateInstance(type, error)!;

        Assert.Same(error, exception.Error);
        Assert.Equal(code, exception.Code);
        Assert.Equal(AthenaErrorCodes.GroupOf(code), exception.Group);
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void Several_errors_get_the_type_of_the_group_of_the_first_code(string code)
    {
        var exception = AthenaException.Create(new[] { ErrorOf(code), ErrorOf(AthenaErrorCodes.InvalidSql) });

        Assert.Equal(s_types[code], exception.GetType());
        Assert.Equal(code, exception.Code);
        Assert.Equal(2, exception.Errors.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ATHENA_NO_SUCH_CODE")]
    [InlineData("athena_throttled")]
    [InlineData("SOMETHING_ELSE")]
    public void A_missing_or_unknown_code_has_no_group_and_gives_the_base_type(string? code)
    {
        Assert.Equal(AthenaErrorGroup.None, AthenaErrorCodes.GroupOf(code));

        var exception = AthenaException.Create(ErrorOf(code));

        Assert.Equal(typeof(AthenaException), exception.GetType());
        Assert.Equal(AthenaErrorGroup.None, exception.Group);
        Assert.False(exception.IsTransient);
    }

    [Fact]
    public void A_message_makes_an_error_without_a_code()
    {
        var exception = AthenaException.Create("Sorting by the nested object `owner` is not supported for Athena.");

        Assert.Equal(typeof(AthenaException), exception.GetType());
        Assert.Null(exception.Code);
        Assert.Equal(AthenaErrorGroup.None, exception.Group);
        Assert.Equal("Sorting by the nested object `owner` is not supported for Athena.", exception.Message);
        Assert.Equal(exception.Message, exception.Error.Message);
        Assert.False(exception.IsTransient);
        Assert.Null(exception.QueryExecutionId);
        Assert.Null(exception.RetryAfter);
        Assert.Null(exception.ResetsAt);
        Assert.Null(exception.Details);
    }

    [Fact]
    public void A_message_with_a_cause_keeps_the_cause()
    {
        var cause = new InvalidOperationException("boom");

        var exception = AthenaException.Create("The statement could not be read.", cause);

        Assert.Same(cause, exception.InnerException);
        Assert.Equal("The statement could not be read.", exception.Message);
        Assert.Null(exception.Code);
    }

    [Fact]
    public void Several_errors_take_the_type_and_the_code_of_the_first()
    {
        var first = ErrorOf(AthenaErrorCodes.Throttled);
        var second = ErrorOf(AthenaErrorCodes.Forbidden);

        var exception = AthenaException.Create(new[] { first, second });

        Assert.IsType<AthenaFailureException>(exception);
        Assert.Equal(AthenaErrorCodes.Throttled, exception.Code);
        Assert.Equal([first, second], exception.Errors);
        Assert.Same(first, exception.Error);
    }

    [Fact]
    public void A_list_of_one_error_is_like_the_error()
    {
        var error = ErrorOf(AthenaErrorCodes.ScanBudgetExceeded);

        var exception = AthenaException.Create(new List<IError> { error });

        Assert.IsType<AthenaLimitException>(exception);
        Assert.Equal([error], exception.Errors);
    }

    [Fact]
    public void An_exception_without_an_error_reads_as_one_without_a_code()
    {
        var exception = AthenaException.Create(Array.Empty<IError>());

        Assert.Equal(typeof(AthenaException), exception.GetType());
        Assert.Null(exception.Code);
        Assert.Equal(AthenaErrorGroup.None, exception.Group);
        Assert.Equal(exception.Message, exception.Error.Message);
    }

    [Fact]
    public void The_factory_refuses_a_missing_error()
    {
        Assert.Throws<ArgumentNullException>(() => AthenaException.Create((IError)null!));
        Assert.Throws<ArgumentNullException>(() => AthenaException.Create((IEnumerable<IError>)null!));
    }

    [Fact]
    public void The_subtypes_are_sealed_and_are_AthenaExceptions_and_GraphQLExceptions()
    {
        foreach (var type in new[] { typeof(AthenaFailureException), typeof(AthenaLimitException), typeof(AthenaPolicyException), typeof(AthenaRequestException) })
        {
            Assert.True(type.IsSealed, type.Name);
            Assert.Equal(typeof(AthenaException), type.BaseType);
        }

        Assert.Equal(typeof(GraphQLException), typeof(AthenaException).BaseType);
        Assert.False(typeof(AthenaException).IsSealed);
    }

    // ---- for Hot Chocolate nothing is different

    [Fact]
    public void It_says_what_the_GraphQLException_of_the_same_errors_says()
    {
        var error = ErrorOf(AthenaErrorCodes.QuotaExceeded, "The quota is used up.");

        var plain = new GraphQLException(error);
        var athena = AthenaException.Create(error);

        Assert.Equal(plain.Message, athena.Message);
        Assert.Equal(plain.Errors, athena.Errors);
        Assert.IsAssignableFrom<GraphQLException>(athena);
    }

    public class Query
    {
        public static IError Error { get; } = ErrorOf(
            AthenaErrorCodes.QuotaExceeded,
            "The quota is used up.",
            builder => builder
                .SetExtension("period", "daily")
                .SetException(new AthenaQueryException("s3://bucket/secret/path failed")));

        public string Plain() => throw new GraphQLException(Error);

        public string Typed() => throw AthenaException.Create(Error);

        public string Policy() => throw new AthenaPolicyException(ErrorOf(AthenaErrorCodes.Forbidden, "Not allowed."));
    }

    [Fact]
    public async Task The_client_gets_the_same_error_as_for_a_GraphQLException()
    {
        var executor = await new ServiceCollection().AddGraphQLServer().AddQueryType<Query>().BuildRequestExecutorAsync();

        var plain = Errors(await executor.ExecuteAsync("{ plain }"));
        var typed = Errors(await executor.ExecuteAsync("{ typed }"));

        Assert.Equal(AthenaErrorCodes.QuotaExceeded, typed.GetProperty("extensions").GetProperty("code").GetString());
        Assert.Equal("The quota is used up.", typed.GetProperty("message").GetString());
        Assert.Equal("daily", typed.GetProperty("extensions").GetProperty("period").GetString());
        Assert.Equal(plain.GetProperty("message").GetString(), typed.GetProperty("message").GetString());
        Assert.Equal(plain.GetProperty("extensions").GetRawText(), typed.GetProperty("extensions").GetRawText());
        Assert.DoesNotContain("secret", typed.GetRawText());
    }

    [Fact]
    public async Task A_subtype_gives_the_error_of_its_code_with_the_path_of_the_field()
    {
        var executor = await new ServiceCollection().AddGraphQLServer().AddQueryType<Query>().BuildRequestExecutorAsync();

        var error = Errors(await executor.ExecuteAsync("{ policy }"));

        Assert.Equal(AthenaErrorCodes.Forbidden, error.GetProperty("extensions").GetProperty("code").GetString());
        Assert.Equal("policy", error.GetProperty("path")[0].GetString());
    }

    private static JsonElement Errors(IExecutionResult result)
    {
        using var document = JsonDocument.Parse(result.ToJson());

        return document.RootElement.GetProperty("errors")[0].Clone();
    }

    // ---- what an exception tells the code that catches it

    [Fact]
    public void The_details_are_the_exception_of_the_error_and_give_the_id_of_the_query()
    {
        var details = new AthenaQueryException("TABLE_NOT_FOUND in s3://bucket") { QueryExecutionId = "q-9", ErrorCategory = 2, ErrorType = 1006 };

        var exception = AthenaException.Create(ErrorOf(
            AthenaErrorCodes.QueryFailed,
            configure: builder => builder.SetException(details).SetExtension("queryExecutionId", "q-from-the-extension")));

        Assert.Same(details, exception.Details);
        Assert.Equal("q-9", exception.QueryExecutionId);
    }

    [Fact]
    public void The_id_of_the_query_comes_from_the_extension_when_there_are_no_details()
    {
        var exception = AthenaException.Create(ErrorOf(
            AthenaErrorCodes.QueryTimeout,
            configure: builder => builder.SetExtension("queryExecutionId", "q-7")));

        Assert.Null(exception.Details);
        Assert.Equal("q-7", exception.QueryExecutionId);
    }

    [Fact]
    public void The_id_of_the_query_is_null_when_nothing_names_it_or_what_names_it_is_no_text()
    {
        Assert.Null(AthenaException.Create(ErrorOf(AthenaErrorCodes.Forbidden)).QueryExecutionId);
        Assert.Null(AthenaException.Create(ErrorOf(AthenaErrorCodes.QueryTimeout, configure: b => b.SetExtension("queryExecutionId", 42))).QueryExecutionId);
        Assert.Null(AthenaException.Create(ErrorOf(AthenaErrorCodes.QueryFailed, configure: b => b.SetException(new InvalidOperationException("x")))).Details);
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void A_code_is_transient_as_the_reference_says(string code)
    {
        var exception = AthenaException.Create(ErrorOf(code));

        Assert.Equal(s_transient.Contains(code), exception.IsTransient);
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(null, null, false)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public void A_failed_query_is_transient_when_athena_says_it_may_be_retried(bool? inDetails, bool? inExtension, bool expected)
    {
        var exception = AthenaException.Create(ErrorOf(
            AthenaErrorCodes.QueryFailed,
            configure: builder =>
            {
                if (inDetails is not null)
                {
                    builder.SetException(new AthenaQueryException("failed") { Retryable = inDetails });
                }

                if (inExtension is not null)
                {
                    builder.SetExtension("retryable", inExtension.Value);
                }
            }));

        Assert.Equal(expected, exception.IsTransient);
    }

    [Fact]
    public void A_cancelled_query_is_not_transient_even_when_athena_calls_it_retryable()
    {
        var exception = AthenaException.Create(ErrorOf(
            AthenaErrorCodes.QueryCancelled,
            configure: builder => builder.SetException(new AthenaQueryException("stopped") { Retryable = true })));

        Assert.False(exception.IsTransient);
    }

    [Fact]
    public void The_circuit_says_when_it_lets_a_query_try_again()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), AthenaException.Create(ErrorOf(AthenaErrorCodes.CircuitOpen, configure: b => b.SetExtension("retryAfterSeconds", 30))).RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(30), AthenaException.Create(ErrorOf(AthenaErrorCodes.CircuitOpen, configure: b => b.SetExtension("retryAfterSeconds", 30L))).RetryAfter);
        Assert.Null(AthenaException.Create(ErrorOf(AthenaErrorCodes.CircuitOpen)).RetryAfter);
        Assert.Null(AthenaException.Create(ErrorOf(AthenaErrorCodes.CircuitOpen, configure: b => b.SetExtension("retryAfterSeconds", "30"))).RetryAfter);
    }

    [Fact]
    public void The_quota_says_when_it_is_renewed()
    {
        var exception = AthenaException.Create(ErrorOf(AthenaErrorCodes.QuotaExceeded, configure: b => b.SetExtension("resetsAt", "2027-03-01T00:00:00Z")));

        Assert.Equal(new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero), exception.ResetsAt);
        Assert.Equal(TimeSpan.Zero, exception.ResetsAt!.Value.Offset);
        Assert.Null(AthenaException.Create(ErrorOf(AthenaErrorCodes.QuotaExceeded)).ResetsAt);
        Assert.Null(AthenaException.Create(ErrorOf(AthenaErrorCodes.QuotaExceeded, configure: b => b.SetExtension("resetsAt", "soon"))).ResetsAt);
        Assert.Null(AthenaException.Create(ErrorOf(AthenaErrorCodes.QuotaExceeded, configure: b => b.SetExtension("resetsAt", 5))).ResetsAt);
    }

    [Fact]
    public void The_time_the_quota_is_renewed_is_the_one_the_quota_writes()
    {
        var resetsAt = new DateTimeOffset(2027, 3, 1, 4, 5, 6, TimeSpan.FromHours(2));
        var usage = new AthenaScanQuotaUsage("DAY", 100, 100, resetsAt);

        var exception = AthenaScanQuotaTracker.Exceeded(usage);

        Assert.IsType<AthenaLimitException>(exception);
        Assert.Equal(resetsAt, exception.ResetsAt);
        Assert.True(exception.IsTransient);
    }

    // ---- what the services give outside a resolver

    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();

    private readonly AthenaOptions _options = new()
    {
        MaxRetries = 0,
        RetryDelay = TimeSpan.FromMilliseconds(1),
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2)
    };

    private AthenaQueryRunner CreateRunner() => new(_athena, Options.Create(_options), NullLogger<AthenaQueryRunner>.Instance);

    private void Starts(Func<Task<StartQueryExecutionResponse>> start)
        => _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>()).Returns(_ => start());

    private void Runs(QueryExecutionState state, AthenaError? error = null, string? reason = null)
        => _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus { State = state, StateChangeReason = reason, AthenaError = error },
                    Statistics = new QueryExecutionStatistics { DataScannedInBytes = 1000, TotalExecutionTimeInMillis = 5 }
                }
            });

    private static Task<StartQueryExecutionResponse> Started() => Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });

    [Fact]
    public async Task The_runner_gives_throttling_as_a_failure_that_may_pass()
    {
        Starts(() => throw new TooManyRequestsException("Too many queries"));

        var exception = await Assert.ThrowsAsync<AthenaFailureException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.Throttled, exception.Code);
        Assert.Equal(AthenaErrorGroup.AthenaFailure, exception.Group);
        Assert.True(exception.IsTransient);
        Assert.Null(exception.QueryExecutionId);
    }

    [Fact]
    public async Task The_runner_gives_a_failed_query_with_the_id_and_what_athena_said()
    {
        Starts(Started);
        Runs(
            QueryExecutionState.FAILED,
            new AthenaError { ErrorCategory = 2, ErrorType = 1006, Retryable = false },
            "TABLE_NOT_FOUND: line 1:15: Table 'zoo_db.nothing' does not exist");

        var exception = await Assert.ThrowsAsync<AthenaFailureException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.QueryFailed, exception.Code);
        Assert.Equal("q-1", exception.QueryExecutionId);
        Assert.False(exception.IsTransient);
        Assert.NotNull(exception.Details);
        Assert.Equal(2, exception.Details!.ErrorCategory);
        Assert.Equal(1006, exception.Details.ErrorType);
        Assert.Contains("zoo_db.nothing", exception.Details.Message);
        Assert.DoesNotContain("zoo_db", exception.Message);
    }

    [Fact]
    public async Task The_runner_gives_a_query_athena_calls_retryable_as_transient()
    {
        Starts(Started);
        Runs(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = 2, ErrorType = 1, Retryable = true }, "slow down");

        var exception = await Assert.ThrowsAsync<AthenaFailureException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.QueryFailed, exception.Code);
        Assert.True(exception.IsTransient);
    }

    [Fact]
    public async Task The_runner_gives_an_error_of_the_service_as_transient()
    {
        Starts(Started);
        Runs(QueryExecutionState.FAILED, new AthenaError { ErrorCategory = 1, ErrorType = 2, Retryable = false }, "internal");

        var exception = await Assert.ThrowsAsync<AthenaFailureException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.ServiceError, exception.Code);
        Assert.True(exception.IsTransient);
    }

    [Fact]
    public async Task The_runner_gives_a_cancelled_query_as_a_failure_nobody_should_repeat()
    {
        Starts(Started);
        Runs(QueryExecutionState.CANCELLED, reason: "Cancelled by somebody");

        var exception = await Assert.ThrowsAsync<AthenaFailureException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.QueryCancelled, exception.Code);
        Assert.Equal("q-1", exception.QueryExecutionId);
        Assert.False(exception.IsTransient);
    }

    [Fact]
    public async Task The_runner_gives_a_rejected_call_with_the_code_of_aws()
    {
        Starts(() => throw new InvalidRequestException("Workgroup nothing is not found") { ErrorCode = "InvalidRequestException" });

        var exception = await Assert.ThrowsAsync<AthenaFailureException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Code);
        Assert.Equal("InvalidRequestException", exception.Details!.AwsErrorCode);
        Assert.False(exception.IsTransient);
    }

    [Fact]
    public async Task The_runner_gives_a_timeout_as_a_limit_with_the_id_of_the_query()
    {
        _options.QueryTimeout = TimeSpan.FromMilliseconds(30);
        Starts(Started);
        Runs(QueryExecutionState.RUNNING);

        var exception = await Assert.ThrowsAsync<AthenaLimitException>(() => CreateRunner().ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.QueryTimeout, exception.Code);
        Assert.Equal("q-1", exception.QueryExecutionId);
        Assert.True(exception.IsTransient);
    }

    [Fact]
    public async Task The_runner_gives_a_statement_that_is_too_long_as_a_limit_nobody_should_repeat()
    {
        _options.MaxQueryLength = 8;
        Starts(Started);

        var exception = await Assert.ThrowsAsync<AthenaLimitException>(() => CreateRunner().ExecuteAsync("SELECT 1 FROM zoo_db.animals"));

        Assert.Equal(AthenaErrorCodes.QueryTooLarge, exception.Code);
        Assert.False(exception.IsTransient);
        await _athena.DidNotReceive().StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_open_circuit_says_when_to_come_back()
    {
        _options.CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = 1, BreakDuration = TimeSpan.FromMinutes(5) };
        Starts(() => throw new TooManyRequestsException("Too many queries"));
        var runner = CreateRunner();

        await Assert.ThrowsAsync<AthenaFailureException>(() => runner.ExecuteAsync("SELECT 1"));
        var exception = await Assert.ThrowsAsync<AthenaFailureException>(() => runner.ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.CircuitOpen, exception.Code);
        Assert.True(exception.IsTransient);
        Assert.NotNull(exception.RetryAfter);
        Assert.InRange(exception.RetryAfter!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task The_factory_gives_a_statement_that_is_not_a_select_as_an_AthenaException_outside_any_resolver()
    {
        await using var provider = new ServiceCollection()
            .AddSingleton(_athena)
            .AddAthenaGateway()
            .BuildServiceProvider();

        var factory = provider.GetRequiredService<IAthenaQueryFactory>();

        var exception = await Assert.ThrowsAnyAsync<AthenaException>(
            async () => await factory.Sql<Zoo>("DELETE FROM zoo_db.animals").ToListAsync());

        Assert.Equal(AthenaErrorCodes.InvalidSql, exception.Code);
        Assert.Equal(AthenaErrorGroup.Server, exception.Group);
        Assert.Equal(typeof(AthenaException), exception.GetType());
    }

    public class Zoo
    {
        public int Id { get; set; }
    }
}

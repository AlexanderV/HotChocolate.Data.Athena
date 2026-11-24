using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-22: a repeated request of a client does not start a second query in Athena.
public class IdempotencyKeyTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly List<StartQueryExecutionRequest> _starts = [];

    public IdempotencyKeyTests()
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _starts.Add(call.Arg<StartQueryExecutionRequest>());
                return new StartQueryExecutionResponse { QueryExecutionId = $"q-{_starts.Count}" };
            });
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse { QueryExecution = Execution(QueryExecutionState.SUCCEEDED) });
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
    }

    [Fact]
    public async Task Without_a_key_every_start_has_a_token_of_its_own()
    {
        await RunAsync("SELECT 1");
        await RunAsync("SELECT 1");

        Assert.NotEqual(_starts[0].ClientRequestToken, _starts[1].ClientRequestToken);
    }

    [Fact]
    public async Task The_same_key_and_statement_give_the_same_token()
    {
        await RunAsync(new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k-1" });
        await RunAsync(new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k-1" });

        Assert.Equal(_starts[0].ClientRequestToken, _starts[1].ClientRequestToken);
    }

    [Fact]
    public async Task The_token_is_as_long_as_Athena_wants_and_does_not_show_the_key()
    {
        await RunAsync(new AthenaStatement("SELECT 1", []) { IdempotencyKey = "my-secret-key" });

        var token = _starts[0].ClientRequestToken;
        Assert.Equal(64, token.Length);
        Assert.Matches("^[0-9a-f]{64}$", token);
        Assert.DoesNotContain("secret", token);
    }

    [Fact]
    public async Task Anything_that_makes_the_query_another_one_makes_the_token_another()
    {
        var statements = new[]
        {
            new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k-1" },
            new AthenaStatement("SELECT 2", []) { IdempotencyKey = "k-1" },
            new AthenaStatement("SELECT 1", ["'x'"]) { IdempotencyKey = "k-1" },
            new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k-2" },
            new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k-1", Principal = "tenant-a" },
            new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k-1", WorkGroup = "reports" }
        };

        foreach (var statement in statements)
        {
            await RunAsync(statement);
        }

        Assert.Equal(statements.Length, _starts.Select(s => s.ClientRequestToken).Distinct().Count());
    }

    [Fact]
    public async Task The_parts_of_a_statement_cannot_be_moved_into_each_other()
    {
        await RunAsync(new AthenaStatement("SELECT 1", ["'a'", "'b'"]) { IdempotencyKey = "k" });
        await RunAsync(new AthenaStatement("SELECT 1", ["'a', 'b'"]) { IdempotencyKey = "k" });
        await RunAsync(new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k\nSELECT 1" });
        await RunAsync(new AthenaStatement("SELECT 1\nk", []) { IdempotencyKey = string.Empty });

        Assert.Equal(4, _starts.Select(s => s.ClientRequestToken).Distinct().Count());
    }

    // A restart must start a query: the token of the failed one would hand back the failed query.
    [Fact]
    public async Task A_restart_after_a_retryable_failure_has_a_token_of_its_own_and_so_has_the_same_restart_of_a_repeat()
    {
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new GetQueryExecutionResponse { QueryExecution = Execution(QueryExecutionState.FAILED, retryable: true) },
                new GetQueryExecutionResponse { QueryExecution = Execution(QueryExecutionState.SUCCEEDED) },
                new GetQueryExecutionResponse { QueryExecution = Execution(QueryExecutionState.FAILED, retryable: true) },
                new GetQueryExecutionResponse { QueryExecution = Execution(QueryExecutionState.SUCCEEDED) });

        await RunAsync(new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k-1", MaxRetries = 1 });
        await RunAsync(new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k-1", MaxRetries = 1 });

        Assert.Equal(4, _starts.Count);
        Assert.NotEqual(_starts[0].ClientRequestToken, _starts[1].ClientRequestToken);
        Assert.Equal(_starts[0].ClientRequestToken, _starts[2].ClientRequestToken);
        Assert.Equal(_starts[1].ClientRequestToken, _starts[3].ClientRequestToken);
    }

    [Fact]
    public async Task A_repeated_start_of_a_query_in_the_background_returns_to_the_same_query()
    {
        var runner = Runner();
        var statement = new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k-1" };

        await runner.BeginAsync(statement);
        await runner.BeginAsync(statement);

        Assert.Equal(_starts[0].ClientRequestToken, _starts[1].ClientRequestToken);
    }

    [Fact]
    public async Task The_key_of_the_request_and_the_path_of_the_field_reach_the_statement()
    {
        var runner = await GatewayAsync("{ logs { id } }", _ => "k-7");

        var key = runner.LastStatement!.IdempotencyKey!;
        Assert.StartsWith("k-7" + (char)10, key);
        Assert.Contains("logs", key);
    }

    [Fact]
    public async Task Without_a_provider_the_statement_has_no_key()
    {
        var runner = await GatewayAsync("{ logs { id } }", null);

        Assert.Null(runner.LastStatement!.IdempotencyKey);
    }

    [Fact]
    public async Task A_provider_with_no_key_leaves_the_statement_without_one()
    {
        var runner = await GatewayAsync("{ logs { id } }", _ => null);

        Assert.Null(runner.LastStatement!.IdempotencyKey);
    }

    [Fact]
    public async Task The_provider_is_asked_once_per_request()
    {
        var asked = 0;

        var runner = await GatewayAsync(
            "{ a: logs { id } b: logs(take: 5) { id } }",
            _ =>
            {
                Interlocked.Increment(ref asked);
                return "k";
            });

        Assert.Equal(1, asked);
        Assert.Equal(2, runner.Statements.Count);
    }

    // ---- support

    private AthenaQueryRunner Runner()
        => new(
            _athena,
            Options.Create(new AthenaOptions { PollInterval = TimeSpan.FromMilliseconds(1), MaxPollInterval = TimeSpan.FromMilliseconds(2), RetryDelay = TimeSpan.FromMilliseconds(1) }),
            NullLogger<AthenaQueryRunner>.Instance);

    private Task RunAsync(AthenaStatement statement) => Runner().ExecuteAsync(statement);

    private static async Task<FakeRunner> GatewayAsync(string query, Func<IServiceProvider, string?>? key)
    {
        var runner = new FakeRunner();
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            runner,
            configureSchema: builder =>
            {
                if (key is not null)
                {
                    builder.Services.AddAthenaIdempotencyKey(key);
                }
            });

        await executor.ExecuteAsync(query);

        return runner;
    }

    private static QueryExecution Execution(QueryExecutionState state, bool retryable = false)
        => new()
        {
            StatementType = StatementType.DML,
            Status = new QueryExecutionStatus
            {
                State = state,
                AthenaError = state == QueryExecutionState.FAILED
                    ? new AthenaError { ErrorCategory = 1, ErrorType = 5, Retryable = retryable }
                    : null
            }
        };

    public class Query
    {
        [UseFiltering]
        public IExecutable<Log> GetLogs(IResolverContext context, int? take = null)
        {
            var query = context.AthenaQuery<Log>("logs");

            return take is { } n ? query.Take(n) : query;
        }
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;
    }
}

using System.Text;
using System.Text.Json;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-10: a query that is started, asked about and stopped by its id, without anyone waiting for it.
public class LongRunningQueryTests
{
    private static readonly byte[] s_key = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
    private static readonly AsyncLocal<string?> s_principal = new();

    private readonly JobRunner _runner = new();

    // ---- the runner

    [Fact]
    public async Task Beginning_a_query_returns_its_id_without_waiting_for_it()
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });

        var id = await new AthenaQueryRunner(athena, Options.Create(new AthenaOptions()), NullLogger<AthenaQueryRunner>.Instance)
            .BeginAsync("SELECT 1");

        Assert.Equal("q-1", id);
        await athena.DidNotReceive().GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
        await athena.DidNotReceive().GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Beginning_a_query_holds_no_place_of_the_gateway()
    {
        var athena = Substitute.For<IAmazonAthena>();
        var count = 0;
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new StartQueryExecutionResponse { QueryExecutionId = $"q-{Interlocked.Increment(ref count)}" });

        var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions { MaxConcurrentQueries = 1, MaxQueuedQueries = 0 }),
            NullLogger<AthenaQueryRunner>.Instance);

        // None of the ten has to wait for a place, none is refused as busy.
        var ids = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => runner.BeginAsync("SELECT 1")));

        Assert.Equal(10, ids.Distinct().Count());
    }

    [Fact]
    public async Task A_statement_that_is_too_long_is_refused_before_it_starts()
    {
        var athena = Substitute.For<IAmazonAthena>();
        var runner = new AthenaQueryRunner(athena, Options.Create(new AthenaOptions { MaxQueryLength = 20 }), NullLogger<AthenaQueryRunner>.Instance);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.BeginAsync("SELECT 1 FROM a_table_with_a_long_name"));

        Assert.Equal(AthenaErrorCodes.QueryTooLarge, exception.Errors[0].Code);
        await athena.DidNotReceive().StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("QUEUED", AthenaJobStatus.Queued)]
    [InlineData("RUNNING", AthenaJobStatus.Running)]
    [InlineData("SUCCEEDED", AthenaJobStatus.Succeeded)]
    public async Task The_state_of_a_query_is_read_by_its_id(string state, AthenaJobStatus expected)
    {
        var runner = CreateRunner(out var athena);
        SetState(athena, QueryExecutionState.FindValue(state));

        var result = await runner.GetStateAsync("q-1");

        Assert.Equal(expected, result.Status);
        Assert.Equal("q-1", result.QueryExecutionId);
        Assert.Equal(2048, result.Statistics!.DataScannedInBytes);
        Assert.Equal(state == "SUCCEEDED", result.IsFinished);
        Assert.Null(result.ErrorCode);
    }

    [Fact]
    public async Task A_failed_query_has_a_general_message_and_a_code()
    {
        var runner = CreateRunner(out var athena);
        SetState(athena, QueryExecutionState.FAILED, reason: "Table s3://secret-bucket/path not found");

        var result = await runner.GetStateAsync("q-1");

        Assert.Equal(AthenaJobStatus.Failed, result.Status);
        Assert.True(result.IsFinished);
        Assert.Equal(AthenaErrorCodes.QueryFailed, result.ErrorCode);
        Assert.DoesNotContain("secret-bucket", result.Message);
    }

    [Fact]
    public async Task The_text_of_Athena_is_shown_when_the_server_asks_for_details()
    {
        var athena = Substitute.For<IAmazonAthena>();
        var runner = new AthenaQueryRunner(athena, Options.Create(new AthenaOptions { IncludeErrorDetails = true }), NullLogger<AthenaQueryRunner>.Instance);
        SetState(athena, QueryExecutionState.FAILED, reason: "Table not found");

        Assert.Contains("Table not found", (await runner.GetStateAsync("q-1")).Message);
    }

    [Fact]
    public async Task A_cancelled_query_says_so()
    {
        var runner = CreateRunner(out var athena);
        SetState(athena, QueryExecutionState.CANCELLED);

        var result = await runner.GetStateAsync("q-1");

        Assert.Equal(AthenaJobStatus.Cancelled, result.Status);
        Assert.Equal(AthenaErrorCodes.QueryCancelled, result.ErrorCode);
    }

    [Fact]
    public async Task Cancelling_stops_the_query_and_returns_its_state()
    {
        var runner = CreateRunner(out var athena);
        SetState(athena, QueryExecutionState.RUNNING);

        var result = await runner.CancelAsync("q-1");

        await athena.Received(1).StopQueryExecutionAsync(
            Arg.Is<StopQueryExecutionRequest>(r => r.QueryExecutionId == "q-1"),
            Arg.Any<CancellationToken>());
        Assert.Equal(AthenaJobStatus.Running, result.Status);
    }

    [Fact]
    public async Task A_query_Athena_does_not_know_is_a_failed_request()
    {
        var runner = CreateRunner(out var athena);
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns<GetQueryExecutionResponse>(_ => throw new InvalidRequestException("QueryExecution was not found"));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.GetStateAsync("q-1"));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Errors[0].Code);
    }

    [Fact]
    public async Task A_query_runs_with_the_client_of_its_principal()
    {
        var other = Substitute.For<IAmazonAthena>();
        SetState(other, QueryExecutionState.RUNNING);
        var shared = Substitute.For<IAmazonAthena>();
        var runner = new AthenaQueryRunner(shared, Options.Create(new AthenaOptions()), NullLogger<AthenaQueryRunner>.Instance, new FixedClient(other));

        await runner.GetStateAsync("q-1", "alice");

        await other.Received(1).GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
        await shared.DidNotReceive().GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    // ---- the executable and the service

    [Fact]
    public async Task Starting_a_query_returns_a_handle_and_runs_nothing_else()
    {
        var json = await ExecuteAsync("{ startEvents }");

        Assert.NotEmpty(Handle(json, "startEvents"));
        Assert.Equal(["""SELECT "id" FROM "events" LIMIT 100"""], _runner.Begun);
        Assert.Empty(_runner.Executed);
        Assert.DoesNotContain("q-1", Handle(json, "startEvents"));
    }

    [Fact]
    public async Task The_handle_gives_the_state_cancels_and_reads()
    {
        var handle = Handle(await ExecuteAsync("{ startEvents }"), "startEvents");

        _runner.Status = AthenaJobStatus.Running;
        Assert.Equal("Running q-1", Field(await ExecuteAsync($"{{ jobState(handle: \"{handle}\") }}"), "jobState"));

        var cancelled = Field(await ExecuteAsync($"{{ cancelJob(handle: \"{handle}\") }}"), "cancelJob");
        Assert.Equal("Running q-1", cancelled);
        Assert.Equal(["q-1"], _runner.Cancelled);

        _runner.Status = AthenaJobStatus.Succeeded;
        Assert.Equal("e-1,e-2", Field(await ExecuteAsync($"{{ readJob(handle: \"{handle}\") }}"), "readJob"));
        Assert.Equal([("q-1", null, 100)], _runner.Reads);
    }

    [Fact]
    public async Task The_rows_of_a_query_that_has_not_succeeded_are_not_read()
    {
        var handle = Handle(await ExecuteAsync("{ startEvents }"), "startEvents");
        _runner.Status = AthenaJobStatus.Running;

        var json = await ExecuteAsync($"{{ readJob(handle: \"{handle}\") }}");

        Assert.Contains(AthenaErrorCodes.JobNotFinished, json);
        Assert.Empty(_runner.Reads);
    }

    [Fact]
    public async Task The_next_page_is_read_by_the_token_of_the_one_before()
    {
        var handle = Handle(await ExecuteAsync("{ startEvents }"), "startEvents");
        _runner.Status = AthenaJobStatus.Succeeded;

        await ExecuteAsync($"{{ readJob(handle: \"{handle}\", token: \"o:2\") }}");

        Assert.Equal([("q-1", "o:2", 100)], _runner.Reads);
        Assert.Equal(0, _runner.StateCalls);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("e1FDLTF9.AAAA")]
    [InlineData("")]
    public async Task A_handle_that_was_not_issued_is_refused(string handle)
    {
        var json = await ExecuteAsync($"{{ jobState(handle: \"{handle}\") }}");

        Assert.Contains(AthenaErrorCodes.InvalidJob, json);
        Assert.Equal(0, _runner.StateCalls);
    }

    [Fact]
    public async Task A_changed_handle_is_refused()
    {
        var handle = Handle(await ExecuteAsync("{ startEvents }"), "startEvents");
        var dot = handle.IndexOf('.');
        var forged = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new[] { "q-other" })) + handle[dot..];

        var json = await ExecuteAsync($"{{ jobState(handle: \"{forged}\") }}");

        Assert.Contains(AthenaErrorCodes.InvalidJob, json);
        Assert.Equal(0, _runner.StateCalls);
    }

    [Fact]
    public async Task A_handle_belongs_to_the_principal_it_was_issued_to()
    {
        s_principal.Value = "alice";
        var handle = Handle(await ExecuteAsync("{ startEvents }", principals: true), "startEvents");

        Assert.Equal("alice", _runner.BegunStatements[0].Principal);

        s_principal.Value = "bob";
        var json = await ExecuteAsync($"{{ jobState(handle: \"{handle}\") }}", principals: true);

        Assert.Contains(AthenaErrorCodes.InvalidJob, json);

        s_principal.Value = "alice";
        _runner.Status = AthenaJobStatus.Running;
        Assert.Equal("Running q-1", Field(await ExecuteAsync($"{{ jobState(handle: \"{handle}\") }}", principals: true), "jobState"));
        Assert.Equal("alice", _runner.LastStatePrincipal);
    }

    [Fact]
    public async Task A_cursor_is_not_taken_for_a_handle()
    {
        var cursor = new Sql.AthenaStoredResultCursor("q-1", null, 10, 0, DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Encode(new Sql.AthenaCursorKeys(s_key), "SELECT 1");

        var json = await ExecuteAsync($"{{ jobState(handle: \"{cursor}\") }}");

        Assert.Contains(AthenaErrorCodes.InvalidJob, json);
    }

    [Fact]
    public async Task Without_a_signing_key_a_query_is_not_started()
    {
        var json = await ExecuteAsync("{ tryStart }", configure: o => o.CursorSigningKey = null);

        Assert.Contains("CursorSigningKey", Field(json, "tryStart"));
        Assert.Empty(_runner.Begun);
    }

    [Fact]
    public async Task The_checks_of_an_ordinary_read_apply()
    {
        var json = await ExecuteAsync("{ startDated }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Begun);
    }

    [Fact]
    public async Task The_rows_are_limited_like_those_of_a_list()
    {
        await ExecuteAsync("{ startLimited }");

        Assert.Equal(["""SELECT "id" FROM "events" LIMIT 20"""], _runner.Begun);
    }

    [Fact]
    public async Task The_start_counts_against_the_queries_of_the_request()
    {
        var json = await ExecuteAsync("{ startEvents startLimited }", configure: o => o.MaxQueriesPerRequest = 1);

        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, json);
        Assert.Single(_runner.Begun);
    }

    [Fact]
    public async Task A_request_that_has_used_up_its_scan_budget_starts_nothing()
    {
        // The query before it scanned 5000 bytes.
        var json = await ExecuteAsync("{ readThenStart }", configure: o => o.MaxScannedBytesPerRequest = 1000);

        Assert.Contains(AthenaErrorCodes.ScanBudgetExceeded, Field(json, "readThenStart"));
        Assert.Empty(_runner.Begun);
    }

    [Fact]
    public async Task The_start_leaves_an_audit_entry()
    {
        var entries = new List<AthenaAuditEntry>();

        await ExecuteAsync("{ startEvents }", configureServices: s => s.AddAthenaAudit((entry, _) =>
        {
            lock (entries)
            {
                entries.Add(entry);
            }

            return ValueTask.CompletedTask;
        }));

        var entry = Assert.Single(entries);
        Assert.Equal(AthenaAuditOutcome.Succeeded, entry.Outcome);
        Assert.Equal("q-1", entry.QueryExecutionId);
        Assert.Equal(0, entry.DataScannedInBytes);
    }

    [Fact]
    public async Task A_runner_that_cannot_run_queries_on_its_own_says_so()
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(new FakeRunner());
        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(o => o.CursorSigningKey = s_key)
            .AddGraphQLServer()
            .AddQueryType<Query>());

        var json = (await executor.ExecuteAsync("{ tryStart }")).ToJson();

        Assert.Contains("IAthenaJobRunner", Field(json, "tryStart"));
    }

    // ---- helpers

    private async Task<string> ExecuteAsync(
        string query,
        Action<AthenaOptions>? configure = null,
        bool principals = false,
        Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        if (principals)
        {
            services.AddAthenaPrincipal(_ => s_principal.Value);
        }

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(o =>
            {
                o.CursorSigningKey = s_key;
                o.DefaultLimit = 100;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    private static string Handle(string json, string field) => Field(json, field);

    private static string Field(string json, string field)
        => JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty(field).GetString()!;

    private static AthenaQueryRunner CreateRunner(out IAmazonAthena athena)
    {
        athena = Substitute.For<IAmazonAthena>();

        return new AthenaQueryRunner(athena, Options.Create(new AthenaOptions()), NullLogger<AthenaQueryRunner>.Instance);
    }

    private static void SetState(IAmazonAthena athena, QueryExecutionState state, string? reason = null)
        => athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus { State = state, StateChangeReason = reason },
                    Statistics = new QueryExecutionStatistics { DataScannedInBytes = 2048 }
                }
            });

    private sealed class FixedClient(IAmazonAthena client) : IAthenaClientFactory
    {
        public IAmazonAthena CreateClient(string principal) => client;
    }

    private sealed class JobRunner : IAthenaQueryRunner, IAthenaStoredResultRunner, IAthenaJobRunner
    {
        public List<string> Begun { get; } = [];

        public List<AthenaStatement> BegunStatements { get; } = [];

        public List<string> Executed { get; } = [];

        public List<string> Cancelled { get; } = [];

        public List<(string QueryExecutionId, string? Token, int MaxRows)> Reads { get; } = [];

        public AthenaJobStatus Status { get; set; } = AthenaJobStatus.Running;

        public int StateCalls { get; private set; }

        public string? LastStatePrincipal { get; private set; }

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Executed.Add(statement.Sql);

            return Task.FromResult(new AthenaResultSet(
                [],
                [],
                new AthenaQueryStatistics("q-read", 5000, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, ReusedPreviousResult: false)));
        }

        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<AthenaResultPage> ReadAsync(string queryExecutionId, string? pageToken, int maxRows, string? principal = null, CancellationToken cancellationToken = default)
        {
            Reads.Add((queryExecutionId, pageToken, maxRows));

            return Task.FromResult(new AthenaResultPage(
                new AthenaResultSet(["id", "kind"], [["e-1", "a"], ["e-2", "b"]]),
                NextToken: null));
        }

        public Task<string> BeginAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Begun.Add(statement.Sql);
            BegunStatements.Add(statement);

            return Task.FromResult("q-1");
        }

        public Task<AthenaJobState> GetStateAsync(string queryExecutionId, string? principal = null, CancellationToken cancellationToken = default)
        {
            StateCalls++;
            LastStatePrincipal = principal;

            return Task.FromResult(new AthenaJobState(queryExecutionId, Status));
        }

        public Task<AthenaJobState> CancelAsync(string queryExecutionId, string? principal = null, CancellationToken cancellationToken = default)
        {
            Cancelled.Add(queryExecutionId);

            return GetStateAsync(queryExecutionId, principal, cancellationToken);
        }
    }

    public class Query
    {
        public Task<string> GetStartEvents(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").StartJobAsync(ct);

        // Hot Chocolate hides the text of an exception from the response.
        public async Task<string> GetTryStart(IResolverContext context, CancellationToken ct)
        {
            try
            {
                return await context.AthenaQuery<Event>("events").StartJobAsync(ct);
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        public async Task<string> GetReadThenStart(IResolverContext context, CancellationToken ct)
        {
            await context.AthenaQuery<Event>("events").ToListAsync(ct);

            try
            {
                return await context.AthenaQuery<Event>("events").StartJobAsync(ct);
            }
            catch (GraphQLException ex)
            {
                return ex.Errors[0].Code!;
            }
        }

        public Task<string> GetStartLimited(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").Take(20).StartJobAsync(ct);

        public Task<string> GetStartDated(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<DatedEvent>("dated_events").StartJobAsync(ct);

        public async Task<string> GetJobState(string handle, [Service] IAthenaJobs jobs, CancellationToken ct)
        {
            var state = await jobs.GetStateAsync(handle, ct);
            return $"{state.Status} {state.QueryExecutionId}";
        }

        public async Task<string> GetCancelJob(string handle, [Service] IAthenaJobs jobs, CancellationToken ct)
        {
            var state = await jobs.CancelAsync(handle, ct);
            return $"{state.Status} {state.QueryExecutionId}";
        }

        public async Task<string> GetReadJob(string handle, string? token, [Service] IAthenaJobs jobs, CancellationToken ct)
        {
            var page = await jobs.ReadAsync(handle, token, 100, ct);
            return string.Join(',', Metadata.AthenaRowMapper.Map<Event>(page.Result).Select(e => e.Id));
        }
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }

    public class DatedEvent
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }
    }
}

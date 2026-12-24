using System.Text.Json;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// TEN-01
public class PrincipalClientTests
{
    private readonly IAmazonAthena _default = Athena("q-default");
    private readonly Dictionary<string, IAmazonAthena> _created = [];
    private readonly List<string> _requested = [];

    private readonly AthenaOptions _options = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(1),
        MaxPollInterval = TimeSpan.FromMilliseconds(2),
        MaxRetries = 0
    };

    // ---- the runner

    [Fact]
    public async Task A_statement_runs_with_the_client_of_its_principal()
    {
        var result = await Runner().ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" });

        Assert.Equal("q-acme-1", result.Statistics!.QueryExecutionId);

        var client = _created["acme-1"];

        await client.Received(1).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
        await client.Received().GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
        await client.Received(1).GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>());
        Assert.Empty(_default.ReceivedCalls());
    }

    [Fact]
    public async Task A_statement_without_a_principal_runs_with_the_client_of_the_gateway()
    {
        var result = await Runner().ExecuteAsync("SELECT 1");

        Assert.Equal("q-default", result.Statistics!.QueryExecutionId);
        Assert.Empty(_requested);
    }

    [Fact]
    public async Task Without_a_factory_a_principal_runs_with_the_client_of_the_gateway()
    {
        using var runner = new AthenaQueryRunner(_default, Options.Create(_options));

        var result = await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" });

        Assert.Equal("q-default", result.Statistics!.QueryExecutionId);
    }

    [Fact]
    public async Task A_client_is_created_once_per_principal()
    {
        using var runner = Runner();

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" });
        await runner.ExecuteAsync(new AthenaStatement("SELECT 2", []) { Principal = "acme" });
        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "globex" });

        Assert.Equal(["acme", "globex"], _requested);
        await _created["acme-1"].Received(2).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
        await _created["globex-1"].Received(1).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stored_result_is_read_with_the_client_of_the_principal()
    {
        using var runner = Runner();

        await runner.ReadAsync("q-1", null, 10, "acme");

        await _created["acme-1"].Received(1).GetQueryResultsAsync(
            Arg.Is<GetQueryResultsRequest>(r => r.QueryExecutionId == "q-1"),
            Arg.Any<CancellationToken>());
        Assert.Empty(_default.ReceivedCalls());
    }

    // ---- result reuse

    [Fact]
    public async Task Athena_does_not_reuse_results_for_a_client_of_a_principal()
    {
        _options.ResultReuseMaxAge = TimeSpan.FromMinutes(10);
        using var runner = Runner();

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" });
        await runner.ExecuteAsync("SELECT 1");

        await _created["acme-1"].Received(1).StartQueryExecutionAsync(
            Arg.Is<StartQueryExecutionRequest>(r => r.ResultReuseConfiguration == null),
            Arg.Any<CancellationToken>());
        await _default.Received(1).StartQueryExecutionAsync(
            Arg.Is<StartQueryExecutionRequest>(r => r.ResultReuseConfiguration.ResultReuseByAgeConfiguration.MaxAgeInMinutes == 10),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_server_can_allow_result_reuse_for_principals()
    {
        _options.ResultReuseMaxAge = TimeSpan.FromMinutes(10);
        _options.ResultReuseForPrincipals = true;
        using var runner = Runner();

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" });

        await _created["acme-1"].Received(1).StartQueryExecutionAsync(
            Arg.Is<StartQueryExecutionRequest>(r => r.ResultReuseConfiguration.ResultReuseByAgeConfiguration.Enabled == true),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Without_a_factory_results_are_reused_for_a_principal_too()
    {
        _options.ResultReuseMaxAge = TimeSpan.FromMinutes(10);
        using var runner = new AthenaQueryRunner(_default, Options.Create(_options));

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" });

        await _default.Received(1).StartQueryExecutionAsync(
            Arg.Is<StartQueryExecutionRequest>(r => r.ResultReuseConfiguration != null),
            Arg.Any<CancellationToken>());
    }

    // ---- the clients the gateway keeps

    [Fact]
    public void The_client_that_was_idle_longest_leaves_when_there_are_too_many()
    {
        _options.MaxPrincipalClients = 2;
        using var pool = Pool();

        pool.Rent("a").Dispose();
        pool.Rent("b").Dispose();
        pool.Rent("a").Dispose();
        pool.Rent("c").Dispose();

        _created["b-1"].Received(1).Dispose();
        _created["a-1"].DidNotReceive().Dispose();
        _created["c-1"].DidNotReceive().Dispose();

        // The principal that lost its client gets a new one.
        pool.Rent("b").Dispose();

        Assert.Equal(["a", "b", "c", "b"], _requested);
    }

    [Fact]
    public void A_client_that_is_in_use_stays()
    {
        _options.MaxPrincipalClients = 1;
        using var pool = Pool();

        var first = pool.Rent("a");
        var second = pool.Rent("b");

        _created["a-1"].DidNotReceive().Dispose();
        _created["b-1"].DidNotReceive().Dispose();

        first.Dispose();
        second.Dispose();
        pool.Rent("c").Dispose();

        _created["a-1"].Received(1).Dispose();
        _created["b-1"].Received(1).Dispose();
    }

    [Fact]
    public async Task An_old_client_is_replaced_and_disposed_when_nobody_uses_it()
    {
        _options.PrincipalClientLifetime = TimeSpan.FromMilliseconds(50);
        using var pool = Pool();

        var running = pool.Rent("a");
        await Task.Delay(120);

        var next = pool.Rent("a");

        Assert.Same(_created["a-2"], next.Client);
        _created["a-1"].DidNotReceive().Dispose();

        running.Dispose();

        _created["a-1"].Received(1).Dispose();
        next.Dispose();
        _created["a-2"].DidNotReceive().Dispose();
    }

    [Fact]
    public void The_gateway_disposes_the_clients_it_asked_for_and_not_its_own()
    {
        var pool = Pool();
        pool.Rent("a").Dispose();
        pool.Rent(null).Dispose();

        pool.Dispose();

        _created["a-1"].Received(1).Dispose();
        _default.DidNotReceive().Dispose();
    }

    // ---- a principal without a client

    [Fact]
    public async Task The_client_does_not_see_why_no_client_could_be_created()
    {
        using var runner = new AthenaQueryRunner(
            _default,
            Options.Create(_options),
            clientFactory: new Factory(_ => throw new InvalidOperationException("arn:aws:iam::123456789012:role/tenant-acme cannot be assumed")));

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(
            () => runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" }))).Errors[0];

        Assert.Equal(AthenaErrorCodes.RequestFailed, error.Code);
        Assert.Equal("Athena cannot be reached for this request.", error.Message);
        Assert.Contains("123456789012", Assert.IsType<AthenaQueryException>(error.Exception).Message);
        Assert.Empty(_default.ReceivedCalls());
    }

    [Fact]
    public async Task A_factory_can_refuse_a_principal_with_an_error_of_its_own()
    {
        using var runner = new AthenaQueryRunner(
            _default,
            Options.Create(_options),
            clientFactory: new Factory(_ => throw new GraphQLException(ErrorBuilder.New().SetMessage("Unknown tenant.").SetCode("TENANT_UNKNOWN").Build())));

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(
            () => runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "nobody" }))).Errors[0];

        Assert.Equal("TENANT_UNKNOWN", error.Code);
    }

    [Fact]
    public async Task A_failed_attempt_is_not_kept()
    {
        var attempts = 0;
        using var runner = new AthenaQueryRunner(
            _default,
            Options.Create(_options),
            clientFactory: new Factory(principal => ++attempts == 1 ? throw new InvalidOperationException("STS is down") : Athena($"q-{principal}")));

        await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" }));

        var result = await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" });

        Assert.Equal("q-acme", result.Statistics!.QueryExecutionId);
    }

    // ---- a running query at shutdown

    [Fact]
    public async Task A_query_that_runs_at_shutdown_is_stopped_with_the_client_that_started_it()
    {
        var client = Athena("q-acme", QueryExecutionState.RUNNING);
        var runner = new AthenaQueryRunner(_default, Options.Create(_options), clientFactory: new Factory(_ => client));

        var running = runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" });

        await WaitUntilAsync(() => client.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAmazonAthena.GetQueryExecutionAsync)));
        await runner.DisposeAsync();

        await client.Received(1).StopQueryExecutionAsync(
            Arg.Is<StopQueryExecutionRequest>(r => r.QueryExecutionId == "q-acme"),
            Arg.Any<CancellationToken>());
        await _default.DidNotReceive().StopQueryExecutionAsync(Arg.Any<StopQueryExecutionRequest>(), Arg.Any<CancellationToken>());

        _ = running.ContinueWith(t => t.Exception, TaskScheduler.Default);
    }

    // ---- the cache of the gateway

    [Fact]
    public async Task Principals_do_not_share_a_cached_result()
    {
        var inner = new CountingRunner();
        var runner = new CachingAthenaQueryRunner(inner, Options.Create(new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) }));

        var acme = await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" });
        var globex = await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "globex" });
        var nobody = await runner.ExecuteAsync("SELECT 1");
        var acmeAgain = await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" });

        Assert.Equal(["acme", "globex", null], inner.Principals);
        Assert.False(globex.FromCache);
        Assert.False(nobody.FromCache);
        Assert.True(acmeAgain.FromCache);
        Assert.Equal(acme.Rows, acmeAgain.Rows);
    }

    [Fact]
    public async Task Principals_do_not_share_a_running_query()
    {
        var inner = new CountingRunner { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var runner = new CachingAthenaQueryRunner(inner, Options.Create(new AthenaOptions()));

        var tasks = new[]
        {
            runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" }),
            runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" }),
            runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "globex" })
        };

        await WaitUntilAsync(() => inner.Count == 2);
        inner.Gate.SetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(2, inner.Count);
    }

    // ---- from a GraphQL request to the statement

    [Fact]
    public async Task The_principal_of_the_request_travels_with_every_statement()
    {
        var runner = new FakeRunner();
        var tenant = new Tenant { Value = "acme" };
        var executor = await ExecutorAsync(runner, tenant);

        await executor.ExecuteAsync("{ a: events { id } b: events { kind } }");

        Assert.Equal("acme", runner.LastStatement!.Principal);
        // Both fields of the request: the provider is asked once.
        Assert.Equal(1, tenant.Asked);

        tenant.Value = "globex";
        await executor.ExecuteAsync("{ events { id } }");

        Assert.Equal("globex", runner.LastStatement.Principal);
        Assert.Equal(2, tenant.Asked);
    }

    [Fact]
    public async Task Without_a_provider_a_statement_has_no_principal()
    {
        var runner = new FakeRunner();
        var executor = await TestGateway.CreateExecutorAsync<Query>(runner);

        await executor.ExecuteAsync("{ events { id } }");

        Assert.Null(runner.LastStatement!.Principal);
    }

    [Fact]
    public async Task Each_tenant_reaches_athena_with_a_client_of_its_own()
    {
        var tenant = new Tenant { Value = "acme" };
        var services = new ServiceCollection()
            .AddSingleton(_default)
            .AddSingleton(tenant)
            .AddAthenaPrincipal(sp => sp.GetRequiredService<Tenant>().Ask())
            .AddAthenaClientFactory((principal, _) => Create(principal))
            .AddAthenaGateway(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(1);
                o.CacheDuration = TimeSpan.FromMinutes(1);
            });
        var executor = await TestGateway.BuildAsync(services.AddGraphQLServer().AddQueryType<Query>().AddFiltering().AddSorting());

        await executor.ExecuteAsync("{ events { id } }");
        tenant.Value = "globex";
        // The same text: the cache of the gateway must not answer for the other tenant.
        await executor.ExecuteAsync("{ events { id } }");

        await _created["acme-1"].Received(1).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
        await _created["globex-1"].Received(1).StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
        await _default.DidNotReceive().StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_cursor_of_a_stored_result_belongs_to_the_principal_it_was_issued_to()
    {
        var runner = new StoredRunner();
        var tenant = new Tenant { Value = "acme" };
        var executor = await ExecutorAsync(runner, tenant, o => o.CursorSigningKey = new byte[32]);

        var first = (await executor.ExecuteAsync("{ stored(first: 2) { nodes { id } pageInfo { endCursor } } }")).ToJson();
        var cursor = JsonDocument.Parse(first).RootElement
            .GetProperty("data").GetProperty("stored").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        var same = (await executor.ExecuteAsync($$"""{ stored(first: 2, after: "{{cursor}}") { nodes { id } } }""")).ToJson();

        Assert.DoesNotContain("errors", same);
        Assert.Equal(["acme", "acme"], runner.Readers);

        tenant.Value = "globex";
        var other = (await executor.ExecuteAsync($$"""{ stored(first: 2, after: "{{cursor}}") { nodes { id } } }""")).ToJson();

        Assert.Contains(AthenaErrorCodes.InvalidCursor, other);
        Assert.Equal(2, runner.Readers.Count);
    }

    // ---- helpers

    private AthenaQueryRunner Runner() => new(_default, Options.Create(_options), clientFactory: new Factory(Create));

    private AthenaClientPool Pool() => new(_default, new Factory(Create), _options);

    private IAmazonAthena Create(string principal)
    {
        lock (_created)
        {
            _requested.Add(principal);

            var number = _requested.Count(p => p == principal);
            var client = Athena($"q-{principal}-{number}");

            _created.Add($"{principal}-{number}", client);
            return client;
        }
    }

    private static IAmazonAthena Athena(string queryExecutionId, QueryExecutionState? state = null)
    {
        var athena = Substitute.For<IAmazonAthena>();

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = queryExecutionId });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus { State = state ?? QueryExecutionState.SUCCEEDED },
                    Statistics = new QueryExecutionStatistics { DataScannedInBytes = 4096 },
                    StatementType = StatementType.DML
                }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse
            {
                ResultSet = new ResultSet
                {
                    ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [new ColumnInfo { Name = "id" }, new ColumnInfo { Name = "kind" }] },
                    Rows =
                    [
                        new Row { Data = [new Datum { VarCharValue = "id" }, new Datum { VarCharValue = "kind" }] },
                        new Row { Data = [new Datum { VarCharValue = "e-1" }, new Datum { VarCharValue = "click" }] }
                    ]
                }
            });

        return athena;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        while (!condition())
        {
            await Task.Delay(5, deadline.Token);
        }
    }

    private static Task<IRequestExecutor> ExecutorAsync(IAthenaQueryRunner runner, Tenant tenant, Action<AthenaOptions>? configure = null)
        => TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton(runner)
            .AddSingleton(tenant)
            .AddAthenaPrincipal(sp => sp.GetRequiredService<Tenant>().Ask())
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting());

    private sealed class Tenant
    {
        public string? Value { get; set; }

        public int Asked;

        public string? Ask()
        {
            Interlocked.Increment(ref Asked);
            return Value;
        }
    }

    private sealed class Factory(Func<string, IAmazonAthena> create) : IAthenaClientFactory
    {
        public IAmazonAthena CreateClient(string principal) => create(principal);
    }

    private sealed class CountingRunner : IAthenaQueryRunner
    {
        public List<string?> Principals { get; } = [];

        public TaskCompletionSource? Gate { get; init; }

        public int Count;

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            lock (Principals)
            {
                Principals.Add(statement.Principal);
            }

            var number = Interlocked.Increment(ref Count);

            if (Gate is not null)
            {
                await Gate.Task;
            }

            return new AthenaResultSet(["a"], [[number.ToString()]]);
        }
    }

    private sealed class StoredRunner : IAthenaQueryRunner, IAthenaStoredResultRunner
    {
        public List<string?> Readers { get; } = [];

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaResultSet(["_col0"], [["10"]]));

        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaQueryStatistics("q-1", 0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, ReusedPreviousResult: false));

        public Task<AthenaResultPage> ReadAsync(
            string queryExecutionId,
            string? pageToken,
            int maxRows,
            string? principal = null,
            CancellationToken cancellationToken = default)
        {
            Readers.Add(principal);

            return Task.FromResult(new AthenaResultPage(
                new AthenaResultSet(["id", "kind"], [["e-1", "a"], ["e-2", "b"]]),
                "next"));
        }
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UsePaging]
        public Task<Connection<Event>> GetStored(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToStoredResultConnectionAsync(context, ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }
}

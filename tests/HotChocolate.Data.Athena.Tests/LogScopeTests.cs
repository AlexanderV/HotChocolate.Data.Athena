using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// OBS-09: the log lines of the gateway say which operation, field and workgroup they are written for.
public class LogScopeTests
{
    private const string RunnerCategory = "HotChocolate.Data.Athena.AthenaQueryRunner";
    private const string CacheCategory = "HotChocolate.Data.Athena.CachingAthenaQueryRunner";
    private const string AuditCategory = "HotChocolate.Data.Athena.Audit";

    private static readonly byte[] s_key = "0123456789abcdef0123456789abcdef"u8.ToArray();

    private readonly ScopeLog _log = new();

    // ---- the lines of the runner

    [Fact]
    public async Task The_lines_of_the_runner_carry_the_operation_the_field_and_the_workgroup()
    {
        var executor = await CreateAsync(Athena(), o => o.WorkGroup = "reports");

        var json = await RunAsync(executor, "query Overview { events { id kind } }");

        Assert.DoesNotContain("\"errors\"", json);

        var lines = _log.Lines.Where(l => l.Category == RunnerCategory).ToList();

        // The statement that is started (Debug) and the one that has been read (Information).
        Assert.Contains(lines, l => l.Level == LogLevel.Debug);
        Assert.Contains(lines, l => l.Level == LogLevel.Information);
        Assert.All(lines, line =>
        {
            Assert.Equal("Overview", line[AthenaLogScopeKeys.OperationName]);
            Assert.Equal("query", line[AthenaLogScopeKeys.OperationType]);
            Assert.Equal("Query.events", line[AthenaLogScopeKeys.Field]);
            Assert.Equal("events", line[AthenaLogScopeKeys.Path]);
            Assert.Equal("reports", line[AthenaLogScopeKeys.WorkGroup]);
        });
    }

    [Fact]
    public async Task The_scope_is_a_list_of_pairs_with_a_text_a_logger_without_pairs_can_print()
    {
        var executor = await CreateAsync(Athena(), o => o.WorkGroup = "reports");

        await RunAsync(executor, "query Overview { events { id } }");

        var scope = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(
            Assert.Single(_log.Lines, l => l.Category == RunnerCategory && l.Level == LogLevel.Information).Scopes.Single());

        Assert.Equal(
            [
                AthenaLogScopeKeys.OperationName,
                AthenaLogScopeKeys.OperationType,
                AthenaLogScopeKeys.Field,
                AthenaLogScopeKeys.Path,
                AthenaLogScopeKeys.WorkGroup
            ],
            scope.Select(p => p.Key));
        Assert.Equal(
            "graphql.operation.name=Overview, graphql.operation.type=query, athena.field=Query.events, athena.path=events, athena.workgroup=reports",
            scope.ToString());
    }

    [Fact]
    public async Task An_anonymous_operation_has_no_name_in_the_scope_and_a_mutation_says_so()
    {
        var executor = await CreateAsync(Athena());

        await RunAsync(executor, "{ events { id } }");
        await RunAsync(executor, "mutation Change { read { id } }");

        var lines = _log.Lines.Where(l => l.Category == RunnerCategory && l.Level == LogLevel.Information).ToList();

        Assert.Equal(2, lines.Count);
        Assert.False(lines[0].Has(AthenaLogScopeKeys.OperationName));
        Assert.Equal("query", lines[0][AthenaLogScopeKeys.OperationType]);
        Assert.Equal("Change", lines[1][AthenaLogScopeKeys.OperationName]);
        Assert.Equal("mutation", lines[1][AthenaLogScopeKeys.OperationType]);
        Assert.Equal("Mutation.read", lines[1][AthenaLogScopeKeys.Field]);
    }

    [Fact]
    public async Task An_alias_is_in_the_path_and_the_field_stays_the_field()
    {
        var executor = await CreateAsync(Athena());

        await RunAsync(executor, "{ latest: events { id } }");

        var line = Assert.Single(_log.Lines, l => l.Category == RunnerCategory && l.Level == LogLevel.Information);

        Assert.Equal("Query.events", line[AthenaLogScopeKeys.Field]);
        Assert.Equal("latest", line[AthenaLogScopeKeys.Path]);
    }

    [Fact]
    public async Task The_warning_about_a_failed_query_carries_the_scope()
    {
        var athena = Athena(_ => Execution(QueryExecutionState.FAILED, error: new AthenaError { ErrorCategory = 2, ErrorType = 1006, Retryable = false }));
        var executor = await CreateAsync(athena);

        var json = await RunAsync(executor, "query Broken { events { id } }");

        Assert.Contains(AthenaErrorCodes.QueryFailed, json);

        var line = Assert.Single(_log.Lines, l => l.Category == RunnerCategory && l.Level == LogLevel.Warning);

        Assert.Equal("Broken", line[AthenaLogScopeKeys.OperationName]);
        Assert.Equal("Query.events", line[AthenaLogScopeKeys.Field]);
    }

    [Fact]
    public async Task The_restart_after_a_retryable_failure_and_the_line_of_the_second_run_stay_in_the_scope()
    {
        var athena = Athena(id => id == "q-1"
            ? Execution(QueryExecutionState.FAILED, error: new AthenaError { ErrorCategory = 1, ErrorType = 1, Retryable = true })
            : Execution(QueryExecutionState.SUCCEEDED));
        var executor = await CreateAsync(athena, o =>
        {
            o.MaxRetries = 1;
            o.RetryDelay = TimeSpan.FromMilliseconds(1);
        });

        var json = await RunAsync(executor, "query Flaky { events { id } }");

        Assert.DoesNotContain("\"errors\"", json);

        var lines = _log.Lines.Where(l => l.Category == RunnerCategory).ToList();

        Assert.Contains(lines, l => l.Level == LogLevel.Warning && l.Message.Contains("retryable", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Level == LogLevel.Information && l.Message.Contains("q-2", StringComparison.Ordinal));
        Assert.All(lines, line => Assert.Equal("Flaky", line[AthenaLogScopeKeys.OperationName]));
    }

    [Fact]
    public async Task The_line_about_a_query_the_gateway_stopped_carries_the_scope()
    {
        var athena = Athena(_ => Execution(QueryExecutionState.RUNNING, scanned: 5000));
        var executor = await CreateAsync(athena, o => o.MaxScannedBytesPerQuery = 1000);

        var json = await RunAsync(executor, "query Costly { events { id } }");

        Assert.Contains(AthenaErrorCodes.ScanBudgetExceeded, json);

        var line = Assert.Single(_log.Lines, l => l.Category == RunnerCategory && l.Level == LogLevel.Warning);

        Assert.Contains("stopped", line.Message, StringComparison.Ordinal);
        Assert.Equal("Costly", line[AthenaLogScopeKeys.OperationName]);
    }

    [Fact]
    public async Task The_line_about_a_query_started_in_the_background_carries_the_scope()
    {
        var executor = await CreateAsync(Athena(), o => o.CursorSigningKey = s_key);

        var json = await RunAsync(executor, "query Later { job }");

        Assert.DoesNotContain("\"errors\"", json);

        var line = Assert.Single(_log.Lines, l => l.Category == RunnerCategory && l.Message.Contains("background", StringComparison.Ordinal));

        Assert.Equal("Later", line[AthenaLogScopeKeys.OperationName]);
        Assert.Equal("Query.job", line[AthenaLogScopeKeys.Field]);
    }

    [Fact]
    public async Task The_line_about_the_circuit_opening_carries_the_scope_of_the_query_that_opened_it()
    {
        var athena = Athena(_ => Execution(QueryExecutionState.FAILED, error: new AthenaError { ErrorCategory = 1, ErrorType = 1, Retryable = false }));
        var executor = await CreateAsync(athena, o => o.CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = 1, BreakDuration = TimeSpan.FromMinutes(5) });

        var json = await RunAsync(executor, "query Down { events { id } }");

        Assert.Contains(AthenaErrorCodes.ServiceError, json);

        var line = Assert.Single(_log.Lines, l => l.Category == RunnerCategory && l.Message.Contains("circuit opened", StringComparison.Ordinal));

        Assert.Equal("Down", line[AthenaLogScopeKeys.OperationName]);
    }

    [Fact]
    public async Task The_line_of_the_audit_log_for_a_statement_carries_the_scope()
    {
        var executor = await CreateAsync(Athena(), configureServices: s => s.AddAthenaAuditLog());

        await RunAsync(executor, "query Overview { events { id } }");

        var line = Assert.Single(_log.Lines, l => l.Category == AuditCategory);

        Assert.Equal("Overview", line[AthenaLogScopeKeys.OperationName]);
        Assert.Equal("Query.events", line[AthenaLogScopeKeys.Field]);
    }

    [Fact]
    public async Task The_line_of_the_audit_log_for_a_refusal_before_a_statement_carries_the_scope_without_a_workgroup()
    {
        var executor = await CreateAsync(Athena(), o => o.WorkGroup = "reports", s => s.AddAthenaAuditLog());

        var json = await RunAsync(executor, "query Unfiltered { logs { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);

        var line = Assert.Single(_log.Lines, l => l.Category == AuditCategory);

        Assert.Equal("Unfiltered", line[AthenaLogScopeKeys.OperationName]);
        Assert.Equal("Query.logs", line[AthenaLogScopeKeys.Field]);
        Assert.False(line.Has(AthenaLogScopeKeys.WorkGroup));
    }

    [Fact]
    public async Task Fields_that_run_side_by_side_each_keep_their_own_scope()
    {
        var executor = await CreateAsync(Athena());

        // Equal statements would share one run: these two are two.
        var json = await RunAsync(executor, """query Both { first: events(where: { kind: { eq: "a" } }) { id } second: events(where: { kind: { eq: "b" } }) { id } }""");

        Assert.DoesNotContain("\"errors\"", json);

        var read = _log.Lines.Where(l => l.Category == RunnerCategory && l.Level == LogLevel.Information).ToList();

        Assert.Equal(2, read.Count);
        Assert.Equal(["first", "second"], read.Select(l => (string)l[AthenaLogScopeKeys.Path]!).Order(StringComparer.Ordinal));
        Assert.Equal(2, read.Select(l => l.Message).Distinct().Count());
    }

    // ---- where the scope is opened

    [Fact]
    public async Task A_query_made_outside_a_field_has_the_workgroup_and_no_field_in_its_scope()
    {
        var executor = await CreateAsync(Athena(), o => o.WorkGroup = "reports");

        await using (var scope = Root(executor).CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Query<AuditTests.Event>("events").ToListAsync();
        }

        var line = Assert.Single(_log.Lines, l => l.Category == RunnerCategory && l.Level == LogLevel.Information);

        Assert.Equal("reports", line[AthenaLogScopeKeys.WorkGroup]);
        Assert.False(line.Has(AthenaLogScopeKeys.Field));
        Assert.False(line.Has(AthenaLogScopeKeys.Path));
        Assert.False(line.Has(AthenaLogScopeKeys.OperationName));
        Assert.False(line.Has(AthenaLogScopeKeys.OperationType));
    }

    [Fact]
    public async Task A_query_outside_a_field_with_no_workgroup_and_no_principal_opens_no_scope()
    {
        var executor = await CreateAsync(Athena());

        await using (var scope = Root(executor).CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Query<AuditTests.Event>("events").ToListAsync();
        }

        Assert.Contains(_log.Lines, l => l.Category == RunnerCategory);
        Assert.Equal(0, _log.ScopesOpened);
        Assert.All(_log.Lines, l => Assert.Empty(l.Scopes));
    }

    [Fact]
    public async Task The_statement_of_a_page_of_a_stored_result_and_the_reading_of_its_pages_are_in_the_scope()
    {
        var runner = new ProbeRunner();
        var executor = await CreateAsync(runner);

        var json = await RunAsync(executor, "query Pages { stored(first: 2) { nodes { id } } }");

        Assert.DoesNotContain("\"errors\"", json);

        var probe = _log.Lines.Where(l => l.Category == "probe").ToList();

        Assert.Equal(["start", "read"], probe.Select(l => l.Message));
        Assert.All(probe, line =>
        {
            Assert.Equal("Pages", line[AthenaLogScopeKeys.OperationName]);
            Assert.Equal("Query.stored", line[AthenaLogScopeKeys.Field]);
        });
    }

    [Fact]
    public async Task The_pages_of_a_stream_are_read_in_the_scope_of_the_field()
    {
        var runner = new ProbeRunner();
        var executor = await CreateAsync(runner);

        var json = await RunAsync(executor, "query Streamed { streamed { id } }");

        Assert.DoesNotContain("\"errors\"", json);

        var probe = _log.Lines.Where(l => l.Category == "probe").ToList();

        Assert.Equal(["start", "read"], probe.Select(l => l.Message));
        Assert.All(probe, line => Assert.Equal("Query.streamed", line[AthenaLogScopeKeys.Field]));
    }

    [Fact]
    public async Task The_scope_is_closed_when_the_statement_is_over()
    {
        var runner = new ProbeRunner();
        var executor = await CreateAsync(runner);

        await RunAsync(executor, "query Overview { events { id } }");

        Assert.Equal(1, _log.ScopesOpened);
        Assert.Equal(0, _log.OpenScopes);
    }

    [Fact]
    public async Task The_refresh_of_an_expired_result_runs_in_the_scope_of_the_request_that_got_it()
    {
        var runner = new ProbeRunner { RefreshWanted = true };
        var executor = await CreateAsync(runner);

        var json = await RunAsync(executor, "query Overview { events { id } }");

        Assert.DoesNotContain("\"errors\"", json);
        await runner.Refreshed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var runs = _log.Lines.Where(l => l.Category == "probe" && l.Message == "run").ToList();

        Assert.Equal(2, runs.Count);
        Assert.All(runs, line =>
        {
            Assert.Equal("Overview", line[AthenaLogScopeKeys.OperationName]);
            Assert.Equal("Query.events", line[AthenaLogScopeKeys.Field]);
        });
    }

    // ---- the shared run

    [Fact]
    public async Task A_run_the_callers_share_carries_the_scope_of_the_first_caller_and_the_others_write_no_line()
    {
        var gate = new TaskCompletionSource();
        var runner = new GatedRunner(Logger("inner"), gate.Task);
        var cache = new CachingAthenaQueryRunner(runner, Options.Create(new AthenaOptions()), logger: Logger<CachingAthenaQueryRunner>());
        var statement = new AthenaStatement("SELECT 1", []);
        var logger = Logger("callers");
        Task<AthenaResultSet> first, second;

        using (logger.BeginScope(new Dictionary<string, object?> { ["caller"] = "A" }))
        {
            first = cache.ExecuteAsync(statement);
        }

        using (logger.BeginScope(new Dictionary<string, object?> { ["caller"] = "B" }))
        {
            second = cache.ExecuteAsync(statement);
        }

        gate.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));

        var lines = _log.Lines.Where(l => l.Category == "inner").ToList();

        Assert.Equal(1, runner.Runs);
        Assert.Equal(["run started", "run finished"], lines.Select(l => l.Message));
        Assert.All(lines, line => Assert.Equal("A", line["caller"]));

        // Nobody writes a line for the caller that joined: not the cache, not the runner.
        Assert.DoesNotContain(_log.Lines, l => l.Has("caller") && Equals(l["caller"], "B"));
        Assert.DoesNotContain(_log.Lines, l => l.Category == CacheCategory);
    }

    [Fact]
    public async Task The_scope_of_the_first_caller_stays_on_the_run_when_it_gives_up_and_another_still_waits()
    {
        var gate = new TaskCompletionSource();
        var runner = new GatedRunner(Logger("inner"), gate.Task);
        var cache = new CachingAthenaQueryRunner(runner, Options.Create(new AthenaOptions()), logger: Logger<CachingAthenaQueryRunner>());
        var statement = new AthenaStatement("SELECT 1", []);
        var logger = Logger("callers");
        using var cancel = new CancellationTokenSource();
        Task<AthenaResultSet> first, second;

        using (logger.BeginScope(new Dictionary<string, object?> { ["caller"] = "A" }))
        {
            first = cache.ExecuteAsync(statement, cancel.Token);
        }

        using (logger.BeginScope(new Dictionary<string, object?> { ["caller"] = "B" }))
        {
            second = cache.ExecuteAsync(statement);
        }

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        gate.SetResult();
        await second.WaitAsync(TimeSpan.FromSeconds(30));

        var lines = _log.Lines.Where(l => l.Category == "inner").ToList();

        Assert.Equal(1, runner.Runs);
        Assert.Equal(["run started", "run finished"], lines.Select(l => l.Message));
        Assert.All(lines, line => Assert.Equal("A", line["caller"]));
    }

    [Fact]
    public async Task The_warning_of_the_cache_carries_the_scope_of_the_caller_whose_run_wrote_it()
    {
        var runner = new GatedRunner(Logger("inner"), Task.CompletedTask);
        var cache = new CachingAthenaQueryRunner(
            runner,
            Options.Create(new AthenaOptions()),
            logger: Logger<CachingAthenaQueryRunner>(),
            store: new FailingStore());
        var logger = Logger("callers");

        using (logger.BeginScope(new Dictionary<string, object?> { ["caller"] = "A" }))
        {
            await cache.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = TimeSpan.FromMinutes(1) }).WaitAsync(TimeSpan.FromSeconds(30));
        }

        var warnings = _log.Lines.Where(l => l.Category == CacheCategory && l.Level == LogLevel.Warning).ToList();

        Assert.NotEmpty(warnings);
        Assert.All(warnings, line => Assert.Equal("A", line["caller"]));
    }

    [Fact]
    public async Task A_statement_without_a_scope_around_it_runs_and_logs_as_before()
    {
        var gate = Task.CompletedTask;
        var runner = new GatedRunner(Logger("inner"), gate);
        var cache = new CachingAthenaQueryRunner(runner, Options.Create(new AthenaOptions()), logger: Logger<CachingAthenaQueryRunner>());

        var result = await cache.ExecuteAsync(new AthenaStatement("SELECT 1", [])).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Single(result.Rows);
        Assert.NotEmpty(_log.Lines);
        Assert.All(_log.Lines, l => Assert.Empty(l.Scopes));
    }

    // ---- the principal

    [Fact]
    public async Task The_principal_is_not_in_the_scope_unless_the_server_allows_it()
    {
        var executor = await CreateAsync(Athena(), configureServices: s => s.AddAthenaPrincipal(_ => "acme"));

        await RunAsync(executor, "{ events { id } }");

        var lines = _log.Lines.Where(l => l.Category == RunnerCategory).ToList();

        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.False(line.Has(AthenaLogScopeKeys.Principal)));
        Assert.DoesNotContain(lines, l => l.Scopes.Any(s => s.ToString()!.Contains("acme", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_principal_is_in_the_scope_when_the_server_allows_it()
    {
        var executor = await CreateAsync(Athena(), o => o.LogScopePrincipal = true, s => s.AddAthenaPrincipal(_ => "acme"));

        await RunAsync(executor, "{ events { id } }");

        var lines = _log.Lines.Where(l => l.Category == RunnerCategory).ToList();

        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.Equal("acme", line[AthenaLogScopeKeys.Principal]));
    }

    [Fact]
    public async Task The_principal_of_a_request_without_one_is_left_out_even_when_allowed()
    {
        var executor = await CreateAsync(Athena(), o => o.LogScopePrincipal = true);

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.DoesNotContain("\"errors\"", json);

        var lines = _log.Lines.Where(l => l.Category == RunnerCategory).ToList();

        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.False(line.Has(AthenaLogScopeKeys.Principal)));
    }

    [Fact]
    public async Task The_principal_alone_does_not_make_a_scope_when_scopes_are_off()
    {
        var executor = await CreateAsync(Athena(), o =>
        {
            o.LogScopes = false;
            o.LogScopePrincipal = true;
        }, s => s.AddAthenaPrincipal(_ => "acme"));

        await RunAsync(executor, "{ events { id } }");

        Assert.Equal(0, _log.ScopesOpened);
    }

    // ---- what the client chooses

    [Fact]
    public async Task A_long_name_of_an_operation_and_a_long_alias_are_cut()
    {
        var executor = await CreateAsync(Athena());
        var name = new string('N', 1000);
        var alias = new string('a', 600);

        var json = await RunAsync(executor, $"query {name} {{ {alias}: events {{ id }} }}");

        Assert.DoesNotContain("\"errors\"", json);

        var line = Assert.Single(_log.Lines, l => l.Category == RunnerCategory && l.Level == LogLevel.Information);

        Assert.Equal(AthenaLogScopeKeys.MaxValueLength, ((string)line[AthenaLogScopeKeys.OperationName]!).Length);
        Assert.Equal(new string('N', AthenaLogScopeKeys.MaxValueLength - 1) + "…", line[AthenaLogScopeKeys.OperationName]);
        Assert.Equal(new string('a', AthenaLogScopeKeys.MaxValueLength - 1) + "…", line[AthenaLogScopeKeys.Path]);
    }

    [Fact]
    public async Task A_name_of_the_longest_allowed_length_is_not_cut()
    {
        var executor = await CreateAsync(Athena());
        var name = new string('N', AthenaLogScopeKeys.MaxValueLength);

        await RunAsync(executor, $"query {name} {{ events {{ id }} }}");

        var line = Assert.Single(_log.Lines, l => l.Category == RunnerCategory && l.Level == LogLevel.Information);

        Assert.Equal(name, line[AthenaLogScopeKeys.OperationName]);
    }

    [Fact]
    public async Task The_scope_holds_neither_the_statement_nor_the_values_of_the_filter()
    {
        var executor = await CreateAsync(Athena(), o =>
        {
            o.WorkGroup = "reports";
            o.IncludeValuesInDiagnostics = true;
        });

        var json = await RunAsync(executor, """query Find { events(where: { kind: { eq: "secret-value" } }) { id } }""");

        Assert.DoesNotContain("\"errors\"", json);

        var lines = _log.Lines.Where(l => l.Category == RunnerCategory).ToList();

        // The statement is in the message of the Debug line, as before, and nowhere in a scope.
        Assert.Contains(lines, l => l.Message.Contains("secret-value", StringComparison.Ordinal));

        foreach (var scope in lines.SelectMany(l => l.Scopes))
        {
            Assert.DoesNotContain("secret-value", scope.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("SELECT", scope.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- the server switches

    [Fact]
    public void Scopes_are_on_by_default_and_the_principal_is_off()
    {
        var options = new AthenaOptions();

        Assert.True(options.LogScopes);
        Assert.False(options.LogScopePrincipal);
    }

    [Fact]
    public void A_value_is_cut_at_two_hundred_and_fifty_six_characters()
    {
        Assert.Equal(256, AthenaLogScopeKeys.MaxValueLength);
    }

    [Fact]
    public async Task With_scopes_off_the_lines_carry_none_and_no_scope_is_opened()
    {
        var executor = await CreateAsync(Athena(), o => o.LogScopes = false);

        await RunAsync(executor, "query Overview { events { id } }");

        Assert.Contains(_log.Lines, l => l.Category == RunnerCategory);
        Assert.Equal(0, _log.ScopesOpened);
        Assert.All(_log.Lines, l => Assert.Empty(l.Scopes));
    }

    [Fact]
    public async Task A_logger_that_is_off_is_not_asked_to_open_a_scope()
    {
        _log.Enabled = false;
        var executor = await CreateAsync(Athena());

        var json = await RunAsync(executor, "query Overview { events { id } }");

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal(0, _log.ScopesOpened);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task A_logger_that_writes_nothing_below_the_errors_is_asked_to_open_a_scope_for_them()
    {
        _log.MinLevel = LogLevel.Error;
        var executor = await CreateAsync(Athena(_ => Execution(QueryExecutionState.FAILED, error: new AthenaError { ErrorCategory = 2, ErrorType = 1006 })));

        await RunAsync(executor, "query Broken { events { id } }");

        // Only RequestFailed writes at Error: a failed query is a Warning, so no line is written, but a scope is worth opening.
        Assert.Equal(1, _log.ScopesOpened);
    }

    [Fact]
    public async Task A_logger_that_writes_only_what_is_critical_is_not_asked_to_open_a_scope()
    {
        // The gateway writes nothing above Error.
        _log.MinLevel = LogLevel.Critical;
        var executor = await CreateAsync(Athena());

        var json = await RunAsync(executor, "query Overview { events { id } }");

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal(0, _log.ScopesOpened);
    }

    [Fact]
    public async Task A_rule_of_the_log_that_turns_off_the_gateway_turns_its_scopes_off()
    {
        var executor = await CreateAsync(Athena(), configureServices: s => s.AddLogging(b => b.AddFilter("HotChocolate.Data.Athena", LogLevel.None)));

        var json = await RunAsync(executor, "query Overview { events { id } }");

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal(0, _log.ScopesOpened);
        Assert.DoesNotContain(_log.Lines, l => l.Category.StartsWith("HotChocolate.Data.Athena", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_rule_of_the_log_that_turns_on_only_the_runner_leaves_its_lines_without_a_scope()
    {
        var executor = await CreateAsync(
            Athena(),
            configureServices: s => s.AddLogging(b => b.AddFilter(null, LogLevel.None).AddFilter(RunnerCategory, LogLevel.Trace)));

        var json = await RunAsync(executor, "query Overview { events { id } }");

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal(0, _log.ScopesOpened);

        var lines = _log.Lines.Where(l => l.Category == RunnerCategory).ToList();

        Assert.NotEmpty(lines);
        Assert.All(lines, l => Assert.Empty(l.Scopes));
    }

    [Fact]
    public void The_request_scope_says_whether_the_lines_will_carry_a_scope()
    {
        var on = new AthenaRequestScope(Options.Create(new AthenaOptions()), logger: Logger<AthenaRequestScope>());
        var off = new AthenaRequestScope(Options.Create(new AthenaOptions { LogScopes = false }), logger: Logger<AthenaRequestScope>());
        var withoutLogger = new AthenaRequestScope(Options.Create(new AthenaOptions()));

        Assert.True(on.LogScopesEnabled);
        Assert.False(off.LogScopesEnabled);
        Assert.False(withoutLogger.LogScopesEnabled);

        _log.Enabled = false;

        Assert.False(on.LogScopesEnabled);
        Assert.Null(on.BeginLogScope(Origin(), "reports", "acme"));
    }

    [Fact]
    public async Task A_logger_that_cannot_open_a_scope_does_not_fail_the_query()
    {
        _log.ThrowOnScope = true;
        var executor = await CreateAsync(Athena());

        var json = await RunAsync(executor, "query Overview { events { id } }");

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Contains("e-1", json);
        Assert.Contains(_log.Lines, l => l.Category == RunnerCategory && l.Level == LogLevel.Information);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_scope_adds_no_line_and_changes_no_message_or_level(bool failing)
    {
        async Task<(List<string> Lines, string Json)> RunWithAsync(bool scopes)
        {
            var log = new ScopeLog();
            var athena = failing
                ? Athena(_ => Execution(QueryExecutionState.FAILED, error: new AthenaError { ErrorCategory = 2, ErrorType = 1006, Retryable = false }))
                : Athena();
            var executor = await TestGateway.BuildAsync(new ServiceCollection()
                .AddSingleton(athena)
                .AddLogging(b => b.AddProvider(log).SetMinimumLevel(LogLevel.Trace))
                .AddAthenaAuditLog()
                .AddAthenaGateway(o =>
                {
                    o.PollInterval = TimeSpan.FromMilliseconds(1);
                    o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
                    o.MaxRetries = 0;
                    o.WorkGroup = "reports";
                    o.LogScopes = scopes;
                })
                .AddGraphQLServer()
                .AddQueryType<Query>()
                .AddFiltering()
                .AddSorting()
                .ModifyCostOptions(o => o.EnforceCostLimits = false));
            var json = (await executor.ExecuteAsync("query Overview { events { id kind } }")).ToJson();

            return ([.. log.Lines.Where(l => l.Category.StartsWith("HotChocolate.Data.Athena", StringComparison.Ordinal)).Select(l => $"{l.Category}|{l.Level}|{l.EventId}|{l.Message}")], json);
        }

        var with = await RunWithAsync(scopes: true);
        var without = await RunWithAsync(scopes: false);

        Assert.NotEmpty(with.Lines);
        Assert.Equal(without.Lines, with.Lines);
        Assert.Equal(without.Json, with.Json);
    }

    // ---- the pairs themselves

    [Fact]
    public void A_scope_has_the_values_that_are_known_and_leaves_out_the_rest()
    {
        var options = new AthenaOptions { LogScopePrincipal = true };
        var logger = Logger("unit");

        using (AthenaLogScope.Begin(logger, options, new AthenaAuditOrigin(null, "query", "Query.events", "events", null), null, "acme"))
        {
            logger.LogInformation("line");
        }

        var scope = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(Assert.Single(_log.Lines).Scopes.Single());

        Assert.Equal(
            [AthenaLogScopeKeys.OperationType, AthenaLogScopeKeys.Field, AthenaLogScopeKeys.Path, AthenaLogScopeKeys.Principal],
            scope.Select(p => p.Key));
        Assert.Equal(4, scope.Count);
        Assert.Equal("acme", scope[3].Value);
        Assert.Equal("graphql.operation.type=query, athena.field=Query.events, athena.path=events, athena.principal=acme", scope.ToString());
    }

    [Fact]
    public void Nothing_is_opened_when_nothing_is_known()
    {
        var logger = Logger("unit");

        Assert.Null(AthenaLogScope.Begin(logger, new AthenaOptions(), origin: null, workGroup: null, principal: null));
        Assert.Null(AthenaLogScope.Begin(logger, new AthenaOptions { LogScopePrincipal = false }, origin: null, workGroup: null, principal: "acme"));
        Assert.Equal(0, _log.ScopesOpened);
    }

    [Fact]
    public void A_value_is_one_line_cut_without_splitting_a_pair_of_surrogates()
    {
        Assert.Equal("a?b?c", AthenaLogScope.Shorten("a\nb\tc"));
        Assert.Equal("plain", AthenaLogScope.Shorten("plain"));

        var cut = AthenaLogScope.Shorten(new string('a', AthenaLogScopeKeys.MaxValueLength - 2) + "\U0001F600zzz");

        Assert.Equal(new string('a', AthenaLogScopeKeys.MaxValueLength - 2) + "…", cut);
        Assert.DoesNotContain(cut, char.IsSurrogate);

        var whole = AthenaLogScope.Shorten(new string('a', AthenaLogScopeKeys.MaxValueLength - 3) + "\U0001F600zzz");

        Assert.Equal(AthenaLogScopeKeys.MaxValueLength, whole.Length);
        Assert.EndsWith("…", whole, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_control_character_in_the_principal_is_replaced_in_the_scope()
    {
        var executor = await CreateAsync(Athena(), o => o.LogScopePrincipal = true, s => s.AddAthenaPrincipal(_ => "ac\nme"));

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.DoesNotContain("\"errors\"", json);

        var lines = _log.Lines.Where(l => l.Category == RunnerCategory).ToList();

        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.Equal("ac?me", line[AthenaLogScopeKeys.Principal]));
    }

    // ---- support

    private static IServiceProvider Root(IRequestExecutor executor)
        => executor.Schema.Services.GetRequiredService<IRootServiceProviderAccessor>().ServiceProvider;

    private static AthenaAuditOrigin Origin() => new("Overview", "query", "Query.events", "events", null);

    private ILogger Logger(string category)
    {
        _factory ??= LoggerFactory.Create(b => b.AddProvider(_log).SetMinimumLevel(LogLevel.Trace));

        return _factory.CreateLogger(category);
    }

    private ILogger<T> Logger<T>()
    {
        _factory ??= LoggerFactory.Create(b => b.AddProvider(_log).SetMinimumLevel(LogLevel.Trace));

        return _factory.CreateLogger<T>();
    }

    private ILoggerFactory? _factory;

    // The runner of the gateway over a substituted client of Athena.
    private async Task<IRequestExecutor> CreateAsync(
        IAmazonAthena athena,
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null)
        => await CreateAsync(
            services => services.AddSingleton(athena),
            o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(1);
                o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
                o.MaxRetries = 0;
                configure?.Invoke(o);
            },
            configureServices);

    // A runner that writes a line of its own, to see in which scope it is called.
    private async Task<IRequestExecutor> CreateAsync(ProbeRunner runner)
        => await CreateAsync(
            services => services.AddSingleton<IAthenaQueryRunner>(sp =>
            {
                runner.Logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("probe");

                return runner;
            }),
            o => o.CursorSigningKey = s_key,
            null);

    private async Task<IRequestExecutor> CreateAsync(
        Action<IServiceCollection> register,
        Action<AthenaOptions> configure,
        Action<IServiceCollection>? configureServices)
    {
        var services = new ServiceCollection();

        register(services);
        services.AddLogging(b => b.AddProvider(_log).SetMinimumLevel(LogLevel.Trace));
        configureServices?.Invoke(services);

        return await TestGateway.BuildAsync(services
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = true;
                configure(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddMutationType<Mutation>()
            .AddFiltering()
            .AddSorting()
            .ModifyPagingOptions(o => o.MaxPageSize = 5000)
            .ModifyCostOptions(o => o.EnforceCostLimits = false));
    }

    private static async Task<string> RunAsync(IRequestExecutor executor, string query)
        => (await executor.ExecuteAsync(query)).ToJson();

    private static QueryExecution Execution(QueryExecutionState state, long scanned = 2048, AthenaError? error = null)
        => new()
        {
            StatementType = StatementType.DML,
            Status = new QueryExecutionStatus { State = state, StateChangeReason = "reason", AthenaError = error },
            Statistics = new QueryExecutionStatistics
            {
                DataScannedInBytes = scanned,
                EngineExecutionTimeInMillis = 400,
                TotalExecutionTimeInMillis = 500,
                ResultReuseInformation = new ResultReuseInformation { ReusedPreviousResult = false }
            }
        };

    // The API as Athena answers it: a new id for every start, the state of the query by its id, the rows with the header row first.
    private static IAmazonAthena Athena(Func<string, QueryExecution>? execution = null)
    {
        var athena = Substitute.For<IAmazonAthena>();
        var starts = 0;

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = $"q-{Interlocked.Increment(ref starts)}" }));
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new GetQueryExecutionResponse
            {
                QueryExecution = (execution ?? (_ => Execution(QueryExecutionState.SUCCEEDED)))(call.Arg<GetQueryExecutionRequest>().QueryExecutionId)
            }));
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new GetQueryResultsResponse
            {
                ResultSet = new ResultSet
                {
                    ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [new ColumnInfo { Name = "id" }, new ColumnInfo { Name = "kind" }] },
                    Rows = [Row("id", "kind"), Row("e-1", "click"), Row("e-2", "view")]
                }
            }));

        return athena;
    }

    private static Row Row(params string[] values) => new() { Data = [.. values.Select(v => new Datum { VarCharValue = v })] };

    // A runner of the application that writes a line when it is called.
    private sealed class ProbeRunner : IAthenaQueryRunner, IAthenaStoredResultRunner
    {
        public ILogger Logger { get; set; } = null!;

        public bool RefreshWanted { get; init; }

        public TaskCompletionSource Refreshed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _runs;

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Logger.LogInformation("run");

            var run = Interlocked.Increment(ref _runs);

            if (run == 2)
            {
                Refreshed.TrySetResult();
            }

            return Task.FromResult(new AthenaResultSet(["id", "kind"], [["e-1", "click"]]) { RefreshWanted = RefreshWanted && !statement.Revalidating });
        }

        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Logger.LogInformation("start");

            return Task.FromResult(new AthenaQueryStatistics("q-1", 0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false));
        }

        public Task<AthenaResultPage> ReadAsync(
            string queryExecutionId,
            string? pageToken,
            int maxRows,
            string? principal = null,
            CancellationToken cancellationToken = default)
        {
            Logger.LogInformation("read");

            return Task.FromResult(new AthenaResultPage(new AthenaResultSet(["id"], [["e-1"], ["e-2"]]), null));
        }
    }

    // The run the callers of a cache share: it ends when the gate opens.
    private sealed class GatedRunner(ILogger logger, Task gate) : IAthenaQueryRunner
    {
        public int Runs;

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Runs);
            logger.LogInformation("run started");
            await gate;
            logger.LogInformation("run finished");

            return new AthenaResultSet(["id"], [["e-1"]]);
        }
    }

    private sealed class FailingStore : IAthenaResultStore
    {
        public Task<AthenaStoredResult?> GetAsync(string key, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("the store is down");

        public Task SetAsync(string key, AthenaStoredResult entry, TimeSpan? lifetime, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("the store is down");
    }

    public class Mutation
    {
        public IExecutable<AuditTests.Event> Read(IResolverContext context) => context.AthenaQuery<AuditTests.Event>("events");
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<AuditTests.Event> GetEvents(IResolverContext context) => context.AthenaQuery<AuditTests.Event>("events");

        public IExecutable<AuditTests.Logged> GetLogs(IResolverContext context) => context.AthenaQuery<AuditTests.Logged>("logs");

        public Task<string> GetJob(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<AuditTests.Event>("events").StartJobAsync(cancellationToken);

        public async Task<List<AuditTests.Event>> GetStreamed(IResolverContext context, CancellationToken cancellationToken)
        {
            var items = new List<AuditTests.Event>();

            await foreach (var item in context.AthenaQuery<AuditTests.Event>("events").StreamAsync(cancellationToken))
            {
                items.Add(item);
            }

            return items;
        }

        [UsePaging]
        public Task<Connection<AuditTests.Event>> GetStored(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<AuditTests.Event>("events").ToStoredResultConnectionAsync(context, cancellationToken);
    }

    /// <summary>
    /// A logging provider that keeps scopes the way the console does (one per flow, shared by all categories) and writes down, with
    /// every line, the scopes that were open when it was written.
    /// </summary>
    internal sealed class ScopeLog : ILoggerProvider
    {
        private readonly AsyncLocal<Node?> _current = new();
        private readonly List<ScopedLine> _lines = [];
        private int _scopesOpened;
        private int _openScopes;

        /// <summary>Whether the logger writes at all.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>The least level the logger writes.</summary>
        public LogLevel MinLevel { get; set; } = LogLevel.Trace;

        /// <summary>The provider cannot open a scope.</summary>
        public bool ThrowOnScope { get; set; }

        public int ScopesOpened => Volatile.Read(ref _scopesOpened);

        public int OpenScopes => Volatile.Read(ref _openScopes);

        public IReadOnlyList<ScopedLine> Lines
        {
            get
            {
                lock (_lines)
                {
                    return [.. _lines];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Node(ScopeLog owner, Node? parent, object state) : IDisposable
        {
            public Node? Parent { get; } = parent;

            public object State { get; } = state;

            public void Dispose()
            {
                Interlocked.Decrement(ref owner._openScopes);
                owner._current.Value = Parent;
            }
        }

        private sealed class Logger(ScopeLog owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                if (owner.ThrowOnScope)
                {
                    throw new InvalidOperationException("this provider cannot open a scope");
                }

                Interlocked.Increment(ref owner._scopesOpened);
                Interlocked.Increment(ref owner._openScopes);

                var node = new Node(owner, owner._current.Value, state);

                owner._current.Value = node;

                return node;
            }

            public bool IsEnabled(LogLevel logLevel) => owner.Enabled && logLevel != LogLevel.None && logLevel >= owner.MinLevel;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                {
                    return;
                }

                var scopes = new List<object>();

                for (var node = owner._current.Value; node is not null; node = node.Parent)
                {
                    scopes.Insert(0, node.State);
                }

                lock (owner._lines)
                {
                    owner._lines.Add(new ScopedLine(category, logLevel, eventId, formatter(state, exception), scopes));
                }
            }
        }
    }

    internal sealed record ScopedLine(string Category, LogLevel Level, EventId EventId, string Message, IReadOnlyList<object> Scopes)
    {
        /// <summary>The pairs of every scope that was open, the inner one over the outer.</summary>
        public IReadOnlyDictionary<string, object?> Values
        {
            get
            {
                var values = new Dictionary<string, object?>();

                foreach (var scope in Scopes.OfType<IEnumerable<KeyValuePair<string, object?>>>())
                {
                    foreach (var (key, value) in scope)
                    {
                        values[key] = value;
                    }
                }

                return values;
            }
        }

        public bool Has(string key) => Values.ContainsKey(key);

        public object? this[string key] => Values[key];
    }
}

using System.Diagnostics;
using System.Security.Claims;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// OBS-02
public class AuditTests
{
    private static readonly DateTimeOffset s_now = new(2026, 11, 3, 9, 30, 0, TimeSpan.Zero);

    private readonly Recorder _recorder = new();
    private int _ids;

    // ---- what an entry says

    [Fact]
    public async Task A_query_leaves_an_entry_that_says_who_asked_what_and_what_it_cost()
    {
        var executor = await CreateAsync(
            s =>
            {
                s.AddAthenaPrincipal(_ => "acme");
                s.AddSingleton<TimeProvider>(new Clock());
            },
            o => o.WorkGroup = "analytics");

        var json = await RunAsync(executor, "query Overview { events { id kind } }", Alice());

        Assert.DoesNotContain("\"errors\"", json);

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Succeeded, entry.Outcome);
        Assert.Null(entry.ErrorCode);
        Assert.Equal("acme", entry.Principal);
        Assert.Equal("alice", entry.User?.Identity?.Name);
        Assert.Equal("Overview", entry.Operation);
        Assert.Equal("query", entry.OperationType);
        Assert.Equal("Query.events", entry.Field);
        Assert.Equal("events", entry.Path);
        Assert.Equal("\"events\"", entry.Table);
        Assert.Equal("analytics", entry.WorkGroup);
        Assert.Equal("q-1", entry.QueryExecutionId);
        Assert.Equal(4096, entry.DataScannedInBytes);
        Assert.False(entry.FromCache);
        Assert.False(entry.ReusedPreviousResult);
        Assert.Equal(2, entry.Rows);
        Assert.Equal(["id", "kind"], entry.Columns);
        Assert.Equal(s_now, entry.Timestamp);
        Assert.True(entry.Elapsed >= TimeSpan.Zero);
    }

    [Fact]
    public async Task An_anonymous_request_without_a_user_or_a_principal_has_neither()
    {
        var executor = await CreateAsync();

        await RunAsync(executor, "{ events { id } }");

        var entry = _recorder.Single();

        Assert.Null(entry.Operation);
        Assert.Equal("query", entry.OperationType);
        Assert.Null(entry.User);
        Assert.Null(entry.Principal);
    }

    [Fact]
    public async Task The_user_is_read_from_the_place_Hot_Chocolate_reads_it_from()
    {
        var executor = await CreateAsync();

        // A resolver parameter of type ClaimsPrincipal is filled by Hot Chocolate itself, without any attribute.
        var json = await RunAsync(executor, "{ who }", Alice());

        Assert.Contains("alice", json);
    }

    [Fact]
    public async Task The_entry_carries_the_trace_of_the_request()
    {
        using var source = new ActivitySource("AuditTests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "AuditTests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        var executor = await CreateAsync();

        using var activity = source.StartActivity("request");
        await RunAsync(executor, "{ events { id } }");

        Assert.NotNull(activity);
        Assert.Equal(activity.TraceId.ToString(), _recorder.Single().TraceId);
    }

    [Fact]
    public async Task The_entry_of_a_relation_names_the_field_of_the_relation()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"logs\"")
                ? Result(["id", "species", "zone"], [["l-1", "lion", "A"]])
                : Result(["name", "id", "keeperid"], [["Savanna", "A", "k-1"]])
        };
        var executor = await TestGateway.CreateExecutorAsync<DeclarativeRelationTests.Query>(
            runner,
            configureSchema: b => b.Services.AddAthenaAudit(_recorder.WriteAsync));

        await executor.ExecuteAsync("query Zoo { zones { name logs { id } } }");

        var entries = _recorder.All();

        Assert.Equal(2, entries.Count);
        Assert.Equal(["Query.zones", "Zone.logs"], entries.Select(e => e.Field).Order(StringComparer.Ordinal));
        Assert.Equal("zones", entries.Single(e => e.Field == "Query.zones").Path);
        Assert.Equal("zones.logs", entries.Single(e => e.Field == "Zone.logs").Path);
        Assert.All(entries, e => Assert.Equal("Zoo", e.Operation));
    }

    // ---- results that did not cost anything

    [Fact]
    public async Task A_result_of_the_cache_of_the_gateway_scanned_nothing()
    {
        var executor = await CreateAsync(runner: new FakeRunner { Handler = _ => Result(cached: true) });

        await RunAsync(executor, "{ events { id } }");

        var entry = _recorder.Single();

        Assert.True(entry.FromCache);
        Assert.Equal(0, entry.DataScannedInBytes);
        Assert.Equal("q-1", entry.QueryExecutionId);
        Assert.Equal(2, entry.Rows);
    }

    [Fact]
    public async Task A_result_Athena_reused_scanned_nothing()
    {
        var executor = await CreateAsync(runner: new FakeRunner { Handler = _ => Result(reused: true) });

        await RunAsync(executor, "{ events { id } }");

        var entry = _recorder.Single();

        Assert.True(entry.ReusedPreviousResult);
        Assert.Equal(0, entry.DataScannedInBytes);
    }

    [Fact]
    public async Task Requests_that_share_a_run_each_have_an_entry_with_the_id_of_that_run()
    {
        var gate = new TaskCompletionSource();
        var inner = new GatedRunner(gate.Task, () => Result());
        var shared = new SharedRunner(new CachingAthenaQueryRunner(inner, Options.Create(new AthenaOptions())), gate);
        var executor = await CreateAsync(runner: shared);

        var json = await RunAsync(executor, "{ a: events { id } b: events { id } }");

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal(1, inner.Runs);

        var entries = _recorder.All();

        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal("q-1", e.QueryExecutionId));
        Assert.All(entries, e => Assert.Equal(4096, e.DataScannedInBytes));
    }

    // ---- what went wrong

    [Fact]
    public async Task A_failed_query_is_recorded_with_its_code_and_its_id()
    {
        var executor = await CreateAsync(runner: new FakeRunner
        {
            Handler = _ => throw new GraphQLException(ErrorBuilder.New()
                .SetMessage("failed")
                .SetCode(AthenaErrorCodes.QueryFailed)
                .SetExtension("queryExecutionId", "q-9")
                .Build())
        });

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.Contains(AthenaErrorCodes.QueryFailed, json);

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Failed, entry.Outcome);
        Assert.Equal(AthenaErrorCodes.QueryFailed, entry.ErrorCode);
        Assert.Equal("q-9", entry.QueryExecutionId);
        Assert.Null(entry.Rows);
        Assert.Empty(entry.Columns);
    }

    [Fact]
    public async Task A_query_stopped_over_its_budget_records_what_it_had_scanned()
    {
        var executor = await CreateAsync(runner: new FakeRunner
        {
            Handler = _ => throw new GraphQLException(ErrorBuilder.New()
                .SetMessage("stopped")
                .SetCode(AthenaErrorCodes.ScanBudgetExceeded)
                .SetExtension("queryExecutionId", "q-7")
                .SetExtension("dataScannedInBytes", 9000L)
                .Build())
        });

        await RunAsync(executor, "{ events { id } }");

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Failed, entry.Outcome);
        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, entry.ErrorCode);
        Assert.Equal("q-7", entry.QueryExecutionId);
        Assert.Equal(9000, entry.DataScannedInBytes);
    }

    [Fact]
    public async Task A_query_the_gateway_did_not_start_is_recorded_as_refused()
    {
        var executor = await CreateAsync(configureOptions: o => o.MaxQueriesPerRequest = 1);

        var json = await RunAsync(executor, "{ a: events { id } b: events { id } }");

        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, json);

        var entries = _recorder.All();

        Assert.Equal(2, entries.Count);

        var refused = Assert.Single(entries, e => e.Outcome == AthenaAuditOutcome.Refused);

        Assert.Equal(AthenaErrorCodes.QueryLimitExceeded, refused.ErrorCode);
        Assert.Null(refused.QueryExecutionId);
        Assert.Equal(0, refused.DataScannedInBytes);
        Assert.Equal("Query.events", refused.Field);
        Assert.Single(entries, e => e.Outcome == AthenaAuditOutcome.Succeeded);
    }

    [Fact]
    public async Task A_query_the_quota_turned_away_is_recorded_as_refused()
    {
        var executor = await CreateAsync(configureOptions: o => o.DailyScanQuota = 1000);

        // The first query scans 4096 bytes and uses the quota up.
        await RunAsync(executor, "{ events { id } }");
        var json = await RunAsync(executor, "{ events { id } }");

        Assert.Contains(AthenaErrorCodes.QuotaExceeded, json);

        var entries = _recorder.All();

        Assert.Equal([AthenaAuditOutcome.Succeeded, AthenaAuditOutcome.Refused], entries.Select(e => e.Outcome));
        Assert.Equal(AthenaErrorCodes.QuotaExceeded, entries[1].ErrorCode);
        Assert.Null(entries[1].QueryExecutionId);
    }

    [Fact]
    public async Task A_query_the_client_gave_up_on_is_recorded_as_cancelled()
    {
        var executor = await CreateAsync(runner: new FakeRunner { Handler = _ => throw new OperationCanceledException() });

        try
        {
            await RunAsync(executor, "{ events { id } }");
        }
        catch (OperationCanceledException)
        {
            // How the engine reports it is not what is tested here.
        }

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Cancelled, entry.Outcome);
        Assert.Null(entry.ErrorCode);
    }

    [Fact]
    public async Task A_statement_that_is_refused_before_it_exists_has_no_entry()
    {
        var executor = await CreateAsync(configureOptions: o => o.RequirePartitionFilter = true);

        var json = await RunAsync(executor, "{ logs { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_recorder.All());
    }

    // ---- how much the entry holds

    [Fact]
    public async Task Basic_keeps_the_statement_out_of_the_entry()
    {
        var executor = await CreateAsync(configureOptions: o => o.AuditDetail = AthenaAuditDetail.Basic);

        await RunAsync(executor, """{ events(where: { kind: { eq: "click" } }) { id } }""");

        var entry = _recorder.Single();

        Assert.Null(entry.Sql);
        Assert.Empty(entry.Parameters);
        Assert.Equal("q-1", entry.QueryExecutionId);
    }

    [Fact]
    public async Task The_statement_is_redacted_by_default()
    {
        var executor = await CreateAsync();

        await RunAsync(executor, """{ events(where: { kind: { eq: "click" } }) { id } }""");

        var entry = _recorder.Single();

        Assert.NotNull(entry.Sql);
        Assert.Contains("FROM \"events\"", entry.Sql);
        Assert.DoesNotContain("click", entry.Sql);
        Assert.Empty(entry.Parameters);
    }

    [Fact]
    public async Task Full_keeps_the_statement_as_it_was_sent()
    {
        var executor = await CreateAsync(configureOptions: o => o.AuditDetail = AthenaAuditDetail.Full);

        await RunAsync(executor, """{ events(where: { kind: { eq: "click" } }) { id } }""");

        Assert.Contains("'click'", _recorder.Single().Sql);
    }

    [Fact]
    public async Task Full_keeps_the_execution_parameters_with_the_statement()
    {
        var executor = await CreateAsync(configureOptions: o =>
        {
            o.AuditDetail = AthenaAuditDetail.Full;
            o.UseExecutionParameters = true;
        });

        await RunAsync(executor, """{ events(where: { kind: { eq: "click" } }) { id } }""");

        var entry = _recorder.Single();

        Assert.DoesNotContain("click", entry.Sql);
        Assert.Equal(["'click'"], entry.Parameters);
    }

    [Fact]
    public async Task Off_writes_nothing_and_the_query_still_runs()
    {
        var executor = await CreateAsync(configureOptions: o => o.AuditDetail = AthenaAuditDetail.Off);

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Empty(_recorder.All());
    }

    // ---- the layers of the settings

    [Fact]
    public async Task The_settings_of_an_entity_come_after_the_global_ones()
    {
        var executor = await CreateAsync(
            s => s.ConfigureAthenaEntity<Event>(e => e.AuditDetail = AthenaAuditDetail.Full),
            o => o.AuditDetail = AthenaAuditDetail.Basic);

        await RunAsync(executor, """{ events(where: { kind: { eq: "click" } }) { id } }""");

        Assert.Contains("'click'", _recorder.Single().Sql);
    }

    [Fact]
    public async Task The_settings_of_a_field_switch_its_audit_off_and_leave_the_others()
    {
        var executor = await CreateAsync(s => s.ConfigureAthenaField("Query.events", f => f.AuditDetail = AthenaAuditDetail.Off));

        await RunAsync(executor, "{ events { id } notes { id } }");

        Assert.Equal("Query.notes", _recorder.Single().Field);
    }

    [Fact]
    public async Task The_attribute_on_the_entity_sets_the_detail()
    {
        var executor = await CreateAsync();

        await RunAsync(executor, """{ notes(where: { text: { eq: "secret" } }) { id } }""");

        var entry = _recorder.Single();

        Assert.Equal("Query.notes", entry.Field);
        Assert.Null(entry.Sql);
    }

    [Fact]
    public async Task The_settings_of_a_query_can_switch_the_audit_off()
    {
        var executor = await CreateAsync();

        await RunAsync(executor, "{ quiet { id } }");

        Assert.Empty(_recorder.All());
    }

    [Fact]
    public async Task The_settings_of_a_query_keep_the_field_in_the_entry()
    {
        var executor = await CreateAsync();

        await RunAsync(executor, "query Named { described { id } }");

        var entry = _recorder.Single();

        Assert.Equal("Query.described", entry.Field);
        Assert.Equal("Named", entry.Operation);

        // The settings of the query raised the detail above the default.
        Assert.Contains("'click'", entry.Sql);
    }

    // ---- the sinks

    [Fact]
    public async Task Every_sink_gets_every_entry()
    {
        var second = new Recorder();
        var executor = await CreateAsync(s =>
        {
            s.AddAthenaAudit(second.WriteAsync);
            s.AddSingleton(second);
            s.AddAthenaAudit<ScopedSink>();
        });

        await RunAsync(executor, "{ events { id } }");

        Assert.Equal("q-1", _recorder.Single().QueryExecutionId);

        // The delegate and the sink with dependencies both write to the second recorder.
        Assert.Equal(["q-1", "q-1"], second.All().Select(e => e.QueryExecutionId));
    }

    [Fact]
    public async Task Without_a_sink_nothing_is_written_and_the_query_runs()
    {
        var services = new ServiceCollection();
        var executor = await TestGateway.BuildAsync(services
            .AddSingleton<IAthenaQueryRunner>(new FakeRunner { Handler = _ => Result() })
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.DoesNotContain("\"errors\"", json);
    }

    [Fact]
    public async Task The_log_sink_writes_an_entry_to_the_log()
    {
        var log = new LogCapture();
        var executor = await CreateAsync(s =>
        {
            s.AddLogging(b => b.AddProvider(log));
            s.AddAthenaPrincipal(_ => "acme");
            s.AddAthenaAuditLog();
        });

        await RunAsync(executor, "query Overview { events { id } }");

        var line = Assert.Single(log.Lines, l => l.Category == "HotChocolate.Data.Athena.Audit");

        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains("q-1", line.Message);
        Assert.Contains("Query.events", line.Message);
        Assert.Contains("acme", line.Message);
        Assert.Equal("q-1", line.State["QueryExecutionId"]);
        Assert.Equal("Overview", line.State["Operation"]);
    }

    [Fact]
    public async Task The_log_sink_warns_about_a_query_that_did_not_succeed()
    {
        var log = new LogCapture();
        var executor = await CreateAsync(
            s =>
            {
                s.AddLogging(b => b.AddProvider(log));
                s.AddAthenaAuditLog();
            },
            runner: new FakeRunner { Handler = _ => throw new InvalidOperationException("boom") });

        await RunAsync(executor, "{ events { id } }");

        Assert.Equal(LogLevel.Warning, Assert.Single(log.Lines, l => l.Category == "HotChocolate.Data.Athena.Audit").Level);
    }

    [Fact]
    public async Task The_log_sink_is_added_once()
    {
        var log = new LogCapture();
        var executor = await CreateAsync(s =>
        {
            s.AddLogging(b => b.AddProvider(log));
            s.AddAthenaAuditLog();
            s.AddAthenaAuditLog();
        });

        await RunAsync(executor, "{ events { id } }");

        Assert.Single(log.Lines, l => l.Category == "HotChocolate.Data.Athena.Audit");
    }

    // ---- a sink that does not work

    [Fact]
    public async Task A_failing_sink_is_logged_and_does_not_stop_the_others_or_the_response()
    {
        var log = new LogCapture();
        var executor = await CreateAsync(s =>
        {
            s.AddLogging(b => b.AddProvider(log));
            s.AddAthenaAudit((_, _) => throw new InvalidOperationException("disk full"));
        });

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Contains("e-1", json);
        Assert.Equal("q-1", _recorder.Single().QueryExecutionId);
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("audit sink", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task In_the_failing_mode_the_client_gets_no_data_when_the_entry_cannot_be_written()
    {
        var executor = await CreateAsync(
            s => s.AddAthenaAudit((_, _) => throw new InvalidOperationException("disk full")),
            o => o.AuditFailureMode = AthenaAuditFailureMode.Fail);

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.Contains(AthenaErrorCodes.AuditFailed, json);
        Assert.DoesNotContain("e-1", json);
        Assert.DoesNotContain("disk full", json);
    }

    [Fact]
    public async Task In_the_failing_mode_the_error_of_the_query_is_not_hidden_by_the_error_of_the_sink()
    {
        var executor = await CreateAsync(
            s => s.AddAthenaAudit((_, _) => throw new InvalidOperationException("disk full")),
            o => o.AuditFailureMode = AthenaAuditFailureMode.Fail,
            new FakeRunner
            {
                Handler = _ => throw new GraphQLException(ErrorBuilder.New().SetMessage("failed").SetCode(AthenaErrorCodes.QueryFailed).Build())
            });

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.Contains(AthenaErrorCodes.QueryFailed, json);
        Assert.DoesNotContain(AthenaErrorCodes.AuditFailed, json);
    }

    [Fact]
    public async Task A_sink_that_does_not_answer_in_time_is_given_up_on()
    {
        var executor = await CreateAsync(
            s => s.AddAthenaAudit((_, _) => new ValueTask(new TaskCompletionSource().Task)),
            o => o.AuditTimeout = TimeSpan.FromMilliseconds(100));

        var json = await RunAsync(executor, "{ events { id } }").WaitAsync(TimeSpan.FromSeconds(20));

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal("q-1", _recorder.Single().QueryExecutionId);
    }

    [Fact]
    public async Task A_sink_that_does_not_answer_in_time_fails_the_query_in_the_failing_mode()
    {
        var executor = await CreateAsync(
            s => s.AddAthenaAudit((_, _) => new ValueTask(new TaskCompletionSource().Task)),
            o =>
            {
                o.AuditTimeout = TimeSpan.FromMilliseconds(100);
                o.AuditFailureMode = AthenaAuditFailureMode.Fail;
            });

        var json = await RunAsync(executor, "{ events { id } }").WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Contains(AthenaErrorCodes.AuditFailed, json);
    }

    // ---- queries that are not a field of the client

    [Fact]
    public async Task A_query_of_the_factory_is_recorded_without_a_field()
    {
        var executor = await CreateAsync(s => s.AddAthenaPrincipal(_ => "acme"));
        var services = executor.Schema.Services.GetRequiredService<IRootServiceProviderAccessor>().ServiceProvider;

        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Query<Event>("events").ToListAsync();

        var entry = _recorder.Single();

        Assert.Equal("acme", entry.Principal);
        Assert.Equal("\"events\"", entry.Table);
        Assert.Equal("q-1", entry.QueryExecutionId);
        Assert.Null(entry.Field);
        Assert.Null(entry.Path);
        Assert.Null(entry.Operation);
        Assert.Null(entry.User);
    }

    [Fact]
    public async Task A_stored_result_is_recorded_when_it_starts_without_a_row_count()
    {
        var runner = new StoredRunner();
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddAthenaAudit(_recorder.WriteAsync)
            .AddAthenaGateway(o => o.CursorSigningKey = "0123456789abcdef0123456789abcdef"u8.ToArray())
            .AddGraphQLServer()
            .AddQueryType<StoredQuery>()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        var json = await RunAsync(executor, "{ events(first: 2) { nodes { id } } }");

        Assert.DoesNotContain("\"errors\"", json);

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Succeeded, entry.Outcome);
        Assert.Equal("q-stored", entry.QueryExecutionId);
        Assert.Equal(4096, entry.DataScannedInBytes);
        Assert.Null(entry.Rows);
        Assert.Equal("StoredQuery.events", entry.Field);
    }

    // ---- support

    private async Task<IRequestExecutor> CreateAsync(
        Action<IServiceCollection>? configure = null,
        Action<AthenaOptions>? configureOptions = null,
        IAthenaQueryRunner? runner = null)
    {
        var services = new ServiceCollection();
        services.AddAthenaAudit(_recorder.WriteAsync);
        services.AddSingleton<IAthenaQueryRunner>(runner ?? new FakeRunner { Handler = _ => Result() });
        configure?.Invoke(services);

        return await TestGateway.BuildAsync(services
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configureOptions?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));
    }

    private static async Task<string> RunAsync(IRequestExecutor executor, string query, ClaimsPrincipal? user = null)
    {
        var request = OperationRequestBuilder.New().SetDocument(query);

        if (user is not null)
        {
            request.SetGlobalState("ClaimsPrincipal", user);
        }

        return (await executor.ExecuteAsync(request.Build())).ToJson();
    }

    private static ClaimsPrincipal Alice() => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "test"));

    private AthenaResultSet Result(bool reused = false, bool cached = false)
        => Result(["id", "kind"], [["e-1", "click"], ["e-2", "view"]], reused, cached);

    private AthenaResultSet Result(string[] columns, string?[][] rows, bool reused = false, bool cached = false)
        => new(
            columns,
            rows,
            new AthenaQueryStatistics(
                $"q-{Interlocked.Increment(ref _ids)}",
                4096,
                TimeSpan.FromMilliseconds(400),
                TimeSpan.Zero,
                TimeSpan.FromMilliseconds(500),
                reused))
        {
            FromCache = cached
        };

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => s_now;
    }

    private sealed class Recorder
    {
        private readonly List<AthenaAuditEntry> _entries = [];

        public ValueTask WriteAsync(AthenaAuditEntry entry, CancellationToken cancellationToken)
        {
            lock (_entries)
            {
                _entries.Add(entry);
            }

            return ValueTask.CompletedTask;
        }

        public IReadOnlyList<AthenaAuditEntry> All()
        {
            lock (_entries)
            {
                return [.. _entries];
            }
        }

        public AthenaAuditEntry Single() => Assert.Single(All());
    }

    // A sink with dependencies, created for every request.
    private sealed class ScopedSink(Recorder recorder) : IAthenaAuditSink
    {
        public ValueTask WriteAsync(AthenaAuditEntry entry, CancellationToken cancellationToken)
            => recorder.WriteAsync(entry, cancellationToken);
    }

    private sealed class LogCapture : ILoggerProvider
    {
        private readonly List<Line> _lines = [];

        public IReadOnlyList<Line> Lines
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

        public sealed record Line(string Category, LogLevel Level, string Message, IReadOnlyDictionary<string, object?> State);

        private sealed class Logger(LogCapture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var values = new Dictionary<string, object?>();

                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var (key, value) in pairs)
                    {
                        values[key] = value;
                    }
                }

                lock (owner._lines)
                {
                    owner._lines.Add(new Line(category, logLevel, formatter(state, exception), values));
                }
            }
        }
    }

    // The run that the callers share: it ends when the gate opens.
    private sealed class GatedRunner(Task gate, Func<AthenaResultSet> result) : IAthenaQueryRunner
    {
        public int Runs;

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Runs);
            await gate;

            return result();
        }
    }

    // Opens the gate once the second caller has joined the run, which happens before its call returns.
    private sealed class SharedRunner(IAthenaQueryRunner inner, TaskCompletionSource gate) : IAthenaQueryRunner
    {
        private int _calls;

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            var task = inner.ExecuteAsync(statement, cancellationToken);

            if (Interlocked.Increment(ref _calls) == 2)
            {
                gate.SetResult();
            }

            return task;
        }
    }

    private sealed class StoredRunner : IAthenaQueryRunner, IAthenaStoredResultRunner
    {
        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaResultSet(["_col0"], [["2"]]));

        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaQueryStatistics("q-stored", 4096, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, ReusedPreviousResult: false));

        public Task<AthenaResultPage> ReadAsync(
            string queryExecutionId,
            string? pageToken,
            int maxRows,
            string? principal = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaResultPage(new AthenaResultSet(["id"], [["e-1"], ["e-2"]]), null));
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }

    // The statement of this entity is never written to the audit.
    [AthenaSettings(AuditDetail = AthenaAuditDetail.Basic)]
    public class Note
    {
        public string Id { get; set; } = string.Empty;

        public string? Text { get; set; }
    }

    public class Logged
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string Day { get; set; } = string.Empty;
    }

    public class Query
    {
        public string? GetWho(ClaimsPrincipal user) => user.Identity?.Name;

        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        public IExecutable<Note> GetNotes(IResolverContext context) => context.AthenaQuery<Note>("notes");

        public IExecutable<Logged> GetLogs(IResolverContext context) => context.AthenaQuery<Logged>("logs");

        public IExecutable<Event> GetQuiet(IResolverContext context)
            => context.AthenaQuery<Event>("events").WithSettings(s => s.AuditDetail = AthenaAuditDetail.Off);

        public IExecutable<Event> GetDescribed(IResolverContext context)
            => context.AthenaQuery<Event>("events")
                .Where(e => e.Kind, "click")
                .WithSettings(s => s.AuditDetail = AthenaAuditDetail.Full);
    }

    public class StoredQuery
    {
        [UsePaging]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToStoredResultConnectionAsync(context, cancellationToken);
    }
}

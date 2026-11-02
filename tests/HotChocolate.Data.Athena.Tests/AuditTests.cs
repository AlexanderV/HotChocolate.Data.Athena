using System.Diagnostics;
using System.Security.Claims;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Configuration;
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
            .AddSorting()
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

    // ---- how many entries a field has

    [Fact]
    public async Task The_count_of_a_page_is_a_statement_with_an_entry_of_its_own()
    {
        var executor = await CreateAsync();

        await RunAsync(executor, "{ eventsPage { items { id } totalCount } }");

        var entries = _recorder.All();

        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal("Query.eventsPage", e.Field));
        Assert.Single(entries, e => e.Rows == 2 && e.Columns.SequenceEqual(["id", "kind"]));
        Assert.Single(entries, e => e.Rows == 1 && e.Columns.SequenceEqual(["_col0"]));
    }

    [Fact]
    public async Task A_statement_that_is_split_to_fit_Athena_has_an_entry_for_every_part()
    {
        var runner = new FakeRunner { Handler = _ => Result() };
        var executor = await CreateAsync(runner: runner, configureOptions: o => o.MaxQueryLength = 120);

        await RunAsync(executor, "{ split { id } }");

        var entries = _recorder.All();

        Assert.True(runner.Statements.Count > 1);
        Assert.Equal(runner.Statements.Count, entries.Count);
        Assert.All(entries, e => Assert.Equal("Query.split", e.Field));
        Assert.Equal(entries.Count, entries.Select(e => e.QueryExecutionId).Distinct().Count());
    }

    [Fact]
    public async Task An_aggregation_field_is_recorded_with_its_field()
    {
        var executor = await CreateAsync();

        var json = await RunAsync(executor, "query Totals { eventsAggregate(groupBy: [KIND]) { keys { kind } count } }");

        Assert.DoesNotContain("\"errors\"", json);

        var entry = _recorder.Single();

        Assert.Equal("Query.eventsAggregate", entry.Field);
        Assert.Equal("Totals", entry.Operation);
        Assert.Equal(AthenaAuditOutcome.Succeeded, entry.Outcome);
    }

    [Fact]
    public async Task An_alias_is_in_the_path_and_the_field_stays_the_field()
    {
        var executor = await CreateAsync();

        await RunAsync(executor, "{ latest: events { id } }");

        var entry = _recorder.Single();

        Assert.Equal("latest", entry.Path);
        Assert.Equal("Query.events", entry.Field);
    }

    [Fact]
    public async Task A_mutation_is_recorded_as_a_mutation()
    {
        var executor = await CreateAsync();

        await RunAsync(executor, "mutation Refresh { read { id } }");

        var entry = _recorder.Single();

        Assert.Equal("mutation", entry.OperationType);
        Assert.Equal("Refresh", entry.Operation);
        Assert.Equal("Mutation.read", entry.Field);
    }

    // ---- what the client writes into an entry

    [Fact]
    public async Task An_operation_name_cannot_carry_a_quote_or_a_line_break()
    {
        var executor = await CreateAsync();

        var json = await RunAsync(executor, "query Evil\"Name\n{ events { id } }");

        Assert.Contains("\"errors\"", json);
        Assert.Empty(_recorder.All());
    }

    [Fact]
    public async Task The_statement_of_an_entry_is_made_when_a_sink_reads_it()
    {
        var executor = await CreateAsync();

        await RunAsync(executor, """{ events(where: { kind: { eq: "click" } }) { id } }""");

        var entry = _recorder.Single();

        Assert.False(entry.IsSqlMade);

        var sql = entry.Sql;

        Assert.True(entry.IsSqlMade);
        Assert.DoesNotContain("click", sql);
        Assert.Same(sql, entry.Sql);
    }

    // ---- where the settings come from

    [Fact]
    public async Task The_settings_are_read_from_the_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Athena:AuditDetail"] = "Basic",
                ["Athena:AuditFailureMode"] = "Fail",
                ["Athena:AuditTimeout"] = "00:00:02",
                ["Athena:Entities:Note:AuditDetail"] = "Full",
                ["Athena:Fields:Query.quiet:AuditDetail"] = "Off"
            })
            .Build();
        var executor = await CreateAsync(s => s.Configure<AthenaOptions>(configuration.GetSection("Athena")));
        var options = executor.Schema.Services.GetRequiredService<IRootServiceProviderAccessor>().ServiceProvider
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<AthenaOptions>>().Value;

        await RunAsync(executor, """{ events { id } notes(where: { text: { eq: "secret" } }) { id } quiet { id } }""");

        Assert.Equal(AthenaAuditFailureMode.Fail, options.AuditFailureMode);
        Assert.Equal(TimeSpan.FromSeconds(2), options.AuditTimeout);

        var entries = _recorder.All();

        Assert.Equal(2, entries.Count);

        // The configuration of the entity comes after the attribute on its class, which says Basic.
        Assert.Contains("'secret'", Assert.Single(entries, e => e.Field == "Query.notes").Sql);
        Assert.Null(Assert.Single(entries, e => e.Field == "Query.events").Sql);
    }

    // ---- sinks

    [Fact]
    public async Task A_sink_of_the_request_gets_the_services_of_that_request()
    {
        var seen = new ConcurrentBag<Guid>();
        var executor = await CreateAsync(s =>
        {
            s.AddScoped<RequestId>();
            s.AddSingleton(seen);
            s.AddAthenaAudit<RequestIdSink>();
        });

        var first = await RunAsync(executor, "{ requestId a: events { id } b: events { id } }");
        await RunAsync(executor, "{ events { id } }");

        Assert.Equal(3, seen.Count);
        Assert.Equal(2, seen.Distinct().Count());
        Assert.Contains(seen.GroupBy(id => id).Single(g => g.Count() == 2).Key.ToString(), first);
    }

    [Fact]
    public async Task A_timeout_of_zero_waits_for_the_sink()
    {
        var done = false;
        var executor = await CreateAsync(
            s => s.AddAthenaAudit(async (_, _) =>
            {
                await Task.Delay(300);
                done = true;
            }),
            o => o.AuditTimeout = TimeSpan.Zero);

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.DoesNotContain("\"errors\"", json);
        Assert.True(done);
    }

    [Fact]
    public async Task The_log_sink_writes_nothing_and_does_not_fail_when_the_application_has_no_logging()
    {
        var sink = new LoggerAthenaAuditSink();

        await sink.WriteAsync(new AthenaAuditEntry { Outcome = AthenaAuditOutcome.Failed }, CancellationToken.None);
    }

    [Fact]
    public async Task In_the_failing_mode_the_bytes_of_the_withheld_query_are_still_charged()
    {
        var executor = await CreateAsync(
            s => s.AddAthenaAudit((_, _) => throw new InvalidOperationException("disk full")),
            o =>
            {
                o.AuditFailureMode = AthenaAuditFailureMode.Fail;
                o.DailyScanQuota = 1000;
            });

        var first = await RunAsync(executor, "{ events { id } }");
        var second = await RunAsync(executor, "{ events { id } }");

        Assert.Contains(AthenaErrorCodes.AuditFailed, first);

        // The first query scanned 4096 bytes before its result was withheld: the quota of 1000 is gone.
        Assert.Contains(AthenaErrorCodes.QuotaExceeded, second);
    }

    // ---- what has no entry yet

    // OBS-13: a refusal before the statement exists is not recorded yet.
    [Fact]
    public async Task A_column_the_user_may_not_read_leaves_no_entry_for_now()
    {
        var runner = new FakeRunner { Handler = _ => Result() };
        var executor = await CreateAsync(s => s.AddSingleton<IAthenaColumnAuthorizer, NoKind>(), runner: runner);

        var json = await RunAsync(executor, "{ events { kind } }");

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(runner.Statements);
        Assert.Empty(_recorder.All());
    }

    // OBS-13
    [Fact]
    public async Task A_query_the_final_stage_refused_leaves_no_entry_for_now()
    {
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final => throw final.Refuse("No.")));

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.Contains(AthenaErrorCodes.QueryRefused, json);
        Assert.Empty(_recorder.All());
    }

    // OBS-13
    [Fact]
    public async Task A_filter_that_is_too_complex_leaves_no_entry_for_now()
    {
        var executor = await CreateAsync(configureOptions: o => o.FilterLimits.MaxPredicates = 1);

        var json = await RunAsync(executor, """{ events(where: { and: [{ kind: { eq: "a" } }, { id: { eq: "b" } }] }) { id } }""");

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
        Assert.Empty(_recorder.All());
    }

    // ---- support

    private async Task<IRequestExecutor> CreateAsync(
        Action<IServiceCollection>? configure = null,
        Action<AthenaOptions>? configureOptions = null,
        IAthenaQueryRunner? runner = null)
    {
        var services = new ServiceCollection();
        services.AddAthenaAudit(_recorder.WriteAsync);
        services.AddSingleton<IAthenaQueryRunner>(runner ?? new FakeRunner { Handler = Answer });
        configure?.Invoke(services);

        return await TestGateway.BuildAsync(services
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configureOptions?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddMutationType<Mutation>()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));
    }

    private AthenaResultSet Answer(string sql)
        => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal) ? Result(["_col0"], [["57"]]) : Result();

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

    private sealed class RequestId
    {
        public Guid Value { get; } = Guid.NewGuid();
    }

    private sealed class RequestIdSink(RequestId id, ConcurrentBag<Guid> seen) : IAthenaAuditSink
    {
        public ValueTask WriteAsync(AthenaAuditEntry entry, CancellationToken cancellationToken)
        {
            seen.Add(id.Value);

            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoKind : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage) => property.Name != nameof(Event.Kind);
    }

    internal sealed class Recorder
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

    public class Mutation
    {
        public IExecutable<Event> Read(IResolverContext context) => context.AthenaQuery<Event>("events");
    }

    public class Query
    {
        public string? GetWho(ClaimsPrincipal user) => user.Identity?.Name;

        public string GetRequestId(IResolverContext context) => context.RequestServices.GetRequiredService<RequestId>().Value.ToString();

        [UseOffsetPaging(IncludeTotalCount = true)]
        [UseFiltering]
        [UseSorting]
        public Task<CollectionSegment<Event>> GetEventsPage(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, cancellationToken);

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventsAggregate(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(cancellationToken);

        public IExecutable<Event> GetSplit(IResolverContext context)
            => context.AthenaQuery<Event>("events").WhereIn(e => e.Kind, Enumerable.Range(1, 40).Select(i => $"kind-{i:00}"));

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
}

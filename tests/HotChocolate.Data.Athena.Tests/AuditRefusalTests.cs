using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HotChocolate.Data.Athena.Tests;

// OBS-13: a query the gateway refuses before its statement exists has an audit entry too.
public class AuditRefusalTests
{
    private static readonly DateTimeOffset s_now = new(2026, 11, 3, 9, 30, 0, TimeSpan.Zero);
    private static readonly byte[] s_key = "0123456789abcdef0123456789abcdef"u8.ToArray();

    private readonly AuditTests.Recorder _recorder = new();
    private readonly Runner _runner = new();

    // ---- what is refused

    [Fact]
    public async Task A_column_the_user_may_not_read_is_recorded_as_refused()
    {
        var executor = await CreateAsync(s =>
        {
            s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Event.Kind)));
            s.AddAthenaPrincipal(_ => "acme");
            s.AddSingleton<TimeProvider>(new Clock());
        });

        var json = await RunAsync(executor, "query Overview { events { kind } }", Alice());

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Refused, entry.Outcome);
        Assert.Equal(AthenaAuditKind.Statement, entry.Kind);
        Assert.Equal(AthenaErrorCodes.ColumnForbidden, entry.ErrorCode);
        Assert.Equal("The field `Kind` must not be used here.", entry.Message);
        Assert.Equal("acme", entry.Principal);
        Assert.Equal("alice", entry.User?.Identity?.Name);
        Assert.Equal("Overview", entry.Operation);
        Assert.Equal("query", entry.OperationType);
        Assert.Equal("Query.events", entry.Field);
        Assert.Equal("events", entry.Path);
        Assert.Equal("\"events\"", entry.Table);
        Assert.Equal(s_now, entry.Timestamp);
        Assert.Equal(TimeSpan.Zero, entry.Elapsed);

        // Nothing was sent: there is no statement, no id, no workgroup, nothing scanned or read.
        Assert.Null(entry.Sql);
        Assert.Empty(entry.Parameters);
        Assert.Null(entry.QueryExecutionId);
        Assert.Null(entry.WorkGroup);
        Assert.Equal(0, entry.DataScannedInBytes);
        Assert.Null(entry.Rows);
        Assert.Empty(entry.Columns);
    }

    [Fact]
    public async Task A_query_without_the_filter_its_partitions_need_is_recorded_as_refused()
    {
        var executor = await CreateAsync(configureOptions: o => o.RequirePartitionFilter = true);

        var json = await RunAsync(executor, "{ logs { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Refused, entry.Outcome);
        Assert.Equal(AthenaErrorCodes.PartitionFilterRequired, entry.ErrorCode);
        Assert.Contains("day", entry.Message);
        Assert.Equal("Query.logs", entry.Field);
        Assert.Equal("\"logs\"", entry.Table);
    }

    [Fact]
    public async Task A_query_the_final_stage_refused_is_recorded_with_the_reason_of_the_server()
    {
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final => throw final.Refuse("Not after hours.")));

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.Contains(AthenaErrorCodes.QueryRefused, json);

        var entry = _recorder.Single();

        Assert.Equal(AthenaErrorCodes.QueryRefused, entry.ErrorCode);
        Assert.Equal("Not after hours.", entry.Message);
        Assert.Equal("Query.events", entry.Field);
    }

    [Fact]
    public async Task An_aggregation_the_final_stage_refused_is_recorded_with_its_field()
    {
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final => throw final.Refuse("No totals.")));

        var json = await RunAsync(executor, "{ eventsAggregate(groupBy: [KIND]) { keys { kind } count } }");

        Assert.Contains(AthenaErrorCodes.QueryRefused, json);

        var entry = _recorder.Single();

        Assert.Equal(AthenaErrorCodes.QueryRefused, entry.ErrorCode);
        Assert.Equal("Query.eventsAggregate", entry.Field);
    }

    [Fact]
    public async Task A_filter_over_the_limits_is_recorded_as_refused()
    {
        var executor = await CreateAsync(configureOptions: o => o.FilterLimits.MaxPredicates = 1);

        var json = await RunAsync(executor, """{ events(where: { and: [{ kind: { eq: "a" } }, { id: { eq: "b" } }] }) { id } }""");

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
        Assert.Equal(AthenaErrorCodes.FilterTooComplex, _recorder.Single().ErrorCode);
    }

    [Fact]
    public async Task An_argument_the_server_does_not_allow_is_recorded_as_refused()
    {
        var executor = await CreateAsync(configureOptions: o => o.Arguments.AllowSample = false);

        var json = await RunAsync(executor, "{ sampled(sample: 10) { id } }");

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);

        var entry = _recorder.Single();

        Assert.Equal(AthenaErrorCodes.ArgumentNotAllowed, entry.ErrorCode);
        Assert.Equal("Query.sampled", entry.Field);
    }

    [Fact]
    public async Task An_offset_deeper_than_the_server_allows_is_recorded_as_refused()
    {
        var executor = await CreateAsync(configureOptions: o => o.MaxOffset = 10);

        var json = await RunAsync(executor, "{ eventsPage(skip: 20, take: 5) { items { id } } }");

        Assert.Contains(AthenaErrorCodes.OffsetTooLarge, json);
        Assert.Empty(_runner.Statements);
        Assert.Equal(AthenaErrorCodes.OffsetTooLarge, _recorder.Single().ErrorCode);
    }

    // COST-22
    [Fact]
    public async Task A_page_bigger_than_the_server_allows_is_recorded_as_refused()
    {
        var executor = await CreateAsync(configureOptions: o =>
        {
            o.MaxLimit = 10;
            o.DefaultLimit = 10;
            o.TakeOverLimit = AthenaLimitHandling.Refuse;
        });

        var json = await RunAsync(executor, "{ eventsPage(take: 20) { items { id } } }");

        Assert.Contains(AthenaErrorCodes.LimitTooLarge, json);
        Assert.Empty(_runner.Statements);
        Assert.Equal(AthenaErrorCodes.LimitTooLarge, _recorder.Single().ErrorCode);
    }

    [Fact]
    public async Task A_cursor_that_was_tampered_with_is_recorded_as_refused()
    {
        var executor = await CreateAsync(configureOptions: o => o.CursorSigningKey = s_key);

        var json = await RunAsync(executor, """{ eventsConnection(first: 2, after: "bm90IGEgY3Vyc29y") { nodes { id } } }""");

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);

        var entry = _recorder.Single();

        Assert.Equal(AthenaErrorCodes.InvalidCursor, entry.ErrorCode);
        Assert.Equal("Query.eventsConnection", entry.Field);
    }

    [Fact]
    public async Task A_cursor_of_a_stored_result_that_was_tampered_with_is_recorded_as_refused()
    {
        var executor = await CreateAsync(configureOptions: o => o.CursorSigningKey = s_key);

        var json = await RunAsync(executor, """{ stored(first: 2, after: "bm90IGEgY3Vyc29y") { nodes { id } } }""");

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Empty(_runner.Statements);

        var entry = _recorder.Single();

        Assert.Equal(AthenaErrorCodes.InvalidCursor, entry.ErrorCode);
        Assert.Equal("Query.stored", entry.Field);
    }

    [Fact]
    public async Task A_cursor_of_a_stored_result_that_has_expired_is_recorded_as_refused()
    {
        var executor = await CreateAsync(configureOptions: o =>
        {
            o.CursorSigningKey = s_key;

            // The cursor keeps whole seconds and the gateway reads the system clock: a lifetime below zero has
            // always passed.
            o.StoredResultLifetime = TimeSpan.FromTicks(1);
        });

        var first = await RunAsync(executor, "{ stored(first: 1) { pageInfo { endCursor } } }");
        var cursor = JsonDocument.Parse(first).RootElement.GetProperty("data").GetProperty("stored")
            .GetProperty("pageInfo").GetProperty("endCursor").GetString();

        var json = await RunAsync(executor, $$"""{ stored(first: 1, after: "{{cursor}}") { nodes { id } } }""");

        Assert.Contains("expired", json);

        var refused = Assert.Single(_recorder.All(), e => e.Outcome == AthenaAuditOutcome.Refused);

        Assert.Equal(AthenaErrorCodes.InvalidCursor, refused.ErrorCode);
        Assert.Equal("The cursor has expired. Request the first page again.", refused.Message);
    }

    [Fact]
    public async Task A_query_of_the_factory_that_may_read_nothing_is_recorded_without_a_field()
    {
        var executor = await CreateAsync(s =>
        {
            s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Event.Id), nameof(Event.Kind)));
            s.AddAthenaPrincipal(_ => "acme");
        });
        var services = executor.Schema.Services.GetRequiredService<IRootServiceProviderAccessor>().ServiceProvider;

        await using (var scope = services.CreateAsyncScope())
        {
            var error = Assert.ThrowsAny<GraphQLException>(() => scope.ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Query<Event>("events"));

            Assert.Equal(AthenaErrorCodes.ColumnForbidden, error.Errors[0].Code);
        }

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Refused, entry.Outcome);
        Assert.Equal(AthenaErrorCodes.ColumnForbidden, entry.ErrorCode);
        Assert.Equal("acme", entry.Principal);
        Assert.Equal("\"events\"", entry.Table);
        Assert.Null(entry.Field);
        Assert.Null(entry.Operation);
    }

    [Fact]
    public async Task Distinct_rows_sorted_by_a_field_that_is_not_selected_are_recorded_as_refused()
    {
        var executor = await CreateAsync();

        var json = await RunAsync(executor, "{ distinctEvents(order: [{ kind: ASC }]) { id } }");

        Assert.Contains(AthenaErrorCodes.InvalidDistinct, json);
        Assert.Empty(_runner.Statements);

        var entry = _recorder.Single();

        Assert.Equal(AthenaErrorCodes.InvalidDistinct, entry.ErrorCode);
        Assert.Equal("Query.distinctEvents", entry.Field);
    }

    [Fact]
    public async Task A_statement_longer_than_Athena_accepts_is_recorded_as_refused()
    {
        var executor = await CreateAsync(configureOptions: o => o.MaxQueryLength = 20);

        var json = await RunAsync(executor, "{ events { id } }");

        Assert.Contains(AthenaErrorCodes.QueryTooLarge, json);
        Assert.Empty(_runner.Statements);
        Assert.Equal(AthenaErrorCodes.QueryTooLarge, _recorder.Single().ErrorCode);
    }

    [Fact]
    public async Task A_statement_that_reads_another_table_is_recorded_as_refused()
    {
        var executor = await CreateAsync();

        var json = await RunAsync(executor, "{ items { id foreign } }");

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
        Assert.Empty(_runner.Statements);

        var entry = _recorder.Single();

        Assert.Equal(AthenaErrorCodes.InvalidSql, entry.ErrorCode);

        // Without IncludeErrorDetails the entry has the text the client got, not the parts of the statement.
        Assert.Equal("The generated SQL was refused before it reached Athena.", entry.Message);
        Assert.Equal("\"items\"", entry.Table);
    }

    [Fact]
    public async Task A_query_that_comes_after_the_time_of_the_operation_is_recorded_as_refused()
    {
        // Every look at the clock is ten seconds later: the five seconds of the operation are gone before the statement.
        var executor = await CreateAsync(s => s.AddSingleton<TimeProvider>(new SteppingClock()));

        var json = await RunAsync(executor, "query @athena(timeout: 5) { events { id } }");

        Assert.Contains(AthenaErrorCodes.QueryTimeout, json);
        Assert.Empty(_runner.Statements);
        Assert.Equal(AthenaErrorCodes.QueryTimeout, _recorder.Single().ErrorCode);
    }

    [Fact]
    public async Task A_limit_of_the_directive_that_cannot_be_a_limit_is_recorded_as_refused()
    {
        var executor = await CreateAsync();

        var json = await RunAsync(executor, "query @athena(maxQueries: 0) { events { id } }");

        Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, json);
        Assert.Empty(_runner.Statements);

        var entry = _recorder.Single();

        Assert.Equal(AthenaErrorCodes.ArgumentOutOfRange, entry.ErrorCode);
        Assert.Equal("Query.events", entry.Field);
    }

    // ---- relations

    [Fact]
    public async Task A_relation_the_batch_of_which_was_refused_is_one_entry_for_all_its_parents()
    {
        var executor = await CreateAsync(configureOptions: o => o.RequirePartitionFilter = true);

        var json = await RunAsync(executor, "{ zones { id visits { id } } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);

        var entries = _recorder.All();

        // The zones were read, the batch of their visits was refused once.
        Assert.Single(entries, e => e.Outcome == AthenaAuditOutcome.Succeeded && e.Field == "Query.zones");

        var refused = Assert.Single(entries, e => e.Outcome == AthenaAuditOutcome.Refused);

        Assert.Equal("Zone.visits", refused.Field);
        Assert.Equal("zones.visits", refused.Path);
        Assert.Equal("\"visits\"", refused.Table);
    }

    [Fact]
    public async Task A_relation_refused_under_every_row_of_a_list_is_one_entry()
    {
        var executor = await CreateAsync(s => s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Visit.Day))));

        var json = await RunAsync(executor, "{ zones { id visits { day } } }");

        Assert.Equal(2, JsonDocument.Parse(json).RootElement.GetProperty("errors").GetArrayLength());

        var refused = Assert.Single(_recorder.All(), e => e.Outcome == AthenaAuditOutcome.Refused);

        Assert.Equal(AthenaErrorCodes.ColumnForbidden, refused.ErrorCode);
        Assert.Equal("Zone.visits", refused.Field);
    }

    // ---- what is not a refusal

    [Fact]
    public async Task A_refusal_of_the_budget_of_the_request_is_one_entry_not_two()
    {
        var executor = await CreateAsync(configureOptions: o => o.MaxQueriesPerRequest = 1);

        await RunAsync(executor, "{ a: events { id } b: events { id } }");

        var refused = Assert.Single(_recorder.All(), e => e.Outcome == AthenaAuditOutcome.Refused);

        Assert.Equal(AthenaErrorCodes.QueryLimitExceeded, refused.ErrorCode);
    }

    [Fact]
    public async Task A_failed_query_is_one_entry_and_carries_the_message_the_client_got()
    {
        var runner = new FakeRunner
        {
            Handler = _ => throw new GraphQLException(ErrorBuilder.New()
                .SetMessage("The query failed.")
                .SetCode(AthenaErrorCodes.QueryFailed)
                .Build())
        };
        var executor = await CreateAsync(runner: runner);

        await RunAsync(executor, "{ events { id } }");

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Failed, entry.Outcome);
        Assert.Equal("The query failed.", entry.Message);
    }

    [Fact]
    public async Task A_value_that_cannot_be_read_after_the_query_ran_is_not_a_refusal()
    {
        var runner = new FakeRunner { Handler = _ => Result(["id", "size"], [["c-1", "big"]]) };
        var executor = await CreateAsync(runner: runner);

        var json = await RunAsync(executor, "{ counters { id size } }");

        Assert.Contains(AthenaErrorCodes.InvalidValue, json);

        // The statement ran and returned its rows: that is its entry, and the only one.
        Assert.Equal(AthenaAuditOutcome.Succeeded, _recorder.Single().Outcome);
    }

    [Fact]
    public async Task A_mistake_in_the_input_without_a_code_is_not_recorded()
    {
        var executor = await CreateAsync();

        var json = await RunAsync(executor, "{ sampled(sample: 200) { id } }");

        Assert.Contains("`sample` has to be within", json);
        Assert.Empty(_recorder.All());
    }

    // ---- what the server decides

    [Fact]
    public async Task Off_for_the_field_writes_no_entry_for_its_refusals()
    {
        var executor = await CreateAsync(s =>
        {
            s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Event.Kind)));
            s.ConfigureAthenaField("Query.events", settings => settings.AuditDetail = AthenaAuditDetail.Off);
        });

        var json = await RunAsync(executor, "{ events { kind } quiet: eventsPage { items { kind } } }");

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Equal("Query.eventsPage", _recorder.Single().Field);
    }

    [Fact]
    public async Task Off_for_the_query_writes_no_entry_for_a_refusal_of_its_statement()
    {
        var executor = await CreateAsync(configureOptions: o => o.RequirePartitionFilter = true);

        var json = await RunAsync(executor, "{ quietLogs { id } logs { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Equal("Query.logs", _recorder.Single().Field);
    }

    [Fact]
    public async Task Off_in_the_attribute_of_the_resolver_writes_no_entry_for_its_refusals()
    {
        var executor = await CreateAsync(s => s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Event.Kind))));

        var json = await RunAsync(executor, "{ hiddenEvents { kind } events { kind } }");

        Assert.Equal(2, JsonDocument.Parse(json).RootElement.GetProperty("errors").GetArrayLength());
        Assert.Equal("Query.events", _recorder.Single().Field);
    }

    [Fact]
    public async Task Without_a_sink_a_refusal_is_only_the_error_of_the_client()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Event.Kind)));
        var executor = await BuildAsync(services, o => o.RequirePartitionFilter = false);

        var json = await RunAsync(executor, "{ events { kind } }");

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
    }

    [Fact]
    public async Task In_the_failing_mode_a_sink_that_fails_does_not_replace_the_refusal()
    {
        var executor = await CreateAsync(
            s =>
            {
                s.AddAthenaAudit((_, _) => throw new InvalidOperationException("disk full"));
                s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Event.Kind)));
            },
            o => o.AuditFailureMode = AthenaAuditFailureMode.Fail);

        var json = await RunAsync(executor, "{ events { kind } }");

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.DoesNotContain(AthenaErrorCodes.AuditFailed, json);

        // The other sink got the entry all the same.
        Assert.Equal(AthenaAuditOutcome.Refused, _recorder.Single().Outcome);
    }

    [Fact]
    public async Task A_sink_of_the_request_has_finished_the_entry_before_it_is_disposed()
    {
        var written = new List<(AthenaAuditEntry Entry, bool Disposed)>();
        var executor = await CreateAsync(s =>
        {
            s.AddSingleton(written);
            s.AddAthenaAudit<SlowSink>();
            s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Event.Kind)));
        });

        // The column is refused in a synchronous method: the write the sink makes of it is still running then.
        await RunAsync(executor, "{ events { kind } }");

        var (entry, disposed) = Assert.Single(written);

        Assert.Equal(AthenaErrorCodes.ColumnForbidden, entry.ErrorCode);
        Assert.False(disposed);
    }

    [Fact]
    public async Task The_log_sink_writes_the_refusal_with_its_message()
    {
        var log = new LogLines();
        var executor = await CreateAsync(s =>
        {
            s.AddLogging(b => b.AddProvider(log));
            s.AddAthenaAuditLog();
            s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Event.Kind)));
        });

        await RunAsync(executor, "{ events { kind } }");

        var line = Assert.Single(log.Lines, l => l.Category == "HotChocolate.Data.Athena.Audit");

        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("Refused", line.Message);
        Assert.Contains("The field `Kind` must not be used here.", line.Message);
    }

    // ---- support

    private Task<IRequestExecutor> CreateAsync(
        Action<IServiceCollection>? configure = null,
        Action<AthenaOptions>? configureOptions = null,
        IAthenaQueryRunner? runner = null)
    {
        var services = new ServiceCollection();
        services.AddAthenaAudit(_recorder.WriteAsync);
        services.AddSingleton<IAthenaQueryRunner>(runner ?? _runner);
        configure?.Invoke(services);

        return BuildAsync(services, o =>
        {
            o.RequirePartitionFilter = false;
            configureOptions?.Invoke(o);
        });
    }

    private static Task<IRequestExecutor> BuildAsync(IServiceCollection services, Action<AthenaOptions> options)
        => TestGateway.BuildAsync(services
            .AddAthenaGateway(options)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .AddAthenaDirective()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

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

    private static AthenaResultSet Result(string[] columns, string?[][] rows)
        => new(columns, rows, new AthenaQueryStatistics("q-1", 4096, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, ReusedPreviousResult: false));

    // Answers every statement and keeps its result, as Athena does, for the pages read by a cursor.
    private sealed class Runner : IAthenaQueryRunner, IAthenaStoredResultRunner
    {
        public List<string> Statements { get; } = [];

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            lock (Statements)
            {
                Statements.Add(statement.Sql);
            }

            return Task.FromResult(
                statement.Sql.StartsWith("SELECT count(*)", StringComparison.Ordinal) ? Result(["_col0"], [["2"]])
                : statement.Sql.Contains("\"zones\"", StringComparison.Ordinal) ? Result(["id"], [["z-1"], ["z-2"]])
                : Result(["id", "kind"], [["e-1", "click"], ["e-2", "view"]]));
        }

        public async Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => (await ExecuteAsync(statement, cancellationToken)).Statistics!;

        public Task<AthenaResultPage> ReadAsync(
            string queryExecutionId,
            string? pageToken,
            int maxRows,
            string? principal = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaResultPage(Result(["id"], [["e-1"], ["e-2"]]), null));
    }

    private sealed class SteppingClock : TimeProvider
    {
        private long _calls;

        public override DateTimeOffset GetUtcNow() => s_now.AddSeconds(10 * Interlocked.Increment(ref _calls));
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => s_now;
    }

    private sealed class Forbid(params string[] properties) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage) => !properties.Contains(property.Name);
    }

    // A sink of the request that takes its time and notes whether the request has disposed it meanwhile.
    private sealed class SlowSink(List<(AthenaAuditEntry, bool)> written) : IAthenaAuditSink, IDisposable
    {
        private bool _disposed;

        public async ValueTask WriteAsync(AthenaAuditEntry entry, CancellationToken cancellationToken)
        {
            await Task.Delay(100, cancellationToken);

            lock (written)
            {
                written.Add((entry, _disposed));
            }
        }

        public void Dispose() => _disposed = true;
    }

    private sealed class LogLines : ILoggerProvider
    {
        private readonly List<(string Category, LogLevel Level, string Message)> _lines = [];

        public IReadOnlyList<(string Category, LogLevel Level, string Message)> Lines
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

        private sealed class Logger(LogLines owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner._lines)
                {
                    owner._lines.Add((category, logLevel, formatter(state, exception)));
                }
            }
        }
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }

    public class Item
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("(SELECT max(\"name\") FROM \"other_db\".\"species\")")]
        public string? Foreign { get; set; }
    }

    public class Logged
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string Day { get; set; } = string.Empty;
    }

    public class Counter
    {
        public string Id { get; set; } = string.Empty;

        public int Size { get; set; }
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("visits", nameof(Id), nameof(Visit.Zone))]
        public List<Visit> Visits { get; set; } = [];
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Event>> GetEventsPage(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, cancellationToken);

        [UsePaging]
        public Task<Connection<Event>> GetEventsConnection(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, cancellationToken);

        [UsePaging]
        public Task<Connection<Event>> GetStored(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToStoredResultConnectionAsync(context, cancellationToken);

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventsAggregate(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(cancellationToken);

        [UseAthenaArguments(AthenaArguments.Sample)]
        public IExecutable<Event> GetSampled(IResolverContext context) => context.AthenaQuery<Event>("events");

        public IExecutable<Logged> GetLogs(IResolverContext context) => context.AthenaQuery<Logged>("logs");

        [UseSorting]
        public IExecutable<Event> GetDistinctEvents(IResolverContext context) => context.AthenaQuery<Event>("events").Distinct();

        [AthenaSettings(AuditDetail = AthenaAuditDetail.Off)]
        public IExecutable<Event> GetHiddenEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        public IExecutable<Item> GetItems(IResolverContext context) => context.AthenaQuery<Item>("items");

        public IExecutable<Logged> GetQuietLogs(IResolverContext context)
            => context.AthenaQuery<Logged>("logs").WithSettings(s => s.AuditDetail = AthenaAuditDetail.Off);

        public IExecutable<Counter> GetCounters(IResolverContext context) => context.AthenaQuery<Counter>("counters");

        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }
}

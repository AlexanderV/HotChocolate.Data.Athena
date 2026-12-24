using System.Reflection;
using System.Text;
using System.Text.Json;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

public class HardeningTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["3"]])
            : new AthenaResultSet(["id", "kind"], [["e-1", "a"], ["e-2", "b"], ["e-3", "c"]])
    };

    // ---- SEC-03: global row filters

    [Theory]
    [InlineData("{ events { id } }", """SELECT "id" FROM "events" WHERE "tenant" = 'acme' LIMIT 100""")]
    [InlineData(
        """{ events(where: { or: [{ tenant: { eq: "other" } }, { kind: { eq: "a" } }] }) { id } }""",
        """SELECT "id" FROM "events" WHERE "tenant" = 'acme' AND ("tenant" = 'other' OR "kind" = 'a') LIMIT 100""")]
    [InlineData("{ eventPages { totalCount } }", """SELECT count(*) FROM "events" WHERE "tenant" = 'acme'""")]
    [InlineData("{ eventsAggregate { count } }", """SELECT count(*) AS "count" FROM "events" WHERE "tenant" = 'acme' LIMIT 100""")]
    [InlineData("{ eventStats { count } }", """SELECT count(*) AS "count" FROM "events" WHERE "tenant" = 'acme' LIMIT 100""")]
    [InlineData("{ eventsFromFactory { id } }", """SELECT "id", "kind", "tenant", "secret" FROM "events" WHERE "tenant" = 'acme' LIMIT 100""")]
    public async Task Row_filter_applies_to_every_read(string query, string expected)
    {
        var json = await ExecuteAsync(query, services => services
            .AddSingleton(new Tenant("acme"))
            .AddAthenaRowFilter<Event>((filter, sp) => filter.Where(e => e.Tenant, sp.GetRequiredService<Tenant>().Id)));

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(expected, _runner.Sql);
    }

    [Fact]
    public async Task Row_filter_fails_closed()
    {
        var json = await ExecuteAsync("{ events { id } }", services => services
            .AddAthenaRowFilter<Event>((_, _) => throw new GraphQLException("No tenant.")));

        Assert.Contains("No tenant.", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- SEC-04: column authorization

    [Theory]
    [InlineData("""{ events(where: { secret: { eq: "x" } }) { id } }""")]
    [InlineData("""{ events(where: { or: [{ kind: { eq: "a" } }, { secret: { startsWith: "x" } }] }) { id } }""")]
    [InlineData("{ events(order: [{ secret: ASC }]) { id } }")]
    [InlineData("{ events { id secret } }")]
    [InlineData("{ events { id masked } }")]
    [InlineData("{ eventsAggregate(groupBy: [SECRET]) { count } }")]
    [InlineData("{ eventsAggregate { max { secret } } }")]
    [InlineData("{ eventsAggregate(having: [{ function: COUNT_DISTINCT, field: SECRET, gt: 1 }]) { count } }")]
    [InlineData("{ eventsAggregate(groupBy: [KIND], order: [{ function: MIN, field: SECRET }]) { count } }")]
    public async Task Forbidden_columns_cannot_be_used(string query)
    {
        var json = await ExecuteAsync(query, services => services.AddSingleton<IAthenaColumnAuthorizer, NoSecrets>());

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Forbidden_columns_are_left_out_when_all_columns_are_read()
    {
        var json = await ExecuteAsync(
            """{ events(where: { kind: { eq: "a" } }, order: [{ kind: ASC }]) { label } }""",
            services => services.AddSingleton<IAthenaColumnAuthorizer, NoSecrets>());

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal("""SELECT "id", "kind", "tenant" FROM "events" WHERE "kind" = 'a' ORDER BY "kind" ASC LIMIT 100""", _runner.Sql);
    }

    // ---- BUG-31: the column that is read when the selection names none

    [Theory]
    [InlineData("{ events { __typename } }", """SELECT "id" FROM "events" LIMIT 100""", null)]
    [InlineData("{ events { __typename } }", """SELECT "kind" FROM "events" LIMIT 100""", nameof(Event.Kind))]
    [InlineData("{ events { label } }", """SELECT "kind" FROM "events" LIMIT 100""", nameof(Event.Kind))]
    [InlineData("{ eventPages { totalCount } }", """SELECT count(*) FROM "events" """, nameof(Event.Kind))]
    public async Task The_column_read_for_an_empty_selection_is_an_allowed_one(string query, string expected, string? allowed)
    {
        var json = await ExecuteAsync(query, services =>
        {
            if (allowed is not null)
            {
                services.AddSingleton<IAthenaColumnAuthorizer>(new Only(allowed));
            }
        });

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(expected.Trim(), _runner.Sql);
    }

    [Theory]
    [InlineData("{ events { __typename } }")]
    [InlineData("{ events { label } }")]
    [InlineData("{ eventPages { items { __typename } } }")]
    public async Task An_entity_without_a_readable_column_is_not_read(string query)
    {
        var json = await ExecuteAsync(query, services => services.AddSingleton<IAthenaColumnAuthorizer>(new Only()));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- SEC-08: signed cursors

    [Fact]
    public async Task Signed_cursors_work_for_the_same_query_only()
    {
        Action<AthenaOptions> configure = o => o.CursorSigningKey = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
        const string page = """eventConnection(first: 2, order: [{ kind: ASC }], where: { kind: { neq: "z" } }, after: {0}) { pageInfo { endCursor } }""";

        var first = await ExecuteAsync("{ " + page.Replace("{0}", "null") + " }", configure: configure);
        var cursor = JsonDocument.Parse(first).RootElement
            .GetProperty("data").GetProperty("eventConnection").GetProperty("pageInfo").GetProperty("endCursor").GetString()!;

        Assert.Contains('.', cursor);

        // The same query accepts its cursor.
        var next = await ExecuteAsync("{ " + page.Replace("{0}", $"\"{cursor}\"") + " }", configure: configure);
        Assert.False(next.Contains("\"errors\""), next);
        Assert.Contains("""("kind" = 'b' AND "id" > 'e-2')""", _runner.Sql);

        var statements = _runner.Statements.Count;

        string[] rejected =
        [
            // changed values
            page.Replace("{0}", $"\"{Tamper(cursor)}\""),
            // another sort
            page.Replace("{0}", $"\"{cursor}\"").Replace("kind: ASC", "kind: DESC"),
            // another filter
            page.Replace("{0}", $"\"{cursor}\"").Replace("neq: \\\"z\\\"", "neq: \\\"y\\\"").Replace("neq: \"z\"", "neq: \"y\""),
            // no signature
            page.Replace("{0}", $"\"{cursor.Split('.')[0]}\"")
        ];

        foreach (var query in rejected)
        {
            var json = await ExecuteAsync("{ " + query + " }", configure: configure);
            Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        }

        Assert.Equal(statements, _runner.Statements.Count);
    }

    // ---- SEC-13, SEC-18: encrypted cursors, the key replaced

    private static readonly byte[] s_oldKey = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
    private static readonly byte[] s_newKey = Encoding.UTF8.GetBytes("fedcba9876543210fedcba9876543210");
    private const string FirstPage = """{ eventConnection(first: 2, order: [{ kind: ASC }]) { pageInfo { endCursor } } }""";

    private static string NextPage(string cursor)
        => $$"""{ eventConnection(first: 2, order: [{ kind: ASC }], after: "{{cursor}}") { pageInfo { endCursor } } }""";

    private static string EndCursor(string json)
        => JsonDocument.Parse(json).RootElement
            .GetProperty("data").GetProperty("eventConnection").GetProperty("pageInfo").GetProperty("endCursor").GetString()!;

    [Fact]
    public async Task An_encrypted_cursor_hides_the_values_and_works_for_the_next_page()
    {
        Action<AthenaOptions> configure = o =>
        {
            o.CursorSigningKey = s_oldKey;
            o.EncryptCursors = true;
        };

        var cursor = EndCursor(await ExecuteAsync(FirstPage, configure: configure));

        Assert.DoesNotContain('.', cursor);
        Assert.DoesNotContain("e-2", Encoding.Latin1.GetString(Convert.FromBase64String(cursor)));

        var next = await ExecuteAsync(NextPage(cursor), configure: configure);

        Assert.DoesNotContain("\"errors\"", next);
        Assert.Contains("""("kind" = 'b' AND "id" > 'e-2')""", _runner.Sql);
    }

    [Fact]
    public async Task The_key_is_replaced_without_invalidating_the_cursors_that_were_issued()
    {
        var cursor = EndCursor(await ExecuteAsync(FirstPage, configure: o => o.CursorSigningKey = s_oldKey));

        var accepted = await ExecuteAsync(NextPage(cursor), configure: o =>
        {
            o.CursorSigningKey = s_newKey;
            o.PreviousCursorSigningKeys.Add(s_oldKey);
        });
        var refused = await ExecuteAsync(NextPage(cursor), configure: o => o.CursorSigningKey = s_newKey);

        Assert.DoesNotContain("\"errors\"", accepted);
        Assert.Contains(AthenaErrorCodes.InvalidCursor, refused);
    }

    // ---- BUG-17: complete batches

    [Fact]
    public async Task Require_complete_reports_a_truncated_result()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .BuildServiceProvider();

        var factory = services.GetRequiredService<IAthenaQueryFactory>();

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            async () => await factory.Query<Event>("events").Take(2).RequireComplete().ToListAsync());

        Assert.Equal(AthenaErrorCodes.ResultTruncated, exception.Errors[0].Code);
        Assert.EndsWith("LIMIT 3", _runner.Sql);

        var complete = await factory.Query<Event>("events").Take(3).RequireComplete().ToListAsync();
        Assert.Equal(3, complete.Count);
    }

    // ---- COST-05: queries per request

    [Fact]
    public async Task Queries_beyond_the_limit_do_not_start()
    {
        var json = await ExecuteAsync(
            "{ a: events { id } b: events(order: [{ id: ASC }]) { id } c: events(order: [{ id: DESC }]) { id } }",
            configure: o => o.MaxQueriesPerRequest = 2);

        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, json);
        Assert.Equal(2, _runner.Statements.Count);
    }

    // ---- BUG-18: time precision

    [Theory]
    [InlineData("2024-01-15T12:30:00.1234567+02:00", "TIMESTAMP '2024-01-15 10:30:00.1234567 UTC'")]
    [InlineData("2024-01-15T10:30:00.120Z", "TIMESTAMP '2024-01-15 10:30:00.12 UTC'")]
    [InlineData("2024-01-15T10:30:00Z", "TIMESTAMP '2024-01-15 10:30:00 UTC'")]
    public void Timestamps_keep_their_precision(string value, string expected)
    {
        Assert.Equal(expected, PrestoSqlFormatter.FormatValue(DateTimeOffset.Parse(value)));
        // BUG-03: a DateTime is a timestamp without a zone.
        Assert.Equal(expected.Replace(" UTC", ""), PrestoSqlFormatter.FormatValue(DateTimeOffset.Parse(value).UtcDateTime));
    }

    // ---- BUG-16, API-05, PERF-03: runner

    [Fact]
    public async Task A_data_row_that_equals_the_column_names_is_kept()
    {
        var athena = CreateAthena(QueryExecutionState.SUCCEEDED);
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse
            {
                ResultSet = new ResultSet
                {
                    ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [new ColumnInfo { Name = "id" }] },
                    Rows =
                    [
                        new Row { Data = [new Datum { VarCharValue = "id" }] },
                        new Row { Data = [new Datum { VarCharValue = "id" }] },
                        new Row { Data = [new Datum { VarCharValue = "x" }] }
                    ]
                }
            });

        using var runner = new AthenaQueryRunner(athena, Options.Create(new AthenaOptions()));
        var result = await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(["id", "x"], result.Rows.Select(r => r[0]));
    }

    [Fact]
    public async Task Disposing_the_runner_stops_the_running_queries()
    {
        var athena = CreateAthena(QueryExecutionState.RUNNING);
        var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions { PollInterval = TimeSpan.FromMilliseconds(20), MaxPollInterval = TimeSpan.FromMilliseconds(20) }));

        using var cts = new CancellationTokenSource();
        var query = runner.ExecuteAsync("SELECT 1", cts.Token);

        await Task.Delay(100);
        await runner.DisposeAsync();

        await athena.Received().StopQueryExecutionAsync(
            Arg.Is<StopQueryExecutionRequest>(r => r.QueryExecutionId == "q-1"),
            Arg.Any<CancellationToken>());

        cts.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => query);
    }

    [Fact]
    public async Task A_full_queue_refuses_new_queries()
    {
        var athena = CreateAthena(QueryExecutionState.RUNNING);
        using var cts = new CancellationTokenSource();
        using var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions { MaxConcurrentQueries = 1, MaxQueuedQueries = 1, PollInterval = TimeSpan.FromMilliseconds(20) }));

        var running = runner.ExecuteAsync("SELECT 1", cts.Token);
        await Task.Delay(50);
        var queued = runner.ExecuteAsync("SELECT 2", cts.Token);
        await Task.Delay(50);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 3", cts.Token));
        Assert.Equal(AthenaErrorCodes.Busy, exception.Errors[0].Code);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
    }

    [Fact]
    public async Task A_query_does_not_wait_longer_than_the_queue_timeout()
    {
        var athena = CreateAthena(QueryExecutionState.RUNNING);
        using var cts = new CancellationTokenSource();
        using var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions { MaxConcurrentQueries = 1, QueueTimeout = TimeSpan.FromMilliseconds(50), PollInterval = TimeSpan.FromMilliseconds(20) }));

        var running = runner.ExecuteAsync("SELECT 1", cts.Token);
        await Task.Delay(30);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 2"));
        Assert.Equal(AthenaErrorCodes.Busy, exception.Errors[0].Code);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    private static string Tamper(string cursor)
    {
        var parts = cursor.Split('.');
        var payload = Encoding.UTF8.GetString(Convert.FromBase64String(parts[0])).Replace("e-2", "e-0");
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)) + "." + parts[1];
    }

    private static IAmazonAthena CreateAthena(QueryExecutionState state)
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
                    Status = new QueryExecutionStatus { State = state }
                }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());

        return athena;
    }

    private async Task<string> ExecuteAsync(
        string query,
        Action<IServiceCollection>? configureServices = null,
        Action<AthenaOptions>? configure = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public sealed record Tenant(string Id);

    public sealed class NoSecrets : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(Event.Secret);
    }

    public sealed class Only(params string[] allowed) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => allowed.Contains(property.Name);
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Event>> GetEventPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, ct);

        [UsePaging(AllowBackwardPagination = false)]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<Event>> GetEventConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, ct);

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(ct);

        public IExecutable<EventStats> GetEventStats(IResolverContext context)
            => context.AthenaAggregate<Event, EventStats>("events", g => g.Count(s => s.Count));

        public async Task<List<Event>> GetEventsFromFactory(IAthenaQueryFactory factory, CancellationToken ct)
            => await factory.Query<Event>("events").ToListAsync(ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        public string? Tenant { get; set; }

        public string? Secret { get; set; }

        public string GetLabel() => $"{Id} {Kind}";

        // SRC-05: a field that declares a protected column inherits its protection.
        [AthenaRequires(nameof(Secret))]
        public string GetMasked() => new('*', Secret?.Length ?? 0);
    }

    public class EventStats
    {
        public long Count { get; set; }
    }
}

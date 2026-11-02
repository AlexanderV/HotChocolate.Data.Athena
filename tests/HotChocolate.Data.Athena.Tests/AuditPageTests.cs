using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// OBS-02: the rows of a stored result reach the client page by page, and each call that reads some is an entry.
public class AuditPageTests
{
    private static readonly byte[] s_key = "0123456789abcdef0123456789abcdef"u8.ToArray();

    private readonly AuditTests.Recorder _recorder = new();
    private readonly StoredRunner _runner = new(rows: 5);

    [Fact]
    public async Task The_first_call_has_an_entry_for_the_statement_and_one_for_the_rows_it_read()
    {
        var executor = await CreateAsync();

        var json = await RunAsync(executor, "query Pages { events(first: 2) { nodes { id } } }");

        Assert.DoesNotContain("\"errors\"", json);

        var entries = _recorder.All();

        Assert.Equal(2, entries.Count);

        var statement = Assert.Single(entries, e => e.Kind == AthenaAuditKind.Statement);

        Assert.Equal("q-1", statement.QueryExecutionId);
        Assert.Equal(4096, statement.DataScannedInBytes);
        Assert.Null(statement.Rows);

        var page = Assert.Single(entries, e => e.Kind == AthenaAuditKind.ResultPage);

        Assert.Equal(AthenaAuditOutcome.Succeeded, page.Outcome);
        Assert.Equal("q-1", page.QueryExecutionId);
        Assert.Equal(2, page.Rows);
        Assert.Equal(["id"], page.Columns);
        Assert.Equal(0, page.DataScannedInBytes);
        Assert.Equal("StoredQuery.events", page.Field);
        Assert.Equal("Pages", page.Operation);
    }

    [Fact]
    public async Task A_later_page_starts_no_statement_but_is_an_entry_all_the_same()
    {
        var executor = await CreateAsync(configureServices: s => s.AddAthenaPrincipal(_ => "acme"));

        var first = await RunAsync(executor, "{ events(first: 2) { nodes { id } pageInfo { endCursor } } }");
        var cursor = JsonDocument.Parse(first).RootElement.GetProperty("data").GetProperty("events")
            .GetProperty("pageInfo").GetProperty("endCursor").GetString();

        await RunAsync(executor, $$"""{ events(first: 2, after: "{{cursor}}") { nodes { id } } }""");

        var entries = _recorder.All();

        Assert.Equal(3, entries.Count);
        Assert.Single(entries, e => e.Kind == AthenaAuditKind.Statement);

        var later = entries[^1];

        Assert.Equal(AthenaAuditKind.ResultPage, later.Kind);
        Assert.Equal("q-1", later.QueryExecutionId);
        Assert.Equal(2, later.Rows);
        Assert.Equal("acme", later.Principal);
    }

    [Fact]
    public async Task A_call_that_reads_no_rows_has_no_entry_for_rows()
    {
        var executor = await CreateAsync();

        await RunAsync(executor, "{ events { totalCount } }");

        // Only the count ran.
        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditKind.Statement, entry.Kind);
        Assert.Equal(1, entry.Rows);
    }

    [Fact]
    public async Task A_page_that_cannot_be_read_is_recorded_as_failed()
    {
        _runner.ReadFails = new GraphQLException(ErrorBuilder.New().SetMessage("gone").SetCode(AthenaErrorCodes.InvalidCursor).Build());
        var executor = await CreateAsync();

        var json = await RunAsync(executor, "{ events(first: 2) { nodes { id } } }");

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);

        var page = Assert.Single(_recorder.All(), e => e.Kind == AthenaAuditKind.ResultPage);

        Assert.Equal(AthenaAuditOutcome.Failed, page.Outcome);
        Assert.Equal(AthenaErrorCodes.InvalidCursor, page.ErrorCode);
        Assert.Equal("q-1", page.QueryExecutionId);
        Assert.Null(page.Rows);
    }

    [Fact]
    public async Task In_the_failing_mode_the_rows_are_withheld_when_their_entry_cannot_be_written()
    {
        var executor = await CreateAsync(
            s => s.AddAthenaAudit((entry, _) => entry.Kind == AthenaAuditKind.ResultPage
                ? throw new InvalidOperationException("disk full")
                : ValueTask.CompletedTask),
            o => o.AuditFailureMode = AthenaAuditFailureMode.Fail);

        var json = await RunAsync(executor, "{ events(first: 2) { nodes { id } } }");

        Assert.Contains(AthenaErrorCodes.AuditFailed, json);
        Assert.DoesNotContain("e-1", json);
    }

    [Fact]
    public async Task Off_writes_neither_the_statement_nor_the_rows()
    {
        var executor = await CreateAsync(options: o => o.AuditDetail = AthenaAuditDetail.Off);

        var json = await RunAsync(executor, "{ events(first: 2) { nodes { id } } }");

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Empty(_recorder.All());
    }

    // ---- support

    private async Task<IRequestExecutor> CreateAsync(Action<IServiceCollection>? configureServices = null, Action<AthenaOptions>? options = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaAudit(_recorder.WriteAsync);
        configureServices?.Invoke(services);

        return await TestGateway.BuildAsync(services
            .AddAthenaGateway(o =>
            {
                o.CursorSigningKey = s_key;
                options?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<StoredQuery>()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));
    }

    private static async Task<string> RunAsync(IRequestExecutor executor, string query)
        => (await executor.ExecuteAsync(query)).ToJson();

    /// <summary>Keeps five rows of the query it has run, like Athena does.</summary>
    private sealed class StoredRunner(int rows) : IAthenaQueryRunner, IAthenaStoredResultRunner
    {
        public Exception? ReadFails { get; set; }

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaResultSet(
                ["_col0"],
                [[rows.ToString()]],
                new AthenaQueryStatistics("q-count", 100, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, ReusedPreviousResult: false)));

        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaQueryStatistics("q-1", 4096, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, ReusedPreviousResult: false));

        public Task<AthenaResultPage> ReadAsync(
            string queryExecutionId,
            string? pageToken,
            int maxRows,
            string? principal = null,
            CancellationToken cancellationToken = default)
        {
            if (ReadFails is not null)
            {
                throw ReadFails;
            }

            var offset = pageToken is null ? 0 : int.Parse(pageToken[2..]);
            var count = Math.Min(maxRows, rows - offset);
            var end = offset + count;

            return Task.FromResult(new AthenaResultPage(
                new AthenaResultSet(
                    ["id"],
                    Enumerable.Range(offset + 1, count).Select(i => (IReadOnlyList<string?>)[$"e-{i}"]).ToArray()),
                end < rows ? $"o:{end}" : null));
        }
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }

    public class StoredQuery
    {
        [UsePaging(IncludeTotalCount = true)]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToStoredResultConnectionAsync(context, cancellationToken);
    }
}

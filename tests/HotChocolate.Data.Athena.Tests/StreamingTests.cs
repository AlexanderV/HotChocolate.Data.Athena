using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// API-11: the rows are read from the result Athena keeps as the consumer asks for them.
public class StreamingTests
{
    private readonly PagedRunner _runner = new(rows: 7) { RowsPerCall = 3 };
    private readonly List<AthenaAuditEntry> _audit = [];

    [Fact]
    public async Task All_rows_come_in_order_from_one_query()
    {
        var ids = await ReadAsync(Query());

        Assert.Equal(["e-1", "e-2", "e-3", "e-4", "e-5", "e-6", "e-7"], ids);
        Assert.Equal(["""SELECT "id" FROM "events" LIMIT 100"""], _runner.Started);
        Assert.Empty(_runner.Executed);
        Assert.Equal([null, "o:3", "o:6"], _runner.Reads.Select(r => r.Token));
        Assert.All(_runner.Reads, r => Assert.Equal(AthenaResultPage.MaxRows, r.MaxRows));
    }

    [Fact]
    public async Task A_page_is_read_when_the_consumer_needs_its_first_row()
    {
        var ids = new List<string>();

        await foreach (var item in Query().StreamAsync())
        {
            ids.Add(item.Id);

            if (ids.Count == 3)
            {
                // The second page has not been asked for yet.
                Assert.Single(_runner.Reads);
            }

            if (ids.Count == 4)
            {
                Assert.Equal(2, _runner.Reads.Count);
                break;
            }
        }

        Assert.Equal(2, _runner.Reads.Count);
    }

    [Fact]
    public async Task The_row_limit_of_a_list_applies()
    {
        await ReadAsync(Query().Take(5));
        await ReadAsync(Query());

        Assert.Equal(["""SELECT "id" FROM "events" LIMIT 5""", """SELECT "id" FROM "events" LIMIT 100"""], _runner.Started);
    }

    [Fact]
    public async Task A_limit_above_the_maximum_is_clamped_or_refused_like_a_list_does()
    {
        await ReadAsync(Query(o => { o.DefaultLimit = 50; o.MaxLimit = 50; }).Take(500));

        Assert.Equal(["""SELECT "id" FROM "events" LIMIT 50"""], _runner.Started);
    }

    [Fact]
    public async Task A_result_that_is_not_complete_fails_when_the_rows_up_to_the_limit_are_read()
    {
        var ids = new List<string>();

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(async () =>
        {
            await foreach (var item in Query().Take(5).RequireComplete().StreamAsync())
            {
                ids.Add(item.Id);
            }
        });

        Assert.Equal(AthenaErrorCodes.ResultTruncated, exception.Errors[0].Code);
        Assert.Equal(["e-1", "e-2", "e-3", "e-4", "e-5"], ids);
        Assert.Equal(["""SELECT "id" FROM "events" LIMIT 6"""], _runner.Started);
    }

    [Fact]
    public async Task A_complete_result_is_not_reported_as_cut_off()
    {
        var ids = await ReadAsync(Query().Take(7).RequireComplete());

        Assert.Equal(7, ids.Count);
    }

    [Fact]
    public async Task The_checks_of_a_read_apply_before_the_query_starts()
    {
        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => ReadAsync(Factory().Query<DatedEvent>("dated_events")));

        Assert.Equal(AthenaErrorCodes.PartitionFilterRequired, exception.Errors[0].Code);
        Assert.Empty(_runner.Started);
    }

    [Fact]
    public async Task The_scan_of_the_query_counts_against_the_budget_of_the_request()
    {
        var factory = Factory(o => o.MaxScannedBytesPerRequest = 1000);

        // The first query scanned 4096 bytes.
        await ReadAsync(factory.Query<Event>("events"));
        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => ReadAsync(factory.Query<Event>("events")));

        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, exception.Errors[0].Code);
        Assert.Single(_runner.Started);
    }

    [Fact]
    public async Task Cancelling_stops_the_reading()
    {
        using var cancel = new CancellationTokenSource();
        var ids = new List<string>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var item in Query().StreamAsync(cancel.Token))
            {
                ids.Add(item.Id);
                cancel.Cancel();
            }
        });

        Assert.Equal(["e-1", "e-2", "e-3"], ids);
        Assert.Single(_runner.Reads);
    }

    [Fact]
    public async Task A_page_that_cannot_be_read_fails_the_enumeration()
    {
        _runner.FailOnToken = "o:3";
        var ids = new List<string>();

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(async () =>
        {
            await foreach (var item in Query().StreamAsync())
            {
                ids.Add(item.Id);
            }
        });

        Assert.Equal(AthenaErrorCodes.InvalidCursor, exception.Errors[0].Code);
        Assert.Equal(["e-1", "e-2", "e-3"], ids);
    }

    [Fact]
    public async Task The_columns_of_the_first_page_serve_pages_that_come_without_them()
    {
        var runner = new PagedRunner(rows: 5) { RowsPerCall = 2, ColumnsOnFirstPageOnly = true };

        var ids = await ReadAsync(Query(runner: runner));

        Assert.Equal(["e-1", "e-2", "e-3", "e-4", "e-5"], ids);
    }

    [Fact]
    public async Task A_runner_that_cannot_keep_results_says_so()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(new FakeRunner())
            .AddAthenaGateway()
            .BuildServiceProvider();
        var query = services.CreateScope().ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Query<Event>("events");

        await Assert.ThrowsAsync<NotSupportedException>(() => ReadAsync(query));
    }

    [Fact]
    public async Task The_start_and_the_reading_have_an_audit_entry_each()
    {
        await ReadAsync(Query(audited: true));

        Assert.Equal(2, _audit.Count);
        var start = _audit.Single(e => e.Kind == AthenaAuditKind.Statement);
        var read = _audit.Single(e => e.Kind == AthenaAuditKind.ResultPage);
        Assert.Equal("q-1", start.QueryExecutionId);
        Assert.Equal(AthenaAuditOutcome.Succeeded, read.Outcome);
        Assert.Equal("q-1", read.QueryExecutionId);
        Assert.Equal(7, read.Rows);
    }

    [Fact]
    public async Task A_consumer_that_stops_early_is_a_cancelled_reading()
    {
        await foreach (var _ in Query(audited: true).StreamAsync())
        {
            break;
        }

        var read = _audit.Single(e => e.Kind == AthenaAuditKind.ResultPage);
        Assert.Equal(AthenaAuditOutcome.Cancelled, read.Outcome);
        Assert.Equal(1, read.Rows);
    }

    [Fact]
    public async Task A_failed_page_is_a_failed_reading()
    {
        _runner.FailOnToken = "o:3";

        await Assert.ThrowsAnyAsync<GraphQLException>(() => ReadAsync(Query(audited: true)));

        var read = _audit.Single(e => e.Kind == AthenaAuditKind.ResultPage);
        Assert.Equal(AthenaAuditOutcome.Failed, read.Outcome);
        Assert.Equal(3, read.Rows);
    }

    // ---- helpers

    private static async Task<List<string>> ReadAsync(AthenaPrestoExecutable<Event> query)
    {
        var ids = new List<string>();

        await foreach (var item in query.StreamAsync())
        {
            ids.Add(item.Id);
        }

        return ids;
    }

    private static async Task ReadAsync(AthenaPrestoExecutable<DatedEvent> query)
    {
        await foreach (var _ in query.StreamAsync())
        {
        }
    }

    private AthenaPrestoExecutable<Event> Query(Action<AthenaOptions>? configure = null, bool audited = false, PagedRunner? runner = null)
        => Factory(configure, audited, runner).Query<Event>("events");

    private IAthenaQueryFactory Factory(Action<AthenaOptions>? configure = null, bool audited = false, PagedRunner? runner = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner ?? _runner)
            .AddAthenaGateway(configure);

        if (audited)
        {
            services.AddAthenaAudit((entry, _) =>
            {
                lock (_audit)
                {
                    _audit.Add(entry);
                }

                return ValueTask.CompletedTask;
            });
        }

        return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<IAthenaQueryFactory>();
    }

    private sealed class PagedRunner(int rows) : IAthenaQueryRunner, IAthenaStoredResultRunner
    {
        public List<string> Started { get; } = [];

        public List<string> Executed { get; } = [];

        public List<(string QueryExecutionId, string? Token, int MaxRows)> Reads { get; } = [];

        public int RowsPerCall { get; init; } = int.MaxValue;

        public string? FailOnToken { get; set; }

        public bool ColumnsOnFirstPageOnly { get; init; }

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Executed.Add(statement.Sql);
            return Task.FromResult(new AthenaResultSet(["_col0"], [[rows.ToString()]]));
        }

        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Started.Add(statement.Sql);

            return Task.FromResult(new AthenaQueryStatistics(
                $"q-{Started.Count}", 4096, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, ReusedPreviousResult: false));
        }

        public Task<AthenaResultPage> ReadAsync(
            string queryExecutionId,
            string? pageToken,
            int maxRows,
            string? principal = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads.Add((queryExecutionId, pageToken, maxRows));

            if (pageToken is not null && pageToken == FailOnToken)
            {
                throw new GraphQLException(ErrorBuilder.New().SetMessage("gone").SetCode(AthenaErrorCodes.InvalidCursor).Build());
            }

            var offset = pageToken is null ? 0 : int.Parse(pageToken[2..]);
            var count = Math.Min(Math.Min(maxRows, RowsPerCall), rows - offset);
            var end = offset + count;

            return Task.FromResult(new AthenaResultPage(
                new AthenaResultSet(
                    ColumnsOnFirstPageOnly && pageToken is not null ? [] : ["id"],
                    Enumerable.Range(offset + 1, count).Select(i => (IReadOnlyList<string?>)[$"e-{i}"]).ToArray()),
                end < rows ? $"o:{end}" : null));
        }
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }

    public class DatedEvent
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }
    }
}

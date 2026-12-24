using System.Text;
using System.Text.Json;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace HotChocolate.Data.Athena.Tests;

// API-04
public class StoredResultPagingTests
{
    private static readonly byte[] s_key = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");

    private readonly StoredRunner _runner = new(rows: 7);

    [Fact]
    public async Task The_first_page_runs_the_query_once_and_reads_a_page_of_its_result()
    {
        var json = await ExecuteAsync("{ events(first: 2, order: [{ kind: ASC }]) { nodes { id } pageInfo { hasNextPage hasPreviousPage } } }");

        Assert.Equal(["""SELECT "id" FROM "events" ORDER BY "kind" ASC LIMIT 10000"""], _runner.Started);
        Assert.Equal([("q-1", null, 2)], _runner.Reads);
        Assert.Equal(["e-1", "e-2"], Ids(json));
        Assert.Contains("\"hasNextPage\": true", json);
        Assert.Contains("\"hasPreviousPage\": false", json);
    }

    [Fact]
    public async Task The_next_page_starts_no_query()
    {
        var first = await ExecuteAsync(Page(2, null));
        var second = await ExecuteAsync(Page(2, EndCursor(first)));

        Assert.Single(_runner.Started);
        Assert.Empty(_runner.Statements);
        Assert.Equal([("q-1", null, 2), ("q-1", "o:2", 2)], _runner.Reads);
        Assert.Equal(["e-3", "e-4"], Ids(second));
        Assert.Contains("\"hasPreviousPage\": true", second);
    }

    [Fact]
    public async Task All_rows_are_read_page_by_page_from_one_query()
    {
        var ids = new List<string>();
        string? cursor = null;
        string json;

        do
        {
            json = await ExecuteAsync(Page(3, cursor));
            ids.AddRange(Ids(json));
            cursor = EndCursor(json);
        }
        while (json.Contains("\"hasNextPage\": true"));

        Assert.Equal(["e-1", "e-2", "e-3", "e-4", "e-5", "e-6", "e-7"], ids);
        Assert.Single(_runner.Started);
    }

    [Fact]
    public async Task The_cursor_of_a_row_continues_right_after_it()
    {
        var first = await ExecuteAsync("{ events(first: 3) { edges { cursor node { id } } } }");
        var cursor = JsonDocument.Parse(first).RootElement
            .GetProperty("data").GetProperty("events").GetProperty("edges")[0].GetProperty("cursor").GetString();

        var second = await ExecuteAsync(Page(4, cursor));

        // The call the row came from is repeated as it was, the rest comes from the call after it.
        Assert.Equal([("q-1", null, 3), ("q-1", null, 3), ("q-1", "o:3", 2)], _runner.Reads);
        Assert.Equal(["e-2", "e-3", "e-4", "e-5"], Ids(second));
        Assert.Single(_runner.Started);
    }

    [Fact]
    public async Task A_page_bigger_than_one_call_of_Athena_is_read_in_several()
    {
        var runner = new StoredRunner(rows: 1200);

        var json = await ExecuteAsync(Page(1100, null), runner, o => o.MaxLimit = 5000);

        Assert.Equal([("q-1", null, 999), ("q-1", "o:999", 101)], runner.Reads);
        Assert.Equal(1100, Ids(json).Count);
        Assert.Contains("\"hasNextPage\": true", json);
    }

    // Athena may return fewer rows than a call asks for.
    [Fact]
    public async Task Short_answers_of_Athena_are_continued()
    {
        var runner = new StoredRunner(rows: 7) { RowsPerCall = 2 };

        var first = await ExecuteAsync(Page(5, null), runner);
        var second = await ExecuteAsync(Page(5, EndCursor(first)), runner);

        Assert.Equal(["e-1", "e-2", "e-3", "e-4", "e-5"], Ids(first));
        Assert.Equal(["e-6", "e-7"], Ids(second));
        Assert.Contains("\"hasNextPage\": false", second);
        Assert.Single(runner.Started);
    }

    [Theory]
    [InlineData("""{ events(first: 2, after: "{0}", where: { kind: { eq: "b" } }) { nodes { id } } }""")]
    [InlineData("""{ events(first: 2, after: "{0}", order: [{ kind: DESC }]) { nodes { id } } }""")]
    [InlineData("""{ events(first: 2, after: "{0}") { nodes { id kind } } }""")]
    public async Task A_cursor_is_valid_for_the_statement_it_was_issued_for(string query)
    {
        var first = await ExecuteAsync(Page(2, null));
        var json = await ExecuteAsync(query.Replace("{0}", EndCursor(first)));

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Single(_runner.Started);
        Assert.Single(_runner.Reads);
    }

    [Fact]
    public async Task A_cursor_of_another_tenant_is_rejected()
    {
        Action<IServiceCollection> Tenant(string id) => services => services
            .AddAthenaRowFilter<Event>((filter, _) => filter.Where(e => e.Kind, id));

        var first = await ExecuteAsync(Page(2, null), configureServices: Tenant("a"));
        var json = await ExecuteAsync(Page(2, EndCursor(first)), configureServices: Tenant("b"));

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Single(_runner.Reads);
    }

    [Fact]
    public async Task A_cursor_that_was_changed_or_made_up_is_rejected()
    {
        var first = await ExecuteAsync(Page(2, null));
        var cursor = EndCursor(first)!;
        var forged = Convert.ToBase64String(Encoding.UTF8.GetBytes("""["q-of-somebody-else",null,2,0,4102444800]"""));

        string[] rejected =
        [
            forged,
            $"{forged}.{cursor.Split('.')[1]}",
            cursor.Split('.')[0],
            "not a cursor"
        ];

        foreach (var value in rejected)
        {
            Assert.Contains(AthenaErrorCodes.InvalidCursor, await ExecuteAsync(Page(2, value)));
        }

        Assert.Single(_runner.Reads);
    }

    [Fact]
    public async Task An_old_cursor_is_rejected()
    {
        var first = await ExecuteAsync(Page(2, null));

        var json = await ExecuteAsync(Page(2, EndCursor(first)), configure: o => o.StoredResultLifetime = TimeSpan.FromTicks(1));

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Contains("expired", json);
        Assert.Single(_runner.Reads);
    }

    [Fact]
    public async Task Without_a_lifetime_a_cursor_does_not_expire()
    {
        var first = await ExecuteAsync(Page(2, null));

        var json = await ExecuteAsync(Page(2, EndCursor(first)), configure: o => o.StoredResultLifetime = null);

        Assert.Equal(["e-3", "e-4"], Ids(json));
    }

    [Theory]
    [InlineData("{ events(last: 2) { nodes { id } } }")]
    [InlineData("""{ events(before: "x") { nodes { id } } }""")]
    public async Task Pages_are_read_forward_only(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Empty(_runner.Started);
    }

    [Fact]
    public async Task The_total_count_alone_keeps_no_result()
    {
        var json = await ExecuteAsync("{ events { totalCount } }");

        Assert.Contains("\"totalCount\": 7", json);
        Assert.Equal(["""SELECT count(*) FROM "events" """.Trim()], _runner.Statements);
        Assert.Empty(_runner.Started);
    }

    [Fact]
    public async Task The_stored_result_is_limited_by_the_server()
    {
        await ExecuteAsync("{ limited(first: 2) { nodes { id } } }", configure: o => o.StoredResultMaxRows = 500);
        await ExecuteAsync(Page(2, null), configure: o => o.StoredResultMaxRows = 500);

        Assert.Equal(
            ["""SELECT "id" FROM "events" LIMIT 50""", """SELECT "id" FROM "events" LIMIT 500"""],
            _runner.Started);
    }

    [Fact]
    public async Task Only_the_query_counts_against_the_request()
    {
        var first = await ExecuteAsync(Page(2, null), configure: o => o.IncludeStatisticsInExtensions = true);
        var second = await ExecuteAsync(Page(2, EndCursor(first)), configure: o => o.IncludeStatisticsInExtensions = true);

        Assert.Contains("\"dataScannedInBytes\": 4096", first);
        Assert.Contains("\"q-1\"", first);
        // No query ran for the second page, so there is nothing to report.
        Assert.DoesNotContain("dataScannedInBytes", second);
    }

    [Fact]
    public async Task A_signing_key_is_required()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .BuildServiceProvider();

        var query = services.GetRequiredService<IAthenaQueryFactory>().Query<Event>("events");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => query.ToStoredResultConnectionAsync(2, null));

        Assert.Contains(nameof(AthenaOptions.CursorSigningKey), exception.Message);
        Assert.Empty(_runner.Started);
    }

    [Fact]
    public async Task A_runner_that_cannot_read_stored_results_is_reported()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(new FakeRunner())
            .AddAthenaGateway(o => o.CursorSigningKey = s_key)
            .BuildServiceProvider();

        var query = services.GetRequiredService<IAthenaQueryFactory>().Query<Event>("events");

        await Assert.ThrowsAsync<NotSupportedException>(() => query.ToStoredResultConnectionAsync(2, null));
    }

    // ---- the runner

    [Fact]
    public async Task The_runner_starts_a_query_without_reading_its_rows()
    {
        var athena = Athena();

        var statistics = await Runner(athena).StartAsync("SELECT 1");

        Assert.Equal("q-1", statistics.QueryExecutionId);
        Assert.Equal(4096, statistics.DataScannedInBytes);
        await athena.DidNotReceive().GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_runner_reads_the_first_rows_without_the_header()
    {
        var athena = Athena();
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(Response("t-2", ["id"], ["id"], ["e-1"], ["e-2"]));

        var page = await Runner(athena).ReadAsync("q-1", null, 2);

        Assert.Equal(["id"], page.Result.Columns);
        Assert.Equal([["e-1"], ["e-2"]], page.Result.Rows);
        Assert.Equal("t-2", page.NextToken);
        await athena.Received(1).GetQueryResultsAsync(
            Arg.Is<GetQueryResultsRequest>(r => r.QueryExecutionId == "q-1" && r.NextToken == null && r.MaxResults == 3),
            Arg.Any<CancellationToken>());
        await athena.DidNotReceive().StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_runner_continues_with_a_token()
    {
        var athena = Athena();
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(Response(null, ["id"], ["e-3"]));

        var page = await Runner(athena).ReadAsync("q-1", "t-2", 2);

        Assert.Equal([["e-3"]], page.Result.Rows);
        Assert.Null(page.NextToken);
        await athena.Received(1).GetQueryResultsAsync(
            Arg.Is<GetQueryResultsRequest>(r => r.NextToken == "t-2" && r.MaxResults == 2),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_result_Athena_does_not_have_is_an_invalid_cursor()
    {
        var athena = Athena();
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidRequestException("QueryExecution q-1 was not found"));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner(athena).ReadAsync("q-1", "t-2", 2));

        Assert.Equal(AthenaErrorCodes.InvalidCursor, exception.Errors[0].Code);
        Assert.DoesNotContain("q-1", exception.Errors[0].Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public async Task The_runner_reads_up_to_999_rows_in_a_call(int maxRows)
        => await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Runner(Athena()).ReadAsync("q-1", null, maxRows));

    [Fact]
    public async Task The_caching_runner_passes_stored_results_on()
    {
        var caching = new CachingAthenaQueryRunner(_runner, Options.Create(new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) }));

        var statistics = await caching.StartAsync("SELECT 1");
        await caching.StartAsync("SELECT 1");
        var page = await caching.ReadAsync(statistics.QueryExecutionId, null, 2);

        Assert.Equal(2, _runner.Started.Count);
        Assert.Equal(2, page.Result.Rows.Count);
    }

    private static IAmazonAthena Athena()
    {
        var athena = Substitute.For<IAmazonAthena>();

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED },
                    Statistics = new QueryExecutionStatistics { DataScannedInBytes = 4096 },
                    StatementType = StatementType.DML
                }
            });

        return athena;
    }

    private static AthenaQueryRunner Runner(IAmazonAthena athena)
        => new(athena, Options.Create(new AthenaOptions { PollInterval = TimeSpan.FromMilliseconds(1) }));

    private static GetQueryResultsResponse Response(string? nextToken, string[] columns, params string[][] rows)
        => new()
        {
            NextToken = nextToken,
            ResultSet = new ResultSet
            {
                ResultSetMetadata = new ResultSetMetadata
                {
                    ColumnInfo = columns.Select(c => new ColumnInfo { Name = c }).ToList()
                },
                Rows = rows.Select(r => new Row { Data = r.Select(v => new Datum { VarCharValue = v }).ToList() }).ToList()
            }
        };

    private static string Page(int first, string? after)
        => $$"""{ events(first: {{first}}, after: {{(after is null ? "null" : $"\"{after}\"")}}) { nodes { id } pageInfo { hasNextPage hasPreviousPage endCursor } } }""";

    private static string? EndCursor(string json)
        => JsonDocument.Parse(json).RootElement
            .GetProperty("data").GetProperty("events").GetProperty("pageInfo").GetProperty("endCursor").GetString();

    private static List<string> Ids(string json)
    {
        var root = JsonDocument.Parse(json).RootElement;
        Assert.False(root.TryGetProperty("errors", out _), json);

        return root.GetProperty("data").GetProperty("events").GetProperty("nodes")
            .EnumerateArray().Select(n => n.GetProperty("id").GetString()!).ToList();
    }

    private async Task<string> ExecuteAsync(
        string query,
        StoredRunner? runner = null,
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(runner ?? _runner);
        configureServices?.Invoke(services);

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(o =>
            {
                o.CursorSigningKey = s_key;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaStatistics()
            .AddFiltering()
            .AddSorting()
            .ModifyPagingOptions(o => o.MaxPageSize = 5000)
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    // GQL-13: the pages of a stored result continue when the value of a default has changed since the first one.
    [Fact]
    public async Task The_cursor_of_a_stored_result_does_not_depend_on_the_value_of_a_default()
    {
        var calls = 0;
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaDefaultFilter<Event>(_ =>
            {
                var from = $"e-{Interlocked.Increment(ref calls)}";
                return e => e.Id != from;
            })
            .AddAthenaGateway(o => o.CursorSigningKey = s_key)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        var first = (await executor.ExecuteAsync("{ events(first: 2) { pageInfo { endCursor } } }")).ToJson();
        var second = (await executor.ExecuteAsync(Page(2, EndCursor(first)))).ToJson();

        Assert.False(second.Contains("errors"), second);
        Assert.Equal(["e-3", "e-4"], Ids(second));
        Assert.Single(_runner.Started);
    }

    // GQL-11
    [Fact]
    public async Task A_deferred_total_count_of_stored_results_is_counted_after_the_page()
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.CursorSigningKey = s_key)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaDefer());

        await using var result = await executor.ExecuteAsync("{ events(first: 2) { nodes { id } ... @defer { totalCount } } }");
        var json = new System.Text.StringBuilder();

        await foreach (var part in Assert.IsAssignableFrom<IResponseStream>(result).ReadResultsAsync())
        {
            json.AppendLine(part.ToJson());
        }

        Assert.Contains("\"totalCount\": 7", json.ToString());
        Assert.Single(_runner.Started);
        Assert.Equal("SELECT count(*) FROM \"events\"", Assert.Single(_runner.Statements));
    }

    /// <summary>Keeps the rows of the queries it has run, like Athena does.</summary>
    private sealed class StoredRunner(int rows) : IAthenaQueryRunner, IAthenaStoredResultRunner
    {
        public List<string> Started { get; } = [];

        public List<string> Statements { get; } = [];

        public List<(string QueryExecutionId, string? Token, int MaxRows)> Reads { get; } = [];

        public int RowsPerCall { get; init; } = int.MaxValue;

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Statements.Add(statement.Sql);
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
            Reads.Add((queryExecutionId, pageToken, maxRows));

            var offset = pageToken is null ? 0 : int.Parse(pageToken[2..]);
            var count = Math.Min(Math.Min(maxRows, RowsPerCall), rows - offset);
            var end = offset + count;

            return Task.FromResult(new AthenaResultPage(
                new AthenaResultSet(
                    ["id"],
                    Enumerable.Range(offset + 1, count).Select(i => (IReadOnlyList<string?>)[$"e-{i}"]).ToArray()),
                end < rows ? $"o:{end}" : null));
        }
    }

    public class Query
    {
        [UsePaging(IncludeTotalCount = true)]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToStoredResultConnectionAsync(context, ct);

        [UsePaging]
        public Task<Connection<Event>> GetLimited(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").Take(50).ToStoredResultConnectionAsync(context, ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }
}

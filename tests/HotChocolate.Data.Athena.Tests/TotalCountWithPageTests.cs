using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// COST-15: the page and the count of its totalCount in one statement.
public class TotalCountWithPageTests
{
    private const string Window = "count(*) OVER () AS \"athena_total\"";

    [Fact]
    public async Task The_page_and_the_count_are_one_statement()
    {
        var runner = Runner(total: 7);

        var json = await RunAsync("{ pages(skip: 0, take: 2) { items { id } totalCount } }", runner, o => o.TotalCountWithPage = true);

        Assert.True(json.Contains("\"totalCount\": 7"), json);
        Assert.Contains("\"e-1\"", json);
        var statement = Assert.Single(runner.Statements);
        Assert.Contains(Window, statement);
        Assert.Contains("LIMIT 3", statement);
        Assert.DoesNotContain(runner.Statements, s => s.StartsWith("SELECT count(*)"));
    }

    [Fact]
    public async Task The_extra_row_still_tells_that_there_is_a_next_page()
    {
        var runner = Runner(total: 7);

        var json = await RunAsync("{ pages(skip: 0, take: 2) { items { id } pageInfo { hasNextPage } totalCount } }", runner, o => o.TotalCountWithPage = true);

        Assert.Contains("\"hasNextPage\": true", json);
        Assert.DoesNotContain("e-3", json);
    }

    [Fact]
    public async Task Without_the_option_the_count_is_a_statement_of_its_own()
    {
        var runner = Runner(total: 7);

        var json = await RunAsync("{ pages(skip: 0, take: 2) { items { id } totalCount } }", runner, _ => { });

        Assert.Equal(2, runner.Statements.Count);
        Assert.Contains(runner.Statements, s => s.StartsWith("SELECT count(*)"));
        Assert.DoesNotContain(runner.Statements, s => s.Contains("athena_total"));
        Assert.Contains("\"totalCount\": 7", json);
    }

    [Fact]
    public async Task A_page_that_does_not_ask_for_the_count_does_not_pay_for_it()
    {
        var runner = Runner(total: 7);

        await RunAsync("{ pages(skip: 0, take: 2) { items { id } } }", runner, o => o.TotalCountWithPage = true);

        Assert.DoesNotContain(runner.Statements, s => s.Contains("athena_total"));
    }

    [Fact]
    public async Task A_page_after_the_last_row_counts_in_a_statement_of_its_own()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.StartsWith("SELECT count(*)")
                ? new AthenaResultSet(["_col0"], [["7"]])
                : new AthenaResultSet(["id", "athena_total"], [])
        };

        var json = await RunAsync("{ pages(skip: 100, take: 2) { items { id } totalCount } }", runner, o => o.TotalCountWithPage = true);

        Assert.True(json.Contains("\"totalCount\": 7"), json);
        Assert.Equal(2, runner.Statements.Count);
    }

    [Fact]
    public async Task An_empty_first_page_is_an_empty_count()
    {
        var runner = new FakeRunner { Handler = _ => new AthenaResultSet(["id", "athena_total"], []) };

        var json = await RunAsync("{ pages(skip: 0, take: 2) { items { id } totalCount } }", runner, o => o.TotalCountWithPage = true);

        Assert.Contains("\"totalCount\": 0", json);
        Assert.Single(runner.Statements);
    }

    [Fact]
    public async Task A_limit_of_the_count_needs_the_count_of_its_own()
    {
        var runner = Runner(total: 7);

        await RunAsync("{ pages(skip: 0, take: 2) { items { id } totalCount } }", runner, o =>
        {
            o.TotalCountWithPage = true;
            o.MaxTotalCount = 100;
        });

        Assert.Equal(2, runner.Statements.Count);
        Assert.DoesNotContain(runner.Statements, s => s.Contains("athena_total"));
    }

    [Fact]
    public async Task A_field_may_choose_for_itself()
    {
        var runner = Runner(total: 7);

        await RunAsync("{ together(skip: 0, take: 2) { items { id } totalCount } }", runner, _ => { });

        Assert.Contains(Window, Assert.Single(runner.Statements));
    }

    [Fact]
    public async Task Distinct_rows_are_counted_apart()
    {
        var runner = Runner(total: 7);
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddAthenaGateway(o => o.TotalCountWithPage = true)
            .BuildServiceProvider();

        await services.GetRequiredService<IAthenaQueryFactory>()
            .Query<Event>("events")
            .Distinct()
            .ToCollectionSegmentAsync(0, 2, includeItems: true, includeTotalCount: true);

        Assert.DoesNotContain(runner.Statements, s => s.Contains("athena_total"));
        Assert.Equal(2, runner.Statements.Count);
    }

    [Fact]
    public async Task A_page_of_a_connection_is_counted_apart()
    {
        var runner = Runner(total: 7);

        await RunAsync("{ connection(first: 2) { nodes { id } totalCount } }", runner, o => o.TotalCountWithPage = true);

        Assert.DoesNotContain(runner.Statements, s => s.Contains("athena_total"));
        Assert.Contains(runner.Statements, s => s.StartsWith("SELECT count(*)"));
    }

    [Fact]
    public void It_is_off_unless_the_server_turns_it_on()
    {
        Assert.False(new AthenaOptions().TotalCountWithPage);
        Assert.Null(new AthenaSettings().TotalCountWithPage);
    }

    // ---- support

    // The page reads one row more than it shows, and every row says how many there are.
    private static FakeRunner Runner(int total)
        => new()
        {
            Handler = sql => sql.StartsWith("SELECT count(*)")
                ? new AthenaResultSet(["_col0"], [[total.ToString()]])
                : sql.Contains("athena_total")
                    ? new AthenaResultSet(["id", "athena_total"], [["e-1", total.ToString()], ["e-2", total.ToString()], ["e-3", total.ToString()]])
                    : new AthenaResultSet(["id"], [["e-1"], ["e-2"], ["e-3"]])
        };

    private static async Task<string> RunAsync(string query, FakeRunner runner, Action<AthenaOptions> configure)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(runner, configure);

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Event>> GetPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, ct);

        [AthenaSettings(TotalCountWithPage = true)]
        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Event>> GetTogether(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, ct);

        [UsePaging(IncludeTotalCount = true)]
        public Task<Connection<Event>> GetConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }
}

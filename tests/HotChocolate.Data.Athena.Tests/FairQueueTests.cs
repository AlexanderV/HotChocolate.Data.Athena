using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// TEN-06
public class FairQueueTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(30);

    private readonly AthenaOptions _options = new() { MaxConcurrentQueries = 1, MaxQueuedQueries = null, QueueTimeout = null };

    // ---- turns

    [Fact]
    public async Task The_principals_take_the_free_places_in_turn()
    {
        var scheduler = new AthenaQueryScheduler(_options);
        var order = new List<string>();
        var first = await scheduler.EnterAsync("a", null, CancellationToken.None);

        // Three queries of a, then one of b: b does not wait for all of a.
        var waiting = new[] { ("a", "a1"), ("a", "a2"), ("a", "a3"), ("b", "b1") }
            .Select(q => RunAsync(scheduler, q.Item1, q.Item2, order))
            .ToArray();

        first.Leave();
        await Task.WhenAll(waiting).WaitAsync(s_wait);

        Assert.Equal(["a1", "b1", "a2", "a3"], order);
    }

    [Fact]
    public async Task Statements_without_a_principal_take_one_turn()
    {
        var scheduler = new AthenaQueryScheduler(_options);
        var order = new List<string>();
        var first = await scheduler.EnterAsync(null, null, CancellationToken.None);

        var waiting = new[] { (null, "n1"), (null, "n2"), ("b", "b1") }
            .Select(q => RunAsync(scheduler, q.Item1, q.Item2, order))
            .ToArray();

        first.Leave();
        await Task.WhenAll(waiting).WaitAsync(s_wait);

        Assert.Equal(["n1", "b1", "n2"], order);
    }

    // ---- limits per principal

    [Fact]
    public async Task A_principal_runs_no_more_than_its_limit_while_places_are_free()
    {
        _options.MaxConcurrentQueries = 4;
        _options.MaxConcurrentQueriesPerPrincipal = 2;
        var scheduler = new AthenaQueryScheduler(_options);

        var a1 = await scheduler.EnterAsync("a", null, CancellationToken.None);
        await scheduler.EnterAsync("a", null, CancellationToken.None);
        var third = scheduler.EnterAsync("a", null, CancellationToken.None);

        // b still gets a place at once.
        await scheduler.EnterAsync("b", null, CancellationToken.None).WaitAsync(s_wait);
        Assert.False(third.IsCompleted);

        a1.Leave();
        await third.WaitAsync(s_wait);
    }

    [Fact]
    public async Task A_principal_of_its_own_share_runs_more()
    {
        _options.MaxConcurrentQueries = 4;
        _options.MaxConcurrentQueriesPerPrincipal = 1;
        _options.PrincipalConcurrency["gold"] = 3;
        var scheduler = new AthenaQueryScheduler(_options);

        for (var i = 0; i < 3; i++)
        {
            await scheduler.EnterAsync("gold", null, CancellationToken.None).WaitAsync(s_wait);
        }

        Assert.False(scheduler.EnterAsync("gold", null, CancellationToken.None).IsCompleted);
    }

    // A place a capped principal cannot take goes to the next one in turn.
    [Fact]
    public async Task A_principal_at_its_limit_lets_the_next_one_have_the_place()
    {
        _options.MaxConcurrentQueries = 2;
        _options.MaxConcurrentQueriesPerPrincipal = 1;
        var scheduler = new AthenaQueryScheduler(_options);

        var a = await scheduler.EnterAsync("a", null, CancellationToken.None);
        var b = await scheduler.EnterAsync("b", null, CancellationToken.None);
        var a2 = scheduler.EnterAsync("a", null, CancellationToken.None);
        var c = scheduler.EnterAsync("c", null, CancellationToken.None);

        b.Leave();

        // a is still running: its waiting query cannot have the place, c can.
        await c.WaitAsync(s_wait);
        Assert.False(a2.IsCompleted);

        a.Leave();
        await a2.WaitAsync(s_wait);
    }

    // ---- the queue, as before

    [Fact]
    public async Task A_full_queue_is_busy()
    {
        _options.MaxQueuedQueries = 1;
        var scheduler = new AthenaQueryScheduler(_options);

        await scheduler.EnterAsync("a", null, CancellationToken.None);
        _ = scheduler.EnterAsync("b", null, CancellationToken.None);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => scheduler.EnterAsync("c", null, CancellationToken.None));

        Assert.Equal(AthenaErrorCodes.Busy, exception.Errors[0].Code);
        Assert.Contains("1 queries are already waiting", exception.Message);
    }

    [Fact]
    public async Task A_query_that_waits_too_long_is_busy_and_leaves_the_queue()
    {
        _options.QueueTimeout = TimeSpan.FromMilliseconds(50);
        _options.MaxQueuedQueries = 1;
        var scheduler = new AthenaQueryScheduler(_options);

        var first = await scheduler.EnterAsync("a", null, CancellationToken.None);
        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => scheduler.EnterAsync("b", null, CancellationToken.None));

        Assert.Contains("No query slot became free within", exception.Message);

        // Its place in the queue is free again, and the next query gets the place. Without the time limit: on a busy machine
        // the 50 ms could pass before the first query below gives its place back.
        _options.QueueTimeout = null;
        var next = scheduler.EnterAsync("c", null, CancellationToken.None);
        first.Leave();
        await next.WaitAsync(s_wait);
    }

    [Fact]
    public async Task A_cancelled_query_leaves_the_queue()
    {
        var scheduler = new AthenaQueryScheduler(_options);
        using var cancellation = new CancellationTokenSource();

        var first = await scheduler.EnterAsync("a", null, CancellationToken.None);
        var cancelled = scheduler.EnterAsync("b", null, cancellation.Token);
        var next = scheduler.EnterAsync("c", null, CancellationToken.None);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        first.Leave();
        await next.WaitAsync(s_wait);
    }

    [Fact]
    public async Task A_place_is_given_back_once()
    {
        var scheduler = new AthenaQueryScheduler(_options);

        var first = await scheduler.EnterAsync("a", null, CancellationToken.None);
        var second = scheduler.EnterAsync("b", null, CancellationToken.None);
        var third = scheduler.EnterAsync("c", null, CancellationToken.None);

        first.Leave();
        first.Leave();

        await second.WaitAsync(s_wait);
        Assert.False(third.IsCompleted);
    }

    // ---- the real runner

    // One place per principal: of the two queries of a only one starts, b starts beside it.
    [Fact]
    public async Task The_runner_gives_each_principal_its_share()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new List<string>();
        var athena = Substitute.For<IAmazonAthena>();

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var sql = call.Arg<StartQueryExecutionRequest>().QueryString;

                lock (started)
                {
                    started.Add(sql);
                }

                await gate.Task;
                return new StartQueryExecutionResponse { QueryExecutionId = sql };
            });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    StatementType = StatementType.DML,
                    Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED },
                    Statistics = new QueryExecutionStatistics { DataScannedInBytes = 0 }
                }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse { ResultSet = new ResultSet { Rows = [] } });

        await using var runner = new AthenaQueryRunner(athena, Options.Create(new AthenaOptions
        {
            MaxConcurrentQueries = 2,
            MaxConcurrentQueriesPerPrincipal = 1,
            PollInterval = TimeSpan.FromMilliseconds(1)
        }));

        var queries = new[] { ("a", "SELECT 'a1'"), ("a", "SELECT 'a2'"), ("b", "SELECT 'b1'") }
            .Select(q => runner.ExecuteAsync(new AthenaStatement(q.Item2, []) { Principal = q.Item1 }))
            .ToArray();

        await WaitUntil(() => started.Count == 2);

        Assert.Contains("SELECT 'a1'", started);
        Assert.Contains("SELECT 'b1'", started);

        gate.SetResult();
        await Task.WhenAll(queries).WaitAsync(s_wait);

        Assert.Equal(3, started.Count);
    }

    private static async Task RunAsync(AthenaQueryScheduler scheduler, string? principal, string name, List<string> order)
    {
        var place = await scheduler.EnterAsync(principal, null, CancellationToken.None);

        lock (order)
        {
            order.Add(name);
        }

        // Gives the place to the next one right away.
        place.Leave();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(s_wait);

        while (!condition())
        {
            await Task.Delay(5, timeout.Token);
        }

        // Nothing more starts while the places are taken.
        await Task.Delay(50);
    }
}

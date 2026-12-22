using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// PERF-11: the cache of the gateway is dropped by a table or whole
public class CacheInvalidationTests
{
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly DistributedCacheTests.FakeDistributedCache _results;
    private readonly DistributedCacheTests.FakeDistributedCache _marks;
    private readonly DistributedCacheTests.FakeDistributedCache _index;
    private readonly List<object> _events = [];
    private readonly AthenaOptions _options = new() { CacheDuration = TimeSpan.FromMinutes(10) };

    public CacheInvalidationTests()
    {
        _results = new DistributedCacheTests.FakeDistributedCache(_clock);
        _marks = new DistributedCacheTests.FakeDistributedCache(_clock);
        _index = new DistributedCacheTests.FakeDistributedCache(_clock);
    }

    // ---- the memory of one instance

    [Fact]
    public async Task A_table_drops_the_results_of_the_statements_that_read_it()
    {
        var inner = new CountingRunner();
        var runner = Memory(inner);
        await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        await runner.ExecuteAsync(Reading("SELECT 2", "sales.users"));

        var done = await runner.InvalidateTableAsync("sales.orders");
        Tick();

        Assert.Equal(1, done.Entries);
        Assert.False(done.Shared);
        Assert.Equal(1, runner.CachedCount);
        Assert.True((await runner.ExecuteAsync(Reading("SELECT 2", "sales.users"))).FromCache);
        Assert.False((await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"))).FromCache);
        Assert.Equal(3, inner.Calls);
    }

    [Theory]
    [InlineData("orders", "sales.orders", true)]
    [InlineData("sales.orders", "awsdatacatalog.sales.orders", true)]
    [InlineData("sales.orders", "sales.orders", true)]
    [InlineData("ORDERS", "sales.orders", true)]
    [InlineData("\"Sales\".\"Orders\"", "sales.orders", true)]
    [InlineData("`orders`", "sales.orders", true)]
    [InlineData(" sales . orders ", "sales.orders", true)]
    // the longer name is not the shorter one
    [InlineData("sales.orders", "orders", false)]
    [InlineData("archive.orders", "sales.orders", false)]
    // a name is whole parts
    [InlineData("rders", "sales.orders", false)]
    [InlineData("orders", "sales.myorders", false)]
    [InlineData("sales", "sales.orders", false)]
    public async Task A_name_stands_for_the_tables_that_end_with_it(string given, string read, bool dropped)
    {
        var runner = Memory(new CountingRunner());
        await runner.ExecuteAsync(Reading("SELECT 1", read));

        var done = await runner.InvalidateTableAsync(given);

        Assert.Equal(dropped ? 1 : 0, done.Entries);
        Assert.Equal(dropped ? 0 : 1, runner.CachedCount);
    }

    [Fact]
    public async Task A_statement_with_several_tables_is_dropped_by_any_of_them()
    {
        var runner = Memory(new CountingRunner());
        await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders", "sales.users"));

        Assert.Equal(0, (await runner.InvalidateTableAsync("sales.items")).Entries);
        Assert.Equal(1, (await runner.InvalidateTableAsync("users")).Entries);
    }

    [Fact]
    public async Task A_statement_that_does_not_know_its_tables_is_dropped_by_every_table()
    {
        var runner = Memory(new CountingRunner());
        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(1, (await runner.InvalidateTableAsync("anything")).Entries);
    }

    [Fact]
    public async Task A_result_that_cannot_change_stays_when_a_table_is_invalidated_and_goes_when_everything_is()
    {
        var inner = new CountingRunner();
        var runner = Memory(inner);
        var snapshot = Reading("SELECT 1", "sales.orders") with { Immutable = true };
        await runner.ExecuteAsync(snapshot);

        var table = await runner.InvalidateTableAsync("orders");
        Tick();

        Assert.Equal(0, table.Entries);
        Assert.True((await runner.ExecuteAsync(snapshot)).FromCache);

        var everything = await runner.ClearAsync();
        Tick();

        Assert.Equal(1, everything.Entries);
        Assert.False((await runner.ExecuteAsync(snapshot)).FromCache);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task Clear_drops_everything_and_frees_the_memory()
    {
        var runner = Memory(new CountingRunner());
        await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        await runner.ExecuteAsync(Reading("SELECT 2", "sales.users"));
        await runner.ExecuteAsync("SELECT 3");

        var done = await runner.ClearAsync();

        Assert.Equal(3, done.Entries);
        Assert.Equal(0, runner.CachedCount);
        Assert.Equal(0, runner.CachedBytes);
    }

    [Fact]
    public async Task The_cache_is_filled_again_after_an_invalidation()
    {
        var inner = new CountingRunner();
        var runner = Memory(inner);
        await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        await runner.InvalidateTableAsync("orders");
        Tick();

        await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));

        Assert.True((await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"))).FromCache);
        Assert.Equal(2, inner.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("sales..orders")]
    [InlineData(".orders")]
    public async Task A_name_without_a_table_is_refused_and_drops_nothing(string name)
    {
        var runner = Memory(new CountingRunner());
        await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));

        await Assert.ThrowsAsync<ArgumentException>(() => runner.InvalidateTableAsync(name));

        Assert.Equal(1, runner.CachedCount);
    }

    [Fact]
    public async Task The_listeners_hear_what_was_dropped()
    {
        var runner = Memory(new CountingRunner());
        await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));

        await runner.InvalidateTableAsync("Sales.\"Orders\"");
        await runner.ClearAsync();

        Assert.Equal(
            [("sales.orders", 1, false), (null, 0, false)],
            _events.OfType<AthenaCacheInvalidatedEvent>().Select(e => (e.Table, e.Entries, e.Shared)));
    }

    [Fact]
    public async Task An_invalidation_is_remembered_for_the_lifetime_of_the_marks_and_then_forgotten()
    {
        _options.Invalidation.MarkLifetime = TimeSpan.FromHours(1);
        var runner = Memory(new CountingRunner());
        await runner.InvalidateTableAsync("orders");
        await runner.InvalidateTableAsync("users");
        await runner.ClearAsync();

        Assert.Equal(2, runner.InvalidationCount);

        _clock.Now += TimeSpan.FromMinutes(59);
        await runner.ExecuteAsync("SELECT 1");

        Assert.Equal(2, runner.InvalidationCount);

        _clock.Now += TimeSpan.FromMinutes(2);
        await runner.ExecuteAsync("SELECT 2");

        Assert.Equal(0, runner.InvalidationCount);
    }

    [Fact]
    public async Task What_a_clear_said_is_not_forgotten()
    {
        _options.Invalidation.MarkLifetime = TimeSpan.FromHours(1);
        var inner = new GatedRunner();
        var runner = Memory(inner);
        var running = runner.ExecuteAsync("SELECT 1");
        await inner.EnteredAsync();
        await runner.ClearAsync();
        _clock.Now += TimeSpan.FromDays(2);
        inner.Release();
        await running;

        // The query began before the clear, however long ago.
        Assert.Equal(0, runner.CachedCount);
    }

    // ---- a query that is running

    [Fact]
    public async Task A_result_of_a_query_that_began_before_the_invalidation_is_not_kept()
    {
        var inner = new GatedRunner();
        var runner = Memory(inner);
        var running = runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        await inner.EnteredAsync();
        Tick();

        await runner.InvalidateTableAsync("orders");
        inner.Release();

        // The caller that waited has its result; the next one reads the table again.
        Assert.False((await running).FromCache);
        Assert.Equal(0, runner.CachedCount);

        Tick();
        inner.Gated = false;
        await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));

        Assert.Equal(2, inner.Calls);
        Assert.Equal(1, runner.CachedCount);
    }

    [Fact]
    public async Task A_query_of_another_table_that_was_running_is_kept()
    {
        var inner = new GatedRunner();
        var runner = Memory(inner);
        var running = runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        await inner.EnteredAsync();
        Tick();

        await runner.InvalidateTableAsync("users");
        inner.Release();
        await running;

        Assert.Equal(1, runner.CachedCount);
    }

    [Fact]
    public async Task A_result_of_a_query_that_began_before_a_clear_is_not_kept()
    {
        var inner = new GatedRunner();
        var runner = Memory(inner);
        var running = runner.ExecuteAsync("SELECT 1");
        await inner.EnteredAsync();
        Tick();

        await runner.ClearAsync();
        inner.Release();
        await running;

        Assert.Equal(0, runner.CachedCount);
    }

    [Fact]
    public async Task A_statement_that_comes_after_the_invalidation_does_not_join_the_query_that_began_before()
    {
        var inner = new GatedRunner();
        var runner = Memory(inner);
        var before = runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        await inner.EnteredAsync();
        Tick();
        await runner.InvalidateTableAsync("orders");
        Tick();

        var after = runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        await inner.EnteredAsync();

        Assert.Equal(2, inner.Calls);

        inner.Release();
        await Task.WhenAll(before, after);

        // Only the one that began after the invalidation is kept.
        Assert.Equal(1, runner.CachedCount);
    }

    [Fact]
    public async Task A_statement_that_comes_after_a_clear_does_not_join_the_query_that_began_before()
    {
        var inner = new GatedRunner();
        var runner = Memory(inner);
        var before = runner.ExecuteAsync("SELECT 1");
        await inner.EnteredAsync();
        Tick();
        await runner.ClearAsync();
        Tick();

        var after = runner.ExecuteAsync("SELECT 1");
        await inner.EnteredAsync();

        Assert.Equal(2, inner.Calls);

        inner.Release();
        await Task.WhenAll(before, after);
    }

    [Fact]
    public async Task A_result_that_cannot_change_is_kept_whatever_the_invalidation_of_its_table_says_and_is_still_joined()
    {
        var inner = new GatedRunner();
        var runner = Memory(inner);
        var snapshot = Reading("SELECT 1", "sales.orders") with { Immutable = true };
        var first = runner.ExecuteAsync(snapshot);
        await inner.EnteredAsync();
        Tick();
        await runner.InvalidateTableAsync("orders");

        var second = runner.ExecuteAsync(snapshot);
        inner.Release();
        await Task.WhenAll(first, second);

        Assert.Equal(1, inner.Calls);
        Assert.Equal(1, runner.CachedCount);
    }

    [Fact]
    public async Task A_query_that_began_at_the_moment_of_the_invalidation_is_not_kept()
    {
        var inner = new GatedRunner();
        var runner = Memory(inner);
        var running = runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        await inner.EnteredAsync();

        // The same moment: nobody can say which came first.
        await runner.InvalidateTableAsync("orders");
        inner.Release();
        await running;

        Assert.Equal(0, runner.CachedCount);
    }

    [Fact]
    public async Task A_query_that_began_at_the_moment_of_a_clear_is_not_kept()
    {
        var inner = new GatedRunner();
        var runner = Memory(inner);
        var running = runner.ExecuteAsync("SELECT 1");
        await inner.EnteredAsync();

        await runner.ClearAsync();
        inner.Release();
        await running;

        Assert.Equal(0, runner.CachedCount);
    }

    [Fact]
    public async Task A_statement_joins_the_query_that_is_running_when_the_invalidation_does_not_concern_it()
    {
        var inner = new GatedRunner();
        var runner = Memory(inner);
        var first = runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        await inner.EnteredAsync();
        await runner.InvalidateTableAsync("users");

        var second = runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        inner.Release();
        await Task.WhenAll(first, second);

        Assert.Equal(1, inner.Calls);
    }

    // ---- the cache the instances share

    [Fact]
    public async Task What_the_shared_cache_stored_before_the_invalidation_is_not_read()
    {
        var (_, first) = Instance();
        var (second, secondRunner) = Instance();
        await first.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        Tick();

        var done = await first.InvalidateTableAsync("orders");
        Tick();

        Assert.True(done.Shared);
        Assert.False((await secondRunner.ExecuteAsync(Reading("SELECT 1", "sales.orders"))).FromCache);
        Assert.Equal(1, second.Calls);

        // The result that was run afterwards is shared again.
        var (third, thirdRunner) = Instance();

        Assert.True((await thirdRunner.ExecuteAsync(Reading("SELECT 1", "sales.orders"))).FromCache);
        Assert.Equal(0, third.Calls);
    }

    [Fact]
    public async Task The_instance_that_invalidates_does_not_read_the_old_result_from_the_shared_cache_either()
    {
        var (inner, runner) = Instance();
        await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        Tick();
        await runner.InvalidateTableAsync("orders");
        Tick();

        var read = await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));

        Assert.False(read.FromCache);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task The_shared_results_of_other_tables_are_still_read()
    {
        var (_, first) = Instance();
        var (second, secondRunner) = Instance();
        await first.ExecuteAsync(Reading("SELECT 1", "sales.users"));
        Tick();
        await first.InvalidateTableAsync("orders");
        Tick();

        Assert.True((await secondRunner.ExecuteAsync(Reading("SELECT 1", "sales.users"))).FromCache);
        Assert.Equal(0, second.Calls);
    }

    [Theory]
    [InlineData("sales.orders", "sales.orders", true)]
    [InlineData("orders", "sales.orders", true)]
    [InlineData("sales.orders", "awsdatacatalog.sales.orders", true)]
    [InlineData("orders", "awsdatacatalog.sales.orders", true)]
    [InlineData("awsdatacatalog.sales.orders", "awsdatacatalog.sales.orders", true)]
    [InlineData("ORDERS", "awsdatacatalog.sales.orders", true)]
    [InlineData("awsdatacatalog.sales.orders", "sales.orders", false)]
    [InlineData("archive.orders", "awsdatacatalog.sales.orders", false)]
    [InlineData("rders", "awsdatacatalog.sales.orders", false)]
    public async Task A_name_in_the_shared_cache_stands_for_the_tables_that_end_with_it(string given, string read, bool invalidated)
    {
        var (_, first) = Instance();
        var (second, secondRunner) = Instance();
        await first.ExecuteAsync(Reading("SELECT 1", read));
        Tick();

        await first.InvalidateTableAsync(given);
        Tick();

        Assert.Equal(!invalidated, (await secondRunner.ExecuteAsync(Reading("SELECT 1", read))).FromCache);
        Assert.Equal(invalidated ? 1 : 0, second.Calls);
    }

    [Fact]
    public async Task Clear_makes_the_whole_shared_cache_old_and_a_statement_that_does_not_know_its_tables_follows_it_only()
    {
        var (_, first) = Instance();
        var (second, secondRunner) = Instance();
        await first.ExecuteAsync("SELECT 1");
        await first.ExecuteAsync(Reading("SELECT 2", "sales.orders"));
        await first.ExecuteAsync(Reading("SELECT 3", "sales.users"));
        Tick();

        await first.InvalidateTableAsync("orders");
        Tick();

        Assert.True((await secondRunner.ExecuteAsync("SELECT 1")).FromCache);
        Assert.Equal(0, second.Calls);

        await first.ClearAsync();
        Tick();
        var (third, thirdRunner) = Instance();

        Assert.False((await thirdRunner.ExecuteAsync("SELECT 1")).FromCache);
        Assert.False((await thirdRunner.ExecuteAsync(Reading("SELECT 2", "sales.orders"))).FromCache);
        Assert.False((await thirdRunner.ExecuteAsync(Reading("SELECT 3", "sales.users"))).FromCache);
        Assert.Equal(3, third.Calls);
    }

    [Fact]
    public async Task A_shared_result_that_cannot_change_survives_a_table_and_not_a_clear()
    {
        var snapshot = Reading("SELECT 1", "sales.orders") with { Immutable = true };
        var (_, first) = Instance();
        await first.ExecuteAsync(snapshot);
        Tick();
        await first.InvalidateTableAsync("orders");
        Tick();
        var (second, secondRunner) = Instance();

        Assert.True((await secondRunner.ExecuteAsync(snapshot)).FromCache);
        Assert.Equal(0, second.Calls);

        await first.ClearAsync();
        Tick();
        var (third, thirdRunner) = Instance();

        Assert.False((await thirdRunner.ExecuteAsync(snapshot)).FromCache);
        Assert.Equal(1, third.Calls);
    }

    [Fact]
    public async Task The_result_is_older_than_the_mark_when_it_was_stored_at_the_moment_of_the_invalidation()
    {
        var (_, first) = Instance();
        var (second, secondRunner) = Instance();
        await first.ExecuteAsync(Reading("SELECT 1", "sales.orders"));

        // The same moment: nobody can say which came first.
        await first.InvalidateTableAsync("orders");

        Assert.False((await secondRunner.ExecuteAsync(Reading("SELECT 1", "sales.orders"))).FromCache);
        Assert.Equal(1, second.Calls);
    }

    [Fact]
    public async Task What_the_instance_that_invalidates_is_asked_for_is_old_by_its_own_mark_even_without_the_marks_of_the_store()
    {
        // A store of the application that has no marks: this instance still does not read what it dropped.
        var runner = Plain(out var inner);
        await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        Tick();

        var done = await runner.InvalidateTableAsync("orders");
        Tick();

        Assert.False(done.Shared);
        Assert.False((await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"))).FromCache);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_store_without_marks_serves_what_it_holds()
    {
        var first = Plain(out _);
        var second = Plain(out var secondInner);
        await first.ExecuteAsync(Reading("SELECT 1", "sales.orders"));

        Assert.True((await second.ExecuteAsync(Reading("SELECT 1", "sales.orders"))).FromCache);
        Assert.Equal(0, secondInner.Calls);
    }

    [Fact]
    public async Task The_marks_show_no_table_and_expire_with_the_lifetime_the_options_say()
    {
        _options.Invalidation.MarkLifetime = TimeSpan.FromHours(3);
        var (_, runner) = Instance();

        await runner.InvalidateTableAsync("Sales.Orders");
        await runner.ClearAsync();

        Assert.All(_marks.Keys, key => Assert.StartsWith("athena:invalidated:", key));
        Assert.DoesNotContain(_marks.Keys, key => key.Contains("orders", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, _marks.Keys.Count);

        // The mark of a table is kept for the lifetime, the one of everything does not expire.
        Assert.Equal([TimeSpan.FromHours(3), null], _marks.Lifetimes);
    }

    [Fact]
    public async Task A_mark_that_cannot_be_read_makes_the_result_a_miss_and_the_query_runs()
    {
        var (_, first) = Instance();
        var (second, secondRunner) = Instance();
        await first.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        Tick();
        _marks.Failure = new InvalidOperationException("marks are down");

        var read = await secondRunner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));

        Assert.False(read.FromCache);
        Assert.Equal(1, second.Calls);
    }

    [Fact]
    public async Task A_mark_that_does_not_answer_in_time_makes_the_result_a_miss()
    {
        _options.Invalidation.Timeout = TimeSpan.FromMilliseconds(50);
        var (_, first) = Instance();
        var (second, secondRunner) = Instance();
        await first.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        Tick();
        _marks.Hang = true;

        var read = await secondRunner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));

        Assert.False(read.FromCache);
        Assert.Equal(1, second.Calls);
    }

    [Fact]
    public async Task A_mark_that_cannot_be_written_fails_the_call_after_the_memory_was_dropped()
    {
        var (_, runner) = Instance();
        await runner.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        _marks.Failure = new InvalidOperationException("marks are down");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.InvalidateTableAsync("orders"));

        Assert.Equal("marks are down", failure.Message);
        Assert.Equal(0, runner.CachedCount);
        Assert.Empty(_events.OfType<AthenaCacheInvalidatedEvent>());
    }

    [Fact]
    public async Task A_mark_that_does_not_answer_in_time_fails_the_call()
    {
        _options.Invalidation.Timeout = TimeSpan.FromMilliseconds(50);
        var (_, runner) = Instance();
        _marks.Hang = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ClearAsync());
    }

    // ---- the index of executions

    [Fact]
    public async Task A_result_that_the_index_points_to_is_not_read_when_it_is_older_than_the_mark()
    {
        var first = Indexed(out var firstInner);
        var second = Indexed(out var secondInner);
        await first.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        Tick();

        await first.InvalidateTableAsync("orders");
        Tick();

        Assert.False((await second.ExecuteAsync(Reading("SELECT 1", "sales.orders"))).FromCache);
        Assert.Equal(0, secondInner.Reads);
        Assert.Equal(1, secondInner.Calls);
        Assert.Equal(1, firstInner.Calls);

        // The query that ran afterwards is the one the index points to.
        var third = Indexed(out var thirdInner);

        Assert.True((await third.ExecuteAsync(Reading("SELECT 1", "sales.orders"))).FromCache);
        Assert.Equal(0, thirdInner.Calls);
        Assert.Equal(1, thirdInner.Reads);
    }

    [Fact]
    public async Task A_result_that_the_index_points_to_is_read_when_the_mark_is_of_another_table()
    {
        var first = Indexed(out _);
        var second = Indexed(out var secondInner);
        await first.ExecuteAsync(Reading("SELECT 1", "sales.users"));
        Tick();
        await first.InvalidateTableAsync("orders");
        Tick();

        Assert.True((await second.ExecuteAsync(Reading("SELECT 1", "sales.users"))).FromCache);
        Assert.Equal(1, secondInner.Reads);
    }

    // ---- the marks

    [Fact]
    public async Task The_latest_of_the_marks_of_the_names_is_the_answer()
    {
        var marks = Marks();
        var early = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        var late = early.AddHours(1);
        await marks.MarkAsync("sales.orders", early);
        await marks.MarkAsync("orders", late);

        Assert.Equal(late, await marks.LatestAsync(["sales.orders", "orders", "users"]));
        Assert.Equal(early, await marks.LatestAsync(["sales.orders", "users"]));
        Assert.Null(await marks.LatestAsync(["users"]));
        Assert.Null(await marks.LatestAsync([]));
    }

    [Fact]
    public async Task A_later_mark_is_not_taken_back_by_an_earlier_one()
    {
        var marks = Marks();
        var early = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        await marks.MarkAsync("orders", early.AddHours(1));

        await marks.MarkAsync("orders", early);

        Assert.Equal(early.AddHours(1), await marks.LatestAsync(["orders"]));
        Assert.Equal(1, _marks.Sets);
    }

    [Fact]
    public async Task A_mark_that_cannot_be_read_is_the_newest_moment_for_a_reader_and_is_replaced_by_a_writer()
    {
        var marks = Marks();
        var moment = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        await marks.MarkAsync("orders", moment);
        _marks.Corrupt();

        Assert.Equal(DateTimeOffset.MaxValue, await marks.LatestAsync(["orders"]));

        await marks.MarkAsync("orders", moment);

        Assert.Equal(moment, await marks.LatestAsync(["orders"]));
    }

    // ---- what the statement knows of its tables

    [Fact]
    public async Task A_statement_of_the_gateway_names_the_tables_it_reads()
    {
        var runner = new FakeRunner();
        var executor = await TestGateway.CreateExecutorAsync<Query>(runner, o => o.CacheDuration = TimeSpan.FromMinutes(1));

        var json = (await executor.ExecuteAsync("{ orders { id } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal(["sales.orders"], runner.LastStatement!.Tables);
    }

    [Fact]
    public async Task A_statement_that_is_not_kept_does_not_name_its_tables()
    {
        var runner = new FakeRunner();
        var executor = await TestGateway.CreateExecutorAsync<Query>(runner);

        await executor.ExecuteAsync("{ orders { id } }");

        Assert.Null(runner.LastStatement!.Tables);
    }

    // ---- the registration

    [Fact]
    public void The_invalidator_is_the_cache_of_the_gateway()
    {
        var cache = new CachingAthenaQueryRunner(new CountingRunner(), Options.Create(_options));
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(cache)
            .AddAthenaGateway()
            .BuildServiceProvider();

        Assert.Same(cache, services.GetRequiredService<IAthenaCacheInvalidator>());
    }

    [Fact]
    public void A_runner_that_is_not_the_cache_cannot_be_invalidated()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(new FakeRunner())
            .AddAthenaGateway()
            .BuildServiceProvider();

        var failure = Assert.Throws<InvalidOperationException>(() => services.GetRequiredService<IAthenaCacheInvalidator>());

        Assert.Contains("FakeRunner", failure.Message);
    }

    [Fact]
    public void The_shared_layers_bring_the_marks()
    {
        foreach (var add in new Func<IServiceCollection, IServiceCollection>[] { s => s.AddAthenaDistributedCache(), s => s.AddAthenaExecutionIndex() })
        {
            using var services = add(new ServiceCollection()
                .AddSingleton<IDistributedCache>(_results)
                .AddSingleton<IAthenaQueryRunner>(new FakeRunner())
                .AddAthenaGateway())
                .BuildServiceProvider();

            Assert.IsType<DistributedAthenaInvalidationMarks>(services.GetRequiredService<IAthenaInvalidationMarks>());
        }

        using var plain = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(new FakeRunner()).AddAthenaGateway().BuildServiceProvider();

        Assert.Null(plain.GetService<IAthenaInvalidationMarks>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task The_cache_of_the_container_leaves_its_marks_in_the_shared_layers_when_there_are_any(bool share, bool marked)
    {
        var services = new ServiceCollection()
            .AddSingleton(ResultSizeTests.Athena(scanned: 0))
            .AddSingleton<TimeProvider>(_clock)
            .AddSingleton<IDistributedCache>(_results)
            .AddAthenaGateway(o => o.CacheDuration = TimeSpan.FromMinutes(1));

        if (share)
        {
            services.AddAthenaDistributedCache();
        }

        await using var provider = services.BuildServiceProvider();

        Assert.Same(provider.GetRequiredService<IAthenaQueryRunner>(), provider.GetRequiredService<IAthenaCacheInvalidator>());
        Assert.Equal(marked, (await provider.GetRequiredService<IAthenaCacheInvalidator>().ClearAsync()).Shared);
    }

    // ---- the options

    [Theory]
    [InlineData("Timeout")]
    [InlineData("MarkLifetime")]
    [InlineData("KeyPrefix")]
    [InlineData("Null")]
    public void A_setting_that_cannot_work_is_refused(string which)
    {
        var options = new AthenaOptions();

        switch (which)
        {
            case "Timeout": options.Invalidation.Timeout = TimeSpan.Zero; break;
            case "MarkLifetime": options.Invalidation.MarkLifetime = TimeSpan.Zero; break;
            case "KeyPrefix": options.Invalidation.KeyPrefix = " "; break;
            default: options.Invalidation = null!; break;
        }

        var result = new AthenaOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("Invalidation", result.FailureMessage);
    }

    [Fact]
    public void No_limit_is_allowed_for_the_time()
    {
        var options = new AthenaOptions();
        options.Invalidation.Timeout = Timeout.InfiniteTimeSpan;

        Assert.True(new AthenaOptionsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public void The_defaults_are_valid()
    {
        var options = new AthenaOptions();

        Assert.True(new AthenaOptionsValidator().Validate(null, options).Succeeded);
        Assert.Equal(TimeSpan.FromSeconds(2), options.Invalidation.Timeout);
        Assert.Equal(TimeSpan.FromDays(1), options.Invalidation.MarkLifetime);
        Assert.Equal("athena:invalidated:", options.Invalidation.KeyPrefix);
    }

    // ---- the mutations

    [Fact]
    public async Task The_mutations_come_beside_the_mutations_of_the_application()
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(new FakeRunner())
            .AddSingleton<IAthenaCacheInvalidator>(new RecordingInvalidator())
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddMutationType<Mutation>()
            .AddFiltering()
            .AddSorting()
            .AddAthenaCacheAdmin(_ => true);
        var executor = await TestGateway.BuildAsync(builder);

        Assert.Equal(["clearAthenaCache", "invalidateAthenaTable", "ping"], executor.Schema.MutationType!.Fields.Select(f => f.Name).Where(n => n != "__typename").Order());
        Assert.Contains("pong", (await executor.ExecuteAsync("mutation { ping }")).ToJson());
    }

    [Fact]
    public async Task The_schema_has_no_mutations_without_the_call()
    {
        var executor = await CreateAdminAsync(null);

        Assert.Null(executor.Schema.MutationType);
    }

    [Fact]
    public async Task The_mutations_drop_a_table_and_everything()
    {
        var invalidator = new RecordingInvalidator();
        var executor = await CreateAdminAsync(_ => true, invalidator);

        var table = (await executor.ExecuteAsync("mutation { invalidateAthenaTable(table: \"sales.orders\") { entries shared } }")).ToJson();
        var all = (await executor.ExecuteAsync("mutation { clearAthenaCache { entries shared } }")).ToJson();

        Assert.True(!table.Contains("errors"), table);
        Assert.Contains("\"entries\": 7", table);
        Assert.Contains("\"shared\": true", table);
        Assert.DoesNotContain("errors", all);
        Assert.Contains("\"entries\": 9", all);
        Assert.Equal(["table:sales.orders", "clear"], invalidator.Calls);
    }

    [Fact]
    public async Task A_request_that_the_server_does_not_allow_gets_a_refusal_and_nothing_is_dropped()
    {
        var invalidator = new RecordingInvalidator();
        var executor = await CreateAdminAsync(_ => false, invalidator);

        var table = (await executor.ExecuteAsync("mutation { invalidateAthenaTable(table: \"orders\") { entries } }")).ToJson();
        var all = (await executor.ExecuteAsync("mutation { clearAthenaCache { entries } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.Forbidden, table);
        Assert.Contains(AthenaErrorCodes.Forbidden, all);
        Assert.Empty(invalidator.Calls);
    }

    [Fact]
    public async Task The_server_says_for_every_request_who_may_and_for_which_table()
    {
        var invalidator = new RecordingInvalidator();
        var asked = new List<(bool HasUser, string? Table)>();
        var executor = await CreateAdminAsync(
            request =>
            {
                asked.Add((request.User is not null, request.Table));

                return request.Table != "payroll";
            },
            invalidator);

        await executor.ExecuteAsync("mutation { invalidateAthenaTable(table: \"sales.orders\") { entries } }");
        var refused = (await executor.ExecuteAsync("mutation { invalidateAthenaTable(table: \"payroll\") { entries } }")).ToJson();
        await executor.ExecuteAsync("mutation { clearAthenaCache { entries } }");

        Assert.Contains(AthenaErrorCodes.Forbidden, refused);
        Assert.Equal([(false, "sales.orders"), (false, "payroll"), (false, null)], asked);
        Assert.Equal(["table:sales.orders", "clear"], invalidator.Calls);
    }

    [Fact]
    public async Task The_server_is_told_who_asks()
    {
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("role", "cache-admin")], "test"));
        var asked = new List<AthenaCacheAdminRequest>();
        var executor = await CreateAdminAsync(request =>
        {
            asked.Add(request);

            return request.User?.HasClaim("role", "cache-admin") == true;
        }, new RecordingInvalidator());

        var request = OperationRequestBuilder.New().SetDocument("mutation { clearAthenaCache { entries } }").SetGlobalState("ClaimsPrincipal", user).Build();
        var allowed = (await executor.ExecuteAsync(request)).ToJson();
        var anonymous = (await executor.ExecuteAsync("mutation { clearAthenaCache { entries } }")).ToJson();

        Assert.DoesNotContain("errors", allowed);
        Assert.Contains(AthenaErrorCodes.Forbidden, anonymous);
        Assert.Same(user, asked[0].User);
        Assert.Null(asked[1].User);
    }

    [Fact]
    public async Task A_name_that_is_not_a_table_is_a_mistake_of_the_client()
    {
        var executor = await CreateAdminAsync(_ => true, new RecordingInvalidator { Refuse = true });

        var json = (await executor.ExecuteAsync("mutation { invalidateAthenaTable(table: \"a..b\") { entries } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.InvalidValue, json);
        Assert.Contains("empty part", json);
    }

    [Fact]
    public async Task The_mutations_drop_the_cache_of_the_container()
    {
        var inner = new CountingRunner();
        var cache = new CachingAthenaQueryRunner(inner, Options.Create(_options), _clock);
        await cache.ExecuteAsync(Reading("SELECT 1", "sales.orders"));
        await cache.ExecuteAsync(Reading("SELECT 2", "sales.users"));
        var executor = await CreateAdminAsync(_ => true, runner: cache);

        var json = (await executor.ExecuteAsync("mutation { invalidateAthenaTable(table: \"orders\") { entries shared } }")).ToJson();

        Assert.Contains("\"entries\": 1", json);
        Assert.Equal(1, cache.CachedCount);
    }

    // ---- helpers

    private static AthenaStatement Reading(string sql, params string[] tables) => new AthenaStatement(sql, []) with { Tables = tables };

    private void Tick() => _clock.Now += TimeSpan.FromSeconds(1);

    private CachingAthenaQueryRunner Memory(IAthenaQueryRunner inner)
        => new(inner, Options.Create(_options), _clock, [new Recorder(_events)]);

    // An instance of the gateway: its own memory and runner, the stores are the ones all share.
    private (CountingRunner Inner, CachingAthenaQueryRunner Runner) Instance()
    {
        var inner = new CountingRunner();
        var options = Options.Create(_options);

        return (inner, new CachingAthenaQueryRunner(
            inner,
            options,
            _clock,
            [new Recorder(_events)],
            null,
            new DistributedAthenaResultStore(_results, options),
            null,
            new DistributedAthenaInvalidationMarks(_marks, options)));
    }

    // A store of the application that comes without marks.
    private CachingAthenaQueryRunner Plain(out CountingRunner inner)
    {
        inner = new CountingRunner();

        return new CachingAthenaQueryRunner(inner, Options.Create(_options), _clock, null, null, new DistributedAthenaResultStore(_results, Options.Create(_options)));
    }

    // An instance that has the index of executions and no store of rows: what it does not have it reads from the query another one ran.
    private CachingAthenaQueryRunner Indexed(out CountingRunner inner)
    {
        inner = new CountingRunner();
        var options = Options.Create(_options);

        return new CachingAthenaQueryRunner(
            inner,
            options,
            _clock,
            null,
            null,
            null,
            new DistributedAthenaExecutionIndex(_index, options),
            new DistributedAthenaInvalidationMarks(_marks, options));
    }

    private DistributedAthenaInvalidationMarks Marks() => new(_marks, Options.Create(_options));

    private async Task<IRequestExecutor> CreateAdminAsync(
        Func<AthenaCacheAdminRequest, bool>? allow,
        RecordingInvalidator? invalidator = null,
        IAthenaQueryRunner? runner = null)
    {
        var services = new ServiceCollection();

        if (invalidator is not null)
        {
            services.AddSingleton<IAthenaCacheInvalidator>(invalidator);
        }

        var builder = services
            .AddSingleton(runner ?? new FakeRunner())
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting();

        if (allow is not null)
        {
            builder.AddAthenaCacheAdmin(allow);
        }

        return await TestGateway.BuildAsync(builder);
    }

    public class Query
    {
        [UseAthenaArguments(AthenaArguments.Take)]
        public IExecutable<Order> GetOrders(HotChocolate.Resolvers.IResolverContext context) => context.AthenaQuery<Order>("sales.orders");
    }

    public class Mutation
    {
        public string Ping() => "pong";
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;
    }

    private sealed class RecordingInvalidator : IAthenaCacheInvalidator
    {
        public List<string> Calls { get; } = [];

        // The name is not a table, as the cache says it.
        public bool Refuse { get; init; }

        public Task<AthenaCacheInvalidation> InvalidateTableAsync(string table, CancellationToken cancellationToken = default)
        {
            if (Refuse)
            {
                throw new ArgumentException("The name is not a table.", nameof(table));
            }

            Calls.Add("table:" + table);

            return Task.FromResult(new AthenaCacheInvalidation(7, true));
        }

        public Task<AthenaCacheInvalidation> ClearAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add("clear");

            return Task.FromResult(new AthenaCacheInvalidation(9, true));
        }
    }

    private sealed class Recorder(List<object> events) : AthenaDiagnosticEventListener
    {
        public override void CacheInvalidated(AthenaCacheInvalidatedEvent e)
        {
            lock (events)
            {
                events.Add(e);
            }
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Counts the statements that reach Athena and answers like the runner of Athena does: with the id of the query, and the rows of it.
    private class CountingRunner : IAthenaQueryRunner, IAthenaStoredResultRunner
    {
        private static readonly AthenaResultSet s_rows = new(["id"], [["1"], ["2"]]);

        public int Calls { get; private set; }

        public int Reads { get; private set; }

        public virtual async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            int call;

            lock (this)
            {
                call = ++Calls;
            }

            await Entering(cancellationToken);

            return s_rows with { Statistics = new AthenaQueryStatistics($"q-{call}", 10, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(100), false) };
        }

        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<AthenaResultPage> ReadAsync(string queryExecutionId, string? pageToken, int maxRows, string? principal = null, CancellationToken cancellationToken = default)
        {
            lock (this)
            {
                Reads++;
            }

            return Task.FromResult(new AthenaResultPage(s_rows, null));
        }

        protected virtual Task Entering(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // Holds every query until the test lets them go.
    private sealed class GatedRunner : CountingRunner
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _entered = new(0);

        public bool Gated { get; set; } = true;

        public void Release() => _gate.TrySetResult();

        public async Task EnteredAsync()
            => Assert.True(await _entered.WaitAsync(TimeSpan.FromSeconds(30)), "The query did not reach the runner.");

        protected override async Task Entering(CancellationToken cancellationToken)
        {
            _entered.Release();

            if (Gated)
            {
                await _gate.Task.WaitAsync(cancellationToken);
            }
        }
    }
}

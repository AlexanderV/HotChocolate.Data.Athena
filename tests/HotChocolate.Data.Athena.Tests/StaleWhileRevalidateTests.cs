using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// PERF-12: an expired result is served for a while and refreshed in the background
public class StaleWhileRevalidateTests
{
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly List<object> _events = [];
    private readonly AthenaOptions _options = new() { CacheDuration = TimeSpan.FromMinutes(1) };

    // ---- what the cache serves

    [Fact]
    public async Task A_result_in_its_term_is_fresh_and_nothing_is_asked()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading());

        _clock.Now += TimeSpan.FromSeconds(59);
        var read = await runner.ExecuteAsync(Reading());

        Assert.True(read.FromCache);
        Assert.False(read.Stale);
        Assert.False(read.RefreshWanted);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task An_expired_result_is_served_while_the_window_lasts_and_a_refresh_is_asked_for()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        var first = await runner.ExecuteAsync(Reading());
        var stored = _clock.Now;

        _clock.Now += TimeSpan.FromSeconds(60);
        var read = await runner.ExecuteAsync(Reading());

        Assert.True(read.FromCache);
        Assert.True(read.Stale);
        Assert.True(read.RefreshWanted);
        Assert.Equal(stored, read.CachedAt);
        Assert.Equal(first.Columns, read.Columns);
        Assert.Equal(1, inner.Calls);
    }

    [Theory]
    [InlineData(179, true)]
    [InlineData(180, false)]
    [InlineData(600, false)]
    public async Task The_window_is_counted_from_the_end_of_the_term(int seconds, bool served)
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading());

        _clock.Now += TimeSpan.FromSeconds(seconds);
        var read = await runner.ExecuteAsync(Reading());

        Assert.Equal(served, read.FromCache);
        Assert.Equal(served ? 1 : 2, inner.Calls);
    }

    // Another result that stays longer keeps the memory from sweeping this one: the end of the window is the lookup's own.
    [Fact]
    public async Task The_window_ends_for_a_result_the_memory_still_holds()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading());
        await runner.ExecuteAsync(Reading("SELECT 2", TimeSpan.FromMinutes(10)));

        _clock.Now += TimeSpan.FromSeconds(179);

        Assert.True((await runner.ExecuteAsync(Reading())).Stale);

        _clock.Now += TimeSpan.FromSeconds(1);

        Assert.False((await runner.ExecuteAsync(Reading())).FromCache);
        Assert.Equal(3, inner.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Without_a_window_an_expired_result_is_not_served(int? seconds)
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        var statement = Reading() with { StaleWhileRevalidate = seconds is { } s ? TimeSpan.FromSeconds(s) : null };
        await runner.ExecuteAsync(statement);

        _clock.Now += TimeSpan.FromSeconds(61);

        Assert.False((await runner.ExecuteAsync(statement)).FromCache);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task The_caller_decides_how_long_the_window_is_not_the_one_that_stored_the_result()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading(window: TimeSpan.FromMinutes(10)));
        _clock.Now += TimeSpan.FromSeconds(90);

        Assert.False((await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []))).FromCache);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task Only_one_caller_is_asked_to_refresh_until_the_time_to_ask_again_has_passed()
    {
        var runner = Runner(new CountingRunner());
        await runner.ExecuteAsync(Reading());
        _clock.Now += TimeSpan.FromSeconds(61);

        Assert.True((await runner.ExecuteAsync(Reading())).RefreshWanted);
        Assert.False((await runner.ExecuteAsync(Reading())).RefreshWanted);

        _clock.Now += TimeSpan.FromSeconds(29);

        Assert.False((await runner.ExecuteAsync(Reading())).RefreshWanted);

        _clock.Now += TimeSpan.FromSeconds(1);

        var again = await runner.ExecuteAsync(Reading());

        Assert.True(again.RefreshWanted);
        Assert.True(again.Stale);
    }

    [Fact]
    public async Task The_time_to_ask_again_is_the_one_of_the_options()
    {
        _options.RevalidationRetryAfter = TimeSpan.FromSeconds(5);
        var runner = Runner(new CountingRunner());
        await runner.ExecuteAsync(Reading());
        _clock.Now += TimeSpan.FromSeconds(61);
        await runner.ExecuteAsync(Reading());

        _clock.Now += TimeSpan.FromSeconds(5);

        Assert.True((await runner.ExecuteAsync(Reading())).RefreshWanted);
    }

    // ---- the refresh

    [Fact]
    public async Task A_statement_that_revalidates_runs_and_the_next_reader_finds_a_fresh_result()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading());
        _clock.Now += TimeSpan.FromSeconds(61);
        var stale = await runner.ExecuteAsync(Reading());

        var refreshed = await runner.ExecuteAsync(Reading() with { Revalidating = true });
        var read = await runner.ExecuteAsync(Reading());

        Assert.True(stale.RefreshWanted);
        Assert.False(refreshed.FromCache);
        Assert.Equal(2, inner.Calls);
        Assert.True(read.FromCache);
        Assert.False(read.Stale);
        Assert.False(read.RefreshWanted);
        Assert.Equal(_clock.Now, read.CachedAt);
        Assert.Equal("q-2", read.Statistics?.QueryExecutionId);
    }

    [Fact]
    public async Task While_the_refresh_runs_the_callers_still_get_the_expired_result_and_ask_for_nothing()
    {
        var inner = new GatedRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading());
        _clock.Now += TimeSpan.FromSeconds(61);
        inner.Gated = true;

        var refresh = runner.ExecuteAsync(Reading() with { Revalidating = true });
        await inner.EnteredAsync();

        var read = await runner.ExecuteAsync(Reading());

        Assert.True(read.FromCache);
        Assert.True(read.Stale);
        Assert.False(read.RefreshWanted);

        inner.Release();
        await refresh;

        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_refresh_does_not_read_the_cache_even_when_the_result_is_fresh()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading());

        var refreshed = await runner.ExecuteAsync(Reading() with { Revalidating = true });

        Assert.False(refreshed.FromCache);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_refresh_that_fails_leaves_the_expired_result_and_is_asked_for_again_later()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading());
        _clock.Now += TimeSpan.FromSeconds(61);
        Assert.True((await runner.ExecuteAsync(Reading())).RefreshWanted);
        inner.Failure = new GraphQLException(ErrorBuilder.New().SetMessage("Athena is down").SetCode(AthenaErrorCodes.ServiceError).Build());

        await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync(Reading() with { Revalidating = true }));

        var read = await runner.ExecuteAsync(Reading());

        Assert.True(read.Stale);
        Assert.False(read.RefreshWanted);

        _clock.Now += TimeSpan.FromSeconds(30);

        Assert.True((await runner.ExecuteAsync(Reading())).RefreshWanted);
    }

    [Fact]
    public async Task The_listeners_hear_how_the_refresh_ended_and_which_results_were_expired()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading());
        _clock.Now += TimeSpan.FromSeconds(61);
        await runner.ExecuteAsync(Reading());
        await runner.ExecuteAsync(Reading() with { Revalidating = true });
        inner.Failure = new GraphQLException(ErrorBuilder.New().SetMessage("Athena is down").SetCode(AthenaErrorCodes.ServiceError).Build());
        await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync(Reading("SELECT 2") with { Revalidating = true }));
        inner.Failure = new InvalidOperationException("broken");
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.ExecuteAsync(Reading("SELECT 3") with { Revalidating = true }));

        Assert.Equal([true, false, false], _events.OfType<AthenaCacheRevalidatedEvent>().Select(e => e.Succeeded));
        Assert.Equal([null, AthenaErrorCodes.ServiceError, null], _events.OfType<AthenaCacheRevalidatedEvent>().Select(e => e.ErrorCode));
        Assert.Equal([true], _events.OfType<AthenaCacheHitEvent>().Select(e => e.Stale));
    }

    [Fact]
    public async Task A_refresh_that_is_cancelled_is_no_failure_to_tell_of()
    {
        var inner = new GatedRunner();
        var runner = Runner(inner);
        inner.Gated = true;
        using var cancel = new CancellationTokenSource();
        var refresh = runner.ExecuteAsync(Reading() with { Revalidating = true }, cancel.Token);
        await inner.EnteredAsync();

        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        Assert.Empty(_events.OfType<AthenaCacheRevalidatedEvent>());
    }

    // ---- what is kept

    [Fact]
    public async Task An_expired_result_is_kept_for_its_window_and_not_longer()
    {
        var runner = Runner(new CountingRunner());
        await runner.ExecuteAsync(Reading());

        _clock.Now += TimeSpan.FromSeconds(150);
        await runner.ExecuteAsync(Reading("SELECT 2"));

        Assert.Equal(2, runner.CachedCount);

        _clock.Now += TimeSpan.FromSeconds(40);
        await runner.ExecuteAsync(Reading("SELECT 3"));

        // The first one is older than the term and the window now; the second one is still in its term.
        Assert.Equal(2, runner.CachedCount);
    }

    [Fact]
    public async Task A_result_that_cannot_change_is_never_expired()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        var snapshot = Reading() with { Immutable = true };
        await runner.ExecuteAsync(snapshot);
        _clock.Now += TimeSpan.FromDays(10);

        var read = await runner.ExecuteAsync(snapshot);

        Assert.True(read.FromCache);
        Assert.False(read.Stale);
        Assert.False(read.RefreshWanted);
    }

    [Fact]
    public async Task A_reader_that_does_not_cache_gets_no_expired_result()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading());
        _clock.Now += TimeSpan.FromSeconds(61);

        var read = await runner.ExecuteAsync(Reading() with { CacheDuration = TimeSpan.Zero });

        Assert.False(read.FromCache);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_reader_that_does_not_ask_for_a_result_that_cannot_change_gets_it_expired_not_as_it_is()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading() with { Immutable = true });
        _clock.Now += TimeSpan.FromSeconds(61);

        var read = await runner.ExecuteAsync(Reading());

        Assert.False(read.FromCache);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task An_invalidation_takes_the_expired_result_away_too()
    {
        var inner = new CountingRunner();
        var runner = Runner(inner);
        await runner.ExecuteAsync(Reading() with { Tables = ["sales.orders"] });
        _clock.Now += TimeSpan.FromSeconds(61);

        await runner.InvalidateTableAsync("orders");
        _clock.Now += TimeSpan.FromSeconds(1);

        Assert.False((await runner.ExecuteAsync(Reading() with { Tables = ["sales.orders"] })).FromCache);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_refresh_that_began_before_an_invalidation_does_not_replace_the_result()
    {
        var inner = new GatedRunner();
        var runner = Runner(inner);
        var statement = Reading() with { Tables = ["sales.orders"] };
        await runner.ExecuteAsync(statement);
        _clock.Now += TimeSpan.FromSeconds(61);
        inner.Gated = true;

        var refresh = runner.ExecuteAsync(statement with { Revalidating = true });
        await inner.EnteredAsync();
        _clock.Now += TimeSpan.FromSeconds(1);
        await runner.InvalidateTableAsync("orders");
        inner.Release();
        await refresh;

        Assert.Equal(0, runner.CachedCount);
    }

    // ---- the window of the statement

    [Theory]
    // the window of the server: 2 minutes after a term of 1
    [InlineData(null, 120)]
    [InlineData(600, 120)]
    // the client accepts at the most this long: the term and the window together are cut
    [InlineData(150, 90)]
    [InlineData(90, 30)]
    // no window is left
    [InlineData(60, null)]
    [InlineData(30, null)]
    [InlineData(0, null)]
    public async Task The_age_the_client_accepts_cuts_the_window(int? maxAge, int? expectedSeconds)
    {
        var runner = new FakeRunner();
        var field = maxAge is { } age ? $"stale(maxAge: {age})" : "stale";

        await ExecuteAsync(runner, $"{{ {field} {{ id }} }}", o => o.StaleWhileRevalidate = TimeSpan.FromMinutes(2));

        Assert.Equal(expectedSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null, runner.LastStatement!.StaleWhileRevalidate);
    }

    [Theory]
    [InlineData("query @athena(maxAge: 90) { stale { id } }", 30)]
    [InlineData("query @athena(maxAge: 30) { stale { id } }", null)]
    [InlineData("query @athena(maxAge: 600) { stale { id } }", 120)]
    // both narrow, the shorter one cuts
    [InlineData("query @athena(maxAge: 150) { stale(maxAge: 90) { id } }", 30)]
    [InlineData("query @athena(maxAge: 90) { stale(maxAge: 150) { id } }", 30)]
    public async Task The_age_of_the_request_cuts_the_window_as_well(string query, int? expectedSeconds)
    {
        var runner = new FakeRunner();

        await ExecuteAsync(runner, query, o => o.StaleWhileRevalidate = TimeSpan.FromMinutes(2), b => b.AddAthenaDirective());

        Assert.Equal(expectedSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null, runner.LastStatement!.StaleWhileRevalidate);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Without_the_window_in_the_options_the_statement_has_none(int? seconds)
    {
        var runner = new FakeRunner();

        await ExecuteAsync(runner, "{ stale { id } }", o => o.StaleWhileRevalidate = seconds is { } s ? TimeSpan.FromSeconds(s) : null);

        Assert.Null(runner.LastStatement!.StaleWhileRevalidate);
    }

    [Fact]
    public async Task Without_a_cache_term_there_is_no_window()
    {
        var runner = new FakeRunner();

        await ExecuteAsync(runner, "{ stale { id } }", o =>
        {
            o.CacheDuration = null;
            o.StaleWhileRevalidate = TimeSpan.FromMinutes(2);
        });

        Assert.Null(runner.LastStatement!.StaleWhileRevalidate);
    }

    // The window comes with the other settings of a layer: a layer that says nothing of it does not take it away.
    [Fact]
    public async Task A_layer_that_says_nothing_of_the_window_leaves_it()
    {
        var runner = new FakeRunner();

        await ExecuteAsync(runner, "{ stale { id } }", o =>
        {
            o.StaleWhileRevalidate = TimeSpan.FromMinutes(5);
            o.Fields["Query.stale"] = new AthenaSettings { CacheDuration = TimeSpan.FromSeconds(30) };
        });

        Assert.Equal(TimeSpan.FromSeconds(30), runner.LastStatement!.CacheDuration);
        Assert.Equal(TimeSpan.FromMinutes(5), runner.LastStatement.StaleWhileRevalidate);
    }

    [Theory]
    // the window after a term of 60 s
    [InlineData(120, 60, null, 120)]
    [InlineData(120, 60, 600, 120)]
    [InlineData(120, 60, 150, 90)]
    [InlineData(120, 60, 180, 120)]
    [InlineData(120, 60, 61, 1)]
    // nothing is left of it
    [InlineData(120, 60, 60, null)]
    [InlineData(120, 60, 30, null)]
    [InlineData(120, 60, 0, null)]
    // off
    [InlineData(0, 60, null, null)]
    [InlineData(-5, 60, null, null)]
    [InlineData(null, 60, null, null)]
    // no term to follow
    [InlineData(120, 0, null, null)]
    [InlineData(120, -1, null, null)]
    [InlineData(120, null, null, null)]
    public void The_window_is_what_the_total_age_leaves_after_the_term(int? stale, int? cache, int? bound, int? expected)
    {
        static TimeSpan? Seconds(int? value) => value is { } s ? TimeSpan.FromSeconds(s) : null;

        Assert.Equal(Seconds(expected), AthenaMaxAge.Stale(Seconds(stale), Seconds(cache), Seconds(bound)));
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(10, null, 10)]
    [InlineData(null, 10, 10)]
    [InlineData(10, 20, 10)]
    [InlineData(20, 10, 10)]
    public void The_shortest_age_is_the_one_that_was_asked_for(int? first, int? second, int? expected)
    {
        static TimeSpan? Seconds(int? value) => value is { } s ? TimeSpan.FromSeconds(s) : null;

        Assert.Equal(Seconds(expected), AthenaMaxAge.Shortest(Seconds(first), Seconds(second)));
    }

    [Fact]
    public async Task A_statement_that_calls_now_has_no_window()
    {
        var runner = new FakeRunner();

        await ExecuteAsync(runner, "{ changing { id seen } }", o => o.StaleWhileRevalidate = TimeSpan.FromMinutes(2));

        Assert.Null(runner.LastStatement!.StaleWhileRevalidate);
        Assert.Equal(TimeSpan.Zero, runner.LastStatement.CacheDuration);
    }

    [Fact]
    public async Task The_server_can_set_the_window_for_an_entity_or_a_field()
    {
        var runner = new FakeRunner();

        await ExecuteAsync(runner, "{ stale { id } }", o => o.Fields["Query.stale"] = new AthenaSettings { StaleWhileRevalidate = TimeSpan.FromSeconds(7) });
        Assert.Equal(TimeSpan.FromSeconds(7), runner.LastStatement!.StaleWhileRevalidate);

        await ExecuteAsync(runner, "{ attributed { id } }", o => o.StaleWhileRevalidate = TimeSpan.FromMinutes(5));
        Assert.Equal(TimeSpan.FromSeconds(20), runner.LastStatement!.StaleWhileRevalidate);

        await ExecuteAsync(runner, "{ stale { id } }", o =>
        {
            o.StaleWhileRevalidate = TimeSpan.FromMinutes(5);
            o.Fields["Query.stale"] = new AthenaSettings { StaleWhileRevalidate = TimeSpan.Zero };
        });
        Assert.Null(runner.LastStatement!.StaleWhileRevalidate);
    }

    [Fact]
    public void The_attribute_takes_seconds()
    {
        var attribute = new AthenaSettingsAttribute { StaleSeconds = 45 };
        var settings = new AthenaOptions();
        attribute.Settings.ApplyTo(settings);

        Assert.Equal(TimeSpan.FromSeconds(45), attribute.Settings.StaleWhileRevalidate);
        Assert.Equal(TimeSpan.FromSeconds(45), settings.StaleWhileRevalidate);
        Assert.Equal(45, attribute.StaleSeconds);
    }

    // ---- the whole way

    [Fact]
    public async Task A_request_gets_the_expired_rows_at_once_and_the_next_one_the_fresh_rows()
    {
        var version = "old";
        var inner = new CountingRunner { Rows = () => [[version]] };
        var refreshed = new TaskCompletionSource<AthenaCacheRevalidatedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = Runner(inner, refreshed);
        var entries = new List<AthenaAuditEntry>();
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            cache,
            o =>
            {
                o.CacheDuration = TimeSpan.FromMinutes(1);
                o.StaleWhileRevalidate = TimeSpan.FromMinutes(2);
                o.IncludeStatisticsInExtensions = true;
            },
            b =>
            {
                b.AddAthenaStatistics();
                b.Services.AddAthenaAudit((entry, _) =>
                {
                    lock (entries)
                    {
                        entries.Add(entry);
                    }

                    return ValueTask.CompletedTask;
                });
            });

        var first = (await executor.ExecuteAsync("{ stale { id } }")).ToJson();

        Assert.Contains("old", first);
        Assert.DoesNotContain("\"stale\": true", first);

        version = "new";
        _clock.Now += TimeSpan.FromSeconds(90);

        var served = (await executor.ExecuteAsync("{ stale { id } }")).ToJson();

        Assert.Contains("old", served);
        Assert.Contains("\"source\": \"cache\"", served);
        Assert.Contains("\"stale\": true", served);

        var told = await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(told.Succeeded);
        Assert.Equal(2, inner.Calls);

        var fresh = (await executor.ExecuteAsync("{ stale { id } }")).ToJson();

        Assert.Contains("new", fresh);
        Assert.Contains("\"source\": \"cache\"", fresh);
        Assert.DoesNotContain("\"stale\": true", fresh);
        Assert.Equal(2, inner.Calls);

        // The refresh is a statement of the request that got the expired result: it has an entry of its own.
        for (var i = 0; i < 3000 && entries.Count < 4; i++)
        {
            await Task.Delay(10);
        }

        lock (entries)
        {
            Assert.Equal(4, entries.Count);
            Assert.Equal(1, entries.Count(e => e.Revalidation));
            Assert.Equal(2, entries.Count(e => e.FromCache));
            Assert.False(entries.Single(e => e.Revalidation).FromCache);
        }
    }

    [Fact]
    public async Task The_refresh_has_a_key_of_its_own_or_Athena_would_hand_back_the_query_that_gave_the_expired_rows()
    {
        var inner = new CountingRunner();
        var refreshed = new TaskCompletionSource<AthenaCacheRevalidatedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = Runner(inner, refreshed);
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            cache,
            o =>
            {
                o.CacheDuration = TimeSpan.FromMinutes(1);
                o.StaleWhileRevalidate = TimeSpan.FromMinutes(2);
                o.ResultReuseMaxAge = TimeSpan.FromMinutes(10);
            },
            b => b.Services.AddAthenaIdempotencyKey(_ => "k-1"));

        await executor.ExecuteAsync("{ stale { id } }");
        _clock.Now += TimeSpan.FromSeconds(90);
        await executor.ExecuteAsync("{ stale { id } }");
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(2, inner.Statements.Count);
        Assert.False(inner.Statements[0].Revalidating);
        Assert.True(inner.Statements[1].Revalidating);
        Assert.NotNull(inner.Statements[0].IdempotencyKey);
        Assert.Equal(inner.Statements[0].IdempotencyKey + "\nrefresh", inner.Statements[1].IdempotencyKey);

        // Athena may still hand back a result it has: the refresh is the statement of the request as it was.
        Assert.Equal(TimeSpan.FromMinutes(10), inner.Statements[1].ResultReuseMaxAge);
        Assert.Equal(inner.Statements[0].Sql, inner.Statements[1].Sql);
        Assert.Equal(inner.Statements[0].CacheDuration, inner.Statements[1].CacheDuration);
    }

    [Fact]
    public async Task A_request_without_a_key_refreshes_without_one()
    {
        var inner = new CountingRunner();
        var refreshed = new TaskCompletionSource<AthenaCacheRevalidatedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = Runner(inner, refreshed);
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            cache,
            o =>
            {
                o.CacheDuration = TimeSpan.FromMinutes(1);
                o.StaleWhileRevalidate = TimeSpan.FromMinutes(2);
            });

        await executor.ExecuteAsync("{ stale { id } }");
        _clock.Now += TimeSpan.FromSeconds(90);
        await executor.ExecuteAsync("{ stale { id } }");
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.All(inner.Statements, s => Assert.Null(s.IdempotencyKey));
    }

    // The refresh is a statement of the request that was served the expired result.
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task The_refresh_counts_in_the_queries_of_the_request(int limit, bool runs)
    {
        var inner = new CountingRunner();
        var cache = Runner(inner);
        var entries = new List<AthenaAuditEntry>();
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            cache,
            o =>
            {
                o.CacheDuration = TimeSpan.FromMinutes(1);
                o.StaleWhileRevalidate = TimeSpan.FromMinutes(2);
                o.MaxQueriesPerRequest = limit;
            },
            b => b.Services.AddAthenaAudit((entry, _) =>
            {
                lock (entries)
                {
                    entries.Add(entry);
                }

                return ValueTask.CompletedTask;
            }));

        await executor.ExecuteAsync("{ stale { id } }");
        _clock.Now += TimeSpan.FromSeconds(90);
        var served = (await executor.ExecuteAsync("{ stale { id } }")).ToJson();

        AthenaAuditEntry refresh = await EntryAsync(entries, e => e.Revalidation);

        Assert.DoesNotContain("errors", served);
        Assert.Equal(runs ? AthenaAuditOutcome.Succeeded : AthenaAuditOutcome.Refused, refresh.Outcome);
        Assert.Equal(runs ? null : AthenaErrorCodes.QueryLimitExceeded, refresh.ErrorCode);
        Assert.Equal(runs ? 2 : 1, inner.Calls);
    }

    private static async Task<AthenaAuditEntry> EntryAsync(List<AthenaAuditEntry> entries, Func<AthenaAuditEntry, bool> match)
    {
        for (var i = 0; i < 3000; i++)
        {
            lock (entries)
            {
                if (entries.FirstOrDefault(match) is { } found)
                {
                    return found;
                }
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("The audit entry did not come.");
    }

    // ---- the options

    [Theory]
    [InlineData("StaleWhileRevalidate")]
    [InlineData("RevalidationRetryAfter")]
    [InlineData("LayerStale")]
    public void A_setting_that_cannot_work_is_refused(string which)
    {
        var options = new AthenaOptions();

        switch (which)
        {
            case "StaleWhileRevalidate": options.StaleWhileRevalidate = TimeSpan.FromSeconds(-1); break;
            case "RevalidationRetryAfter": options.RevalidationRetryAfter = TimeSpan.Zero; break;
            default: options.Fields["Query.x"] = new AthenaSettings { StaleWhileRevalidate = TimeSpan.FromSeconds(-1) }; break;
        }

        var result = new AthenaOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(which == "LayerStale" ? "StaleWhileRevalidate" : which, result.FailureMessage);
    }

    [Fact]
    public void The_defaults_are_valid_and_the_window_is_off()
    {
        var options = new AthenaOptions();

        Assert.True(new AthenaOptionsValidator().Validate(null, options).Succeeded);
        Assert.Null(options.StaleWhileRevalidate);
        Assert.Equal(TimeSpan.FromSeconds(30), options.RevalidationRetryAfter);
    }

    // ---- helpers

    private readonly List<IAthenaDiagnosticEventListener> _listeners = [];

    private static AthenaStatement Reading(string sql = "SELECT 1", TimeSpan? window = null)
        => new(sql, []) { StaleWhileRevalidate = window ?? TimeSpan.FromMinutes(2) };

    private CachingAthenaQueryRunner Runner(IAthenaQueryRunner inner, TaskCompletionSource<AthenaCacheRevalidatedEvent>? revalidated = null)
    {
        _listeners.Add(new Recorder(_events, revalidated));

        return new CachingAthenaQueryRunner(inner, Options.Create(_options), _clock, _listeners);
    }

    private static async Task ExecuteAsync(FakeRunner runner, string query, Action<AthenaOptions> configure, Action<IRequestExecutorBuilder>? schema = null)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            runner,
            o =>
            {
                o.CacheDuration = TimeSpan.FromMinutes(1);
                configure(o);
            },
            schema);

        var json = (await executor.ExecuteAsync(query)).ToJson();

        Assert.DoesNotContain("errors", json);
    }

    public class Query
    {
        [UseAthenaArguments(AthenaArguments.MaxAge)]
        public IExecutable<Order> GetStale(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [AthenaSettings(StaleSeconds = 20)]
        public IExecutable<Order> GetAttributed(IResolverContext context) => context.AthenaQuery<Order>("orders");

        public IExecutable<Moving> GetChanging(IResolverContext context) => context.AthenaQuery<Moving>("moving");
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;
    }

    public class Moving
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("now()")]
        public DateTimeOffset? Seen { get; set; }
    }

    private sealed class Recorder(List<object> events, TaskCompletionSource<AthenaCacheRevalidatedEvent>? revalidated) : AthenaDiagnosticEventListener
    {
        public override void CacheHit(AthenaCacheHitEvent e)
        {
            lock (events)
            {
                events.Add(e);
            }
        }

        public override void CacheRevalidated(AthenaCacheRevalidatedEvent e)
        {
            lock (events)
            {
                events.Add(e);
            }

            revalidated?.TrySetResult(e);
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private class CountingRunner : IAthenaQueryRunner
    {
        public Func<IReadOnlyList<IReadOnlyList<string?>>> Rows { get; init; } = () => [["1"]];

        public Exception? Failure { get; set; }

        public int Calls { get; private set; }

        public List<AthenaStatement> Statements { get; } = [];

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            int call;

            lock (this)
            {
                call = ++Calls;
                Statements.Add(statement);
            }

            await Entering(cancellationToken);

            if (Failure is { } failure)
            {
                throw failure;
            }

            return new AthenaResultSet(["id"], Rows(), new AthenaQueryStatistics($"q-{call}", 10, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(100), false));
        }

        protected virtual Task Entering(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // Holds the queries after the first until the test lets them go.
    private sealed class GatedRunner : CountingRunner
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _entered = new(0);

        public bool Gated { get; set; }

        public void Release() => _gate.TrySetResult();

        public async Task EnteredAsync()
            => Assert.True(await _entered.WaitAsync(TimeSpan.FromSeconds(30)), "The query did not reach the runner.");

        protected override async Task Entering(CancellationToken cancellationToken)
        {
            if (!Gated)
            {
                return;
            }

            _entered.Release();
            await _gate.Task.WaitAsync(cancellationToken);
        }
    }
}

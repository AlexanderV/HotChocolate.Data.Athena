using System.Security.Claims;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Language;
using HotChocolate.PersistedOperations;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// PERF-13: the cache of the gateway has the results of given operations before a client asks
public class CacheWarmupTests
{
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly Tenant _tenant = new() { Value = "acme" };
    private readonly CountingRunner _inner = new();
    private readonly Events _events = new();
    private readonly List<AthenaAuditEntry> _entries = [];
    private readonly Seen _seen = new();

    // ---- what a run puts in the cache

    [Fact]
    public async Task A_client_finds_the_result_the_warmer_ran()
    {
        var app = await AppAsync(w => w.Add("{ warm { id } }"));

        var results = await app.Warmer.WarmAsync();
        var client = (await app.Executor.ExecuteAsync("{ warm { id } }")).ToJson();

        Assert.True(Assert.Single(results).Succeeded);
        Assert.Equal(1, _inner.Calls);
        Assert.Contains("\"id\": \"row-1\"", client);
    }

    [Fact]
    public async Task A_run_keeps_what_the_cache_has_and_a_refresh_replaces_it()
    {
        var app = await AppAsync(w => w.Add("{ warm { id } }"));
        await app.Warmer.WarmAsync();

        await app.Warmer.WarmAsync();
        Assert.Equal(1, _inner.Calls);

        _inner.Version = "new";
        var refreshed = await app.Warmer.WarmAsync(refresh: true);
        var client = (await app.Executor.ExecuteAsync("{ warm { id } }")).ToJson();

        Assert.True(Assert.Single(refreshed).Refresh);
        Assert.Equal(2, _inner.Calls);
        Assert.Contains("\"id\": \"new-2\"", client);
        Assert.Equal(2, _inner.Calls);
    }

    [Fact]
    public async Task A_refresh_replaces_the_result_even_when_it_is_fresh_and_the_cache_is_not_asked()
    {
        var app = await AppAsync(w => w.Add("{ warm { id } }"));

        await app.Warmer.WarmAsync(refresh: true);
        await app.Warmer.WarmAsync(refresh: true);

        Assert.Equal(2, _inner.Calls);
        Assert.All(_inner.Statements, s => Assert.True(s.Revalidating));
    }

    [Fact]
    public async Task A_client_request_never_reads_or_replaces_in_the_way_of_the_warmer()
    {
        var app = await AppAsync(w => w.Add("{ warm { id } }"));

        await app.Executor.ExecuteAsync("{ warm { id } }");
        await app.Executor.ExecuteAsync("{ other { id } }");

        Assert.All(_inner.Statements, s => Assert.False(s.Revalidating));
    }

    [Fact]
    public async Task The_variables_and_the_name_of_the_operation_reach_the_request()
    {
        var app = await AppAsync(w =>
        {
            w.Add("query First($id: String) { warm(id: $id) { id } } query Second { other { id } }", op =>
            {
                op.OperationName = "First";
                op.Variables = new Dictionary<string, object?> { ["id"] = "x-1" };
            });
        });

        await app.Warmer.WarmAsync();

        Assert.Equal(1, _inner.Calls);
        Assert.True(_inner.Statements[0].Parameters.Any(p => p.Contains("x-1")) || _inner.Statements[0].Sql.Contains("x-1"));
    }

    [Fact]
    public async Task A_persisted_operation_is_run_by_its_id()
    {
        var app = await AppAsync(
            w => w.AddPersisted("abc123"),
            schema: b =>
            {
                b.UsePersistedOperationPipeline();
                b.ConfigureSchemaServices(services => services.AddSingleton<IOperationDocumentStorage>(new Storage("abc123", "{ warm { id } }")));
            });

        var results = await app.Warmer.WarmAsync();
        var client = (await app.Executor.ExecuteAsync("{ warm { id } }")).ToJson();

        Assert.Equal("abc123", Assert.Single(results).Operation);
        Assert.True(results[0].Succeeded);
        Assert.Equal(1, _inner.Calls);
        Assert.Contains("row-1", client);
    }

    [Fact]
    public async Task A_persisted_operation_the_store_does_not_know_fails_and_the_others_run()
    {
        var app = await AppAsync(
            w =>
            {
                w.AddPersisted("missing");
                w.Add("{ warm { id } }");
            },
            schema: b =>
            {
                b.UsePersistedOperationPipeline();
                b.ConfigureSchemaServices(services => services.AddSingleton<IOperationDocumentStorage>(new Storage("abc123", "{ warm { id } }")));
            });

        var results = await app.Warmer.WarmAsync();

        Assert.Equal([false, true], results.Select(r => r.Succeeded));
        Assert.Equal(1, _inner.Calls);
    }

    // ---- what a run reports

    [Fact]
    public async Task A_result_has_the_name_of_the_operation()
    {
        var app = await AppAsync(w =>
        {
            w.Add("{ warm { id } }", op => op.Name = "countries");
            w.Add("query Orders { other { id } }", op => op.OperationName = "Orders");
            w.Add("{ warm(id: \"a\") { id } }");
        });

        var results = await app.Warmer.WarmAsync();

        Assert.Equal(["countries", "Orders", "#3"], results.Select(r => r.Operation));
        Assert.All(results, r => Assert.True(r.Succeeded));
        Assert.All(results, r => Assert.False(r.Refresh));
        Assert.All(results, r => Assert.Null(r.ErrorCode));
        Assert.All(results, r => Assert.True(r.Duration >= TimeSpan.Zero));
    }

    [Fact]
    public async Task The_name_is_the_one_given_before_the_name_of_the_operation()
    {
        var app = await AppAsync(w => w.Add("query Orders { warm { id } }", op =>
        {
            op.Name = "orders-by-day";
            op.OperationName = "Orders";
        }));

        var results = await app.Warmer.WarmAsync();

        Assert.Equal("orders-by-day", Assert.Single(results).Operation);
    }

    [Fact]
    public async Task The_code_is_the_one_of_the_first_error()
    {
        var app = await AppAsync(w => w.Add("{ two }"));

        var results = await app.Warmer.WarmAsync();

        Assert.False(Assert.Single(results).Succeeded);
        Assert.Equal("FIRST", results[0].ErrorCode);
    }

    [Fact]
    public async Task An_operation_that_cannot_even_be_set_up_fails_and_the_others_run()
    {
        var app = await AppAsync(w =>
        {
            w.Add("{ other { id } }", op => op.Configure = (_, _) => throw new InvalidOperationException("no way"));
            w.Add("{ warm { id } }");
        });

        var results = await app.Warmer.WarmAsync();

        Assert.Equal([false, true], results.Select(r => r.Succeeded));
        Assert.Null(results[0].ErrorCode);
        Assert.Equal(1, _inner.Calls);
        Assert.Equal([false, true], _events.Warmed.Select(e => e.Succeeded));
    }

    [Fact]
    public async Task A_failing_operation_does_not_stop_the_others_and_says_why()
    {
        _inner.Fail = statement => statement.Sql.Contains("others")
            ? new GraphQLException(ErrorBuilder.New().SetMessage("Athena is down").SetCode(AthenaErrorCodes.ServiceError).Build())
            : null;
        var app = await AppAsync(w =>
        {
            w.Add("{ other { id } }", op => op.Name = "broken");
            w.Add("{ nothing { id } }", op => op.Name = "invalid");
            w.Add("{ warm { id } }", op => op.Name = "fine");
        });

        var results = await app.Warmer.WarmAsync();

        Assert.Equal(["broken", "invalid", "fine"], results.Select(r => r.Operation));
        Assert.Equal([false, false, true], results.Select(r => r.Succeeded));
        Assert.Equal(AthenaErrorCodes.ServiceError, results[0].ErrorCode);
        Assert.Null(results[2].ErrorCode);
    }

    [Fact]
    public async Task The_listeners_hear_every_run()
    {
        _inner.Fail = statement => statement.Sql.Contains("others")
            ? new GraphQLException(ErrorBuilder.New().SetMessage("Athena is down").SetCode(AthenaErrorCodes.ServiceError).Build())
            : null;
        var app = await AppAsync(w =>
        {
            w.Add("{ warm { id } }", op => op.Name = "fine");
            w.Add("{ other { id } }", op => op.Name = "broken");
        });

        await app.Warmer.WarmAsync();
        await app.Warmer.WarmAsync(refresh: true);

        var told = _events.Warmed;

        Assert.Equal(["fine", "broken", "fine", "broken"], told.Select(e => e.Operation));
        Assert.Equal([false, false, true, true], told.Select(e => e.Refresh));
        Assert.Equal([true, false, true, false], told.Select(e => e.Succeeded));
        Assert.Equal([null, AthenaErrorCodes.ServiceError, null, AthenaErrorCodes.ServiceError], told.Select(e => e.ErrorCode));
    }

    [Fact]
    public async Task The_operations_run_for_every_identity_in_turn()
    {
        var app = await AppAsync(w => w.Add("{ warm { id } }", op => op.As("acme").As("globex")));

        var results = await app.Warmer.WarmAsync();

        Assert.Equal(["acme", "globex"], results.Select(r => r.Identity!.Principal));
        Assert.Equal(["acme", "globex"], _inner.Statements.Select(s => s.Principal));
    }

    // ---- who a result is for

    [Fact]
    public async Task What_is_warmed_for_a_principal_is_read_by_that_principal_only()
    {
        var app = await AppAsync(w => w.Add("{ warm { id } }", op => op.As("acme").As("globex")));
        await app.Warmer.WarmAsync();

        _tenant.Value = "acme";
        await app.Executor.ExecuteAsync("{ warm { id } }");
        _tenant.Value = "globex";
        await app.Executor.ExecuteAsync("{ warm { id } }");

        Assert.Equal(2, _inner.Calls);

        _tenant.Value = "initech";
        await app.Executor.ExecuteAsync("{ warm { id } }");

        Assert.Equal(3, _inner.Calls);
        Assert.Equal("initech", _inner.Statements[^1].Principal);
    }

    [Fact]
    public async Task Without_an_identity_the_provider_names_the_principal_as_for_any_request()
    {
        _tenant.Value = "acme";
        var app = await AppAsync(w => w.Add("{ warm { id } }"));

        await app.Warmer.WarmAsync();
        await app.Executor.ExecuteAsync("{ warm { id } }");

        Assert.Equal("acme", Assert.Single(_inner.Statements).Principal);
        Assert.Equal(1, _inner.Calls);
    }

    [Fact]
    public async Task An_identity_without_a_principal_leaves_it_to_the_provider()
    {
        _tenant.Value = "acme";
        var app = await AppAsync(w => w.Add("{ warm { id } }", op => op.As(null)));

        await app.Warmer.WarmAsync();

        Assert.Equal("acme", Assert.Single(_inner.Statements).Principal);
    }

    [Fact]
    public async Task A_request_that_is_not_the_warmers_cannot_name_its_principal()
    {
        _tenant.Value = "acme";
        var app = await AppAsync(w => w.Add("{ warm { id } }"));

        await app.Executor.ExecuteAsync(OperationRequestBuilder.New()
            .SetDocument("{ warm { id } }")
            .SetGlobalState(AthenaCacheWarmup.PrincipalKey, "globex")
            .Build());

        Assert.Equal("acme", Assert.Single(_inner.Statements).Principal);
    }

    // A DataLoader reads its statements through the factory: the field that asks for it never creates a query by itself.
    [Fact]
    public async Task A_statement_of_the_factory_is_the_warmers_too()
    {
        var app = await AppAsync(w => w.Add("{ viaFactory }", op => op.As("globex")), audit: true);

        await app.Warmer.WarmAsync();
        await app.Warmer.WarmAsync(refresh: true);

        Assert.Equal(["globex", "globex"], _inner.Statements.Select(s => s.Principal));
        Assert.Equal([false, true], _inner.Statements.Select(s => s.Revalidating));
        lock (_entries)
        {
            Assert.Equal([true, true], _entries.Select(e => e.Warmup));
        }
    }

    [Fact]
    public async Task The_user_is_the_user_of_the_request()
    {
        var app = await AppAsync(w => w.Add(
            "{ who }",
            op => op.As("acme", new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ann")], "test")))));

        var results = await app.Warmer.WarmAsync();

        Assert.True(Assert.Single(results).Succeeded);
        Assert.Equal(["ann"], _seen.Users);
    }

    [Fact]
    public async Task The_application_sets_the_request_up_for_each_identity()
    {
        var configured = new List<(string? Principal, bool HasBuilder)>();
        var app = await AppAsync(w => w.Add("{ who }", op =>
        {
            op.As("acme").As("globex");
            op.Configure = (builder, identity) =>
            {
                configured.Add((identity?.Principal, builder is not null));
                builder.SetGlobalState("ClaimsPrincipal", new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, $"user-of-{identity?.Principal}")], "test")));
            };
        }));

        await app.Warmer.WarmAsync();

        Assert.Equal([("acme", true), ("globex", true)], configured);
        Assert.Equal(["user-of-acme", "user-of-globex"], _seen.Users);
    }

    // ---- what the request is

    [Fact]
    public async Task The_audit_says_which_entries_are_the_warmers()
    {
        var app = await AppAsync(w => w.Add("{ warm { id } }"), audit: true);

        await app.Warmer.WarmAsync();
        await app.Warmer.WarmAsync(refresh: true);
        await app.Executor.ExecuteAsync("{ other { id } }");

        AthenaAuditEntry[] entries;
        lock (_entries)
        {
            entries = [.. _entries];
        }

        Assert.Equal([true, true, false], entries.Select(e => e.Warmup));
        Assert.Equal([false, true, false], entries.Select(e => e.Revalidation));
    }

    [Fact]
    public async Task The_request_budget_and_the_audit_apply_to_the_warmer_like_to_a_client()
    {
        var app = await AppAsync(
            w => w.Add("{ warm { id } other { id } }"),
            configure: o => o.MaxQueriesPerRequest = 1,
            audit: true);

        var results = await app.Warmer.WarmAsync();

        Assert.False(Assert.Single(results).Succeeded);
        Assert.Equal(AthenaErrorCodes.QueryLimitExceeded, results[0].ErrorCode);
        Assert.Equal(1, _inner.Calls);
        lock (_entries)
        {
            Assert.Equal([AthenaAuditOutcome.Succeeded, AthenaAuditOutcome.Refused], _entries.Select(e => e.Outcome).Order());
            Assert.All(_entries, e => Assert.True(e.Warmup));
        }
    }

    [Fact]
    public async Task Operations_run_side_by_side_only_as_many_as_allowed()
    {
        _inner.Delay = TimeSpan.FromMilliseconds(40);
        var one = await AppAsync(w =>
        {
            w.MaxConcurrency = 1;
            w.Add("{ warm { id } }");
            w.Add("{ other { id } }");
            w.Add("{ warm(id: \"x\") { id } }");
        });

        await one.Warmer.WarmAsync();

        Assert.Equal(3, _inner.Calls);
        Assert.Equal(1, _inner.Peak);

        var two = await AppAsync(w =>
        {
            w.MaxConcurrency = 3;
            w.Add("{ warm { id } }");
            w.Add("{ other { id } }");
            w.Add("{ warm(id: \"x\") { id } }");
        });

        _inner.Peak = 0;
        await two.Warmer.WarmAsync();

        Assert.True(_inner.Peak > 1);
    }

    [Fact]
    public async Task Cancelling_stops_the_run_and_is_no_failure_to_tell_of()
    {
        _inner.Delay = TimeSpan.FromMinutes(5);
        var app = await AppAsync(w => w.Add("{ warm { id } }"));
        using var cancel = new CancellationTokenSource();

        var run = app.Warmer.WarmAsync(cancellationToken: cancel.Token);
        await WaitAsync(() => _inner.Calls == 1);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Empty(_events.Warmed);
    }

    // ---- the schedule

    [Fact]
    public async Task The_service_runs_the_operations_at_the_start_and_does_not_ask_the_cache_again_later_without_an_interval()
    {
        var app = await AppAsync(w => w.Add("{ warm { id } }"));

        await app.StartAsync();
        await WaitAsync(() => _events.Warmed.Count == 1);

        Assert.False(_events.Warmed[0].Refresh);
        Assert.True(await Completed(app.Service));
        Assert.Equal(1, _inner.Calls);
        Assert.Equal(0, _time.Pending);
    }

    [Fact]
    public async Task The_service_runs_again_after_every_interval_and_replaces_the_results()
    {
        var app = await AppAsync(w =>
        {
            w.Interval = TimeSpan.FromMinutes(4);
            w.Jitter = 0;
            w.Add("{ warm { id } }");
        });

        await app.StartAsync();
        await WaitAsync(() => _events.Warmed.Count == 1);
        await WaitAsync(() => _time.Pending == 1);

        Assert.Equal(TimeSpan.FromMinutes(4), _time.NextDue);

        _time.Advance(TimeSpan.FromMinutes(3));
        Assert.Single(_events.Warmed);

        _time.Advance(TimeSpan.FromMinutes(1));
        await WaitAsync(() => _events.Warmed.Count == 2);
        await WaitAsync(() => _time.Pending == 1);
        _time.Advance(TimeSpan.FromMinutes(4));
        await WaitAsync(() => _events.Warmed.Count == 3);

        Assert.Equal([false, true, true], _events.Warmed.Select(e => e.Refresh));
        Assert.Equal(3, _inner.Calls);

        await app.StopAsync();
    }

    [Fact]
    public async Task Without_the_run_at_the_start_the_first_run_waits_for_the_interval_and_refreshes()
    {
        var app = await AppAsync(w =>
        {
            w.RunOnStart = false;
            w.Interval = TimeSpan.FromMinutes(1);
            w.Jitter = 0;
            w.Add("{ warm { id } }");
        });

        await app.StartAsync();
        await WaitAsync(() => _time.Pending == 1);

        Assert.Empty(_events.Warmed);
        Assert.Equal(0, _inner.Calls);

        _time.Advance(TimeSpan.FromMinutes(1));
        await WaitAsync(() => _events.Warmed.Count == 1);

        Assert.True(_events.Warmed[0].Refresh);

        await app.StopAsync();
    }

    [Fact]
    public async Task The_operations_have_intervals_of_their_own()
    {
        var app = await AppAsync(w =>
        {
            w.Jitter = 0;
            w.Interval = TimeSpan.FromMinutes(10);
            w.Add("{ warm { id } }", op => op.Name = "fast");
            w.Add("{ other { id } }", op => op.Name = "slow");
            w.Add("{ warm(id: \"x\") { id } }", op =>
            {
                op.Name = "often";
                op.Interval = TimeSpan.FromMinutes(1);
            });
        });

        await app.StartAsync();
        await WaitAsync(() => _events.Warmed.Count == 3);
        await WaitAsync(() => _time.Pending == 1);

        Assert.Equal(TimeSpan.FromMinutes(1), _time.NextDue);

        _time.Advance(TimeSpan.FromMinutes(1));
        await WaitAsync(() => _events.Warmed.Count == 4);

        Assert.Equal("often", _events.Warmed[3].Operation);
        Assert.True(_events.Warmed[3].Refresh);

        await WaitAsync(() => _time.Pending == 1);
        _time.Advance(TimeSpan.FromMinutes(9));
        await WaitAsync(() => _events.Warmed.Count >= 7);

        // At the ten minutes the two with the interval of ten are due; "often" ran at one and runs again at two and so on.
        var later = _events.Warmed.Skip(4).Select(e => e.Operation).ToArray();
        Assert.Contains("fast", later);
        Assert.Contains("slow", later);

        await app.StopAsync();
    }

    [Fact]
    public async Task The_start_waits_for_the_delay()
    {
        var app = await AppAsync(w =>
        {
            w.StartDelay = TimeSpan.FromSeconds(30);
            w.Add("{ warm { id } }");
        });

        await app.StartAsync();
        await WaitAsync(() => _time.Pending == 1);

        Assert.Equal(TimeSpan.FromSeconds(30), _time.NextDue);
        Assert.Equal(0, _inner.Calls);

        _time.Advance(TimeSpan.FromSeconds(30));
        await WaitAsync(() => _events.Warmed.Count == 1);

        await app.StopAsync();
    }

    [Fact]
    public async Task The_jitter_shortens_the_wait_but_not_below_what_it_allows()
    {
        var app = await AppAsync(w =>
        {
            w.Interval = TimeSpan.FromMinutes(4);
            w.Jitter = 0.5;
            w.Add("{ warm { id } }");
        });

        await app.StartAsync();
        await WaitAsync(() => _time.Pending == 1);

        Assert.InRange(_time.NextDue!.Value, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4));
        Assert.True(_time.NextDue < TimeSpan.FromMinutes(4));

        await app.StopAsync();
    }

    [Fact]
    public async Task With_nothing_to_run_the_service_does_nothing_and_does_not_wait_for_the_delay()
    {
        var app = await AppAsync(w =>
        {
            w.RunOnStart = false;
            w.StartDelay = TimeSpan.FromSeconds(30);
            w.Add("{ warm { id } }");
        });

        await app.StartAsync();

        Assert.True(await Completed(app.Service));
        Assert.Equal(0, _inner.Calls);
        Assert.Equal(0, _time.Pending);
    }

    [Fact]
    public async Task Stopping_ends_the_schedule()
    {
        var app = await AppAsync(w =>
        {
            w.Interval = TimeSpan.FromMinutes(1);
            w.Add("{ warm { id } }");
        });

        await app.StartAsync();
        await WaitAsync(() => _time.Pending == 1);
        await app.StopAsync();

        Assert.True(await Completed(app.Service));
        Assert.Equal(1, _inner.Calls);
    }

    [Fact]
    public async Task A_failing_run_does_not_end_the_schedule()
    {
        _inner.Fail = _ => new InvalidOperationException("broken");
        var app = await AppAsync(w =>
        {
            w.Interval = TimeSpan.FromMinutes(1);
            w.Jitter = 0;
            w.Add("{ warm { id } }");
        });

        await app.StartAsync();
        await WaitAsync(() => _events.Warmed.Count == 1);
        await WaitAsync(() => _time.Pending == 1);
        _time.Advance(TimeSpan.FromMinutes(1));
        await WaitAsync(() => _events.Warmed.Count == 2);

        Assert.All(_events.Warmed, e => Assert.False(e.Succeeded));

        await app.StopAsync();
    }

    [Theory]
    [InlineData(240, 0, 0, 240)]
    [InlineData(240, 0.5, 0, 240)]
    [InlineData(240, 0.5, 1, 120)]
    [InlineData(240, 0.5, 0.5, 180)]
    [InlineData(240, 1, 1, 0)]
    public void The_wait_is_shorter_by_a_part_of_the_interval(int interval, double jitter, double random, int expected)
        => Assert.Equal(TimeSpan.FromSeconds(expected), AthenaCacheWarmupService.Wait(TimeSpan.FromSeconds(interval), jitter, random));

    // ---- where it runs

    [Fact]
    public async Task The_warmer_runs_on_the_schema_it_was_added_to()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_inner)
            .AddAthenaGateway(o => o.CacheDuration = null);
        services.AddGraphQLServer("sales").AddQueryType<Query>().AddFiltering().AddAthenaCacheWarmup(w => w.Add("{ other { id } }"));
        services.AddGraphQLServer("other").AddQueryType<Different>();
        var app = services.BuildServiceProvider();

        var results = await app.GetRequiredService<IAthenaCacheWarmer>().WarmAsync();

        Assert.True(Assert.Single(results).Succeeded);
        Assert.Equal(1, _inner.Calls);
    }

    [Fact]
    public async Task The_schema_can_be_named_in_the_options()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_inner)
            .AddAthenaGateway(o => o.CacheDuration = null);
        services.AddGraphQLServer("sales").AddQueryType<Different>();
        services.AddGraphQLServer("shop").AddQueryType<Query>().AddFiltering().AddAthenaCacheWarmup(w =>
        {
            w.SchemaName = "sales";
            w.Add("{ different }");
        });
        var app = services.BuildServiceProvider();

        var results = await app.GetRequiredService<IAthenaCacheWarmer>().WarmAsync();

        Assert.True(Assert.Single(results).Succeeded);
        Assert.Equal(0, _inner.Calls);
    }

    // ---- the options

    [Theory]
    [InlineData("none", "Operations")]
    [InlineData("both", "exactly one")]
    [InlineData("neither", "exactly one")]
    [InlineData("delay", "StartDelay")]
    [InlineData("interval", "Interval")]
    [InlineData("opinterval", "Operations[0].Interval")]
    [InlineData("jitter", "Jitter")]
    [InlineData("jitter-low", "Jitter")]
    [InlineData("concurrency", "MaxConcurrency")]
    [InlineData("emptyprincipal", "empty principal")]
    [InlineData("nullidentity", "empty identity")]
    public void A_setting_that_cannot_work_is_refused(string which, string mentions)
    {
        var options = new AthenaWarmupOptions();

        if (which != "none")
        {
            options.Add("{ warm { id } }");
        }

        switch (which)
        {
            case "both": options.Operations[0].DocumentId = "abc"; break;
            case "neither": options.Operations[0].Query = null; break;
            case "delay": options.StartDelay = TimeSpan.FromSeconds(-1); break;
            case "interval": options.Interval = TimeSpan.Zero; break;
            case "opinterval": options.Operations[0].Interval = TimeSpan.FromSeconds(-1); break;
            case "jitter": options.Jitter = 1.5; break;
            case "jitter-low": options.Jitter = -0.1; break;
            case "concurrency": options.MaxConcurrency = 0; break;
            case "emptyprincipal": options.Operations[0].Identities.Add(new AthenaWarmupIdentity(" ")); break;
            case "nullidentity": options.Operations[0].Identities.Add(null!); break;
        }

        var result = new AthenaWarmupOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(mentions, result.FailureMessage);
    }

    [Fact]
    public void The_defaults_are_valid_and_the_warmer_runs_once_at_the_start()
    {
        var options = new AthenaWarmupOptions();
        options.Add("{ warm { id } }");
        options.AddPersisted("abc");

        Assert.True(new AthenaWarmupOptionsValidator().Validate(null, options).Succeeded);
        Assert.True(options.RunOnStart);
        Assert.Equal(TimeSpan.Zero, options.StartDelay);
        Assert.Null(options.Interval);
        Assert.Equal(0.1, options.Jitter);
        Assert.Equal(1, options.MaxConcurrency);
        Assert.Null(options.SchemaName);
    }

    [Fact]
    public void A_setting_that_cannot_work_stops_the_start_of_the_application()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_inner)
            .AddAthenaGateway();
        services.AddGraphQLServer().AddQueryType<Query>().AddAthenaCacheWarmup(w =>
        {
            w.Add("{ warm { id } }");
            w.MaxConcurrency = 0;
        });
        var app = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => app.GetRequiredService<IStartupValidator>().Validate());
    }

    [Fact]
    public void An_operation_is_added_by_its_text_or_its_id()
    {
        var options = new AthenaWarmupOptions();

        var text = options.Add("{ warm { id } }", op => op.Name = "a");
        var stored = options.AddPersisted("abc123", op => op.Name = "b");

        Assert.Equal([text, stored], options.Operations);
        Assert.Equal("{ warm { id } }", text.Query);
        Assert.Null(text.DocumentId);
        Assert.Equal("abc123", stored.DocumentId);
        Assert.Null(stored.Query);
        Assert.Throws<ArgumentException>(() => options.Add(" "));
        Assert.Throws<ArgumentException>(() => options.AddPersisted(""));
    }

    // ---- helpers

    private async Task<bool> Completed(AthenaCacheWarmupService service)
    {
        await WaitAsync(() => service.ExecuteTask!.IsCompleted);

        return true;
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(30);

        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("The condition did not come true.");
            }

            await Task.Delay(5);
        }
    }

    private async Task<App> AppAsync(
        Action<AthenaWarmupOptions> warm,
        Action<AthenaOptions>? configure = null,
        Action<IRequestExecutorBuilder>? schema = null,
        bool audit = false)
    {
        var athena = new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) };
        configure?.Invoke(athena);

        var cache = new CachingAthenaQueryRunner(_inner, Options.Create(athena), _time, [_events]);
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(cache)
            .AddSingleton<TimeProvider>(_time)
            .AddSingleton(_tenant)
            .AddSingleton(_seen)
            .AddAthenaPrincipal(sp => sp.GetRequiredService<Tenant>().Value)
            .AddAthenaDiagnosticListener(_events)
            .AddAthenaGateway(o =>
            {
                o.CacheDuration = TimeSpan.FromMinutes(1);
                configure?.Invoke(o);
            });

        if (audit)
        {
            services.AddAthenaAudit((entry, _) =>
            {
                lock (_entries)
                {
                    _entries.Add(entry);
                }

                return ValueTask.CompletedTask;
            });
        }

        var builder = services
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .AddAthenaCacheWarmup(warm);

        schema?.Invoke(builder);

        var executor = await TestGateway.BuildAsync(builder);
        var root = executor.Schema.Services.GetRequiredService<IRootServiceProviderAccessor>().ServiceProvider;

        return new App(executor, root);
    }

    private sealed class App(IRequestExecutor executor, IServiceProvider root)
    {
        public IRequestExecutor Executor { get; } = executor;

        public IAthenaCacheWarmer Warmer { get; } = root.GetRequiredService<IAthenaCacheWarmer>();

        public AthenaCacheWarmupService Service { get; } = root.GetServices<IHostedService>().OfType<AthenaCacheWarmupService>().Single();

        public Task StartAsync() => Service.StartAsync(CancellationToken.None);

        public Task StopAsync() => Service.StopAsync(CancellationToken.None);
    }

    public sealed class Tenant
    {
        public string? Value { get; set; }
    }

    public sealed class Seen
    {
        public List<string?> Users { get; } = [];
    }

    public class Query
    {
        public IExecutable<Item> GetWarm(IResolverContext context, string? id = null)
        {
            var query = context.AthenaQuery<Item>("items");

            return id is null ? query : query.Where(i => i.Id == id);
        }

        public IExecutable<Item> GetOther(IResolverContext context) => context.AthenaQuery<Item>("others");

        public string GetTwo()
            => throw new GraphQLException(
                ErrorBuilder.New().SetMessage("first").SetCode("FIRST").Build(),
                ErrorBuilder.New().SetMessage("second").SetCode("SECOND").Build());

        public async Task<string> GetViaFactory([Service] IAthenaQueryFactory factory)
        {
            var rows = await factory.Query<Item>("items").ToListAsync();

            return string.Join(",", rows.Select(row => row.Id));
        }

        public string? GetWho([Service] Seen seen, IResolverContext context)
        {
            var user = context.ContextData.TryGetValue("ClaimsPrincipal", out var value) ? (value as ClaimsPrincipal)?.Identity?.Name : null;

            lock (seen.Users)
            {
                seen.Users.Add(user);
            }

            return user;
        }
    }

    public class Different
    {
        public string GetDifferent() => "different";
    }

    public class Item
    {
        public string Id { get; set; } = string.Empty;
    }

    private sealed class Storage(string id, string text) : IOperationDocumentStorage
    {
        public ValueTask<IOperationDocument?> TryReadAsync(OperationDocumentId documentId, CancellationToken cancellationToken)
            => ValueTask.FromResult<IOperationDocument?>(documentId.Value == id ? new OperationDocumentSourceText(text) : null);

        public ValueTask SaveAsync(OperationDocumentId documentId, IOperationDocument document, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    private sealed class Events : AthenaDiagnosticEventListener
    {
        private readonly List<AthenaCacheWarmedEvent> _warmed = [];

        public IReadOnlyList<AthenaCacheWarmedEvent> Warmed
        {
            get
            {
                lock (_warmed)
                {
                    return [.. _warmed];
                }
            }
        }

        public override void CacheWarmed(AthenaCacheWarmedEvent e)
        {
            lock (_warmed)
            {
                _warmed.Add(e);
            }
        }
    }

    private sealed class CountingRunner : IAthenaQueryRunner
    {
        private int _running;

        public string Version { get; set; } = "row";

        public TimeSpan? Delay { get; set; }

        public Func<AthenaStatement, Exception?>? Fail { get; set; }

        public int Calls { get; set; }

        public int Peak { get; set; }

        public List<AthenaStatement> Statements { get; } = [];

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            int call;

            lock (this)
            {
                call = ++Calls;
                Statements.Add(statement);
                Peak = Math.Max(Peak, Interlocked.Increment(ref _running));
            }

            try
            {
                if (Delay is { } delay)
                {
                    await Task.Delay(delay, cancellationToken);
                }

                if (Fail?.Invoke(statement) is { } failure)
                {
                    throw failure;
                }

                return new AthenaResultSet(["id"], [[$"{Version}-{call}"]], new AthenaQueryStatistics($"q-{call}", 10, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false));
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }
    }

    // A clock that moves when the test says so, and the timers that wait for it.
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private readonly object _sync = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = start;

        public int Pending
        {
            get
            {
                lock (_sync)
                {
                    return _timers.Count(t => t.Due is not null);
                }
            }
        }

        public TimeSpan? NextDue
        {
            get
            {
                lock (_sync)
                {
                    return _timers.Where(t => t.Due is not null).Select(t => t.Due!.Value - _now).Min();
                }
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_sync)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);

            return timer;
        }

        public void Advance(TimeSpan by)
        {
            List<ManualTimer> due;

            lock (_sync)
            {
                _now += by;
                due = _timers.Where(t => t.Due is { } at && at <= _now).ToList();

                foreach (var timer in due)
                {
                    timer.Due = null;
                }
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._sync)
                {
                    Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;

                    if (!owner._timers.Contains(this))
                    {
                        owner._timers.Add(this);
                    }
                }

                return true;
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (owner._sync)
                {
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();

                return ValueTask.CompletedTask;
            }
        }
    }
}

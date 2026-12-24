using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// PERF-14: classes of queries in the queue of the gateway
public class PriorityClassTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(30);

    // A resolver runs in a flow of its own: what it writes into the box, the test reads.
    private static readonly AsyncLocal<System.Runtime.CompilerServices.StrongBox<string?>?> s_hash = new();

    private readonly AthenaOptions _options = new() { MaxConcurrentQueries = 1, MaxQueuedQueries = null, QueueTimeout = null };
    private readonly FakeRunner _runner = new();

    public PriorityClassTests()
    {
        Classes(_options);
    }

    // The classes of the tests: what a person waits for, what a client may choose to wait longer, and two between.
    private static void Classes(AthenaOptions options)
    {
        options.PriorityClasses["INTERACTIVE"] = new AthenaPriorityClass { Rank = 0, WorkGroup = "interactive" };
        options.PriorityClasses["PREMIUM"] = new AthenaPriorityClass { Rank = 5, WorkGroup = "premium", ClientSelectable = true };
        options.PriorityClasses["REPORT"] = new AthenaPriorityClass { Rank = 10, WorkGroup = "reports", ClientSelectable = true };
        options.PriorityClasses["URGENT"] = new AthenaPriorityClass { Rank = -5 };
    }

    // ---- the queue: the rank

    [Fact]
    public async Task A_more_urgent_query_gets_the_free_place_before_a_less_urgent_one_that_came_first()
    {
        var scheduler = new AthenaQueryScheduler(_options);
        var order = new List<string>();
        var holder = await scheduler.EnterAsync("a", null, CancellationToken.None);

        var waiting = new[] { ("a", "REPORT", "report"), ("a", "INTERACTIVE", "interactive") }
            .Select(q => RunAsync(scheduler, q.Item1, q.Item2, q.Item3, order))
            .ToArray();

        holder.Leave();
        await Task.WhenAll(waiting).WaitAsync(s_wait);

        Assert.Equal(["interactive", "report"], order);
    }

    [Fact]
    public async Task Among_principals_the_smaller_rank_comes_before_the_turn()
    {
        var scheduler = new AthenaQueryScheduler(_options);
        var order = new List<string>();
        var holder = await scheduler.EnterAsync("a", null, CancellationToken.None);

        // b asked first, but its query is a report.
        var waiting = new[] { ("b", "REPORT", "b-report"), ("c", "INTERACTIVE", "c-interactive") }
            .Select(q => RunAsync(scheduler, q.Item1, q.Item2, q.Item3, order))
            .ToArray();

        holder.Leave();
        await Task.WhenAll(waiting).WaitAsync(s_wait);

        Assert.Equal(["c-interactive", "b-report"], order);
    }

    [Fact]
    public async Task Queries_of_one_principal_stand_by_rank_and_by_arrival_within_a_rank()
    {
        var scheduler = new AthenaQueryScheduler(_options);
        var order = new List<string>();
        var holder = await scheduler.EnterAsync("a", null, CancellationToken.None);

        var waiting = new[]
            {
                ("a", "REPORT", "r1"), ("a", "REPORT", "r2"), ("a", "INTERACTIVE", "i1"), ("a", "REPORT", "r3"), ("a", "INTERACTIVE", "i2")
            }
            .Select(q => RunAsync(scheduler, q.Item1, q.Item2, q.Item3, order))
            .ToArray();

        holder.Leave();
        await Task.WhenAll(waiting).WaitAsync(s_wait);

        Assert.Equal(["i1", "i2", "r1", "r2", "r3"], order);
    }

    [Fact]
    public async Task Principals_of_the_same_rank_still_take_turns()
    {
        var scheduler = new AthenaQueryScheduler(_options);
        var order = new List<string>();
        var holder = await scheduler.EnterAsync("a", null, CancellationToken.None);

        var waiting = new[] { ("a", "a1"), ("a", "a2"), ("a", "a3"), ("b", "b1") }
            .Select(q => RunAsync(scheduler, q.Item1, "INTERACTIVE", q.Item2, order))
            .ToArray();

        holder.Leave();
        await Task.WhenAll(waiting).WaitAsync(s_wait);

        Assert.Equal(["a1", "b1", "a2", "a3"], order);
    }

    [Fact]
    public async Task A_query_without_a_class_stands_where_rank_0_does()
    {
        var scheduler = new AthenaQueryScheduler(_options);
        var order = new List<string>();
        var holder = await scheduler.EnterAsync("a", null, CancellationToken.None);

        // Three principals, so that only the rank can put them in this order.
        var waiting = new[] { ("b", "REPORT", "report"), ("c", null, "none"), ("d", "URGENT", "urgent") }
            .Select(q => RunAsync(scheduler, q.Item1, q.Item2, q.Item3, order))
            .ToArray();

        holder.Leave();
        await Task.WhenAll(waiting).WaitAsync(s_wait);

        Assert.Equal(["urgent", "none", "report"], order);
    }

    // ---- the queue: the cap

    [Fact]
    public async Task A_class_at_its_cap_waits_though_places_are_free_and_the_others_do_not()
    {
        _options.MaxConcurrentQueries = 3;
        _options.PriorityClasses["REPORT"].MaxConcurrentQueries = 1;
        var scheduler = new AthenaQueryScheduler(_options);

        var first = await scheduler.EnterAsync("a", "REPORT", CancellationToken.None);
        var second = scheduler.EnterAsync("a", "REPORT", CancellationToken.None);

        // The second report waits for the first although two places are free, and it does not hold back the same principal's other classes.
        Assert.False(second.IsCompleted);
        await scheduler.EnterAsync("a", "INTERACTIVE", CancellationToken.None).WaitAsync(s_wait);
        await scheduler.EnterAsync("a", null, CancellationToken.None).WaitAsync(s_wait);
        Assert.False(second.IsCompleted);

        first.Leave();
        await second.WaitAsync(s_wait);
    }

    [Fact]
    public async Task A_query_behind_one_of_a_class_at_its_cap_gets_the_place_that_the_first_cannot_take()
    {
        _options.MaxConcurrentQueries = 2;
        _options.PriorityClasses["INTERACTIVE"].MaxConcurrentQueries = 1;
        var scheduler = new AthenaQueryScheduler(_options);
        var order = new List<string>();

        var interactive = await scheduler.EnterAsync("a", "INTERACTIVE", CancellationToken.None);
        var report = await scheduler.EnterAsync("a", "REPORT", CancellationToken.None);

        // Both places are taken. The second interactive query is first in line of a (by rank) but its class is at its cap.
        var secondInteractive = RunAsync(scheduler, "a", "INTERACTIVE", "i2", order);
        var secondReport = RunAsync(scheduler, "a", "REPORT", "r2", order);

        report.Leave();
        await secondReport.WaitAsync(s_wait);

        // The free place went to the one that could take it.
        Assert.False(secondInteractive.IsCompleted);

        interactive.Leave();
        await secondInteractive.WaitAsync(s_wait);
        Assert.Equal(["r2", "i2"], order);
    }

    [Fact]
    public async Task A_query_at_the_cap_of_its_class_does_not_hold_back_the_next_principal()
    {
        _options.MaxConcurrentQueries = 2;
        _options.PriorityClasses["INTERACTIVE"].MaxConcurrentQueries = 1;
        var scheduler = new AthenaQueryScheduler(_options);
        var order = new List<string>();

        var running = await scheduler.EnterAsync("a", "INTERACTIVE", CancellationToken.None);
        var other = await scheduler.EnterAsync("z", null, CancellationToken.None);

        // b has the better rank and the older turn but its class is at its cap: c takes the place.
        var capped = RunAsync(scheduler, "b", "INTERACTIVE", "b-interactive", order);
        var report = RunAsync(scheduler, "c", "REPORT", "c-report", order);

        other.Leave();
        await report.WaitAsync(s_wait);
        Assert.False(capped.IsCompleted);

        running.Leave();
        await capped.WaitAsync(s_wait);
        Assert.Equal(["c-report", "b-interactive"], order);
    }

    [Fact]
    public async Task A_place_comes_back_to_the_class_once()
    {
        _options.MaxConcurrentQueries = 3;
        _options.PriorityClasses["REPORT"].MaxConcurrentQueries = 1;
        var scheduler = new AthenaQueryScheduler(_options);

        var first = await scheduler.EnterAsync("a", "REPORT", CancellationToken.None);

        first.Leave();
        first.Leave();

        // One place of the class is free, not two: the second query takes it, the third waits.
        await scheduler.EnterAsync("a", "REPORT", CancellationToken.None).WaitAsync(s_wait);
        Assert.False(scheduler.EnterAsync("a", "REPORT", CancellationToken.None).IsCompleted);
    }

    [Fact]
    public async Task A_query_that_gave_up_does_not_hold_a_place_of_its_class()
    {
        _options.MaxConcurrentQueries = 2;
        _options.PriorityClasses["REPORT"].MaxConcurrentQueries = 1;
        var scheduler = new AthenaQueryScheduler(_options);
        using var cancellation = new CancellationTokenSource();

        var running = await scheduler.EnterAsync("a", "REPORT", CancellationToken.None);
        var cancelled = scheduler.EnterAsync("a", "REPORT", cancellation.Token);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        running.Leave();
        await scheduler.EnterAsync("a", "REPORT", CancellationToken.None).WaitAsync(s_wait);
    }

    [Fact]
    public async Task The_names_of_classes_do_not_depend_on_the_case()
    {
        _options.MaxConcurrentQueries = 3;
        _options.PriorityClasses["REPORT"].MaxConcurrentQueries = 1;
        var scheduler = new AthenaQueryScheduler(_options);

        await scheduler.EnterAsync("a", "report", CancellationToken.None);

        Assert.False(scheduler.EnterAsync("a", "Report", CancellationToken.None).IsCompleted);
    }

    [Fact]
    public async Task A_class_that_is_not_declared_is_a_mistake_and_takes_nothing()
    {
        var scheduler = new AthenaQueryScheduler(_options);

        await Assert.ThrowsAsync<InvalidOperationException>(() => scheduler.EnterAsync("a", "NOPE", CancellationToken.None));

        // The only place is still free.
        await scheduler.EnterAsync("a", null, CancellationToken.None).WaitAsync(s_wait);
    }

    [Fact]
    public async Task The_queue_counts_the_waiting_of_every_class()
    {
        _options.MaxQueuedQueries = 1;
        var scheduler = new AthenaQueryScheduler(_options);

        await scheduler.EnterAsync("a", null, CancellationToken.None);
        _ = scheduler.EnterAsync("a", "REPORT", CancellationToken.None);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => scheduler.EnterAsync("b", "INTERACTIVE", CancellationToken.None));

        Assert.Equal(AthenaErrorCodes.Busy, exception.Errors[0].Code);
    }

    // ---- which class a query is in

    [Fact]
    public void Without_a_choice_the_class_of_the_server_stays()
    {
        Assert.Equal(("REPORT", _options.PriorityClasses["REPORT"]), AthenaPriorities.Resolve(_options, "REPORT", null));
        Assert.Equal(((string?)null, (AthenaPriorityClass?)null), AthenaPriorities.Resolve(_options, null, null));
    }

    [Theory]
    // less urgent than what the server gave, and the same
    [InlineData("INTERACTIVE", "REPORT")]
    [InlineData("PREMIUM", "REPORT")]
    [InlineData("REPORT", "REPORT")]
    [InlineData("PREMIUM", "PREMIUM")]
    // nothing given stands at rank 0
    [InlineData(null, "PREMIUM")]
    [InlineData(null, "REPORT")]
    public void A_client_may_choose_a_class_that_is_not_more_urgent(string? assigned, string chosen)
    {
        var (name, priority) = AthenaPriorities.Resolve(_options, assigned, chosen);

        Assert.Equal(chosen, name);
        Assert.Same(_options.PriorityClasses[chosen], priority);
    }

    [Theory]
    [InlineData("REPORT", "PREMIUM")]
    [InlineData("PREMIUM", "INTERACTIVE")]
    [InlineData(null, "URGENT")]
    public void A_class_more_urgent_than_the_one_of_the_server_is_refused(string? assigned, string chosen)
    {
        _options.PriorityClasses["INTERACTIVE"].ClientSelectable = true;
        _options.PriorityClasses["URGENT"].ClientSelectable = true;

        var exception = Assert.ThrowsAny<GraphQLException>(() => AthenaPriorities.Resolve(_options, assigned, chosen));

        Assert.Equal(AthenaErrorCodes.ArgumentNotAllowed, exception.Errors[0].Code);
        Assert.Contains("more urgent", exception.Errors[0].Message);
    }

    [Fact]
    public void A_class_that_is_not_for_clients_is_refused_whatever_its_rank()
    {
        var exception = Assert.ThrowsAny<GraphQLException>(() => AthenaPriorities.Resolve(_options, null, "INTERACTIVE"));

        Assert.Equal(AthenaErrorCodes.ArgumentNotAllowed, exception.Errors[0].Code);
        Assert.Contains("not for clients to choose", exception.Errors[0].Message);
    }

    [Fact]
    public void A_class_that_does_not_exist_is_out_of_range()
    {
        var exception = Assert.ThrowsAny<GraphQLException>(() => AthenaPriorities.Resolve(_options, null, "NOPE"));

        Assert.Equal(AthenaErrorCodes.ArgumentOutOfRange, exception.Errors[0].Code);
    }

    [Fact]
    public void The_class_has_the_name_it_was_declared_with()
    {
        Assert.Equal("REPORT", AthenaPriorities.Resolve(_options, null, "report").Name);
        Assert.Equal("REPORT", AthenaPriorities.Resolve(_options, "report", null).Name);
    }

    // ---- what a statement gets

    [Fact]
    public async Task Without_classes_nothing_changes()
    {
        var json = await ExecuteAsync("{ plain { id } }", o => o.WorkGroup = "main");

        Assert.DoesNotContain("errors", json);
        Assert.Null(_runner.LastStatement!.Priority);
        Assert.Equal("main", _runner.LastStatement.WorkGroup);
    }

    [Fact]
    public async Task The_class_of_the_options_gives_the_workgroup_and_the_place()
    {
        await ExecuteAsync("{ plain { id } }", o =>
        {
            Classes(o);
            o.WorkGroup = "main";
            o.Priority = "REPORT";
        });

        Assert.Equal("REPORT", _runner.LastStatement!.Priority);
        Assert.Equal("reports", _runner.LastStatement.WorkGroup);
    }

    [Fact]
    public async Task A_class_without_a_workgroup_keeps_the_one_of_the_options()
    {
        await ExecuteAsync("{ plain { id } }", o =>
        {
            Classes(o);
            o.WorkGroup = "main";
            o.Priority = "URGENT";
        });

        Assert.Equal("URGENT", _runner.LastStatement!.Priority);
        Assert.Equal("main", _runner.LastStatement.WorkGroup);
    }

    [Fact]
    public async Task The_layers_assign_the_class_like_any_setting()
    {
        void Configure(AthenaOptions o)
        {
            Classes(o);
            o.Priority = "INTERACTIVE";
        }

        await ExecuteAsync("{ plain { id } }", Configure);
        Assert.Equal("INTERACTIVE", _runner.LastStatement!.Priority);

        await ExecuteAsync("{ plain { id } }", o =>
        {
            Configure(o);
            o.Entities["Order"] = new AthenaSettings { Priority = "REPORT" };
        });
        Assert.Equal("REPORT", _runner.LastStatement!.Priority);

        // the field comes after the entity
        await ExecuteAsync("{ plain { id } }", o =>
        {
            Configure(o);
            o.Entities["Order"] = new AthenaSettings { Priority = "REPORT" };
            o.Fields["Query.plain"] = new AthenaSettings { Priority = "PREMIUM" };
        });
        Assert.Equal("PREMIUM", _runner.LastStatement!.Priority);

        await ExecuteAsync("{ reporting { id } }", Configure);
        Assert.Equal("REPORT", _runner.LastStatement!.Priority);
        Assert.Equal("reports", _runner.LastStatement.WorkGroup);

        // and the operation after the field
        var hash = await HashOfAsync("{ plain { id } }");

        await ExecuteAsync("{ plain { id } }", o =>
        {
            Configure(o);
            o.Fields["Query.plain"] = new AthenaSettings { Priority = "PREMIUM" };
            o.Operations[hash] = new AthenaOperationSettings { Query = { Priority = "REPORT" } };
        });
        Assert.Equal("REPORT", _runner.LastStatement!.Priority);
    }

    [Fact]
    public async Task The_server_can_assign_a_class_to_a_user()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaPrincipal(_ => "acme")
            .AddAthenaUserSettings(c => c.Principal == "acme" ? new AthenaUserSettings { Query = { Priority = "REPORT" } } : null)
            .AddAthenaGateway(o =>
            {
                Classes(o);
                o.Priority = "INTERACTIVE";
            })
            .AddGraphQLServer()
            .AddQueryType<Query>();
        var executor = await TestGateway.BuildAsync(services);

        await executor.ExecuteAsync("{ plain { id } }");

        Assert.Equal("REPORT", _runner.LastStatement!.Priority);
        Assert.Equal("reports", _runner.LastStatement.WorkGroup);
    }

    [Fact]
    public async Task A_user_cannot_be_given_a_class_that_does_not_exist()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaUserSettings(_ => new AthenaUserSettings { Query = { Priority = "NOPE" } })
            .AddAthenaGateway(Classes)
            .AddGraphQLServer()
            .AddQueryType<Query>();
        var executor = await TestGateway.BuildAsync(services);

        var result = await executor.ExecuteAsync("{ plain { id } }");
        var exception = Assert.IsType<InvalidOperationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains("NOPE", exception.Message);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_server_in_code_chooses_the_class_and_the_workgroup_that_comes_with_it()
    {
        await ExecuteAsync("{ coded { id } }", o => { Classes(o); o.WorkGroup = "main"; });

        Assert.Equal("REPORT", _runner.LastStatement!.Priority);
        Assert.Equal("reports", _runner.LastStatement.WorkGroup);

        // a workgroup named for the query comes before the one of the class
        await ExecuteAsync("{ codedGroup { id } }", o => { Classes(o); o.WorkGroup = "main"; });

        Assert.Equal("REPORT", _runner.LastStatement!.Priority);
        Assert.Equal("explicit", _runner.LastStatement.WorkGroup);
    }

    [Fact]
    public async Task The_server_in_code_comes_before_the_layers()
    {
        await ExecuteAsync("{ coded { id } }", o =>
        {
            Classes(o);
            o.Priority = "PREMIUM";
        });

        Assert.Equal("REPORT", _runner.LastStatement!.Priority);

        // and before the layers that come after the options
        await ExecuteAsync("{ coded { id } }", o =>
        {
            Classes(o);
            o.Entities["Order"] = new AthenaSettings { Priority = "PREMIUM" };
            o.Fields["Query.coded"] = new AthenaSettings { Priority = "INTERACTIVE" };
        });

        Assert.Equal("REPORT", _runner.LastStatement!.Priority);
    }

    [Fact]
    public async Task The_factory_can_name_the_class_too()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(Classes)
            .BuildServiceProvider();

        await services.GetRequiredService<IAthenaQueryFactory>().Query<Order>("orders").WithPriority("REPORT").ToListAsync();

        Assert.Equal("REPORT", _runner.LastStatement!.Priority);
        Assert.Equal("reports", _runner.LastStatement.WorkGroup);
    }

    [Fact]
    public async Task A_class_that_is_not_declared_stops_the_query()
    {
        var json = await ExecuteAsync("{ coded { id } }", o => { });

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the audit and the cache

    [Fact]
    public async Task The_entry_of_the_audit_says_the_class()
    {
        var entries = new List<AthenaAuditEntry>();
        var services = new ServiceCollection()
            .AddAthenaAudit((entry, _) =>
            {
                lock (entries)
                {
                    entries.Add(entry);
                }

                return ValueTask.CompletedTask;
            })
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(Classes)
            .AddGraphQLServer()
            .AddQueryType<Query>();
        var executor = await TestGateway.BuildAsync(services);

        await executor.ExecuteAsync("{ coded { id } plain { id } }");

        Assert.Equal(["REPORT", null], entries.OrderBy(e => e.Path).Select(e => e.Priority));
        Assert.Equal("reports", entries.Single(e => e.Path == "coded").WorkGroup);
    }

    [Fact]
    public async Task The_cache_does_not_tell_classes_apart_but_workgroups_still_it_does()
    {
        var cache = new CachingAthenaQueryRunner(_runner, Microsoft.Extensions.Options.Options.Create(new AthenaOptions()));
        var term = TimeSpan.FromMinutes(1);

        await cache.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = term, Priority = "REPORT" });
        var shared = await cache.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = term, Priority = "INTERACTIVE" });

        Assert.True(shared.FromCache);
        Assert.Single(_runner.Statements);

        var other = await cache.ExecuteAsync(new AthenaStatement("SELECT 1", []) { CacheDuration = term, Priority = "INTERACTIVE", WorkGroup = "interactive" });

        Assert.False(other.FromCache);
        Assert.Equal(2, _runner.Statements.Count);
    }

    [Fact]
    public async Task A_query_that_joins_a_run_in_flight_has_no_place_of_its_own_in_the_queue()
    {
        var inner = new GateRunner();
        var cache = new CachingAthenaQueryRunner(inner, Microsoft.Extensions.Options.Options.Create(new AthenaOptions()));

        var report = cache.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Priority = "REPORT" });
        await inner.Started.Task.WaitAsync(s_wait);

        var interactive = cache.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Priority = "INTERACTIVE" });

        Assert.False(interactive.IsCompleted);

        inner.Release.SetResult();
        await Task.WhenAll(report, interactive).WaitAsync(s_wait);

        // one run, in the class of the one that came first
        Assert.Equal(["REPORT"], inner.Priorities);
    }

    // ---- the directive

    [Fact]
    public async Task The_client_chooses_a_less_urgent_class_and_the_workgroup_follows()
    {
        var json = await ExecuteAsync(
            "query @athena(priority: REPORT) { plain { id } }",
            o => { Classes(o); o.Priority = "INTERACTIVE"; o.WorkGroup = "main"; },
            b => b.AddAthenaDirective());

        Assert.DoesNotContain("errors", json);
        Assert.Equal("REPORT", _runner.LastStatement!.Priority);
        Assert.Equal("reports", _runner.LastStatement.WorkGroup);
    }

    [Fact]
    public async Task The_choice_holds_for_every_query_of_the_request()
    {
        var capture = new CapturingRunner();
        var executor = await TestGateway.CreateExecutorAsync<Query>(capture, Classes, b => b.AddAthenaDirective());

        var json = (await executor.ExecuteAsync("query @athena(priority: REPORT) { plain { id } other { id } reporting { id } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal(3, capture.Statements.Count);
        Assert.All(capture.Statements, s => Assert.Equal(("REPORT", "reports"), (s.Priority, s.WorkGroup)));
    }

    [Fact]
    public async Task The_choice_is_never_a_more_urgent_class_than_the_server_gave()
    {
        var json = await ExecuteAsync(
            "query @athena(priority: PREMIUM) { coded { id } }",
            Classes,
            b => b.AddAthenaDirective());

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Contains("more urgent than the class the server gave the query", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_same_class_as_the_server_gave_is_allowed()
    {
        var json = await ExecuteAsync("query @athena(priority: REPORT) { coded { id } }", Classes, b => b.AddAthenaDirective());

        Assert.DoesNotContain("errors", json);
        Assert.Equal("REPORT", _runner.LastStatement!.Priority);
    }

    [Fact]
    public async Task A_variable_can_carry_the_class()
    {
        var executor = await CreateAsync(Classes, b => b.AddAthenaDirective());
        var request = OperationRequestBuilder.New()
            .SetDocument("query($p: AthenaPriority) @athena(priority: $p) { plain { id } }")
            .SetVariableValues(new Dictionary<string, object?> { ["p"] = "REPORT" })
            .Build();

        var json = (await executor.ExecuteAsync(request)).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal("REPORT", _runner.LastStatement!.Priority);
    }

    [Fact]
    public async Task The_schema_has_the_argument_for_the_classes_a_client_may_choose_only()
    {
        var executor = await CreateAsync(Classes, b => b.AddAthenaDirective());
        var schema = executor.Schema.ToString();

        Assert.Contains("priority: AthenaPriority", schema);
        Assert.Contains("enum AthenaPriority", schema);

        var introspection = OperationRequestBuilder.New().SetDocument("""{ __type(name: "AthenaPriority") { enumValues { name } } }""").AllowIntrospection().Build();
        var type = (await executor.ExecuteAsync(introspection)).ToJson();

        Assert.Contains("\"PREMIUM\"", type);
        Assert.Contains("\"REPORT\"", type);
        Assert.DoesNotContain("INTERACTIVE", type);
        Assert.DoesNotContain("URGENT", type);

        // a class that is not for clients cannot even be written
        var json = (await executor.ExecuteAsync("query @athena(priority: INTERACTIVE) { plain { id } }")).ToJson();

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    // no class a client may choose
    [InlineData(false, true)]
    // the server turned the argument off
    [InlineData(true, false)]
    public async Task Otherwise_the_schema_does_not_have_it(bool selectable, bool directiveArgument)
    {
        var executor = await CreateAsync(
            o =>
            {
                Classes(o);

                foreach (var priority in o.PriorityClasses.Values)
                {
                    priority.ClientSelectable = selectable;
                }
            },
            b => b.AddAthenaDirective(d => d.Priority = directiveArgument));

        Assert.DoesNotContain("priority", executor.Schema.ToString());
    }

    [Fact]
    public async Task Without_classes_the_directive_is_what_it_was()
    {
        var executor = await CreateAsync(_ => { }, b => b.AddAthenaDirective());

        Assert.DoesNotContain("AthenaPriority", executor.Schema.ToString());
        Assert.Contains("timeout", executor.Schema.ToString());
    }

    [Fact]
    public async Task Without_the_directive_the_client_cannot_choose()
    {
        var json = await ExecuteAsync("query @athena(priority: REPORT) { plain { id } }", Classes);

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }


    // ---- the options

    [Fact]
    public void The_options_that_are_right_have_no_findings()
    {
        Assert.Equal(ValidateOptionsResult.Success, new AthenaOptionsValidator().Validate(null, _options));
    }

    [Theory]
    [InlineData("name", "PriorityClasses[\"bad name\"] has a name that is not one of the schema")]
    [InlineData("cap", "PriorityClasses[\"REPORT\"].MaxConcurrentQueries")]
    [InlineData("workgroup", "PriorityClasses[\"REPORT\"].WorkGroup is empty")]
    [InlineData("null", "PriorityClasses[\"REPORT\"] must not be null")]
    [InlineData("default", "Priority (\"NOPE\") is not a class of PriorityClasses")]
    [InlineData("entity", "Entities[\"Order\"].Priority (\"NOPE\") is not a class of PriorityClasses")]
    [InlineData("field", "Fields[\"Query.plain\"].Priority (\"NOPE\") is not a class of PriorityClasses")]
    [InlineData("operation", "Operations[\"abc\"].Query.Priority (\"NOPE\") is not a class of PriorityClasses")]
    public void A_mistake_in_the_classes_is_found_at_the_start(string mistake, string finding)
    {
        switch (mistake)
        {
            case "name": _options.PriorityClasses["bad name"] = new AthenaPriorityClass(); break;
            case "cap": _options.PriorityClasses["REPORT"].MaxConcurrentQueries = 0; break;
            case "workgroup": _options.PriorityClasses["REPORT"].WorkGroup = " "; break;
            case "null": _options.PriorityClasses["REPORT"] = null!; break;
            case "default": _options.Priority = "NOPE"; break;
            case "entity": _options.Entities["Order"] = new AthenaSettings { Priority = "NOPE" }; break;
            case "field": _options.Fields["Query.plain"] = new AthenaSettings { Priority = "NOPE" }; break;
            default: _options.Operations["abc"] = new AthenaOperationSettings { Query = { Priority = "NOPE" } }; break;
        }

        var result = new AthenaOptionsValidator().Validate(null, _options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains(finding, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Report")]
    [InlineData("report")]
    public void The_case_of_the_assigned_class_does_not_matter(string name)
    {
        _options.Priority = name;

        Assert.Equal(ValidateOptionsResult.Success, new AthenaOptionsValidator().Validate(null, _options));
    }

    [Theory]
    [InlineData("REPORT", true)]
    [InlineData("report", true)]
    [InlineData("_batch2", true)]
    [InlineData("A", true)]
    [InlineData("2fast", false)]
    [InlineData("two words", false)]
    [InlineData("a-b", false)]
    [InlineData("", false)]
    [InlineData("отчет", false)]
    public void A_name_is_a_name_of_the_schema(string name, bool valid)
    {
        _options.PriorityClasses[name] = new AthenaPriorityClass();

        var result = new AthenaOptionsValidator().Validate(null, _options);

        Assert.Equal(valid, !result.Failed);
    }

    [Fact]
    public async Task A_class_is_written_in_capitals_in_the_schema_and_keeps_its_name()
    {
        var executor = await CreateAsync(o => o.PriorityClasses["MyBatch"] = new AthenaPriorityClass { Rank = 3, WorkGroup = "batch-group", ClientSelectable = true }, b => b.AddAthenaDirective());

        Assert.Contains("MYBATCH", executor.Schema.ToString());

        var json = (await executor.ExecuteAsync("query @athena(priority: MYBATCH) { plain { id } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal("MyBatch", _runner.LastStatement!.Priority);
        Assert.Equal("batch-group", _runner.LastStatement.WorkGroup);
    }

    [Fact]
    public void The_options_can_be_read_from_the_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Athena:Priority"] = "INTERACTIVE",
                ["Athena:PriorityClasses:INTERACTIVE:WorkGroup"] = "interactive",
                ["Athena:PriorityClasses:REPORT:Rank"] = "10",
                ["Athena:PriorityClasses:REPORT:MaxConcurrentQueries"] = "2",
                ["Athena:PriorityClasses:REPORT:ClientSelectable"] = "true"
            })
            .Build();
        using var services = new ServiceCollection()
            .Configure<AthenaOptions>(configuration.GetSection("Athena"))
            .BuildServiceProvider();

        var options = services.GetRequiredService<IOptions<AthenaOptions>>().Value;

        Assert.Equal("INTERACTIVE", options.Priority);
        Assert.Equal("interactive", options.PriorityClasses["INTERACTIVE"].WorkGroup);
        Assert.Equal((10, 2, true), (options.PriorityClasses["REPORT"].Rank, options.PriorityClasses["REPORT"].MaxConcurrentQueries, options.PriorityClasses["REPORT"].ClientSelectable));
    }

    [Fact]
    public void The_attribute_assigns_the_class()
    {
        Assert.Equal("REPORT", new AthenaSettingsAttribute { Priority = "REPORT" }.Settings.Priority);
        Assert.Null(new AthenaSettingsAttribute().Settings.Priority);
    }

    [Fact]
    public void A_layer_that_says_nothing_keeps_the_class()
    {
        var options = new AthenaOptions { Priority = "REPORT" };

        new AthenaSettings().ApplyTo(options);
        Assert.Equal("REPORT", options.Priority);

        new AthenaSettings { Priority = "PREMIUM" }.ApplyTo(options);
        Assert.Equal("PREMIUM", options.Priority);
    }

    // ---- the workgroups of the classes are checked at the start

    [Fact]
    public async Task The_workgroups_of_the_classes_are_checked_with_the_others()
    {
        var athena = Substitute.For<IAmazonAthena>();

        athena.GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new GetWorkGroupResponse
            {
                WorkGroup = new WorkGroup
                {
                    Name = call.Arg<GetWorkGroupRequest>().WorkGroup,
                    State = WorkGroupState.ENABLED,
                    Configuration = new WorkGroupConfiguration
                    {
                        EnforceWorkGroupConfiguration = true,
                        EngineVersion = new EngineVersion { EffectiveEngineVersion = "Athena engine version 3" },
                        ResultConfiguration = new ResultConfiguration { OutputLocation = "s3://results/" }
                    }
                }
            });
        _options.WorkGroup = "main";
        _options.PriorityClasses["REPORT"].WorkGroup = "reports";
        _options.PriorityClasses["PREMIUM"].WorkGroup = "reports";

        var checker = new AthenaWorkGroupChecker(athena, Microsoft.Extensions.Options.Options.Create(_options));
        await checker.CheckAsync();

        var names = athena.ReceivedCalls()
            .Select(c => c.GetArguments()[0])
            .OfType<GetWorkGroupRequest>()
            .Select(r => r.WorkGroup)
            .Order()
            .ToArray();

        Assert.Equal(["interactive", "main", "reports"], names);
    }

    // ---- the real runner

    [Fact]
    public async Task The_runner_starts_the_urgent_query_before_the_report_that_came_first()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new List<string>();
        var athena = Substitute.For<IAmazonAthena>();

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var request = call.Arg<StartQueryExecutionRequest>();

                lock (started)
                {
                    started.Add(request.QueryString);
                }

                if (request.QueryString == "SELECT 'holder'")
                {
                    await gate.Task;
                }

                return new StartQueryExecutionResponse { QueryExecutionId = request.QueryString };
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

        _options.PollInterval = TimeSpan.FromMilliseconds(1);
        await using var runner = new AthenaQueryRunner(athena, Microsoft.Extensions.Options.Options.Create(_options));

        var holder = runner.ExecuteAsync("SELECT 'holder'");
        await WaitUntil(() => started.Count == 1);

        var report = runner.ExecuteAsync(new AthenaStatement("SELECT 'report'", []) { Priority = "REPORT", WorkGroup = "reports" });
        var interactive = runner.ExecuteAsync(new AthenaStatement("SELECT 'interactive'", []) { Priority = "INTERACTIVE" });

        gate.SetResult();
        await Task.WhenAll(holder, report, interactive).WaitAsync(s_wait);

        Assert.Equal(["SELECT 'holder'", "SELECT 'interactive'", "SELECT 'report'"], started);
    }

    // ---- helpers

    private static async Task RunAsync(AthenaQueryScheduler scheduler, string? principal, string? priority, string name, List<string> order)
    {
        var place = await scheduler.EnterAsync(principal, priority, CancellationToken.None);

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

        // Nothing more starts while the place is taken.
        await Task.Delay(50);
    }

    private Task<IRequestExecutor> CreateAsync(Action<AthenaOptions>? configure, Action<IRequestExecutorBuilder>? configureSchema = null)
        => TestGateway.CreateExecutorAsync<Query>(_runner, configure, configureSchema);

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null, Action<IRequestExecutorBuilder>? configureSchema = null)
    {
        _runner.Statements.Clear();

        var executor = await CreateAsync(configure, configureSchema);

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    private static async Task<string> HashOfAsync(string document)
    {
        var box = new System.Runtime.CompilerServices.StrongBox<string?>();
        s_hash.Value = box;
        var executor = await TestGateway.CreateExecutorAsync<Query>(new FakeRunner(), Classes);

        await executor.ExecuteAsync(document);

        return box.Value ?? string.Empty;
    }

    private sealed class GateRunner : IAthenaQueryRunner
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string?> Priorities { get; } = [];

        public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            lock (Priorities)
            {
                Priorities.Add(statement.Priority);
            }

            Started.TrySetResult();
            await Release.Task;

            return new AthenaResultSet([], []);
        }
    }

    private sealed class CapturingRunner : IAthenaQueryRunner
    {
        public List<AthenaStatement> Statements { get; } = [];

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            lock (Statements)
            {
                Statements.Add(statement);
            }

            return Task.FromResult(new AthenaResultSet([], []));
        }
    }

    public class Query
    {
        public IExecutable<Order> GetPlain(IResolverContext context)
        {
            if (s_hash.Value is { } box)
            {
                box.Value = context.Operation.Hash;
            }

            return context.AthenaQuery<Order>("orders");
        }

        public IExecutable<Order> GetOther(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [AthenaSettings(Priority = "REPORT")]
        public IExecutable<Order> GetReporting(IResolverContext context) => context.AthenaQuery<Order>("orders");

        public IExecutable<Order> GetCoded(IResolverContext context) => context.AthenaQuery<Order>("orders").WithPriority("REPORT");

        public IExecutable<Order> GetCodedGroup(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithPriority("REPORT").WithWorkGroup("explicit");
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;
    }
}

using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// TEN-04: the layer of the user comes after the entity, the field and the operation.
public class UserSettingsTests
{
    private static readonly AsyncLocal<System.Runtime.CompilerServices.StrongBox<string?>?> s_hash = new();

    private sealed class Tenant
    {
        public string? Value { get; set; }
    }

    private sealed class Run(IRequestExecutor executor, FakeRunner runner, Tenant tenant, List<AthenaUserSettingsContext> seen)
    {
        public IRequestExecutor Executor => executor;

        public FakeRunner Runner => runner;

        public Tenant Tenant => tenant;

        public List<AthenaUserSettingsContext> Seen => seen;

        public async Task<string> ExecuteAsync(string query) => (await executor.ExecuteAsync(query)).ToJson();
    }

    private static async Task<Run> StartAsync(
        Func<AthenaUserSettingsContext, AthenaUserSettings?>? user,
        Action<AthenaOptions>? configure = null,
        string? tenantName = "acme",
        FakeRunner? fake = null)
    {
        var runner = fake ?? new FakeRunner();
        var tenant = new Tenant { Value = tenantName };
        var seen = new List<AthenaUserSettingsContext>();
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddSingleton(tenant)
            .AddAthenaPrincipal(sp => sp.GetRequiredService<Tenant>().Value);

        if (user is not null)
        {
            services.AddAthenaUserSettings(context =>
            {
                lock (seen)
                {
                    seen.Add(context);
                }

                return user(context);
            });
        }

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>());

        return new Run(executor, runner, tenant, seen);
    }

    // ---- what the function is given

    [Fact]
    public async Task The_function_gets_the_principal_the_entity_and_the_field()
    {
        var run = await StartAsync(_ => null);

        await run.ExecuteAsync("{ logs { id } }");

        var context = Assert.Single(run.Seen, c => c.FieldKey == "Query.logs");
        Assert.Equal("acme", context.Principal);
        Assert.Equal(typeof(Log), context.EntityType);
    }

    [Fact]
    public async Task The_function_gets_the_values_that_the_layers_before_it_made()
    {
        var run = await StartAsync(
            _ => null,
            o =>
            {
                o.DefaultLimit = 10;
                o.MaxLimit = 1000;
                o.Fields["Query.logs"] = new AthenaSettings { MaxLimit = 200 };
            });

        await run.ExecuteAsync("{ logs { id } }");

        var context = Assert.Single(run.Seen, c => c.FieldKey == "Query.logs");
        Assert.Equal(10, context.Current.DefaultLimit);
        Assert.Equal(200, context.Current.MaxLimit);
    }

    [Fact]
    public async Task What_the_function_does_to_the_values_it_is_given_changes_nothing()
    {
        var limits = new List<int>();
        var run = await StartAsync(context =>
        {
            limits.Add(context.Current.MaxLimit);
            context.Current.MaxLimit = 1;
            context.Current.WorkGroup = "hacked";

            return null;
        });

        await run.ExecuteAsync("{ logs { id } }");
        await run.ExecuteAsync("{ logs { id } }");

        Assert.NotEqual("hacked", run.Runner.LastStatement!.WorkGroup);
        Assert.NotEmpty(limits);
        Assert.DoesNotContain(1, limits);
    }

    [Fact]
    public async Task A_request_without_a_principal_is_asked_about_too()
    {
        var run = await StartAsync(c => c.Principal is null ? new AthenaUserSettings { Query = { DefaultLimit = 3 } } : null, tenantName: null);

        await run.ExecuteAsync("{ logs { id } }");

        Assert.Contains("LIMIT 3", run.Runner.Sql);
    }

    // ---- what it does

    [Fact]
    public async Task The_answer_of_the_function_is_applied_to_the_query()
    {
        var run = await StartAsync(c => new AthenaUserSettings { Query = { DefaultLimit = 7, WorkGroup = $"wg-{c.Principal}" } });

        await run.ExecuteAsync("{ logs { id } }");

        Assert.Contains("LIMIT 7", run.Runner.Sql);
        Assert.Equal("wg-acme", run.Runner.LastStatement!.WorkGroup);
    }

    [Fact]
    public async Task Each_user_gets_what_the_function_says_for_that_user()
    {
        var run = await StartAsync(c => new AthenaUserSettings { Query = { DefaultLimit = c.Principal == "acme" ? 5 : 9 } });

        await run.ExecuteAsync("{ logs { id } }");
        Assert.Contains("LIMIT 5", run.Runner.Sql);

        run.Tenant.Value = "globex";
        await run.ExecuteAsync("{ logs { id } }");
        Assert.Contains("LIMIT 9", run.Runner.Sql);
    }

    [Fact]
    public async Task An_answer_of_nothing_leaves_the_settings_as_they_are()
    {
        var run = await StartAsync(_ => null, o => o.DefaultLimit = 11);

        await run.ExecuteAsync("{ logs { id } }");

        Assert.Contains("LIMIT 11", run.Runner.Sql);
    }

    [Fact]
    public async Task The_user_layer_has_the_last_word_over_the_entity_the_field_and_the_operation()
    {
        const string document = "{ tight { id } }";
        var hash = await HashOfAsync(document);

        // The field says 2, the operation says 9, the user says 5.
        var run = await StartAsync(
            _ => new AthenaUserSettings { Query = { DefaultLimit = 5 } },
            o => o.Operations[hash] = new AthenaOperationSettings { Query = { DefaultLimit = 9 } });

        await run.ExecuteAsync(document);

        Assert.Contains("LIMIT 5", run.Runner.Sql);
    }

    [Fact]
    public async Task The_code_of_the_resolver_has_the_last_word_over_the_user_layer()
    {
        var run = await StartAsync(_ => new AthenaUserSettings { Query = { DefaultLimit = 5 } });

        await run.ExecuteAsync("{ coded { id } }");

        // The resolver says WithSettings(DefaultLimit = 4).
        Assert.Contains("LIMIT 4", run.Runner.Sql);
    }

    [Fact]
    public async Task The_function_may_lift_a_limit_of_the_layers_before_it()
    {
        var run = await StartAsync(
            c => new AthenaUserSettings { Query = { MaxLimit = c.Current.MaxLimit * 10 } },
            o => { o.DefaultLimit = 10; o.MaxLimit = 20; });

        var json = await run.ExecuteAsync("{ logs(take: 150) { id } }");

        Assert.True(run.Runner.Sql is not null, json);
        Assert.Contains("LIMIT 150", run.Runner.Sql);
    }

    // ---- the budget of the request

    [Fact]
    public async Task A_user_has_a_number_of_queries_of_its_own()
    {
        var run = await StartAsync(c => new AthenaUserSettings { MaxQueriesPerRequest = c.Principal == "acme" ? 1 : 5 });
        const string twoQueries = "{ a: logs { id } b: logs(take: 5) { id } }";

        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, await run.ExecuteAsync(twoQueries));

        run.Tenant.Value = "globex";
        Assert.DoesNotContain("errors", await run.ExecuteAsync(twoQueries));
    }

    [Fact]
    public async Task The_number_of_queries_of_a_user_may_be_above_the_global_one()
    {
        var run = await StartAsync(_ => new AthenaUserSettings { MaxQueriesPerRequest = 5 }, o => o.MaxQueriesPerRequest = 1);

        Assert.DoesNotContain("errors", await run.ExecuteAsync("{ a: logs { id } b: logs(take: 5) { id } }"));
    }

    [Fact]
    public async Task A_user_has_a_scan_budget_of_its_own()
    {
        var run = await StartAsync(
            _ => new AthenaUserSettings { MaxScannedBytesPerRequest = 1000 },
            fake: new FakeRunner
            {
                ResultSet = new AthenaResultSet(["id"], [["a"]], new AthenaQueryStatistics("q-1", 5000, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false))
            });

        // The first query scans 5000 bytes, the second one finds the budget used up.
        Assert.Contains(AthenaErrorCodes.ScanBudgetExceeded, await run.ExecuteAsync("{ twice { id } }"));
    }

    [Fact]
    public async Task The_function_sees_the_budget_the_operation_gave_the_request()
    {
        const string document = "{ logs { id } }";
        var hash = await HashOfAsync(document);
        var run = await StartAsync(
            _ => null,
            o =>
            {
                o.MaxQueriesPerRequest = 20;
                o.Operations[hash] = new AthenaOperationSettings { MaxQueriesPerRequest = 3 };
            });

        await run.ExecuteAsync(document);

        Assert.Contains(run.Seen, c => c.FieldKey is null && c.Current.MaxQueriesPerRequest == 3);
    }

    // ---- outside of a resolver

    [Fact]
    public async Task A_query_of_the_factory_has_the_user_layer_too()
    {
        var run = await StartAsync(c => new AthenaUserSettings { Query = { DefaultLimit = c.EntityType == typeof(Log) ? 6 : 99 } });

        await run.ExecuteAsync("{ fromFactory { id } }");

        Assert.Contains("LIMIT 6", run.Runner.Sql);
        Assert.Contains(run.Seen, c => c.EntityType == typeof(Log) && c.FieldKey is null);
    }

    // ---- what the function may not do

    [Fact]
    public async Task A_value_that_could_not_start_the_host_is_refused_for_the_query()
    {
        var run = await StartAsync(_ => new AthenaUserSettings { Query = { MaxLimit = 0 } });

        var json = await run.ExecuteAsync("{ logs { id } }");

        Assert.Contains("errors", json);
        Assert.Empty(run.Runner.Statements);
    }

    [Fact]
    public async Task A_budget_below_one_is_refused_for_the_request()
    {
        var run = await StartAsync(_ => new AthenaUserSettings { MaxQueriesPerRequest = 0 });

        var json = await run.ExecuteAsync("{ logs { id } }");

        Assert.Contains("errors", json);
        Assert.Empty(run.Runner.Statements);
    }

    [Fact]
    public async Task Without_a_function_nothing_changes()
    {
        var run = await StartAsync(null, o => o.DefaultLimit = 13);

        await run.ExecuteAsync("{ logs { id } }");

        Assert.Contains("LIMIT 13", run.Runner.Sql);
    }

    // ---- support

    private static async Task<string> HashOfAsync(string document)
    {
        var box = new System.Runtime.CompilerServices.StrongBox<string?>();
        s_hash.Value = box;
        var run = await StartAsync(null);

        await run.ExecuteAsync(document);

        return box.Value ?? string.Empty;
    }

    public class Query
    {
        public async Task<IEnumerable<Log>> GetLogs(IResolverContext context, CancellationToken ct, int? take = null)
        {
            Note(context);

            var query = context.AthenaQuery<Log>("logs");

            return await (take is { } n ? query.Take(n) : query).ToListAsync(ct);
        }

        [AthenaSettings(DefaultLimit = 2)]
        public async Task<IEnumerable<Log>> GetTight(IResolverContext context, CancellationToken ct)
        {
            Note(context);

            return await context.AthenaQuery<Log>("logs").ToListAsync(ct);
        }

        [AthenaSettings(DefaultLimit = 2)]
        public async Task<IEnumerable<Log>> GetCoded(IResolverContext context, CancellationToken ct)
            => await context.AthenaQuery<Log>("logs").WithSettings(s => s.DefaultLimit = 4).ToListAsync(ct);

        public async Task<IEnumerable<Log>> GetTwice(IResolverContext context, CancellationToken ct)
        {
            await context.AthenaQuery<Log>("logs").ToListAsync(ct);

            return await context.AthenaQuery<Log>("logs").Take(3).ToListAsync(ct);
        }

        public async Task<IEnumerable<Log>> GetFromFactory(IAthenaQueryFactory factory, CancellationToken ct)
            => await factory.Query<Log>("logs").ToListAsync(ct);

        private static void Note(IResolverContext context)
        {
            if (s_hash.Value is { } box)
            {
                box.Value = context.Operation.Hash;
            }
        }
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;
    }
}

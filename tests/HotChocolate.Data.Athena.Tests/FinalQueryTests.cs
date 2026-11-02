using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// HC-17
public class FinalQueryTests
{
    private readonly FakeRunner _runner;

    public FinalQueryTests()
    {
        _runner = new FakeRunner
        {
            Handler = sql => sql.StartsWith("SELECT count(*)")
                ? new AthenaResultSet(["_col0"], [["57"]])
                : sql.Contains("\"logs\"")
                    ? new AthenaResultSet(["id", "species", "zone"], [["l-1", "lion", "A"]])
                    : sql.Contains("\"zones\"")
                        ? new AthenaResultSet(["name", "id", "keeperid"], [["Savanna", "A", "k-1"]])
                        : new AthenaResultSet(["id", "kind", "tenant"], [["e-1", "click", "t1"], ["e-2", "view", "t1"], ["e-3", "click", "t2"]])
        };
    }

    // ---- what the second stage gets

    [Fact]
    public async Task The_final_stage_sees_the_entity_the_field_and_the_query_with_the_arguments_of_the_client()
    {
        AthenaFinalQuery? seen = null;
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final =>
        {
            seen = final;
            return final.Query;
        }));

        await Execute(executor, """{ events(where: { kind: { eq: "click" } }, order: [{ id: DESC }], take: 5, skip: 2, distinct: true) { id } }""");

        Assert.NotNull(seen);
        Assert.Equal(typeof(Event), seen.EntityType);
        Assert.Equal("Query.events", seen.Field);
        Assert.Equal(5, seen.Query.Take);
        Assert.Equal(2, seen.Query.Skip);
        Assert.True(seen.Query.IsDistinct);
        Assert.Equal(["\"kind\" = 'click'"], seen.Query.Predicates);
        Assert.Equal(["id"], seen.Query.Columns.Select(c => c.Trim('"')));
        Assert.Equal("id", seen.Query.OrderBy.Single().Column.Name);
        Assert.True(seen.Query.OrderBy.Single().Descending);
        Assert.Null(seen.Principal);
    }

    [Fact]
    public async Task The_snapshot_and_the_sample_of_the_client_are_in_the_query()
    {
        AthenaQueryDefinition? seen = null;
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final => seen = final.Query));

        await Execute(executor, """{ events(asOf: "2024-05-01T10:00:00Z", sample: 10) { id } }""");

        Assert.Contains("FOR TIMESTAMP AS OF", seen!.TimeTravel);
        Assert.NotNull(seen.Sample);
    }

    [Fact]
    public async Task The_final_stage_knows_the_principal_of_the_request()
    {
        string? principal = null;
        var executor = await CreateAsync(s =>
        {
            s.AddAthenaPrincipal(_ => "tenant-7");
            s.AddAthenaFinalQuery(final =>
            {
                principal = final.Principal;
                return final.Query;
            });
        });

        await Execute(executor, "{ events { id } }");

        Assert.Equal("tenant-7", principal);
    }

    [Fact]
    public async Task The_final_stage_comes_after_the_row_filters()
    {
        AthenaQueryDefinition? seen = null;
        var executor = await CreateAsync(s =>
        {
            s.AddAthenaRowFilter<Event>((filter, _) => filter.Where(e => e.Tenant, "t1"));
            s.AddAthenaFinalQuery(final => seen = final.Query);
        });

        await Execute(executor, """{ events(where: { kind: { eq: "click" } }) { id } }""");

        // The row filter is in front of the filter of the client, and both are there for the second stage.
        Assert.Equal(["\"tenant\" = 't1'", "\"kind\" = 'click'"], seen!.Predicates);
    }

    [Fact]
    public async Task The_interceptors_see_what_the_ones_before_them_made()
    {
        var steps = new List<int?>();
        var executor = await CreateAsync(s =>
        {
            s.AddAthenaFinalQuery(final =>
            {
                steps.Add(final.Query.Take);
                return final.Query with { Take = 40 };
            });
            s.AddAthenaFinalQuery(final =>
            {
                steps.Add(final.Query.Take);
                return final.Query with { Take = 30 };
            });
        });

        await Execute(executor, "{ events(take: 50) { id } }");

        Assert.Equal([50, 40], steps);
        Assert.EndsWith("LIMIT 30", _runner.Sql);
    }

    [Fact]
    public async Task An_interceptor_without_a_second_stage_is_left_alone()
    {
        var executor = await CreateAsync(s => s.AddSingleton<IAthenaQueryInterceptor, FirstStageOnly>());

        await Execute(executor, "{ events { id } }");

        Assert.Equal("""SELECT "id" FROM "events" WHERE "tenant" = 'first' LIMIT 100""", _runner.Sql);
    }

    // ---- what it can do

    [Fact]
    public async Task The_final_stage_can_lower_the_limit_the_client_chose()
    {
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final => final.Query with { Take = Math.Min(final.Query.Take ?? 100, 10) }));

        await Execute(executor, "{ events(take: 500) { id } }");

        Assert.Equal("""SELECT "id" FROM "events" LIMIT 10""", _runner.Sql);
    }

    [Fact]
    public async Task The_final_stage_can_add_a_predicate()
    {
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final =>
            final.Query.IsDistinct ? final.Query.Where<Event>(e => e.Tenant == "t1") : final.Query));

        await Execute(executor, "{ events(distinct: true) { kind } }");
        await Execute(executor, "{ events { kind } }");

        Assert.Equal(
            ["""SELECT DISTINCT "kind" FROM "events" WHERE "tenant" = 't1' LIMIT 100""", """SELECT "kind" FROM "events" LIMIT 100"""],
            _runner.Statements.Order(StringComparer.Ordinal).Reverse());
    }

    [Fact]
    public async Task A_predicate_of_the_final_stage_counts_for_the_partition_check()
    {
        var withPartition = (await (await CreateAsync(_ => { }, partitionFilter: true)).ExecuteAsync("{ logs { id } }")).ToJson();

        var executor = await CreateAsync(
            s => s.AddAthenaFinalQuery(final => final.Query.WhereEquals(AthenaEntityMapFor<Logged>("Day"), "2024-01-15")),
            partitionFilter: true);
        var json = (await executor.ExecuteAsync("{ logs { id } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, withPartition);
        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal("""SELECT "id" FROM "logs" WHERE "day" = '2024-01-15' LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_final_stage_can_refuse_the_query()
    {
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final =>
            final.Query.TimeTravel is not null ? throw final.Refuse("History is not for you.") : final.Query));

        var json = (await executor.ExecuteAsync("""{ events(asOf: "2024-05-01T10:00:00Z") { id } }""")).ToJson();

        Assert.Contains(AthenaErrorCodes.QueryRefused, json);
        Assert.Contains("History is not for you.", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- where it works

    [Fact]
    public async Task A_page_takes_the_limit_of_the_final_stage_and_counts_with_its_predicates()
    {
        var calls = 0;
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final =>
        {
            calls++;
            return final.Query.WhereEquals(AthenaEntityMapFor<Event>("Tenant"), "t1") with { Take = Math.Min(final.Query.Take ?? 100, 2) };
        }));

        var json = (await executor.ExecuteAsync("{ eventsPage(skip: 4, take: 20) { items { id } pageInfo { hasNextPage } totalCount } }")).ToJson();

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Contains("""SELECT "id" FROM "events" WHERE "tenant" = 't1' ORDER BY "id" ASC OFFSET 4 LIMIT 3""", _runner.Statements);
        Assert.Contains("""SELECT count(*) FROM "events" WHERE "tenant" = 't1'""", _runner.Statements);
        Assert.Contains("\"hasNextPage\": true", json);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_page_without_arguments_goes_through_the_final_stage_too()
    {
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final => final.Query.Where<Event>(e => e.Tenant == "t1")));

        await Execute(executor, "{ eventsPage { items { id } totalCount } }");

        Assert.All(_runner.Statements, sql => Assert.Contains("\"tenant\" = 't1'", sql));
        Assert.Equal(2, _runner.Statements.Count);
    }

    [Fact]
    public async Task A_connection_goes_through_the_final_stage()
    {
        string? field = null;
        int? take = -1;
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final =>
        {
            field = final.Field;
            take = final.Query.Take;
            return final.Query.Where<Event>(e => e.Tenant == "t1");
        }));

        await Execute(executor, "{ eventsConnection(first: 2) { nodes { id } totalCount } }");

        Assert.Equal("Query.eventsConnection", field);
        // `first` is read by the pager after this stage: the page size is not part of the description of a connection.
        Assert.Null(take);
        Assert.All(_runner.Statements, sql => Assert.Contains("\"tenant\" = 't1'", sql));
        Assert.Equal(2, _runner.Statements.Count);
    }

    [Fact]
    public async Task An_aggregation_goes_through_the_final_stage()
    {
        AthenaFinalQuery? seen = null;
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final =>
        {
            seen = final;
            return final.Query.Where<Event>(e => e.Tenant == "t1");
        }));

        await Execute(executor, "{ eventsAggregate(groupBy: [KIND]) { keys { kind } count } }");

        Assert.Equal(typeof(Event), seen!.EntityType);
        Assert.Equal("Query.eventsAggregate", seen.Field);
        Assert.True(seen.Query.IsAggregate);
        Assert.Equal(["\"kind\""], seen.Query.GroupBy);
        Assert.Contains("""WHERE "tenant" = 't1' GROUP BY "kind" """.Trim(), _runner.Sql);
    }

    [Fact]
    public async Task An_aggregation_can_be_refused_by_its_keys()
    {
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final =>
            final.Query is { IsAggregate: true, GroupBy.Count: > 0 } ? throw final.Refuse("No groups.") : final.Query));

        var json = (await executor.ExecuteAsync("{ eventsAggregate(groupBy: [KIND]) { keys { kind } } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.QueryRefused, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_relation_goes_through_the_final_stage_with_its_own_entity_and_field()
    {
        var seen = new List<(Type Entity, string Field)>();
        var executor = await TestGateway.CreateExecutorAsync<DeclarativeRelationTests.Query>(
            _runner,
            configureSchema: b => b.Services.AddAthenaFinalQuery(final =>
            {
                lock (seen)
                {
                    seen.Add((final.EntityType, final.Field));
                }

                return final.Query;
            }));

        var json = (await executor.ExecuteAsync("{ zones { name logs { id } } }")).ToJson();

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Contains((typeof(DeclarativeRelationTests.Zone), "Query.zones"), seen);
        Assert.Contains((typeof(DeclarativeRelationTests.AnimalLog), "Zone.logs"), seen);
    }

    [Fact]
    public async Task A_relation_can_be_refused_by_the_final_stage()
    {
        var executor = await TestGateway.CreateExecutorAsync<DeclarativeRelationTests.Query>(
            _runner,
            configureSchema: b => b.Services.AddAthenaFinalQuery(final =>
                final.EntityType == typeof(DeclarativeRelationTests.AnimalLog) ? throw final.Refuse("No logs.") : final.Query));

        var json = (await executor.ExecuteAsync("{ zones { name logs { id } } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.QueryRefused, json);
    }

    [Fact]
    public async Task A_query_of_the_factory_has_no_client_and_no_second_stage()
    {
        var called = false;
        var executor = await CreateAsync(s => s.AddAthenaFinalQuery(final =>
        {
            called = true;
            return final.Query;
        }));
        var services = executor.Schema.Services.GetRequiredService<IRootServiceProviderAccessor>().ServiceProvider;

        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Query<Event>("events").ToListAsync();

        Assert.False(called);
        Assert.Equal("""SELECT "id", "kind", "tenant" FROM "events" LIMIT 100""", _runner.Sql);
    }

    // ---- support

    private async Task<IRequestExecutor> CreateAsync(Action<IServiceCollection> configure, bool partitionFilter = false)
    {
        var services = new ServiceCollection();
        configure(services);

        var builder = services
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = partitionFilter)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false);

        return await TestGateway.BuildAsync(builder);
    }

    private static async Task Execute(IRequestExecutor executor, string query)
    {
        var json = (await executor.ExecuteAsync(query)).ToJson();

        Assert.DoesNotContain("\"errors\"", json);
    }

    private static Metadata.AthenaColumn AthenaEntityMapFor<T>(string property)
        => Metadata.AthenaEntityMap.For(typeof(T)).Columns.Single(c => c.Property.Name == property);

    private sealed class FirstStageOnly : IAthenaQueryInterceptor
    {
        public AthenaQueryDefinition Apply(Type entityType, AthenaQueryDefinition query, IServiceProvider services)
            => entityType == typeof(Event) ? query.Where<Event>(e => e.Tenant == "first") : query;
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        public string? Tenant { get; set; }
    }

    public class Logged
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string Day { get; set; } = string.Empty;
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Logged> GetLogs(IResolverContext context) => context.AthenaQuery<Logged>("logs");

        [UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Distinct | AthenaArguments.TimeTravel | AthenaArguments.Sample)]
        [UseFiltering]
        [UseSorting]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseOffsetPaging(IncludeTotalCount = true)]
        [UseFiltering]
        [UseSorting]
        public Task<CollectionSegment<Event>> GetEventsPage(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, cancellationToken);

        [UsePaging(IncludeTotalCount = true)]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<Event>> GetEventsConnection(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, cancellationToken);

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventsAggregate(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(cancellationToken);
    }
}

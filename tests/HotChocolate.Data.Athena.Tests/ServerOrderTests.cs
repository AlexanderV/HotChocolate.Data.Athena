using System.Reflection;
using System.Text;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// GQL-16
public class ServerOrderTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["2"]])
            : new AthenaResultSet(
                ["id", "region", "created", "amount", "parent"],
                [["e-1", "eu", "2026-01-02 00:00:00.000", "1", "p-1"], ["e-2", "us", "2026-01-01 00:00:00.000", "2", "p-1"]])
    };

    // ---- the default order

    [Fact]
    public async Task The_default_order_applies_when_the_client_does_not_sort()
    {
        var json = await ExecuteAsync("{ newest { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "created" DESC, "id" ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_order_of_the_client_replaces_the_default_one()
    {
        var json = await ExecuteAsync("{ newest(order: [{ region: ASC }]) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "region" ASC LIMIT 100""", _runner.Sql);
    }

    // ---- the forced order

    [Fact]
    public async Task The_forced_order_comes_first_and_the_client_orders_the_ties()
    {
        var json = await ExecuteAsync("{ byRegion(order: [{ amount: DESC }]) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "region" ASC, "amount" DESC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_client_cannot_turn_a_forced_column_around()
    {
        var json = await ExecuteAsync("{ byRegion(order: [{ region: DESC }, { id: DESC }]) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "region" ASC, "id" DESC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Without_an_order_of_the_client_the_default_one_follows_the_forced_one()
    {
        var json = await ExecuteAsync("{ byRegionNewest { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "region" ASC, "created" DESC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task ThenBy_adds_to_the_forced_order_and_OrderBy_replaces_it()
    {
        Assert.DoesNotContain("errors", await ExecuteAsync("{ thenBy { id } }"));
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "region" ASC, "amount" DESC LIMIT 100""", _runner.Sql);

        Assert.DoesNotContain("errors", await ExecuteAsync("{ replaced { id } }"));
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "amount" ASC LIMIT 100""", _runner.Sql);
    }

    // ---- the layers of the settings

    [Fact]
    public async Task The_entity_sets_an_order_for_all_its_fields()
    {
        Assert.DoesNotContain("errors", await ExecuteAsync("{ ordered { id } }"));
        Assert.Equal("""SELECT "id" FROM "ordered" ORDER BY "created" DESC, "id" ASC LIMIT 100""", _runner.Sql);

        Assert.DoesNotContain("errors", await ExecuteAsync("{ ordered(order: [{ region: ASC }]) { id } }"));
        Assert.Equal("""SELECT "id" FROM "ordered" ORDER BY "region" ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_field_replaces_the_order_of_the_entity_and_an_empty_one_removes_it()
    {
        Assert.DoesNotContain("errors", await ExecuteAsync("{ orderedByAmount { id } }"));
        Assert.Equal("""SELECT "id" FROM "ordered" ORDER BY "amount" ASC LIMIT 100""", _runner.Sql);

        Assert.DoesNotContain("errors", await ExecuteAsync("{ orderedByNothing { id } }"));
        Assert.Equal("""SELECT "id" FROM "ordered" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_configuration_sets_the_order_of_a_field()
    {
        var json = await ExecuteAsync(
            "{ events(order: [{ id: ASC }]) { id } }",
            o => o.Fields["Query.events"] = new AthenaSettings { ForcedOrder = "region desc, Created" });

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "region" DESC, "created" ASC, "id" ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task WithSettings_sets_the_order_of_one_query()
    {
        var json = await ExecuteAsync("{ withSettings { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "ordered" ORDER BY "region" ASC LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData("Missing", "`Missing` in the order of the server is not a column of `Event`.")]
    [InlineData("Region UP", "`Region UP` in the order of the server is not `Property`, then `ASC` or `DESC`, then `NULLS FIRST` or `NULLS LAST`, then `IGNORE CASE`.")]
    [InlineData("Tags", "`Tags` in the order of the server is an array, an object or a binary value, which cannot be sorted.")]
    [InlineData("Region,", "The order of the server `Region,` has an empty item.")]
    public async Task An_order_that_does_not_fit_the_entity_is_a_mistake_of_the_server(string order, string message)
    {
        var executor = await CreateAsync(o => o.Fields["Query.events"] = new AthenaSettings { DefaultOrder = order });
        var result = await executor.ExecuteAsync("{ events { id } }");
        var exception = Assert.IsType<InvalidOperationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Equal(message, exception.Message);
        Assert.Empty(_runner.Statements);
    }

    // ---- pages without an order

    [Fact]
    public async Task Offset_pages_without_an_order_are_sorted_by_the_key()
    {
        var json = await ExecuteAsync("{ page(skip: 2, take: 2) { items { region } } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "region" FROM "events" ORDER BY "id" ASC OFFSET 2 LIMIT 3""", _runner.Sql);
    }

    [Fact]
    public async Task Offset_pages_keep_the_order_of_the_client_and_of_the_server()
    {
        Assert.DoesNotContain("errors", await ExecuteAsync("{ page(take: 2, order: [{ region: DESC }]) { items { id } } }"));
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "region" DESC LIMIT 3""", _runner.Sql);

        Assert.DoesNotContain("errors", await ExecuteAsync("{ newestPage(take: 2) { items { id } } }"));
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "created" DESC LIMIT 3""", _runner.Sql);
    }

    // A sort costs: a list is a page only when it has a `skip`, also of 0.
    [Fact]
    public async Task A_list_with_skip_is_sorted_by_the_key_and_one_without_is_not()
    {
        Assert.DoesNotContain("errors", await ExecuteAsync("{ paged(skip: 0, take: 2) { region } }"));
        Assert.Equal("""SELECT "region" FROM "events" ORDER BY "id" ASC LIMIT 2""", _runner.Sql);

        Assert.DoesNotContain("errors", await ExecuteAsync("{ paged(take: 2) { region } }"));
        Assert.Equal("""SELECT "region" FROM "events" LIMIT 2""", _runner.Sql);
    }

    [Fact]
    public async Task Distinct_pages_are_sorted_by_the_selected_columns()
    {
        var json = await ExecuteAsync("{ distinctPage(take: 2) { items { region amount } } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT DISTINCT "region", "amount" FROM "events" ORDER BY "region" ASC, "amount" ASC LIMIT 3""", _runner.Sql);
    }

    [Fact]
    public async Task Pages_of_an_entity_without_a_key_stay_unsorted()
    {
        var json = await ExecuteAsync("{ keylessPage(take: 2) { items { region } } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "region" FROM "keyless" LIMIT 3""", _runner.Sql);
    }

    [Fact]
    public async Task A_factory_query_with_skip_is_sorted_by_the_key()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.Entities[nameof(Event)] = new AthenaSettings { ForcedOrder = "Region" })
            .BuildServiceProvider();
        var factory = services.GetRequiredService<IAthenaQueryFactory>();

        await factory.Query<Ordered>("ordered").Skip(10).Take(5).ToListAsync();
        Assert.Equal(
            """SELECT "id", "region", "created", "amount" FROM "ordered" ORDER BY "created" DESC, "id" ASC OFFSET 10 LIMIT 5""",
            _runner.Sql);

        await factory.Query<Event>("events").Skip(10).Take(5).ToListAsync();
        Assert.EndsWith("""FROM "events" ORDER BY "region" ASC OFFSET 10 LIMIT 5""", _runner.Sql);
    }

    // ---- cursor pages

    [Fact]
    public async Task Cursor_pages_follow_the_order_of_the_server_and_end_with_the_key()
    {
        var json = await ExecuteAsync("{ connection(first: 1) { edges { cursor } } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id", "created" FROM "events" ORDER BY "created" DESC, "id" ASC LIMIT 2""", _runner.Sql);

        var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes("""["2026-01-02T00:00:00", "e-1"]"""));
        json = await ExecuteAsync($"{{ connection(first: 1, after: \"{cursor}\") {{ nodes {{ id }} }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            "SELECT \"id\", \"created\" FROM \"events\" WHERE ((\"created\" < TIMESTAMP '2026-01-02 00:00:00' OR \"created\" IS NULL) "
            + "OR (\"created\" = TIMESTAMP '2026-01-02 00:00:00' AND \"id\" > 'e-1')) ORDER BY \"created\" DESC, \"id\" ASC LIMIT 2",
            _runner.Sql);
    }

    // ---- what else meets the order of the server

    [Fact]
    public async Task With_distinct_a_default_column_that_is_not_selected_is_left_out()
    {
        var json = await ExecuteAsync("{ distinctNewest { region } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT DISTINCT "region" FROM "events" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task With_distinct_a_forced_column_has_to_be_selected()
    {
        var json = await ExecuteAsync("{ distinctByAmount { region } }");

        Assert.Contains("ATHENA_INVALID_DISTINCT", json);
        Assert.Contains("The server sorts the rows by `Amount`: with `distinct` select it.", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_masked_column_is_sorted_by_its_mask()
    {
        var executor = await CreateAsync(configureServices: s => s.AddAthenaColumnMask<Event, string?>(e => e.Region, AthenaColumnMask.Null));
        var json = (await executor.ExecuteAsync("{ byRegion { id } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY (IF(false, "region")) ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_rows_of_a_relation_are_numbered_in_the_default_order_of_its_field()
    {
        var json = await ExecuteAsync("{ parents { events(take: 1) { id } } }");

        Assert.DoesNotContain("errors", json);
        Assert.Contains(
            """row_number() OVER (PARTITION BY "parent" ORDER BY "amount" DESC)""",
            _runner.Statements.Last(sql => sql.Contains("\"events\"")));
    }

    [Fact]
    public async Task The_rows_of_a_relation_follow_the_order_of_the_child_entity()
    {
        var json = await ExecuteAsync("{ parents { ordered(take: 1) { id } } }");

        Assert.DoesNotContain("errors", json);
        Assert.Contains(
            """row_number() OVER (PARTITION BY "region" ORDER BY "created" DESC, "id" ASC)""",
            _runner.Statements.Last(sql => sql.Contains("\"ordered\"")));
    }

    // The calls of the resolver come after the final stage, the settings before it.
    [Fact]
    public async Task The_final_stage_sees_the_order_of_the_settings_and_may_change_it()
    {
        var executor = await CreateAsync(configureServices: s => s.AddAthenaFinalQuery(final => final.Query with
        {
            DefaultOrderBy = [.. final.Query.DefaultOrderBy.Take(1)]
        }));
        var json = (await executor.ExecuteAsync("{ ordered { id } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "ordered" ORDER BY "created" DESC LIMIT 100""", _runner.Sql);
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
        => (await (await CreateAsync(configure)).ExecuteAsync(query)).ToJson();

    private async Task<IRequestExecutor> CreateAsync(
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        return await TestGateway.BuildAsync(services
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting());
    }

    public class Query
    {
        [UseSorting]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseSorting]
        public IExecutable<Event> GetNewest(IResolverContext context)
            => context.AthenaQuery<Event>("events").OrderByDefault(e => e.Created, descending: true).ThenByDefault(e => e.Id);

        [UseSorting]
        public IExecutable<Event> GetByRegion(IResolverContext context)
            => context.AthenaQuery<Event>("events").OrderBy(e => e.Region);

        public IExecutable<Event> GetByRegionNewest(IResolverContext context)
            => context.AthenaQuery<Event>("events").OrderBy(e => e.Region).OrderByDefault(e => e.Created, descending: true);

        [AthenaSettings(ForcedOrder = "Region")]
        public IExecutable<Event> GetThenBy(IResolverContext context)
            => context.AthenaQuery<Event>("events").ThenBy(e => e.Amount, descending: true);

        [AthenaSettings(ForcedOrder = "Region")]
        public IExecutable<Event> GetReplaced(IResolverContext context)
            => context.AthenaQuery<Event>("events").OrderBy(e => e.Amount);

        [UseSorting]
        public IExecutable<Ordered> GetOrdered(IResolverContext context) => context.AthenaQuery<Ordered>("ordered");

        [AthenaSettings(DefaultOrder = "Amount")]
        public IExecutable<Ordered> GetOrderedByAmount(IResolverContext context) => context.AthenaQuery<Ordered>("ordered");

        [AthenaSettings(DefaultOrder = "")]
        public IExecutable<Ordered> GetOrderedByNothing(IResolverContext context) => context.AthenaQuery<Ordered>("ordered");

        public IExecutable<Ordered> GetWithSettings(IResolverContext context)
            => context.AthenaQuery<Ordered>("ordered").WithSettings(s => s.DefaultOrder = "Region");

        [UseOffsetPaging]
        [UseSorting]
        public Task<CollectionSegment<Event>> GetPage(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, ct);

        [UseOffsetPaging]
        public Task<CollectionSegment<Event>> GetNewestPage(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").OrderByDefault(e => e.Created, descending: true).ToCollectionSegmentAsync(context, ct);

        [UseOffsetPaging]
        public Task<CollectionSegment<Event>> GetDistinctPage(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").Distinct().ToCollectionSegmentAsync(context, ct);

        [UseOffsetPaging]
        public Task<CollectionSegment<Keyless>> GetKeylessPage(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("keyless").ToCollectionSegmentAsync(context, ct);

        [UseAthenaArguments(AthenaArguments.Paging)]
        public IExecutable<Event> GetPaged(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UsePaging]
        public Task<Connection<Event>> GetConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").OrderByDefault(e => e.Created, descending: true).ToConnectionAsync(context, ct);

        public IExecutable<Event> GetDistinctNewest(IResolverContext context)
            => context.AthenaQuery<Event>("events").Distinct().OrderByDefault(e => e.Created, descending: true);

        public IExecutable<Event> GetDistinctByAmount(IResolverContext context)
            => context.AthenaQuery<Event>("events").Distinct().OrderBy(e => e.Amount);

        public IExecutable<Parent> GetParents(IResolverContext context) => context.AthenaQuery<Parent>("parents");
    }

    public class Event
    {
        public string Id { get; set; } = "";

        public string? Region { get; set; }

        public DateTime? Created { get; set; }

        public int Amount { get; set; }

        public string? Parent { get; set; }

        public List<string>? Tags { get; set; }
    }

    [AthenaSettings(DefaultOrder = "Created DESC, Id")]
    public class Ordered
    {
        public string Id { get; set; } = "";

        public string? Region { get; set; }

        public DateTime? Created { get; set; }

        public int Amount { get; set; }
    }

    public class Keyless
    {
        public string? Region { get; set; }
    }

    public class Parent
    {
        public string Id { get; set; } = "";

        [AthenaRelation("events", nameof(Id), nameof(Event.Parent), AllowFullScan = true)]
        [UseAthenaArguments(AthenaArguments.Paging)]
        [AthenaSettings(DefaultOrder = "Amount DESC")]
        public List<Event> Events { get; set; } = [];

        [AthenaRelation("ordered", nameof(Id), nameof(ServerOrderTests.Ordered.Region), AllowFullScan = true)]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public List<Ordered> Ordered { get; set; } = [];
    }
}

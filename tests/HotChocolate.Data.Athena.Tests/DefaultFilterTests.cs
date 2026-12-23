using System.Text;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// GQL-13: a condition of the server for what the client says nothing about.
public class DefaultFilterTests
{
    public class Event
    {
        public int Id { get; set; }

        [AthenaPartition]
        public DateOnly Day { get; set; }

        public string? Region { get; set; }

        public string? Kind { get; set; }

        [AthenaRelation("tags", nameof(Id), nameof(Tag.EventId))]
        public List<Tag> Tags { get; set; } = [];
    }

    public class Tag
    {
        public int EventId { get; set; }

        public string? Name { get; set; }

        public bool Hidden { get; set; }
    }

    public class Owner
    {
        public int Id { get; set; }

        public bool Gone { get; set; }
    }

    public class Pet
    {
        public int OwnerId { get; set; }

        [AthenaRelation("owners", nameof(OwnerId), nameof(Owner.Id), Join = true)]
        public Owner? Owner { get; set; }
    }

    private static readonly DateOnly s_from = new(2024, 3, 1);

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Event> GetEvents(IResolverContext context)
            => context.AthenaQuery<Event>("events").WhereByDefault(e => e.Day >= s_from);

        [UseFiltering]
        public IExecutable<Event> GetPlain(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        [AthenaSettings(DefaultFilters = false)]
        public IExecutable<Event> GetEverything(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UsePaging(IncludeTotalCount = true)]
        [UseFiltering]
        public Task<Connection<Event>> GetPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, cancellationToken);

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetStats(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(cancellationToken);

        public IExecutable<Pet> GetPets(IResolverContext context) => context.AthenaQuery<Pet>("pets");

        [UseAthenaAggregation<Event>]
        public async Task<IReadOnlyList<AthenaAggregateRow>> GetRecentStats(IResolverContext context, CancellationToken cancellationToken)
            => await context.AthenaAggregation<Event>("events").WhereByDefault(e => e.Day >= s_from).ExecuteAsync(cancellationToken);

        public async Task<int> FactoryCount([Service] IAthenaQueryFactory factory, CancellationToken cancellationToken)
            => await factory.Query<Event>("events").AllowFullScan().CountAsync(cancellationToken);
    }

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
            ? new AthenaResultSet(["_col0"], [["2"]])
            : sql.Contains("FROM \"tags\"")
                ? new AthenaResultSet(["name", "eventid"], [["a", "1"]])
                : new AthenaResultSet(["id"], [["1"], ["2"]])
    };

    private Task<IRequestExecutor> CreateAsync(Action<IServiceCollection>? services = null, Action<AthenaOptions>? configure = null)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner).AddAthenaGateway(configure);
        services?.Invoke(collection);

        return TestGateway.BuildAsync(collection
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));
    }

    private async Task<string> RunAsync(string query, Action<IServiceCollection>? services = null)
        => (await (await CreateAsync(services)).ExecuteAsync(query)).ToJson();

    private static void LastDays(IServiceCollection services)
        => services.AddAthenaDefaultFilter<Event>(_ => e => e.Day >= s_from);

    private const string Default = "\"day\" >= DATE '2024-03-01'";

    [Fact]
    public async Task The_default_of_the_resolver_applies_without_a_filter_and_satisfies_the_partition_check()
    {
        var json = await RunAsync("{ events { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Equal($"SELECT \"id\" FROM \"events\" WHERE {Default} LIMIT 100", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_condition_on_another_column_keeps_the_default()
    {
        await RunAsync("{ events(where: { kind: { eq: \"x\" } }) { id } }");

        Assert.Equal($"SELECT \"id\" FROM \"events\" WHERE \"kind\" = 'x' AND {Default} LIMIT 100", Assert.Single(_runner.Statements));
    }

    [Theory]
    [InlineData("{ day: { eq: \"2020-01-01\" } }", "\"day\" = DATE '2020-01-01'")]
    [InlineData("{ and: [{ day: { gte: \"2020-01-01\" } }] }", "(\"day\" >= DATE '2020-01-01')")]
    public async Task A_condition_of_the_client_on_the_column_takes_the_place_of_the_default(string where, string expected)
    {
        await RunAsync($"{{ events(where: {where}) {{ id }} }}");

        Assert.Equal($"SELECT \"id\" FROM \"events\" WHERE {expected} LIMIT 100", Assert.Single(_runner.Statements));
    }

    // The condition of the client does not narrow the partition, and the default is gone: the check says so.
    [Fact]
    public async Task A_condition_that_does_not_narrow_still_takes_the_place_of_the_default()
    {
        var json = await RunAsync("{ events(where: { or: [{ day: { eq: \"2020-01-01\" } }, { kind: { eq: \"x\" } }] }) { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    // COST-19: an or that narrows the partition in every branch counts as the condition of the client on it.
    [Fact]
    public async Task An_or_that_narrows_in_every_branch_takes_the_place_of_the_default()
    {
        var json = await RunAsync("{ events(where: { or: [{ day: { eq: \"2020-01-01\" } }, { day: { eq: \"2020-01-02\" } }] }) { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Equal(
            "SELECT \"id\" FROM \"events\" WHERE (\"day\" = DATE '2020-01-01' OR \"day\" = DATE '2020-01-02') LIMIT 100",
            Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_registered_default_applies_to_lists_pages_counts_and_aggregations()
    {
        var executor = await CreateAsync(LastDays);

        await executor.ExecuteAsync("{ plain { id } }");
        await executor.ExecuteAsync("{ pages(first: 1) { totalCount nodes { id } } }");
        await executor.ExecuteAsync("{ stats { count } }");

        Assert.Equal(4, _runner.Statements.Count);
        Assert.All(_runner.Statements, sql => Assert.Contains($"WHERE {Default}", sql));
    }

    [Fact]
    public async Task Without_it_the_same_field_is_refused()
    {
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, await RunAsync("{ plain { id } }"));
    }

    [Fact]
    public async Task The_server_turns_the_registered_defaults_off_for_a_field()
    {
        var json = await RunAsync("{ everything { id } }", LastDays);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
    }

    [Fact]
    public async Task A_query_of_the_factory_has_no_default()
    {
        await RunAsync("{ factoryCount }", LastDays);

        Assert.Equal("SELECT count(*) FROM \"events\"", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task Several_defaults_apply_each_by_its_own_columns()
    {
        await RunAsync("{ plain(where: { region: { eq: \"us\" } }) { id } }", s =>
        {
            LastDays(s);
            s.AddAthenaDefaultFilter<Event>(_ => e => e.Region == "eu");
            s.AddAthenaDefaultFilter<Event>(_ => e => e.Kind != "test");
        });

        Assert.Equal(
            $"SELECT \"id\" FROM \"events\" WHERE \"region\" = 'us' AND {Default} AND \"kind\" <> 'test' LIMIT 100",
            Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_default_of_the_related_entity_applies_to_the_relation()
    {
        await RunAsync(
            "{ plain { tags { name } } }",
            s =>
            {
                LastDays(s);
                s.AddAthenaDefaultFilter<Tag>(_ => t => !t.Hidden);
            });

        Assert.Contains(_runner.Statements, sql => sql.Contains("FROM \"tags\" WHERE") && sql.Contains("\"hidden\""));
    }

    [Fact]
    public async Task A_joined_relation_has_the_default_of_its_entity_too()
    {
        await RunAsync("{ pets { owner { id } } }", s => s.AddAthenaDefaultFilter<Owner>(_ => o => !o.Gone));

        var sql = Assert.Single(_runner.Statements);
        Assert.Contains("LEFT JOIN", sql);
        Assert.Contains("\"gone\"", sql);
    }

    [Fact]
    public async Task An_aggregation_of_a_resolver_can_have_a_default_of_its_own()
    {
        await RunAsync("{ recentStats { count } }");

        Assert.Contains($"WHERE {Default}", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_subquery_of_a_filter_by_related_rows_has_no_default()
    {
        await RunAsync(
            "{ plain(where: { tags: { some: { name: { eq: \"a\" } } } }) { id } }",
            s =>
            {
                LastDays(s);
                s.AddAthenaDefaultFilter<Tag>(_ => t => !t.Hidden);
            });

        Assert.DoesNotContain("\"hidden\"", Assert.Single(_runner.Statements));
    }

    // A condition on related rows says nothing about the columns of the parent.
    [Fact]
    public async Task A_filter_by_related_rows_does_not_take_the_place_of_a_default()
    {
        var json = await RunAsync("{ plain(where: { tags: { some: { name: { eq: \"a\" } } } }) { id } }", LastDays);

        Assert.False(json.Contains("errors"), json);
        Assert.Contains(Default, Assert.Single(_runner.Statements));
    }

    // The value of a default can change from one request to the next: the cursor of a page does not depend on it.
    [Fact]
    public async Task A_cursor_continues_when_the_value_of_the_default_has_changed()
    {
        var days = 0;
        // A signed cursor is only valid for the sort order and the filter it was made for.
        var executor = await CreateAsync(
            s => s.AddAthenaDefaultFilter<Event>(_ =>
            {
                var from = s_from.AddDays(Interlocked.Increment(ref days));
                return e => e.Day >= from;
            }),
            o => o.CursorSigningKey = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef"));

        var first = (await executor.ExecuteAsync("{ pages(first: 1) { pageInfo { endCursor } } }")).ToJson();
        var cursor = JsonDocument.Parse(first).RootElement.GetProperty("data").GetProperty("pages").GetProperty("pageInfo").GetProperty("endCursor").GetString();
        var second = (await executor.ExecuteAsync($"{{ pages(first: 1, after: \"{cursor}\") {{ nodes {{ id }} }} }}")).ToJson();

        Assert.False(second.Contains("errors"), second);
        Assert.NotEqual(_runner.Statements[0], _runner.Statements[1]);

        // A cursor of a page with the default is not one of a page where the client set the column.
        var other = (await executor.ExecuteAsync(
            $"{{ pages(first: 1, after: \"{cursor}\", where: {{ day: {{ gte: \"2024-01-01\" }} }}) {{ nodes {{ id }} }} }}")).ToJson();

        Assert.Contains(AthenaErrorCodes.InvalidCursor, other);
    }

    [Fact]
    public void A_default_has_to_read_a_column()
    {
        var map = Metadata.AthenaEntityMap.For<Event>();
        var query = Sql.AthenaQueryDefinition.Create("events", map);

        Assert.Throws<ArgumentException>(() => query.WhereByDefault<Event>(e => s_from.Year > 0));
    }
}

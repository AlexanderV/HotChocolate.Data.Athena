using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// FLT-07
public class NullSafeNegationTests
{
    private readonly FakeRunner _runner = new() { ResultSet = new AthenaResultSet(["id"], [["e-1"]]) };

    // ---- the operators are in the schema beside neq and nin

    [Theory]
    [InlineData("StringOperationFilterInput")]
    [InlineData("IntOperationFilterInput")]
    [InlineData("DateTimeOperationFilterInput")]
    [InlineData("BooleanOperationFilterInput")]
    [InlineData("NullableOfKindOperationFilterInput")]
    public async Task Every_filter_type_with_neq_and_nin_gets_both(string type)
    {
        var schema = (await CreateExecutorAsync()).Schema.ToString();
        var start = schema.IndexOf($"input {type} ", StringComparison.Ordinal);

        Assert.True(start >= 0, schema);

        var block = schema[start..schema.IndexOf('}', start)];

        Assert.Contains("neqOrNull: ", block);

        if (type != "BooleanOperationFilterInput")
        {
            Assert.Contains("ninOrNull: [", block);
        }
    }

    [Fact]
    public async Task Without_AddAthenaFiltering_the_operators_are_not_there()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        Assert.DoesNotContain("neqOrNull", executor.Schema.ToString());
    }

    // ---- what the client asks for

    [Theory]
    [InlineData("""{ events(where: { name: { neqOrNull: "a" } }) { id } }""", """("name" IS NULL OR "name" <> 'a')""")]
    [InlineData("""{ events(where: { name: { neqOrNull: null } }) { id } }""", "\"name\" IS NOT NULL")]
    [InlineData("""{ events(where: { name: { ninOrNull: ["a", "b"] } }) { id } }""", """("name" IS NULL OR "name" NOT IN ('a', 'b'))""")]
    // A list with null asks for the rows with a value.
    [InlineData("""{ events(where: { name: { ninOrNull: ["a", null] } }) { id } }""", "\"name\" NOT IN ('a')")]
    [InlineData("""{ events(where: { name: { ninOrNull: [] } }) { id } }""", "true")]
    [InlineData("""{ events(where: { size: { neqOrNull: 5 } }) { id } }""", """("size" IS NULL OR "size" <> 5)""")]
    [InlineData("""{ events(where: { kind: { neqOrNull: CLICK } }) { id } }""", """("kind" IS NULL OR "kind" <> 'Click')""")]
    [InlineData("""{ events(where: { kind: { ninOrNull: [CLICK, VIEW] } }) { id } }""", """("kind" IS NULL OR "kind" NOT IN ('Click', 'View'))""")]
    [InlineData("""{ events(where: { flag: { neqOrNull: true } }) { id } }""", """("flag" IS NULL OR "flag" <> true)""")]
    [InlineData("""{ events(where: { or: [{ name: { neqOrNull: "a" } }, { size: { eq: 1 } }] }) { id } }""", """(("name" IS NULL OR "name" <> 'a') OR "size" = 1)""")]
    [InlineData("""{ events(where: { tags: { some: { neqOrNull: "x" } } }) { id } }""", """any_match("tags", x -> (x IS NULL OR x <> 'x'))""")]
    public async Task The_client_asks_for_the_rows_without_a_value(string query, string predicate)
    {
        var json = await ExecuteAsync(query);

        Assert.False(json.Contains("errors"), json);
        Assert.Equal($"""SELECT "id" FROM "events" WHERE {predicate} LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData("""{ events(where: { name: { neq: "a" } }) { id } }""", "\"name\" <> 'a'")]
    [InlineData("""{ events(where: { name: { nin: ["a", "b"] } }) { id } }""", "\"name\" NOT IN ('a', 'b')")]
    public async Task By_default_neq_and_nin_follow_SQL(string query, string predicate)
    {
        await ExecuteAsync(query);

        Assert.Equal($"""SELECT "id" FROM "events" WHERE {predicate} LIMIT 100""", _runner.Sql);
    }

    // ---- what the server sets for neq and nin

    [Theory]
    [InlineData("""{ events(where: { name: { neq: "a" } }) { id } }""", """("name" IS NULL OR "name" <> 'a')""")]
    [InlineData("""{ events(where: { name: { nin: ["a", "b"] } }) { id } }""", """("name" IS NULL OR "name" NOT IN ('a', 'b'))""")]
    [InlineData("""{ events(where: { kind: { neq: CLICK } }) { id } }""", """("kind" IS NULL OR "kind" <> 'Click')""")]
    // null and a list with null still ask for the rows with a value; an empty list keeps every row.
    [InlineData("""{ events(where: { name: { neq: null } }) { id } }""", "\"name\" IS NOT NULL")]
    [InlineData("""{ events(where: { name: { nin: ["a", null] } }) { id } }""", "\"name\" NOT IN ('a')")]
    [InlineData("""{ events(where: { name: { nin: [] } }) { id } }""", "true")]
    // The other operators stay as they are.
    [InlineData("""{ events(where: { name: { eq: "a" } }) { id } }""", "\"name\" = 'a'")]
    [InlineData("""{ events(where: { name: { ncontains: "a" } }) { id } }""", "\"name\" NOT LIKE '%a%' ESCAPE '\\'")]
    [InlineData("""{ events(where: { tags: { some: { neq: "x" } } }) { id } }""", """any_match("tags", x -> (x IS NULL OR x <> 'x'))""")]
    public async Task The_server_makes_neq_and_nin_match_the_rows_without_a_value(string query, string predicate)
    {
        var json = await ExecuteAsync(query, o => o.NegationMatchesNull = true);

        Assert.False(json.Contains("errors"), json);
        Assert.Equal($"""SELECT "id" FROM "events" WHERE {predicate} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_field_sets_it_with_the_attribute()
    {
        await ExecuteAsync("""{ nullSafe(where: { name: { neq: "a" } }) { id } }""");

        Assert.Equal("""SELECT "id" FROM "events" WHERE ("name" IS NULL OR "name" <> 'a') LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_field_can_go_back_to_SQL()
    {
        await ExecuteAsync("""{ plain(where: { name: { neq: "a" } }) { id } }""", o => o.NegationMatchesNull = true);

        Assert.Equal("""SELECT "id" FROM "events" WHERE "name" <> 'a' LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task An_entity_sets_it_in_the_options()
    {
        await ExecuteAsync(
            """{ events(where: { name: { neq: "a" } }) { id } }""",
            o => o.Entities[nameof(Event)] = new AthenaSettings { NegationMatchesNull = true });

        Assert.Equal("""SELECT "id" FROM "events" WHERE ("name" IS NULL OR "name" <> 'a') LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_where_of_an_aggregation_follows_it_too()
    {
        await ExecuteAsync(
            """{ eventsAggregate(where: { name: { neq: "a" } }) { count } }""",
            o => o.NegationMatchesNull = true);

        Assert.Equal("""SELECT count(*) AS "count" FROM "events" WHERE ("name" IS NULL OR "name" <> 'a') LIMIT 100""", _runner.Sql);
    }

    // A negation never narrows a partition.
    [Fact]
    public async Task A_null_safe_negation_is_not_a_partition_filter()
    {
        var json = await ExecuteAsync("""{ days(where: { day: { neqOrNull: "2024-06-15" } }) { id } }""", partitions: true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_list_counts_against_the_limit_of_the_filter()
    {
        var json = await ExecuteAsync(
            """{ events(where: { name: { ninOrNull: ["a", "b", "c"] } }) { id } }""",
            o => o.FilterLimits.MaxListSize = 2);

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null, bool partitions = false)
    {
        var executor = await CreateExecutorAsync(o =>
        {
            o.RequirePartitionFilter = partitions;
            configure?.Invoke(o);
        });

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    private Task<IRequestExecutor> CreateExecutorAsync(Action<AthenaOptions>? configure = null)
        => TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering()
            .AddSorting());

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        [AthenaSettings(NegationMatchesNull = true)]
        public IExecutable<Event> GetNullSafe(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        [AthenaSettings(NegationMatchesNull = false)]
        public IExecutable<Event> GetPlain(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(ct);

        [UseFiltering]
        public IExecutable<Visit> GetDays(IResolverContext context) => context.AthenaQuery<Visit>("days");
    }

    public enum Kind
    {
        Click,
        View
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public int? Size { get; set; }

        public Kind? Kind { get; set; }

        public bool? Flag { get; set; }

        public DateTime? Created { get; set; }

        public List<string?> Tags { get; set; } = [];
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string Day { get; set; } = string.Empty;
    }
}

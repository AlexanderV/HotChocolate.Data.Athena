using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// FLT-04: filters over a map column, as a list of its entries.
public class MapFilterTests
{
    private readonly FakeRunner _runner = new();

    // ---- the entries

    [Theory]
    [InlineData(
        """attributes: { some: { key: { eq: "color" }, value: { eq: "red" } } }""",
        """any_match(map_entries("attributes"), x -> x[1] = 'color' AND x[2] = 'red')""")]
    [InlineData(
        """attributes: { all: { value: { startsWith: "a" } } }""",
        """all_match(map_entries("attributes"), x -> x[2] LIKE 'a%' ESCAPE '\')""")]
    [InlineData(
        """attributes: { none: { key: { in: ["a", "b"] } } }""",
        """none_match(map_entries("attributes"), x -> x[1] IN ('a', 'b'))""")]
    [InlineData(
        """attributes: { some: { key: { eq: "it's" } } }""",
        """any_match(map_entries("attributes"), x -> x[1] = 'it''s')""")]
    [InlineData(
        """counters: { some: { key: { eq: "hits" }, value: { gt: 10 } } }""",
        """any_match(map_entries("counters"), x -> x[1] = 'hits' AND x[2] > 10)""")]
    [InlineData(
        """flags: { some: { key: { eq: "beta" }, value: { eq: true } } }""",
        """any_match(map_entries("flags"), x -> x[1] = 'beta' AND x[2] = true)""")]
    [InlineData(
        """attributes: { any: true }""",
        """cardinality("attributes") > 0""")]
    [InlineData(
        """attributes: { any: false }""",
        """cardinality("attributes") = 0""")]
    public async Task A_map_is_filtered_through_its_entries(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ devices(where: {{ {where} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "devices" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    // ---- the key

    [Theory]
    [InlineData("""attributes: { hasKey: "color" }""", """contains(map_keys("attributes"), 'color')""")]
    [InlineData("""counters: { hasKey: "it's" }""", """contains(map_keys("counters"), 'it''s')""")]
    public async Task The_presence_of_a_key_is_asked_directly(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ devices(where: {{ {where} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "devices" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_key_that_is_null_is_refused()
    {
        var json = await ExecuteAsync("{ devices(where: { attributes: { hasKey: null } }) { id } }");

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- with the rest of the filter

    [Fact]
    public async Task A_map_condition_goes_with_the_others_and_with_or()
    {
        var json = await ExecuteAsync(
            """{ devices(where: { or: [{ attributes: { hasKey: "a" } }, { id: { eq: "d-1" }, counters: { some: { value: { lt: 3 } } } }] }) { id } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Contains(
            """(contains(map_keys("attributes"), 'a') OR ("id" = 'd-1' AND any_match(map_entries("counters"), x -> x[2] < 3)))""",
            _runner.Sql);
    }

    [Fact]
    public async Task An_entry_without_conditions_matches_any_entry()
    {
        await ExecuteAsync("{ devices(where: { attributes: { some: {} } }) { id } }");

        Assert.Contains("""any_match(map_entries("attributes"), x -> true)""", _runner.Sql);
    }

    [Fact]
    public async Task A_map_condition_does_not_satisfy_the_partition_check()
    {
        var json = await ExecuteAsync("""{ partitioned(where: { attributes: { hasKey: "a" } }) { id } }""", o => o.RequirePartitionFilter = true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
    }

    // ---- the limits of a filter apply

    [Fact]
    public async Task The_conditions_of_a_map_count_against_the_limits_of_the_filter()
    {
        var json = await ExecuteAsync(
            """{ devices(where: { attributes: { some: { key: { eq: "a" }, value: { eq: "b" } } } }) { id } }""",
            o => o.FilterLimits.MaxPredicates = 1);

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_map_condition_may_not_be_nested_deeper_than_the_limit()
    {
        var json = await ExecuteAsync(
            """{ devices(where: { or: [{ attributes: { some: { key: { eq: "a" } } } }] }) { id } }""",
            o => o.FilterLimits.MaxDepth = 1);

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
    }

    // ---- the schema

    [Fact]
    public async Task The_schema_has_one_filter_type_for_the_maps_of_a_value_type()
    {
        var executor = await CreateExecutorAsync();
        var sdl = executor.Schema.ToString();

        Assert.Contains("input StringMapFilterInput", sdl);
        Assert.Contains("input Int64MapFilterInput", sdl);
        Assert.Contains("input BooleanMapFilterInput", sdl);
        Assert.Contains("hasKey: String", sdl);
    }

    [Fact]
    public async Task A_map_of_another_value_type_is_given_a_filter_by_the_server()
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .AddQueryType<BadgeQuery>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering(convention => convention.BindAthenaMap<Guid>())
            .AddSorting());

        var json = (await executor.ExecuteAsync(
            """{ badges(where: { badges: { some: { key: { eq: "gold" }, value: { eq: "12151fd2-7586-11e9-8f9e-2a86e4085a59" } } } }) { id } }""")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "holders" WHERE any_match(map_entries("badges"), x -> x[1] = 'gold' AND x[2] = '12151fd2-7586-11e9-8f9e-2a86e4085a59') LIMIT 100""", _runner.Sql);
    }

    // ---- support

    private Task<IRequestExecutor> CreateExecutorAsync(Action<AthenaOptions>? configure = null)
        => TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering()
            .AddSorting());

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
        => (await (await CreateExecutorAsync(configure)).ExecuteAsync(query)).ToJson();

    public class Query
    {
        [UseFiltering]
        public IExecutable<Device> GetDevices(IResolverContext context) => context.AthenaQuery<Device>("devices");

        [UseFiltering]
        public IExecutable<PartitionedDevice> GetPartitioned(IResolverContext context)
            => context.AthenaQuery<PartitionedDevice>("devices");
    }

    public class BadgeQuery
    {
        [UseFiltering]
        public IExecutable<Holder> GetBadges(IResolverContext context) => context.AthenaQuery<Holder>("holders");
    }

    public class Holder
    {
        public string Id { get; set; } = string.Empty;

        public Dictionary<string, Guid>? Badges { get; set; }
    }

    public class Device
    {
        public string Id { get; set; } = string.Empty;

        public Dictionary<string, string>? Attributes { get; set; }

        public Dictionary<string, long>? Counters { get; set; }

        public IReadOnlyDictionary<string, bool>? Flags { get; set; }
    }

    public class PartitionedDevice
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }

        public Dictionary<string, string>? Attributes { get; set; }
    }
}

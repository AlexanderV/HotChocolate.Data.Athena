using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// FLT-05: a column that holds JSON as text is filtered by the paths the server declared.
public class JsonFieldFilterTests
{
    private readonly FakeRunner _runner = new();

    [Theory]
    [InlineData(
        """userId: { eq: "u-1" }""",
        """json_extract_scalar("payload", '$.user.id') = 'u-1'""")]
    [InlineData(
        """userId: { in: ["a", "b"] }""",
        """json_extract_scalar("payload", '$.user.id') IN ('a', 'b')""")]
    [InlineData(
        """userId: { contains: "x" }""",
        """json_extract_scalar("payload", '$.user.id') LIKE '%x%' ESCAPE '\'""")]
    [InlineData(
        """userId: { eq: null }""",
        """json_extract_scalar("payload", '$.user.id') IS NULL""")]
    [InlineData(
        """userId: { icontains: "X" }""",
        """lower(json_extract_scalar("payload", '$.user.id')) LIKE lower('%X%') ESCAPE '\'""")]
    [InlineData(
        """amount: { gt: 10 }""",
        """TRY_CAST(json_extract_scalar("payload", '$.total') AS bigint) > 10""")]
    [InlineData(
        """amount: { in: [1, 2] }""",
        """TRY_CAST(json_extract_scalar("payload", '$.total') AS bigint) IN (1, 2)""")]
    [InlineData(
        """ratio: { lte: 0.5 }""",
        """TRY_CAST(json_extract_scalar("payload", '$.stats.ratio') AS double) <= 0.5""")]
    [InlineData(
        """paid: { eq: true }""",
        """TRY_CAST(json_extract_scalar("payload", '$.paid') AS boolean) = true""")]
    [InlineData(
        """firstTag: { eq: "vip" }""",
        """json_extract_scalar("payload", '$.tags[0]') = 'vip'""")]
    [InlineData(
        """quoted: { eq: "a" }""",
        """json_extract_scalar("payload", '$["odd key"]') = 'a'""")]
    public async Task A_declared_path_is_filtered_like_a_field(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ events(where: {{ {where} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "events" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_fields_go_with_the_other_conditions_and_with_or()
    {
        var json = await ExecuteAsync(
            """{ events(where: { or: [{ userId: { eq: "a" } }, { id: { eq: "e-1" }, amount: { gt: 1 } }] }) { id } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Contains(
            """(json_extract_scalar("payload", '$.user.id') = 'a' OR ("id" = 'e-1' AND TRY_CAST(json_extract_scalar("payload", '$.total') AS bigint) > 1))""",
            _runner.Sql);
    }

    // ---- the path never comes from the client

    [Fact]
    public async Task A_value_that_looks_like_a_path_stays_a_value()
    {
        await ExecuteAsync("""{ events(where: { userId: { eq: "$.user.id') OR ('1'='1" } }) { id } }""");

        Assert.Contains("""= '$.user.id'') OR (''1''=''1'""", _runner.Sql);
        Assert.Contains("""'$.user.id') = '$.user.id''""", _runner.Sql);
    }

    [Fact]
    public async Task The_raw_text_of_the_column_is_still_a_field_of_its_own()
    {
        var json = await ExecuteAsync("""{ events(where: { payload: { startsWith: "{" } }) { id } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Contains("""WHERE "payload" LIKE '{%' ESCAPE '\'""", _runner.Sql);
    }

    // ---- the limits and the guards

    [Fact]
    public async Task A_path_is_not_a_filter_by_partition()
    {
        var json = await ExecuteAsync("""{ partitioned(where: { userId: { eq: "a" } }) { id } }""", o => o.RequirePartitionFilter = true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
    }

    [Fact]
    public async Task The_conditions_count_against_the_limits_of_the_filter()
    {
        var json = await ExecuteAsync(
            """{ events(where: { userId: { eq: "a" }, amount: { gt: 1 } }) { id } }""",
            o => o.FilterLimits.MaxPredicates = 1);

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
    }

    [Fact]
    public async Task The_column_is_checked_like_any_other()
    {
        var json = await ExecuteAsync(
            """{ events(where: { userId: { eq: "a" } }) { id } }""",
            configureServices: services => services.AddSingleton<IAthenaColumnAuthorizer>(new Deny("Payload")));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the schema and the declaration

    [Fact]
    public async Task The_schema_has_a_field_for_each_declared_path()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();

        foreach (var field in new[] { "userId:", "amount:", "ratio:", "paid:", "firstTag:" })
        {
            Assert.Contains(field, sdl);
        }

        Assert.DoesNotContain("$.user.id", sdl);
    }

    [Theory]
    [InlineData("user.id")]
    [InlineData("$..id")]
    [InlineData("$.a b")]
    [InlineData("$.a') OR ('1'='1")]
    [InlineData("$.a[*]")]
    [InlineData("$.a[-1]")]
    [InlineData("")]
    public void A_path_that_is_not_a_plain_path_is_refused(string path)
        => Assert.Throws<ArgumentException>(() => new AthenaJsonFieldAttribute("name", path));

    [Fact]
    public void A_name_has_to_be_a_name_of_GraphQL()
        => Assert.Throws<ArgumentException>(() => new AthenaJsonFieldAttribute("user id", "$.a"));

    [Fact]
    public void Only_scalar_types_are_read_from_a_path()
        => Assert.Throws<ArgumentException>(() => new AthenaJsonFieldAttribute("a", "$.a") { Type = typeof(DateTime) }.Validate());

    [Fact]
    public async Task A_name_that_a_property_has_already_is_refused()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => TestGateway.CreateExecutorAsync<ClashQuery>(_runner, configureSchema: b => b.AddAthenaFiltering()));

        Assert.Contains("id", ex.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Without_AddAthenaFiltering_there_are_no_such_fields()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        Assert.DoesNotContain("userId", executor.Schema.ToString());
    }

    // ---- support

    private Task<IRequestExecutor> CreateExecutorAsync(Action<AthenaOptions>? configure = null, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        return TestGateway.BuildAsync(services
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
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null, Action<IServiceCollection>? configureServices = null)
        => (await (await CreateExecutorAsync(configure, configureServices)).ExecuteAsync(query)).ToJson();

    private sealed class Deny(string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo member, AthenaColumnUsage usage) => member.Name != property;
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        public IExecutable<PartitionedEvent> GetPartitioned(IResolverContext context) => context.AthenaQuery<PartitionedEvent>("events");
    }

    public class ClashQuery
    {
        [UseFiltering]
        public IExecutable<Clash> GetClash(IResolverContext context) => context.AthenaQuery<Clash>("events");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        [AthenaJsonField("userId", "$.user.id")]
        [AthenaJsonField("amount", "$.total", Type = typeof(long))]
        [AthenaJsonField("ratio", "$.stats.ratio", Type = typeof(double))]
        [AthenaJsonField("paid", "$.paid", Type = typeof(bool))]
        [AthenaJsonField("firstTag", "$.tags[0]")]
        [AthenaJsonField("quoted", "$[\"odd key\"]")]
        public string? Payload { get; set; }
    }

    public class PartitionedEvent
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }

        [AthenaJsonField("userId", "$.user.id")]
        public string? Payload { get; set; }
    }

    public class Clash
    {
        public string Id { get; set; } = string.Empty;

        [AthenaJsonField("id", "$.id")]
        public string? Payload { get; set; }
    }
}

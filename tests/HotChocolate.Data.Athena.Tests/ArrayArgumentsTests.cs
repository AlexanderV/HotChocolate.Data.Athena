using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// FLT-10: a client cuts an array of the answer: the elements it wants, and a window of them.
public class ArrayArgumentsTests
{
    private readonly FakeRunner _runner = new();

    [Theory]
    [InlineData("tags(take: 2)", """CAST(slice("tags", 1, 2) AS JSON)""")]
    [InlineData("tags(skip: 3, take: 2)", """CAST(slice("tags", 4, 2) AS JSON)""")]
    [InlineData("tags(skip: 3)", """CAST(slice("tags", 4, cardinality("tags")) AS JSON)""")]
    [InlineData("tags(take: 0)", """CAST(slice("tags", 1, 0) AS JSON)""")]
    [InlineData("""tags(where: { eq: "a" })""", """CAST(filter("tags", x -> x = 'a') AS JSON)""")]
    [InlineData("""tags(where: { neq: "a" })""", """CAST(filter("tags", x -> x <> 'a') AS JSON)""")]
    [InlineData("""tags(where: { in: ["a", "b"] })""", """CAST(filter("tags", x -> x IN ('a', 'b')) AS JSON)""")]
    [InlineData("""tags(where: { startsWith: "v" })""", """CAST(filter("tags", x -> x LIKE 'v%' ESCAPE '\') AS JSON)""")]
    [InlineData("""tags(where: { contains: "i", neq: "vip" })""", """CAST(filter("tags", x -> x <> 'vip' AND x LIKE '%i%' ESCAPE '\') AS JSON)""")]
    [InlineData("""scores(where: { gt: 10, lte: 100 })""", """CAST(filter("scores", x -> x > 10 AND x <= 100) AS JSON)""")]
    [InlineData("""scores(where: { in: [1, 2] }, take: 5)""", """CAST(slice(filter("scores", x -> x IN (1, 2)), 1, 5) AS JSON)""")]
    [InlineData("""tags(where: { eq: "a" }, skip: 1, take: 2)""", """CAST(slice(filter("tags", x -> x = 'a'), 2, 2) AS JSON)""")]
    [InlineData("lines(take: 1)", """CAST(slice("lines", 1, 1) AS JSON)""")]
    public async Task An_array_is_cut_by_the_arguments_of_its_field(string field, string expected)
    {
        var name = field[..field.IndexOf('(')];
        var json = await ExecuteAsync($"{{ orders {{ id {field} {(name == "lines" ? "{ sku }" : "")} }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Contains($"{expected} AS \"{name}\"", _runner.Sql);
    }

    [Fact]
    public async Task An_array_without_arguments_is_read_as_before()
    {
        await ExecuteAsync("{ orders { id tags scores } }");

        Assert.DoesNotContain("slice(", _runner.Sql);
        Assert.DoesNotContain("filter(", _runner.Sql);
    }

    [Fact]
    public async Task A_condition_that_is_null_is_no_condition()
    {
        var json = await ExecuteAsync("""{ orders { id tags(where: { eq: null }) } }""");

        Assert.DoesNotContain("errors", json);
        Assert.DoesNotContain("filter(", _runner.Sql);
    }

    [Fact]
    public async Task The_arguments_are_read_from_variables_too()
    {
        var executor = await CreateExecutorAsync();
        var result = await executor.ExecuteAsync(OperationRequestBuilder.New()
            .SetDocument("query($n: Int, $f: StringElementFilterInput) { orders { id tags(take: $n, where: $f) } }")
            .SetVariableValues(new Dictionary<string, object?> { ["n"] = 3, ["f"] = new Dictionary<string, object?> { ["eq"] = "a" } })
            .Build());

        Assert.DoesNotContain("errors", result.ToJson());
        Assert.Contains("""CAST(slice(filter("tags", x -> x = 'a'), 1, 3) AS JSON) AS """ + "\"tags\"", _runner.Sql);
    }

    [Fact]
    public async Task Two_fields_that_cut_one_array_differently_are_refused()
    {
        var json = await ExecuteAsync("{ orders { id a: tags(take: 1) b: tags(take: 2) } }");

        Assert.Contains("errors", json);
        Assert.Contains("`tags`", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Two_fields_that_cut_one_array_in_the_same_way_are_read_once()
    {
        var json = await ExecuteAsync("{ orders { id a: tags(take: 1) b: tags(take: 1) } }");

        Assert.DoesNotContain("errors", json);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(_runner.Sql!, "slice"));
    }

    // ---- what the client may ask for

    [Theory]
    [InlineData("tags(skip: -1)")]
    [InlineData("tags(take: -1)")]
    public async Task A_negative_window_is_refused(string field)
    {
        var json = await ExecuteAsync($"{{ orders {{ id {field} }} }}");

        Assert.Contains("errors", json);
        Assert.Contains("must not be negative", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_size_of_a_list_is_limited_like_in_a_filter()
    {
        var json = await ExecuteAsync(
            """{ orders { id tags(where: { in: ["a", "b", "c"] }) } }""",
            o => o.FilterLimits.MaxListSize = 2);

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_value_that_looks_like_SQL_stays_a_value()
    {
        await ExecuteAsync("""{ orders { id tags(where: { eq: "a' OR '1'='1" }) } }""");

        Assert.Contains("""x = 'a'' OR ''1''=''1'""", _runner.Sql);
    }

    [Fact]
    public async Task A_masked_array_cannot_be_cut()
    {
        var json = await ExecuteAsync(
            "{ orders { id tags(take: 1) } }",
            configureServices: services => services.AddAthenaColumnMask<Order, List<string>?>(o => o.Tags, AthenaColumnMask.Null));

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_column_the_user_may_not_read_is_refused_as_before()
    {
        var json = await ExecuteAsync(
            "{ orders { id tags(take: 1) } }",
            configureServices: services => services.AddSingleton<IAthenaColumnAuthorizer>(new Deny()));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the schema

    [Fact]
    public async Task The_schema_has_the_arguments_and_the_types_of_the_element()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();

        Assert.Contains("input StringElementFilterInput", sdl);
        Assert.Contains("input Int64ElementFilterInput", sdl);

        var strings = sdl[sdl.IndexOf("input StringElementFilterInput", StringComparison.Ordinal)..];
        strings = strings[..strings.IndexOf('}')];
        var numbers = sdl[sdl.IndexOf("input Int64ElementFilterInput", StringComparison.Ordinal)..];
        numbers = numbers[..numbers.IndexOf('}')];

        Assert.Contains("contains:", strings);
        Assert.DoesNotContain("contains:", numbers);
        Assert.Contains("gt:", numbers);
    }

    [Fact]
    public async Task An_array_of_rows_has_the_window_but_no_filter()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();
        var lines = sdl[sdl.IndexOf("lines(", StringComparison.Ordinal)..];
        lines = lines[..lines.IndexOf(')')];

        Assert.Contains("skip: Int", lines);
        Assert.Contains("take: Int", lines);
        Assert.DoesNotContain("where", lines);
    }

    [Fact]
    public async Task An_attribute_on_a_property_that_is_no_array_is_an_error()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<WrongQuery>(_runner));

        Assert.Contains("Name", ex.ToString());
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

    private sealed class Deny : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo member, AthenaColumnUsage usage) => member.Name != nameof(Order.Tags);
    }

    public class Query
    {
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");
    }

    public class WrongQuery
    {
        public IExecutable<Wrong> GetWrong(IResolverContext context) => context.AthenaQuery<Wrong>("wrong");
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        [UseAthenaArrayArguments]
        public List<string>? Tags { get; set; }

        [UseAthenaArrayArguments]
        public List<long>? Scores { get; set; }

        [UseAthenaArrayArguments]
        public List<Line>? Lines { get; set; }
    }

    public class Line
    {
        public string? Sku { get; set; }
    }

    public class Wrong
    {
        public string Id { get; set; } = string.Empty;

        [UseAthenaArrayArguments]
        public string? Name { get; set; }
    }
}

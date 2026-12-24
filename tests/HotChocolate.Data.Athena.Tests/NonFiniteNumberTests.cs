using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// BUG-07
public class NonFiniteNumberTests
{
    private static AthenaResultSet Rows(params string?[][] rows) => new(["id", "score", "ratio", "history"], rows);

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void A_value_graphql_cannot_carry_is_an_error(string value)
    {
        var error = Assert.ThrowsAny<GraphQLException>(
            () => AthenaRowMapper.Map<Metric>(Rows(["a", "1.5", "2", "[1]"], ["b", value, null, null]))).Errors[0];

        Assert.Equal(AthenaErrorCodes.InvalidValue, error.Code);
        Assert.Equal(
            "The value of `score` in row 2 is NaN or Infinity, which the GraphQL type Float cannot carry. "
            + "Filter such rows out or allow AthenaNonFiniteHandling.UseNull.",
            error.Message);
    }

    [Fact]
    public void A_nested_value_is_an_error_with_its_path()
    {
        var error = Assert.ThrowsAny<GraphQLException>(
            () => AthenaRowMapper.Map<Metric>(Rows(["a", "1", "1", """[1.5,"NaN"]"""]))).Errors[0];

        Assert.Equal(AthenaErrorCodes.InvalidValue, error.Code);
        Assert.StartsWith("The value of `history` in row 1 at `$[1]` is NaN or Infinity", error.Message);
    }

    [Fact]
    public void Values_become_null_when_the_settings_allow_it()
    {
        var options = new AthenaOptions { NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull };

        var metric = AthenaRowMapper.Map<Metric>(Rows(["a", "NaN", "-Infinity", """[1.5,"NaN","Infinity"]"""]), options).Single();

        Assert.Null(metric.Score);
        Assert.Null(metric.Ratio);
        Assert.Equal([1.5, null, null], metric.History!);
    }

    [Fact]
    public void Values_are_kept_for_server_code()
    {
        var options = new AthenaOptions { NonFiniteNumberHandling = AthenaNonFiniteHandling.Keep };

        var metric = AthenaRowMapper.Map<Metric>(Rows(["a", "NaN", "-Infinity", """["Infinity"]"""]), options).Single();

        Assert.True(double.IsNaN(metric.Score!.Value));
        Assert.True(float.IsNegativeInfinity(metric.Ratio!.Value));
        Assert.Equal([double.PositiveInfinity], metric.History!);
    }

    [Fact]
    public void A_column_overrides_the_setting_of_the_gateway()
    {
        var result = new AthenaResultSet(["id", "loose", "strict"], [["a", "NaN", "1"], ["b", "1", "NaN"]]);

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Mixed>(result));

        Assert.Contains("`strict` in row 2", error.Errors[0].Message);
        Assert.Null(AthenaRowMapper.Map<Mixed>(new AthenaResultSet(["id", "loose"], [["a", "NaN"]])).Single().Loose);
    }

    [Fact]
    public void A_property_that_cannot_be_null_falls_back_to_the_null_handling()
    {
        var result = new AthenaResultSet(["id", "level"], [["a", "NaN"]]);
        var options = new AthenaOptions { NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull };

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Required>(result, options));

        Assert.Equal(AthenaErrorCodes.NullValue, error.Errors[0].Code);

        options.NullHandling = AthenaNullHandling.UseDefault;

        Assert.Equal(0, AthenaRowMapper.Map<Required>(result, options).Single().Level);
    }

    [Theory]
    [InlineData("score: { isNan: true }", "is_nan(\"score\")")]
    [InlineData("score: { isNan: false }", "NOT is_nan(\"score\")")]
    [InlineData("ratio: { isFinite: true }", "is_finite(\"ratio\")")]
    [InlineData("score: { isFinite: false, gt: 1.5 }", "NOT is_finite(\"score\") AND \"score\" > 1.5")]
    [InlineData("history: { some: { isNan: true } }", "any_match(\"history\", x -> is_nan(x))")]
    public async Task The_client_filters_them_with_operators(string where, string expected)
    {
        var runner = new FakeRunner();

        var json = await ExecuteAsync($"{{ metrics(where: {{ {where} }}) {{ id }} }}", runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "metrics" WHERE {expected} LIMIT 100""", runner.Sql);
    }

    [Fact]
    public async Task The_operators_exist_only_for_floating_point_fields()
    {
        var schema = (await CreateExecutorAsync(new FakeRunner())).Schema.ToString();

        Assert.Contains("isNan: Boolean", Type(schema, "FloatOperationFilterInput"));
        Assert.Contains("isFinite: Boolean", Type(schema, "FloatOperationFilterInput"));
        Assert.DoesNotContain("isNan", Type(schema, "IntOperationFilterInput"));
        Assert.DoesNotContain("isNan", Type(schema, "StringOperationFilterInput"));
    }

    [Fact]
    public void The_server_writes_them_as_functions()
    {
        Assert.Equal("nan()", PrestoSqlFormatter.FormatValue(double.NaN));
        Assert.Equal("infinity()", PrestoSqlFormatter.FormatValue(double.PositiveInfinity));
        Assert.Equal("-infinity()", PrestoSqlFormatter.FormatValue(float.NegativeInfinity));
        Assert.Equal("is_nan(\"x\")", PrestoSqlFormatter.FormatEquals("\"x\"", double.NaN));
        Assert.Equal("\"x\" = infinity()", PrestoSqlFormatter.FormatEquals("\"x\"", double.PositiveInfinity));
        Assert.Equal("(\"x\" IN (1, infinity()) OR is_nan(\"x\"))", PrestoSqlFormatter.FormatIn("\"x\"", new[] { 1, double.PositiveInfinity, double.NaN }));
        Assert.Equal("is_nan(\"x\")", PrestoSqlFormatter.FormatIn("\"x\"", new[] { double.NaN }));
        Assert.Equal("(is_nan(\"x\") OR \"x\" IS NULL)", PrestoSqlFormatter.FormatIn("\"x\"", new double?[] { double.NaN, null }));
        Assert.Equal("(\"x\" NOT IN (1) AND NOT is_nan(\"x\"))", PrestoSqlFormatter.FormatIn("\"x\"", new double?[] { 1, double.NaN, null }, negate: true));
    }

    [Fact]
    public async Task Server_predicates_find_nan()
    {
        var runner = new FakeRunner();

        await ExecuteAsync("{ broken { id } }", runner);

        Assert.Equal("""SELECT "id" FROM "metrics" WHERE is_nan("score") AND ("ratio" IN (infinity()) OR is_nan("ratio")) LIMIT 100""", runner.Sql);
    }

    [Fact]
    public async Task The_client_gets_the_error_or_null()
    {
        var runner = new FakeRunner { ResultSet = Rows(["a", "NaN", "1", null]) };

        var json = await ExecuteAsync("{ metrics { id score } }", runner);

        Assert.Contains(AthenaErrorCodes.InvalidValue, json);

        json = await ExecuteAsync("{ metrics { id score } }", runner, o => o.NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull);

        Assert.DoesNotContain("errors", json);
        Assert.Contains("\"score\": null", json);
    }

    [Fact]
    public async Task Aggregates_follow_the_setting()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["count", "avg_score", "max_score"], [["2", "NaN", "Infinity"]]) };

        var json = await ExecuteAsync("{ metricsAggregate { count avg { score } } }", runner);

        Assert.Contains(AthenaErrorCodes.InvalidValue, json);
        Assert.Contains("\"count\": 2", json);

        json = await ExecuteAsync(
            "{ metricsAggregate { count avg { score } max { score } } }",
            runner,
            o => o.NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(2, json.Split("\"score\": null").Length - 1);
    }

    private static string Type(string schema, string name)
    {
        var start = schema.IndexOf($"input {name} ", StringComparison.Ordinal);
        return schema[start..schema.IndexOf('}', start)];
    }

    private static async Task<string> ExecuteAsync(string query, FakeRunner runner, Action<AthenaOptions>? configure = null)
        => (await (await CreateExecutorAsync(runner, configure)).ExecuteAsync(query)).ToJson();

    private static Task<IRequestExecutor> CreateExecutorAsync(FakeRunner runner, Action<AthenaOptions>? configure = null)
        => TestGateway.BuildAsync(
            new ServiceCollection()
                .AddSingleton<IAthenaQueryRunner>(runner)
                .AddAthenaGateway(configure)
                .AddGraphQLServer()
                .AddQueryType<Query>()
                .AddAthenaFiltering());

    public class Query
    {
        [UseFiltering]
        public IExecutable<Metric> GetMetrics(IResolverContext context) => context.AthenaQuery<Metric>("metrics");

        public IExecutable<Metric> GetBroken(IResolverContext context)
            => context.AthenaQuery<Metric>("metrics")
                .Where(m => m.Score, double.NaN)
                .WhereIn(m => m.Ratio, [float.PositiveInfinity, float.NaN]);

        [UseAthenaAggregation<Metric>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetMetricsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Metric>("metrics").ExecuteAsync(ct);
    }

    public class Metric
    {
        public string Id { get; set; } = string.Empty;

        public double? Score { get; set; }

        public float? Ratio { get; set; }

        public List<double?>? History { get; set; }

        public int? Visits { get; set; }
    }

    public class Mixed
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn(NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull)]
        public double? Loose { get; set; }

        public double? Strict { get; set; }
    }

    public class Required
    {
        public string Id { get; set; } = string.Empty;

        public double Level { get; set; }
    }
}

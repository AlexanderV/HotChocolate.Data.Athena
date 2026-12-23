using System.Runtime.CompilerServices;
using System.Text.Json;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-13. The table `measures`, by group:
//   a  price 10, 20, 30, 40 (and a row where it is null), qty 1, 2, 3, 5 (and 6 in the row without a price), ratio 1, 2, 4, 8, 16
//   b  one row: price 50, qty 4
//   c  two rows without a price, one of them with qty 7
//   d  price 5 four times, qty 1 to 4
//   e  price 0, 4, 9, qty 1 to 3
//   f  price -1, 4, 9, qty 1 to 3
[Collection(TrinoCollection.Name)]
public class StatisticalAggregateTrinoTests(TrinoFixture trino) : IAsyncLifetime
{
    private const string Table = "memory.default.measures";

    private static readonly ConditionalWeakTable<TrinoFixture, Task> s_tables = new();

    public Task InitializeAsync() => s_tables.GetValue(trino, CreateTableAsync);

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task CreateTableAsync(TrinoFixture trino)
    {
        await trino.Runner.ExecuteAsync(
            $"CREATE TABLE {Table} (id varchar, grp varchar, price decimal(10, 2), qty integer, ratio double)");
        await trino.Runner.ExecuteAsync(
            $"""
            INSERT INTO {Table} VALUES
            ('m-1', 'a', 10.00, 1, 1e0), ('m-2', 'a', 20.00, 2, 2e0), ('m-3', 'a', 30.00, 3, 4e0), ('m-4', 'a', 40.00, 5, 8e0),
            ('m-5', 'a', NULL, 6, 16e0),
            ('m-6', 'b', 50.00, 4, 1.5e0),
            ('m-7', 'c', NULL, NULL, NULL), ('m-8', 'c', NULL, 7, NULL),
            ('m-9', 'd', 5.00, 1, 2e0), ('m-10', 'd', 5.00, 2, 2e0), ('m-11', 'd', 5.00, 3, 2e0), ('m-12', 'd', 5.00, 4, 2e0),
            ('m-13', 'e', 0.00, 1, 1e0), ('m-14', 'e', 4.00, 2, 1e0), ('m-15', 'e', 9.00, 3, 1e0),
            ('m-16', 'f', -1.00, 1, 1e0), ('m-17', 'f', 4.00, 2, 1e0), ('m-18', 'f', 9.00, 3, 1e0)
            """);
    }

    [ExtendObjectType(typeof(Query))]
    public class Fields
    {
        [UseAthenaAggregation<Measure>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetMeasuresAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Measure>(Table).ExecuteAsync(ct);

        [UseAthenaAggregation<Measure>(Connection = true)]
        public Task<Connection<AthenaAggregateRow>> GetMeasuresPages(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Measure>(Table).ToConnectionAsync(context, ct);

        [UseFiltering(typeof(Measure))]
        public IExecutable<MeasureStats> GetMeasureStats(IResolverContext context)
            => context.AthenaAggregate<Measure, MeasureStats>(Table, g => g
                .Key(s => s.Grp, m => m.Grp)
                .StddevSamp(s => s.StddevSamp, m => m.Price)
                .StddevPop(s => s.StddevPop, m => m.Price)
                .VarSamp(s => s.VarSamp, m => m.Price)
                .VarPop(s => s.VarPop, m => m.Price)
                .Skewness(s => s.Skewness, m => m.Ratio)
                .Kurtosis(s => s.Kurtosis, m => m.Ratio)
                .GeometricMean(s => s.GeometricMean, m => m.Price)
                .Corr(s => s.Corr, m => m.Price, m => m.Qty)
                .CovarPop(s => s.CovarPop, m => m.Price, m => m.Qty)
                .CovarSamp(s => s.CovarSamp, m => m.Price, m => m.Qty)
                .RegrSlope(s => s.RegrSlope, m => m.Price, m => m.Qty)
                .RegrIntercept(s => s.RegrIntercept, m => m.Price, m => m.Qty)
                .Having(s => s.VarPop, AthenaComparison.GreaterThanOrEqual, 0));
    }

    public class Measure
    {
        public string Id { get; set; } = string.Empty;

        public string? Grp { get; set; }

        public decimal? Price { get; set; }

        public int? Qty { get; set; }

        public double? Ratio { get; set; }
    }

    public class MeasureStats
    {
        public string? Grp { get; set; }

        public double? StddevSamp { get; set; }

        public double? StddevPop { get; set; }

        public double? VarSamp { get; set; }

        public double? VarPop { get; set; }

        public double? Skewness { get; set; }

        public double? Kurtosis { get; set; }

        public double? GeometricMean { get; set; }

        public double? Corr { get; set; }

        public double? CovarPop { get; set; }

        public double? CovarSamp { get; set; }

        public double? RegrSlope { get; set; }

        public double? RegrIntercept { get; set; }
    }

    private Task<JsonElement> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
        => trino.ExecuteAsync(query, configure, configureSchema: Extend);

    private Task<string> ExecuteRawAsync(string query, Action<AthenaOptions>? configure = null)
        => trino.ExecuteRawAsync(query, configure, configureSchema: Extend);

    private static void Extend(IRequestExecutorBuilder builder) => builder.AddTypeExtension<Fields>();

    // ---- the values of one column

    [Fact]
    public async Task The_statistics_of_a_column_are_what_the_definitions_say_and_null_values_are_left_out()
    {
        var data = await ExecuteAsync(
            """
            {
              measuresAggregate(where: { grp: { in: ["a", "b", "c"] } }, groupBy: [GRP], order: [{ key: GRP }]) {
                keys { grp }
                stddevSamp { price qty }
                stddevPop { price }
                varSamp { price qty }
                varPop { price qty }
                skewness { price ratio }
                kurtosis { price ratio }
                geometricMean { price }
              }
            }
            """);

        var groups = data.GetProperty("measuresAggregate").EnumerateArray().ToArray();

        Assert.Equal(["a", "b", "c"], groups.Select(g => g.GetProperty("keys").GetProperty("grp").GetString()));

        // Prices 10, 20, 30, 40: the row of the group without a price is not among them.
        var a = groups[0];

        Near(12.909944487358056, a, "stddevSamp", "price");
        Near(11.180339887498949, a, "stddevPop", "price");
        Near(166.66666666666666, a, "varSamp", "price");
        Near(125, a, "varPop", "price");
        Near(0, a, "skewness", "price");
        Near(-1.2, a, "kurtosis", "price");
        Near(22.133638394006436, a, "geometricMean", "price");

        // The quantities 1, 2, 3, 5 and 6 are five values: that row has a quantity.
        Near(4.3, a, "varSamp", "qty");
        Near(3.44, a, "varPop", "qty");
        Near(2.0736441353327724, a, "stddevSamp", "qty");

        Near(0.8890481348169545, a, "skewness", "ratio");
        Near(1.303763440860216, a, "kurtosis", "ratio");

        // A group of one value: the sample statistics are null, the population ones 0, and the moments need more values.
        var b = groups[1];

        Null(b, "stddevSamp", "price");
        Near(0, b, "stddevPop", "price");
        Null(b, "varSamp", "price");
        Near(0, b, "varPop", "price");
        Null(b, "skewness", "price");
        Null(b, "kurtosis", "price");
        Near(50, b, "geometricMean", "price");

        // A group without a value of the column: null, but the population variance of the quantity that exists is 0.
        var c = groups[2];

        Null(c, "stddevSamp", "price");
        Null(c, "stddevPop", "price");
        Null(c, "varPop", "price");
        Null(c, "geometricMean", "price");
        Near(0, c, "varPop", "qty");
        Null(c, "varSamp", "qty");
    }

    [Fact]
    public async Task The_moments_need_three_and_four_values()
    {
        var data = await ExecuteAsync(
            """
            {
              measuresAggregate(where: { grp: { in: ["e"] } }, groupBy: [GRP]) { skewness { price } kurtosis { price } }
            }
            """);

        var e = data.GetProperty("measuresAggregate")[0];

        // Three values have a skewness and no kurtosis.
        Near(0.13506152278474087, e, "skewness", "price");
        Null(e, "kurtosis", "price");
    }

    // ---- two columns

    [Fact]
    public async Task The_statistics_of_two_columns_use_the_rows_where_neither_is_null()
    {
        var data = await ExecuteAsync(
            """
            {
              measuresAggregate(where: { grp: { in: ["a", "b", "c"] } }, groupBy: [GRP], order: [{ key: GRP }]) {
                corr { price(x: QTY) }
                covarPop { price(x: QTY) }
                covarSamp { price(x: QTY) }
                regrSlope { price(x: QTY) qty(x: PRICE) }
                regrIntercept { price(x: QTY) qty(x: PRICE) }
              }
            }
            """);

        var groups = data.GetProperty("measuresAggregate").EnumerateArray().ToArray();

        // The pairs (10, 1), (20, 2), (30, 3), (40, 5); the row with the quantity 6 and no price is not one of them.
        var a = groups[0];

        Near(0.9827076298239907, a, "corr", "price");
        Near(16.25, a, "covarPop", "price");
        Near(21.666666666666668, a, "covarSamp", "price");
        Near(7.428571428571429, a, "regrSlope", "price");
        Near(4.571428571428569, a, "regrIntercept", "price");

        // The other way round: the quantity as the dependent value.
        Near(0.13, a, "regrSlope", "qty");
        Near(-0.5, a, "regrIntercept", "qty");

        // One pair: the covariance of the population is 0, nothing else is defined.
        var b = groups[1];

        Null(b, "corr", "price");
        Near(0, b, "covarPop", "price");
        Null(b, "covarSamp", "price");
        Null(b, "regrSlope", "price");
        Null(b, "regrIntercept", "price");

        // No pair at all.
        var c = groups[2];

        Null(c, "corr", "price");
        Null(c, "covarPop", "price");
        Null(c, "covarSamp", "price");
        Null(c, "regrSlope", "price");
    }

    [Fact]
    public async Task A_constant_column_has_no_correlation_and_no_line_over_it()
    {
        var data = await ExecuteAsync(
            """
            {
              measuresAggregate(where: { grp: { in: ["d"] } }, groupBy: [GRP]) {
                corr { price(x: QTY) }
                covarSamp { price(x: QTY) }
                regrSlope { price(x: QTY) qty(x: PRICE) }
                regrIntercept { price(x: QTY) qty(x: PRICE) }
              }
            }
            """);

        var d = data.GetProperty("measuresAggregate")[0];

        // The price is 5 whatever the quantity: a flat line, and nothing to correlate.
        Null(d, "corr", "price");
        Near(0, d, "covarSamp", "price");
        Near(0, d, "regrSlope", "price");
        Near(5, d, "regrIntercept", "price");

        // The quantity over a price that never changes has no slope.
        Null(d, "regrSlope", "qty");
        Null(d, "regrIntercept", "qty");
    }

    [Fact]
    public async Task A_decimal_column_keeps_all_its_digits_in_the_functions_that_would_answer_with_a_real()
    {
        // Without the cast the engine takes the real form for a decimal and an integer: about seven digits.
        var data = await ExecuteAsync(
            """
            {
              measuresAggregate(where: { grp: { in: ["a"] } }, groupBy: [GRP]) {
                corr { price(x: QTY) }
                geometricMean { price }
              }
            }
            """);

        var a = data.GetProperty("measuresAggregate")[0];

        Assert.True(Math.Abs(0.9827076298239907 - a.GetProperty("corr").GetProperty("price").GetDouble()) < 1e-12);
        Assert.True(Math.Abs(22.133638394006436 - a.GetProperty("geometricMean").GetProperty("price").GetDouble()) < 1e-12);

        var plain = await trino.Runner.ExecuteAsync($"SELECT typeof(corr(price, qty)) FROM {Table} WHERE grp = 'a'");

        Assert.Equal("real", plain.Rows[0][0]);
    }

    // ---- what is not a number

    [Fact]
    public async Task A_group_of_equal_values_has_no_skewness_and_a_value_that_is_not_a_number_follows_the_settings()
    {
        const string query = "{ measuresAggregate(where: { grp: { in: [\"d\"] } }, groupBy: [GRP]) { stddevSamp { price } skewness { price } kurtosis { price } } }";

        // By default the field fails, like any double that is not a number.
        var json = await ExecuteRawAsync(query);

        Assert.Contains(AthenaErrorCodes.InvalidValue, json);

        var data = await ExecuteAsync(query, o => o.NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull);
        var d = data.GetProperty("measuresAggregate")[0];

        Near(0, d, "stddevSamp", "price");
        Null(d, "skewness", "price");
        Null(d, "kurtosis", "price");
    }

    [Fact]
    public async Task The_geometric_mean_is_0_with_a_zero_and_not_a_number_with_a_negative_value()
    {
        var data = await ExecuteAsync(
            "{ measuresAggregate(where: { grp: { in: [\"e\"] } }, groupBy: [GRP]) { geometricMean { price } } }");

        Near(0, data.GetProperty("measuresAggregate")[0], "geometricMean", "price");

        var f = "{ measuresAggregate(where: { grp: { in: [\"f\"] } }, groupBy: [GRP]) { geometricMean { price } } }";

        Assert.Contains(AthenaErrorCodes.InvalidValue, await ExecuteRawAsync(f));

        data = await ExecuteAsync(f, o => o.NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull);

        Null(data.GetProperty("measuresAggregate")[0], "geometricMean", "price");
    }

    // ---- with the rest of the aggregation

    [Fact]
    public async Task Groups_are_kept_and_sorted_by_a_statistic()
    {
        // The population variance of the price: a 125, f 16.7, e 13.6, b and d 0, c none.
        var data = await ExecuteAsync(
            """
            {
              measuresAggregate(
                groupBy: [GRP]
                order: [{ function: VAR_POP, field: PRICE, direction: DESC }, { key: GRP }]
              ) { keys { grp } }
            }
            """);

        Assert.Equal("a,f,e,b,d,c", Keys(data.GetProperty("measuresAggregate")));

        // Sample standard deviation over 4: only the group a.
        data = await ExecuteAsync(
            "{ measuresAggregate(groupBy: [GRP], having: [{ function: STDDEV_SAMP, field: PRICE, gt: 12 }]) { keys { grp } } }");

        Assert.Equal("a", Keys(data.GetProperty("measuresAggregate")));

        // The geometric mean of the price: only a (22.1) and b (50) are above 10, the others are 5 or 0 or not numbers.
        data = await ExecuteAsync(
            "{ measuresAggregate(where: { grp: { in: [\"a\", \"b\", \"c\", \"e\"] } }, groupBy: [GRP], having: [{ function: GEOMETRIC_MEAN, field: PRICE, gt: 10 }], order: [{ key: GRP }]) { keys { grp } } }");

        Assert.Equal("a,b", Keys(data.GetProperty("measuresAggregate")));
    }

    [Fact]
    public async Task A_statistic_over_the_rows_that_satisfy_a_condition_and_the_statistic_over_all_of_them_are_two_values()
    {
        var data = await ExecuteAsync(
            """
            {
              measuresAggregate(where: { grp: { in: ["a"] } }, groupBy: [GRP]) {
                stddevSamp { price big: price(where: { qty: { gte: 2 } }) one: price(where: { qty: { gt: 3 } }) }
                corr { price(x: QTY) late: price(x: QTY, where: { qty: { gte: 2 } }) }
              }
            }
            """);

        var a = data.GetProperty("measuresAggregate")[0];

        Near(12.909944487358056, a, "stddevSamp", "price");

        // 20, 30, 40.
        Near(10, a.GetProperty("stddevSamp"), "big");

        // One row is left: the sample statistic of one value is null.
        Null(a.GetProperty("stddevSamp"), "one");

        // (20, 2), (30, 3), (40, 5)
        Near(0.9819805060619659, a.GetProperty("corr"), "late");
    }

    [Fact]
    public async Task The_groups_are_read_in_pages_ordered_by_a_statistic()
    {
        var keys = new List<string?>();
        string? after = null;

        for (var i = 0; i < 10; i++)
        {
            var data = await ExecuteAsync(
                $$"""
                {
                  measuresPages(
                    groupBy: [GRP]
                    order: [{ function: STDDEV_SAMP, field: PRICE, direction: DESC }]
                    first: 2
                    {{(after is null ? string.Empty : $"after: \"{after}\"")}}
                  ) { edges { node { keys { grp } } } pageInfo { hasNextPage endCursor } }
                }
                """,
                o => o.CursorSigningKey = Enumerable.Range(1, 32).Select(n => (byte)n).ToArray());

            var page = data.GetProperty("measuresPages");

            keys.AddRange(page.GetProperty("edges").EnumerateArray().Select(e => e.GetProperty("node").GetProperty("keys").GetProperty("grp").GetString()));

            if (!page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            after = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        // The sample standard deviation of the price: a 12.9, f 5, e 4.5, d 0; b and c have none and come last, each group once.
        Assert.Equal(["a", "f", "e", "d", "b", "c"], keys);
    }

    // ---- described in code

    [Fact]
    public async Task The_description_in_code_gives_the_same_values()
    {
        var data = await ExecuteAsync("{ measureStats(where: { grp: { in: [\"a\", \"b\", \"c\"] } }) { grp stddevSamp stddevPop varSamp varPop skewness kurtosis geometricMean corr covarPop covarSamp regrSlope regrIntercept } }");

        var groups = data.GetProperty("measureStats").EnumerateArray().ToDictionary(g => g.GetProperty("grp").GetString()!);

        var a = groups["a"];

        Near(12.909944487358056, a, "stddevSamp");
        Near(11.180339887498949, a, "stddevPop");
        Near(166.66666666666666, a, "varSamp");
        Near(125, a, "varPop");
        Near(0.8890481348169545, a, "skewness");
        Near(1.303763440860216, a, "kurtosis");
        Near(22.133638394006436, a, "geometricMean");
        Near(0.9827076298239907, a, "corr");
        Near(16.25, a, "covarPop");
        Near(21.666666666666668, a, "covarSamp");
        Near(7.428571428571429, a, "regrSlope");
        Near(4.571428571428569, a, "regrIntercept");

        var b = groups["b"];

        Null(b, "stddevSamp");
        Near(0, b, "stddevPop");
        Null(b, "corr");

        // The group without a price has no variance, so `Having` (>= 0) left it out; the group of one value kept its 0.
        Assert.Equal(["a", "b"], groups.Keys.Order(StringComparer.Ordinal));
    }

    private static string Keys(JsonElement groups)
        => string.Join(",", groups.EnumerateArray().Select(g => g.GetProperty("keys").GetProperty("grp").GetString()));

    private static void Near(double expected, JsonElement group, params string[] path)
    {
        var value = Find(group, path);

        Assert.True(value.ValueKind == JsonValueKind.Number, $"{string.Join(".", path)} is {value.ValueKind}, not a number.");
        Assert.True(Math.Abs(expected - value.GetDouble()) < 1e-9, $"{string.Join(".", path)}: expected {expected}, got {value.GetDouble()}.");
    }

    private static void Null(JsonElement group, params string[] path)
        => Assert.True(Find(group, path).ValueKind == JsonValueKind.Null, $"{string.Join(".", path)} is not null.");

    private static JsonElement Find(JsonElement group, string[] path)
        => path.Aggregate(group, (element, name) => element.GetProperty(name));
}

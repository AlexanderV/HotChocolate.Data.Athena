using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-14. The table `gauges`, by group (price, temp, hits, ratio, big, note, taken, flag):
//   w  eight rows over the range [0, 100) in four buckets: -5 (bucket 0), 0, 24.9 (both 1), 25 (2), 50 (3), 99.9 (4), 100 and 150 (both 5), and a row without a value
//   f  one row at 0.29, which the engine puts into the bucket 29 of 100 and not the 30th
//   n  temp 1, 2, 3 with weights (hits) 10, 20, 30, a row without temp and a row without weight (temp 4)
//   p  a bigint 16777217 and a decimal 12345678.12 that a real would not hold
//   x  not finite values: temp NaN, +Infinity, -Infinity and 1.5
//   y  ratio 2 with temp NaN and ratio 3 with temp 5, for a weight that is not a number
//   e  one row, every value null
//   h  note a, a, b, null, c; hits 1, 1, 2, null, 1; taken three days; flag true, true, false, null, true; temp 1.5, 1.5, 2.5, null, 1.5
[Collection(TrinoCollection.Name)]
public class HistogramAggregateTrinoTests(TrinoFixture trino) : IAsyncLifetime
{
    private const string Table = "memory.default.gauges";

    private static readonly ConditionalWeakTable<TrinoFixture, Task> s_tables = new();

    public Task InitializeAsync() => s_tables.GetValue(trino, CreateTableAsync);

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task CreateTableAsync(TrinoFixture trino)
    {
        await trino.Runner.ExecuteAsync(
            $"CREATE TABLE {Table} (id varchar, grp varchar, price decimal(10, 2), temp double, hits integer, ratio real, big bigint, note varchar, taken date, flag boolean)");
        await trino.Runner.ExecuteAsync(
            $"""
            INSERT INTO {Table} VALUES
            ('w-1', 'w', -5.00, -5e0, NULL, CAST(-0.5 AS real), NULL, NULL, NULL, NULL),
            ('w-2', 'w', 0.00, 0e0, NULL, CAST(0 AS real), NULL, NULL, NULL, NULL),
            ('w-3', 'w', 24.99, 24.9e0, NULL, CAST(0.25 AS real), NULL, NULL, NULL, NULL),
            ('w-4', 'w', 25.00, 25e0, NULL, CAST(0.5 AS real), NULL, NULL, NULL, NULL),
            ('w-5', 'w', 50.00, 50e0, NULL, CAST(0.75 AS real), NULL, NULL, NULL, NULL),
            ('w-6', 'w', 99.99, 99.9e0, NULL, CAST(0.99 AS real), NULL, NULL, NULL, NULL),
            ('w-7', 'w', 100.00, 100e0, NULL, CAST(1 AS real), NULL, NULL, NULL, NULL),
            ('w-8', 'w', 150.00, 150e0, NULL, CAST(2 AS real), NULL, NULL, NULL, NULL),
            ('w-9', 'w', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL),
            ('f-1', 'f', NULL, 0.29e0, NULL, NULL, NULL, NULL, NULL, NULL),
            ('n-1', 'n', NULL, 1e0, 10, NULL, NULL, NULL, NULL, NULL),
            ('n-2', 'n', NULL, 2e0, 20, NULL, NULL, NULL, NULL, NULL),
            ('n-3', 'n', NULL, 3e0, 30, NULL, NULL, NULL, NULL, NULL),
            ('n-4', 'n', NULL, NULL, 5, NULL, NULL, NULL, NULL, NULL),
            ('n-5', 'n', NULL, 4e0, NULL, NULL, NULL, NULL, NULL, NULL),
            ('p-1', 'p', 12345678.12, NULL, NULL, NULL, 16777217, NULL, NULL, NULL),
            ('x-1', 'x', NULL, nan(), NULL, CAST(nan() AS real), NULL, NULL, NULL, NULL),
            ('x-2', 'x', NULL, infinity(), NULL, CAST(infinity() AS real), NULL, NULL, NULL, NULL),
            ('x-3', 'x', NULL, -infinity(), NULL, CAST(-infinity() AS real), NULL, NULL, NULL, NULL),
            ('x-4', 'x', NULL, 1.5e0, NULL, CAST(0.5 AS real), NULL, NULL, NULL, NULL),
            ('y-1', 'y', NULL, nan(), NULL, CAST(2 AS real), NULL, NULL, NULL, NULL),
            ('y-2', 'y', NULL, 5e0, NULL, CAST(3 AS real), NULL, NULL, NULL, NULL),
            ('e-1', 'e', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL),
            ('h-1', 'h', NULL, 1.5e0, 1, NULL, NULL, 'a', DATE '2024-01-01', true),
            ('h-2', 'h', NULL, 1.5e0, 1, NULL, NULL, 'a', DATE '2024-01-01', true),
            ('h-3', 'h', NULL, 2.5e0, 2, NULL, NULL, 'b', DATE '2024-01-02', false),
            ('h-4', 'h', NULL, NULL, NULL, NULL, NULL, NULL, DATE '2024-01-02', NULL),
            ('h-5', 'h', NULL, 1.5e0, 1, NULL, NULL, 'c', DATE '2024-01-03', true)
            """);
    }

    [ExtendObjectType(typeof(Query))]
    public class Fields
    {
        [UseAthenaAggregation<Gauge>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetGaugesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Gauge>(Table).ExecuteAsync(ct);

        [UseAthenaAggregation<Gauge>(Connection = true)]
        public Task<Connection<AthenaAggregateRow>> GetGaugesPages(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Gauge>(Table).ToConnectionAsync(context, ct);

        [UseFiltering(typeof(Gauge))]
        public IExecutable<GaugeStats> GetGaugeStats(IResolverContext context)
            => context.AthenaAggregate<Gauge, GaugeStats>(Table, g => g
                .KeyOfBuckets(s => s.Bucket, m => m.Temp, 0, 100, 4)
                .Histogram(s => s.Notes, m => m.Note)
                .NumericHistogram(s => s.Spread, 5, m => m.Temp)
                .NumericHistogram(s => s.Weighted, 5, m => m.Temp, m => m.Hits));
    }

    public class Gauge
    {
        public string Id { get; set; } = string.Empty;

        public string? Grp { get; set; }

        public decimal? Price { get; set; }

        public double? Temp { get; set; }

        public int? Hits { get; set; }

        public float? Ratio { get; set; }

        public long? Big { get; set; }

        public string? Note { get; set; }

        public DateOnly? Taken { get; set; }

        public bool? Flag { get; set; }
    }

    public class GaugeStats
    {
        public long? Bucket { get; set; }

        public Dictionary<string, long>? Notes { get; set; }

        public Dictionary<double, double>? Spread { get; set; }

        public Dictionary<double, double?>? Weighted { get; set; }
    }

    private Task<JsonElement> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
        => trino.ExecuteAsync(query, configure, configureSchema: Extend);

    private Task<string> ExecuteRawAsync(string query, Action<AthenaOptions>? configure = null)
        => trino.ExecuteRawAsync(query, configure, configureSchema: Extend);

    private static void Extend(IRequestExecutorBuilder builder) => builder.AddTypeExtension<Fields>();

    // ---- width_bucket

    [Fact]
    public async Task The_rows_are_counted_by_the_bucket_their_value_falls_into_with_the_edges_outside_the_range()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "w" } }, valueBuckets: [{ field: TEMP, low: 0, high: 100, count: 4 }], order: [{ key: TEMP }]) {
                buckets { temp }
                count
              }
            }
            """);

        // Below the range is the bucket 0, the high bound and above it the bucket 5 (count + 1), and no value is a group of its own, last.
        Assert.Equal(
            ["0:1", "1:2", "2:1", "3:1", "4:1", "5:2", "null:1"],
            data.GetProperty("gaugesAggregate").EnumerateArray().Select(g => $"{Bucket(g, "temp")}:{g.GetProperty("count").GetInt64()}"));
    }

    [Fact]
    public async Task A_decimal_a_real_and_an_integer_column_are_put_into_buckets_as_numbers()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "w" } }, valueBuckets: [{ field: PRICE, low: 0, high: 100, count: 4 }], order: [{ key: PRICE }]) {
                buckets { price }
                count
              }
            }
            """);

        // 24.99 is in the first bucket and 25.00 starts the second, whatever the scale of the decimal.
        Assert.Equal(
            ["0:1", "1:2", "2:1", "3:1", "4:1", "5:2", "null:1"],
            data.GetProperty("gaugesAggregate").EnumerateArray().Select(g => $"{Bucket(g, "price")}:{g.GetProperty("count").GetInt64()}"));

        data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "w" } }, valueBuckets: [{ field: RATIO, low: 0, high: 1, count: 4 }], order: [{ key: RATIO }]) {
                buckets { ratio }
                count
              }
            }
            """);

        // The real values -0.5, 0, 0.25, 0.5, 0.75, 0.99, 1, 2: 0.25 and 0.75 are exact in a real and start their buckets.
        Assert.Equal(
            ["0:1", "1:1", "2:1", "3:1", "4:2", "5:2", "null:1"],
            data.GetProperty("gaugesAggregate").EnumerateArray().Select(g => $"{Bucket(g, "ratio")}:{g.GetProperty("count").GetInt64()}"));
    }

    [Fact]
    public async Task A_big_integer_keeps_all_its_digits_when_it_is_put_into_a_bucket()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "p" } }, valueBuckets: [{ field: BIG, low: 16777216, high: 16777226, count: 10 }]) {
                buckets { big }
              }
            }
            """);

        // A real would read 16777217 as 16777216, the first bucket; the second is the right one.
        Assert.Equal("2", Bucket(data.GetProperty("gaugesAggregate")[0], "big"));
    }

    [Fact]
    public async Task A_value_that_is_not_a_number_does_not_fail_the_query_and_goes_to_the_group_without_a_value()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "x" } }, valueBuckets: [{ field: TEMP, low: 0, high: 10, count: 2 }], order: [{ key: TEMP }]) {
                buckets { temp }
                count
              }
            }
            """);

        // -Infinity is below the range, 1.5 is in the first bucket, +Infinity above the range, and NaN is no bucket at all.
        Assert.Equal(
            ["0:1", "1:1", "3:1", "null:1"],
            data.GetProperty("gaugesAggregate").EnumerateArray().Select(g => $"{Bucket(g, "temp")}:{g.GetProperty("count").GetInt64()}"));

        data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "x" } }, valueBuckets: [{ field: RATIO, low: 0, high: 10, count: 2 }], order: [{ key: RATIO }]) {
                buckets { ratio }
                count
              }
            }
            """);

        Assert.Equal(
            ["0:1", "1:1", "3:1", "null:1"],
            data.GetProperty("gaugesAggregate").EnumerateArray().Select(g => $"{Bucket(g, "ratio")}:{g.GetProperty("count").GetInt64()}"));
    }

    [Fact]
    public async Task The_arithmetic_of_the_engine_is_not_corrected()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "f" } }, valueBuckets: [{ field: TEMP, low: 0, high: 1, count: 100 }]) {
                buckets { temp }
              }
            }
            """);

        // 0.29 is 28.999999999999996 hundredths: the engine floors it into the bucket 29, as every engine that multiplies does.
        Assert.Equal("29", Bucket(data.GetProperty("gaugesAggregate")[0], "temp"));
    }

    [Fact]
    public async Task The_totals_of_the_buckets_are_made_by_rollup()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(
                where: { grp: { eq: "w" } }
                valueBuckets: [{ field: TEMP, low: 0, high: 100, count: 4 }]
                groupBy: [GRP]
                grouping: ROLLUP
                order: [{ key: TEMP }, { key: GRP }]
              ) {
                buckets { temp }
                keys { grp }
                rolledUp { temp grp }
                count
              }
            }
            """);

        var rows = data.GetProperty("gaugesAggregate").EnumerateArray().ToArray();

        bool Rolled(JsonElement row, string key) => row.GetProperty("rolledUp").GetProperty(key).GetBoolean();

        // ROLLUP (bucket, group): a row for each bucket and group, a total for each bucket, and the total of all.
        var details = rows.Where(r => !Rolled(r, "grp")).ToArray();
        var perBucket = rows.Where(r => Rolled(r, "grp") && !Rolled(r, "temp")).ToArray();
        var all = rows.Where(r => Rolled(r, "temp")).ToArray();

        Assert.Equal(15, rows.Length);
        Assert.Equal(["0:1", "1:2", "2:1", "3:1", "4:1", "5:2", "null:1"], details.Select(r => $"{Bucket(r, "temp")}:{r.GetProperty("count").GetInt64()}"));
        Assert.Equal(["0:1", "1:2", "2:1", "3:1", "4:1", "5:2", "null:1"], perBucket.Select(r => $"{Bucket(r, "temp")}:{r.GetProperty("count").GetInt64()}"));

        // The group without a value of the bucket is not the total of all: the flag tells them apart.
        Assert.Equal(9, Assert.Single(all).GetProperty("count").GetInt64());
        Assert.Equal(JsonValueKind.Null, all[0].GetProperty("buckets").GetProperty("temp").ValueKind);
    }

    [Fact]
    public async Task The_groups_of_a_connection_follow_one_another_by_the_bucket_without_repeats()
    {
        var buckets = new List<string>();
        string? after = null;

        for (var page = 0; page < 10; page++)
        {
            var data = await ExecuteAsync(
                $$"""
                {
                  gaugesPages(where: { grp: { eq: "w" } }, valueBuckets: [{ field: TEMP, low: 0, high: 100, count: 4 }], first: 3{{(after is null ? string.Empty : $", after: \"{after}\"")}}) {
                    edges { node { buckets { temp } count } }
                    pageInfo { hasNextPage endCursor }
                  }
                }
                """,
                o => o.CursorSigningKey = Enumerable.Range(1, 32).Select(n => (byte)n).ToArray());

            var connection = data.GetProperty("gaugesPages");

            buckets.AddRange(connection.GetProperty("edges").EnumerateArray().Select(e => Bucket(e.GetProperty("node"), "temp")));

            if (!connection.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            after = connection.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        // The bucket is a number the cursor holds, and the group without a value comes last.
        Assert.Equal(["0", "1", "2", "3", "4", "5", "null"], buckets);
    }

    // ---- numeric_histogram

    [Fact]
    public async Task The_values_are_given_as_centres_with_the_weights_of_their_rows_and_null_values_are_left_out()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "n" } }, groupBy: [GRP]) {
                numericHistogram { temp(buckets: 10) { center weight } }
              }
            }
            """);

        // Four values: the row without a temperature is not among them.
        Assert.Equal(
            ["1:1", "2:1", "3:1", "4:1"],
            Centres(data.GetProperty("gaugesAggregate")[0].GetProperty("numericHistogram").GetProperty("temp")));
    }

    [Fact]
    public async Task A_column_of_weights_makes_the_centres_weigh_by_it_and_a_row_without_a_weight_is_left_out()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "n" } }, groupBy: [GRP]) {
                numericHistogram { temp(buckets: 10, weight: HITS) { center weight } }
              }
            }
            """);

        // 1, 2, 3 weigh 10, 20, 30; the temperature 4 has no weight and the weight 5 has no temperature.
        Assert.Equal(
            ["1:10", "2:20", "3:30"],
            Centres(data.GetProperty("gaugesAggregate")[0].GetProperty("numericHistogram").GetProperty("temp")));
    }

    [Fact]
    public async Task Fewer_buckets_than_values_merge_the_nearest_centres_and_the_total_weight_stays()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "n" } }, groupBy: [GRP]) {
                numericHistogram { temp(buckets: 2) { center weight } }
              }
            }
            """);

        var entries = data.GetProperty("gaugesAggregate")[0].GetProperty("numericHistogram").GetProperty("temp").EnumerateArray().ToArray();

        Assert.Equal(2, entries.Length);
        Assert.Equal(4.0, entries.Sum(e => e.GetProperty("weight").GetDouble()));

        // From the smallest centre up, as numbers.
        Assert.True(entries[0].GetProperty("center").GetDouble() < entries[1].GetProperty("center").GetDouble());
    }

    [Fact]
    public async Task A_big_integer_and_a_decimal_keep_all_their_digits_in_the_centres()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "p" } }, groupBy: [GRP]) {
                numericHistogram { big(buckets: 3) { center } price(buckets: 3) { center } }
              }
            }
            """);

        var histograms = data.GetProperty("gaugesAggregate")[0].GetProperty("numericHistogram");

        // The real form of the function would give 1.6777216E7 and 1.2345678E7.
        Assert.Equal(16777217, histograms.GetProperty("big")[0].GetProperty("center").GetDouble());
        Assert.Equal(12345678.12, histograms.GetProperty("price")[0].GetProperty("center").GetDouble());
    }

    [Fact]
    public async Task A_value_that_is_not_finite_is_left_out_and_the_others_are_kept()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "x" } }, groupBy: [GRP]) {
                numericHistogram { temp(buckets: 5) { center weight } ratio(buckets: 5) { center weight } }
              }
            }
            """);

        var histograms = data.GetProperty("gaugesAggregate")[0].GetProperty("numericHistogram");

        Assert.Equal(["1.5:1"], Centres(histograms.GetProperty("temp")));
        Assert.Equal(["0.5:1"], Centres(histograms.GetProperty("ratio")));
    }

    [Fact]
    public async Task A_weight_that_is_not_a_number_is_an_error_or_null_as_the_server_chose()
    {
        const string query =
            """
            {
              gaugesAggregate(where: { grp: { eq: "y" } }, groupBy: [GRP]) {
                numericHistogram { ratio(buckets: 5, weight: TEMP) { center weight } }
              }
            }
            """;

        // The engine prints the weight NaN as a string in the JSON of the map; a Float cannot carry it.
        Assert.Contains(AthenaErrorCodes.InvalidValue, await ExecuteRawAsync(query));

        var data = await ExecuteAsync(query, o => o.NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull);

        var entries = data.GetProperty("gaugesAggregate")[0].GetProperty("numericHistogram").GetProperty("ratio").EnumerateArray().ToArray();

        Assert.Equal([2.0, 3.0], entries.Select(e => e.GetProperty("center").GetDouble()));
        Assert.Equal(JsonValueKind.Null, entries[0].GetProperty("weight").ValueKind);
        Assert.Equal(5.0, entries[1].GetProperty("weight").GetDouble());
    }

    [Fact]
    public async Task A_group_without_a_value_has_no_numeric_histogram()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "e" } }, groupBy: [GRP]) {
                numericHistogram { temp(buckets: 3) { center } }
                histogram { note { key } }
              }
            }
            """);

        var group = data.GetProperty("gaugesAggregate")[0];

        Assert.Equal(JsonValueKind.Null, group.GetProperty("numericHistogram").GetProperty("temp").ValueKind);
        Assert.Equal(JsonValueKind.Null, group.GetProperty("histogram").GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task A_condition_on_the_field_narrows_the_values_of_the_numeric_histogram()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "n" } }, groupBy: [GRP]) {
                numericHistogram { temp(buckets: 10, where: { temp: { gt: 1.5 } }) { center weight } }
              }
            }
            """);

        Assert.Equal(
            ["2:1", "3:1", "4:1"],
            Centres(data.GetProperty("gaugesAggregate")[0].GetProperty("numericHistogram").GetProperty("temp")));
    }

    // ---- histogram

    [Fact]
    public async Task The_rows_of_a_group_are_counted_by_the_text_of_the_values_of_a_column_and_null_is_not_a_value()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "h" } }, groupBy: [GRP]) {
                count
                histogram {
                  note { key count }
                  hits { key count }
                  taken { key count }
                  flag { key count }
                  temp { key count }
                }
              }
            }
            """);

        var group = data.GetProperty("gaugesAggregate")[0];
        var histogram = group.GetProperty("histogram");

        Assert.Equal(5, group.GetProperty("count").GetInt64());
        Assert.Equal(["a:2", "b:1", "c:1"], Counts(histogram.GetProperty("note")));
        Assert.Equal(["1:3", "2:1"], Counts(histogram.GetProperty("hits")));
        // The row without a note has a day: it is counted there, and not among the notes.
        Assert.Equal(["2024-01-01:2", "2024-01-02:2", "2024-01-03:1"], Counts(histogram.GetProperty("taken")));
        Assert.Equal(["false:1", "true:3"], Counts(histogram.GetProperty("flag")));

        // The text of a double is the one the engine casts: 1.5E0.
        Assert.Equal(["1.5E0:3", "2.5E0:1"], Counts(histogram.GetProperty("temp")));
    }

    [Fact]
    public async Task The_limit_keeps_the_first_keys_in_the_order_of_their_text()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "h" } }, groupBy: [GRP]) {
                histogram { note(limit: 2) { key count } }
              }
            }
            """);

        Assert.Equal(["a:2", "b:1"], Counts(data.GetProperty("gaugesAggregate")[0].GetProperty("histogram").GetProperty("note")));
    }

    [Fact]
    public async Task A_condition_on_the_field_narrows_the_rows_that_are_counted()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { eq: "h" } }, groupBy: [GRP]) {
                histogram { note(where: { hits: { gt: 1 } }) { key count } }
              }
            }
            """);

        Assert.Equal(["b:1"], Counts(data.GetProperty("gaugesAggregate")[0].GetProperty("histogram").GetProperty("note")));
    }

    [Fact]
    public async Task The_histogram_of_a_group_is_one_value_beside_the_other_aggregates()
    {
        var data = await ExecuteAsync(
            """
            {
              gaugesAggregate(where: { grp: { in: ["h", "w"] } }, groupBy: [GRP], order: [{ key: GRP }]) {
                keys { grp }
                count
                histogram { note { key count } }
              }
            }
            """);

        var groups = data.GetProperty("gaugesAggregate").EnumerateArray().ToArray();

        Assert.Equal(["h", "w"], groups.Select(g => g.GetProperty("keys").GetProperty("grp").GetString()));
        Assert.Equal(["a:2", "b:1", "c:1"], Counts(groups[0].GetProperty("histogram").GetProperty("note")));
        Assert.Equal(JsonValueKind.Null, groups[1].GetProperty("histogram").GetProperty("note").ValueKind);
        Assert.Equal(9, groups[1].GetProperty("count").GetInt64());
    }

    // ---- described in code

    [Fact]
    public async Task The_description_in_code_gives_the_same_values()
    {
        var data = await ExecuteAsync(
            "{ gaugeStats(where: { grp: { in: [\"w\", \"n\", \"h\"] } }) { bucket notes { key value } spread { key value } weighted { key value } } }");

        var groups = data.GetProperty("gaugeStats").EnumerateArray().ToArray();

        // The groups of the rows by the bucket of the temperature, the groups without a temperature among them.
        var byBucket = groups.ToDictionary(g => g.GetProperty("bucket").ValueKind == JsonValueKind.Null ? -1 : g.GetProperty("bucket").GetInt64());

        Assert.Equal([-1L, 0L, 1L, 2L, 3L, 4L, 5L], byBucket.Keys.Order());

        // The bucket 1 holds the temperatures 0 and 24.9 of w, 1 to 4 of n and 1.5, 1.5, 2.5, 1.5 of h: ten values.
        var first = byBucket[1];

        Assert.Equal(["a:2", "b:1", "c:1"], first.GetProperty("notes").EnumerateArray().Select(e => $"{e.GetProperty("key").GetString()}:{e.GetProperty("value").GetInt64()}").Order());
        Assert.Equal(10.0, first.GetProperty("spread").EnumerateArray().Sum(e => e.GetProperty("value").GetDouble()));

        // The weights are the hits: 10, 20, 30 of n (the temperature 4 has none), and 1, 1, 2, 1 of h.
        Assert.Equal(65.0, first.GetProperty("weighted").EnumerateArray().Sum(e => e.GetProperty("value").GetDouble()));

        // The group of the bucket 5 has no note and no weight at all.
        Assert.Equal(JsonValueKind.Null, byBucket[5].GetProperty("notes").ValueKind);
        Assert.Equal(JsonValueKind.Null, byBucket[5].GetProperty("weighted").ValueKind);
        Assert.Equal(2.0, byBucket[5].GetProperty("spread").EnumerateArray().Sum(e => e.GetProperty("value").GetDouble()));
    }

    // ---- reading

    private static string Bucket(JsonElement group, string column)
    {
        var value = group.GetProperty("buckets").GetProperty(column);

        return value.ValueKind == JsonValueKind.Null ? "null" : value.GetInt64().ToString(CultureInfo.InvariantCulture);
    }

    private static string[] Centres(JsonElement entries)
        => [.. entries.EnumerateArray().Select(e => $"{e.GetProperty("center").GetDouble().ToString(CultureInfo.InvariantCulture)}:{e.GetProperty("weight").GetDouble().ToString(CultureInfo.InvariantCulture)}")];

    private static string[] Counts(JsonElement entries)
        => [.. entries.EnumerateArray().Select(e => $"{e.GetProperty("key").GetString()}:{e.GetProperty("count").GetInt64()}")];
}

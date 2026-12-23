using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// AGG-14
public partial class HistogramAggregateTests
{
    // Every item of the statement is a column of the answer: the dictionaries come as JSON, the keys of buckets as numbers.
    private readonly FakeRunner _runner = new() { Handler = Result };

    [GeneratedRegex("AS \"([^\"]+)\"")]
    private static partial Regex Alias();

    private static AthenaResultSet Result(string sql)
    {
        var columns = Alias().Matches(sql).Select(m => m.Groups[1].Value).ToArray();

        return new AthenaResultSet(
            columns,
            [[.. columns.Select(Value)]]);

        static string? Value(string column)
            => column == "k_taken" ? "2024-01-01"
                : column.StartsWith("g_", StringComparison.Ordinal) ? "false"
                : column.StartsWith("k_", StringComparison.Ordinal) ? "ann"
                : column.StartsWith("kb_", StringComparison.Ordinal) ? "2"
                : column.StartsWith("histogram_", StringComparison.Ordinal) ? """{"b":2,"a":5,"10":1}"""
                : column.StartsWith("numerichistogram_", StringComparison.Ordinal) ? """{"10.5":2.0,"2.5":1.0,"100.0":3.0,"1.0E-7":0.5}"""
                : column.StartsWith("buckets_", StringComparison.Ordinal) ? "3"
                : "1";
    }

    // ---- histogram

    [Fact]
    public async Task The_rows_of_a_group_are_counted_by_the_values_of_a_column()
    {
        var json = await ExecuteAsync(
            "{ samplesAggregate(groupBy: [ZONE]) { keys { zone } histogram { note { key count } } } }");

        Assert.Equal(
            """
            SELECT "zone" AS "k_zone", CAST(map_from_entries(slice(array_sort(map_entries(histogram(CAST("note" AS varchar)))), 1, 100)) AS JSON) AS "histogram_note_100" FROM "samples" GROUP BY "zone" LIMIT 100
            """.Trim(),
            _runner.Sql);

        // The entries come in the order of the keys as text, whatever the engine printed.
        Assert.Equal(
            ["10=1", "a=5", "b=2"],
            Group(json, 0).GetProperty("histogram").GetProperty("note").EnumerateArray()
                .Select(e => $"{e.GetProperty("key").GetString()}={e.GetProperty("count").GetInt64()}"));
    }

    [Fact]
    public async Task The_number_of_entries_is_the_limit_of_the_field_and_the_server_bounds_it()
    {
        await ExecuteAsync("{ samplesAggregate { histogram { hits(limit: 7) { key } } } }");

        Assert.Contains("1, 7)) AS JSON) AS \"histogram_hits_7\"", _runner.Sql);

        _runner.Statements.Clear();

        foreach (var limit in new[] { 0, 101 })
        {
            var json = await TestGateway.ExecuteAsync<Query>($"{{ samplesAggregate {{ histogram {{ hits(limit: {limit}) {{ key }} }} }} }}", _runner);

            Assert.Contains("`limit` of `hits` has to be within [1, 100]", json);
        }

        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Every_column_has_a_histogram_and_the_values_of_any_type_are_text()
    {
        await ExecuteAsync("{ samplesAggregate { histogram { price { key } taken { key } temp { key } zone { key } } } }");

        Assert.Contains("""histogram(CAST("price" AS varchar))""", _runner.Sql);
        Assert.Contains("""histogram(CAST("taken" AS varchar))""", _runner.Sql);
        Assert.Contains("""histogram(CAST("temp" AS varchar))""", _runner.Sql);
        Assert.Contains("""histogram(CAST("zone" AS varchar))""", _runner.Sql);
    }

    [Fact]
    public async Task A_condition_on_the_field_narrows_the_rows_that_are_counted()
    {
        await ExecuteAsync("""{ samplesAggregate { histogram { note(where: { zone: { eq: "n" } }) { key } } } }""");

        Assert.Contains("""histogram(CAST("note" AS varchar)) FILTER (WHERE "zone" = 'n')""", _runner.Sql);
        Assert.Matches("""AS "histogram_note_100_f[0-9a-f]{12}" FROM""", _runner.Sql);
    }

    [Fact]
    public async Task A_group_without_values_has_no_histogram()
    {
        var runner = new FakeRunner { Handler = sql => new AthenaResultSet(Alias().Matches(sql).Select(m => m.Groups[1].Value).ToArray(), [[null]]) };

        var json = await TestGateway.ExecuteAsync<Query>("{ samplesAggregate { histogram { note { key } } } }", runner);

        Assert.Equal(JsonValueKind.Null, Group(json, 0).GetProperty("histogram").GetProperty("note").ValueKind);
    }

    // ---- numeric histogram

    [Fact]
    public async Task The_values_of_a_number_are_put_into_buckets_by_the_client()
    {
        var json = await ExecuteAsync(
            "{ samplesAggregate(groupBy: [ZONE]) { keys { zone } numericHistogram { price(buckets: 5) { center weight } } } }");

        Assert.Equal(
            """
            SELECT "zone" AS "k_zone", CAST(numeric_histogram(5, CAST("price" AS double)) AS JSON) AS "numerichistogram_price_5" FROM "samples" GROUP BY "zone" LIMIT 100
            """.Trim(),
            _runner.Sql);

        // From the smallest centre up, as numbers: 1.0E-7 before 2.5 before 10.5, and 100 last.
        Assert.Equal(
            [(1.0E-7, 0.5), (2.5, 1.0), (10.5, 2.0), (100.0, 3.0)],
            Group(json, 0).GetProperty("numericHistogram").GetProperty("price").EnumerateArray()
                .Select(e => (e.GetProperty("center").GetDouble(), e.GetProperty("weight").GetDouble())));
    }

    [Fact]
    public async Task A_column_of_weights_makes_the_buckets_weigh_by_it()
    {
        await ExecuteAsync("{ samplesAggregate { numericHistogram { price(buckets: 3, weight: HITS) { center } } } }");

        Assert.Equal(
            """
            SELECT CAST(numeric_histogram(3, CAST("price" AS double), CAST("hits" AS double)) AS JSON) AS "numerichistogram_price_3_hits" FROM "samples" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task A_value_that_is_not_finite_is_left_out_of_the_buckets_of_a_floating_column()
    {
        await ExecuteAsync("{ samplesAggregate { numericHistogram { temp(buckets: 4) { center } ratio(buckets: 4) { center } hits(buckets: 4) { center } } } }");

        // The engine would put NaN and infinity among the centres, where no Float and no JSON key can carry them.
        Assert.Contains("""numeric_histogram(4, IF(is_finite(CAST("temp" AS double)), CAST("temp" AS double)))""", _runner.Sql);
        Assert.Contains("""numeric_histogram(4, IF(is_finite(CAST("ratio" AS double)), CAST("ratio" AS double)))""", _runner.Sql);
        Assert.Contains("""numeric_histogram(4, CAST("hits" AS double))""", _runner.Sql);
    }

    [Fact]
    public async Task Different_numbers_of_buckets_and_conditions_are_values_of_their_own()
    {
        await ExecuteAsync(
            """
            {
              samplesAggregate {
                numericHistogram {
                  coarse: price(buckets: 2) { weight }
                  fine: price(buckets: 50) { center }
                  late: price(buckets: 2, where: { hits: { gt: 3 } }) { center }
                }
              }
            }
            """);

        Assert.Contains("AS \"numerichistogram_price_2\"", _runner.Sql);
        Assert.Contains("AS \"numerichistogram_price_50\"", _runner.Sql);
        Assert.Contains("""numeric_histogram(2, CAST("price" AS double)) FILTER (WHERE "hits" > 3)""", _runner.Sql);
        Assert.Matches("""AS "numerichistogram_price_2_f[0-9a-f]{12}" FROM""", _runner.Sql);
    }

    [Fact]
    public async Task The_number_of_buckets_is_bounded_by_the_server()
    {
        foreach (var buckets in new[] { 1, 0, -3, 101 })
        {
            var json = await TestGateway.ExecuteAsync<Query>($"{{ samplesAggregate {{ numericHistogram {{ price(buckets: {buckets}) {{ center }} }} }} }}", _runner);

            Assert.Contains("`buckets` of `price` has to be within [2, 100]", json);
        }

        var narrow = await TestGateway.ExecuteAsync<Query>("{ plainAggregate { numericHistogram { price(buckets: 6) { center } } } }", _runner);

        Assert.Contains("`buckets` of `price` has to be within [2, 5]", narrow);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_number_of_buckets_is_required_and_text_has_no_numeric_histogram()
    {
        var json = await TestGateway.ExecuteAsync<Query>("{ samplesAggregate { numericHistogram { price { center } } } }", _runner);

        Assert.Contains("buckets", json);
        Assert.Contains("\"errors\"", json);

        json = await TestGateway.ExecuteAsync<Query>("{ samplesAggregate { numericHistogram { note(buckets: 3) { center } } } }", _runner);

        Assert.Contains("\"errors\"", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_buckets_can_be_a_variable_and_the_weight_too()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);
        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument(
                    """
                    query($n: Int!, $w: SampleNumericField) {
                      samplesAggregate { numericHistogram { price(buckets: $n, weight: $w) { center } } }
                    }
                    """)
                .SetVariableValues(new Dictionary<string, object?> { ["n"] = 8, ["w"] = "HITS" })
                .Build());

        Assert.False(result.ToJson().Contains("\"errors\""), result.ToJson());
        Assert.Contains("numeric_histogram(8, CAST(\"price\" AS double), CAST(\"hits\" AS double))", _runner.Sql);
    }

    // ---- buckets of equal width as keys

    [Fact]
    public async Task The_rows_are_grouped_by_the_bucket_a_number_falls_into()
    {
        var json = await ExecuteAsync(
            """
            {
              samplesAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 100, count: 4 }], order: [{ key: PRICE }]) {
                buckets { price }
                keys { price }
                count
              }
            }
            """);

        Assert.Equal(
            """
            SELECT width_bucket(CAST("price" AS double), 0, 100, 4) AS "kb_price", count(*) AS "count" FROM "samples" GROUP BY width_bucket(CAST("price" AS double), 0, 100, 4) ORDER BY width_bucket(CAST("price" AS double), 0, 100, 4) ASC LIMIT 100
            """.Trim(),
            _runner.Sql);

        var group = Group(json, 0);

        Assert.Equal(2, group.GetProperty("buckets").GetProperty("price").GetInt64());

        // The value of the column itself is not a key of the group.
        Assert.Equal(JsonValueKind.Null, group.GetProperty("keys").GetProperty("price").ValueKind);
    }

    [Fact]
    public async Task The_bounds_may_be_fractions_and_negative()
    {
        await ExecuteAsync(
            "{ samplesAggregate(valueBuckets: [{ field: HITS, low: -2.5, high: 1e-7, count: 3 }]) { buckets { hits } } }");

        Assert.Contains("""width_bucket(CAST("hits" AS double), -2.5, 1E-07, 3)""", _runner.Sql);
    }

    [Fact]
    public async Task A_floating_column_puts_a_value_that_is_not_a_number_into_no_bucket()
    {
        await ExecuteAsync(
            """
            { samplesAggregate(valueBuckets: [{ field: TEMP, low: 0, high: 1, count: 2 }, { field: RATIO, low: 0, high: 1, count: 2 }]) { buckets { temp ratio } } }
            """);

        // The engine fails the whole statement for NaN: the row goes to the group without a value instead.
        Assert.Contains("width_bucket(IF(is_nan(CAST(\"temp\" AS double)), NULL, CAST(\"temp\" AS double)), 0, 1, 2) AS \"kb_temp\"", _runner.Sql);
        Assert.Contains("width_bucket(IF(is_nan(CAST(\"ratio\" AS double)), NULL, CAST(\"ratio\" AS double)), 0, 1, 2) AS \"kb_ratio\"", _runner.Sql);
    }

    [Fact]
    public async Task Buckets_go_before_the_other_keys_and_count_among_them()
    {
        await ExecuteAsync(
            """
            {
              samplesAggregate(
                timeBuckets: [{ field: TAKEN, unit: MONTH }]
                valueBuckets: [{ field: PRICE, low: 0, high: 10, count: 2 }]
                groupBy: [ZONE]
              ) { keys { taken zone } buckets { price } count }
            }
            """);

        Assert.Equal(
            """
            SELECT date_trunc('month', "taken") AS "k_taken", width_bucket(CAST("price" AS double), 0, 10, 2) AS "kb_price", "zone" AS "k_zone", count(*) AS "count" FROM "samples" GROUP BY date_trunc('month', "taken"), width_bucket(CAST("price" AS double), 0, 10, 2), "zone" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task A_request_with_buckets_and_no_group_by_does_not_group_by_the_default_keys()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            "{ keyedAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 10, count: 2 }]) { count } }",
            _runner);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.DoesNotContain("\"zone\"", _runner.Sql);

        _runner.Statements.Clear();
        await TestGateway.ExecuteAsync<Query>("{ keyedAggregate { count } }", _runner);

        Assert.Contains("GROUP BY \"zone\"", _runner.Sql);
    }

    [Fact]
    public async Task The_totals_of_the_buckets_are_made_by_rollup_through_a_derived_table()
    {
        await ExecuteAsync(
            "{ samplesAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 10, count: 2 }], groupBy: [ZONE], grouping: ROLLUP) { buckets { price } rolledUp { price zone } count } }");

        Assert.Contains("""width_bucket(CAST("price" AS double), 0, 10, 2) AS "athena_g1" FROM "samples") GROUP BY ROLLUP ("athena_g1", "zone")""", _runner.Sql);
        Assert.Contains("grouping (\"athena_g1\") = 1 AS \"g_price\"", _runner.Sql);
    }

    [Fact]
    public async Task A_bucket_is_a_member_of_a_grouping_set()
    {
        await ExecuteAsync(
            "{ samplesAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 10, count: 2 }], groupingSets: [[PRICE, ZONE], [ZONE], []]) { buckets { price } count } }");

        Assert.Contains("""GROUP BY GROUPING SETS (("athena_g1", "zone"), ("zone"), ())""", _runner.Sql);
    }

    [Fact]
    public async Task The_bounds_and_the_count_are_checked_before_the_statement_is_sent()
    {
        foreach (var (bucket, message) in new[]
        {
            ("{ field: PRICE, low: 5, high: 5, count: 4 }", "`low` has to be smaller than `high`"),
            ("{ field: PRICE, low: 9, high: 1, count: 4 }", "`low` has to be smaller than `high`"),
            ("{ field: PRICE, low: 0, high: 10, count: 0 }", "`count` of `PRICE` has to be within [1, 100]"),
            ("{ field: PRICE, low: 0, high: 10, count: -1 }", "`count` of `PRICE` has to be within [1, 100]"),
            ("{ field: PRICE, low: 0, high: 10, count: 101 }", "`count` of `PRICE` has to be within [1, 100]"),
            ("{ field: PRICE, low: 0, high: 10, count: 4 }, { field: PRICE, low: 0, high: 5, count: 2 }", "`valueBuckets` has `PRICE` more than once")
        })
        {
            var json = await TestGateway.ExecuteAsync<Query>($"{{ samplesAggregate(valueBuckets: [{bucket}]) {{ count }} }}", _runner);

            Assert.Contains(message, json);
        }

        var both = await TestGateway.ExecuteAsync<Query>(
            "{ samplesAggregate(groupBy: [PRICE], valueBuckets: [{ field: PRICE, low: 0, high: 10, count: 2 }]) { count } }",
            _runner);

        Assert.Contains("`PRICE` is both in `groupBy` and in `valueBuckets`", both);

        var narrow = await TestGateway.ExecuteAsync<Query>(
            "{ narrowAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 10, count: 6 }]) { count } }",
            _runner);

        Assert.Contains("`count` of `PRICE` has to be within [1, 5]", narrow);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_bucket_counts_among_the_keys_the_server_allows()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            "{ narrowAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 10, count: 2 }], groupBy: [ZONE, HITS]) { count } }",
            _runner);

        Assert.Contains("The rows are grouped by 3 keys, `narrowAggregate` allows 2", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- what the schema offers

    [Fact]
    public async Task The_schema_has_the_argument_the_bucket_field_and_the_entries()
    {
        var schema = await SchemaAsync();
        var group = Block(schema, "type SampleAggregate ");

        Assert.Matches(@"(?s)buckets(\(.*?\))?: SampleAggregateBuckets", group);
        Assert.Matches(@"(?s)histogram: SampleHistogramFields!", group);
        Assert.Matches(@"(?s)numericHistogram: SampleNumericHistogramFields!", group);
        Assert.Contains("valueBuckets: [SampleValueBucketInput!]", Block(schema, "samplesAggregate(", ')'));

        // The numeric columns that can be keys: not the text, not the date.
        Assert.Equal("PRICE, TEMP, HITS, RATIO", Values(schema, "enum SampleBucketField"));

        var input = Block(schema, "input SampleValueBucketInput");

        Assert.Contains("field: SampleBucketField!", input);
        Assert.Contains("low: Float!", input);
        Assert.Contains("high: Float!", input);
        Assert.Contains("count: Int!", input);

        var buckets = Block(schema, "type SampleAggregateBuckets");

        Assert.True(Regex.Matches(buckets, @"^\s*\w+: Long( @cost.*)?\r?$", RegexOptions.Multiline).Count == 4, buckets);
        Assert.Contains("price: Long", buckets);
        Assert.DoesNotContain("zone", buckets);
        Assert.DoesNotContain("taken", buckets);

        // A histogram of any column; the buckets of a number need a number.
        var histogram = Block(schema, "type SampleHistogramFields");

        Assert.Matches(@"(?s)note\(.*?limit: Int! = 100.*?\): \[SampleHistogramEntry!\]", histogram);
        Assert.Matches(@"(?s)taken\(.*?\): \[SampleHistogramEntry!\]", histogram);

        var numeric = Block(schema, "type SampleNumericHistogramFields");

        Assert.Matches(@"(?s)price\(.*?buckets: Int!.*?weight: SampleNumericField.*?\): \[SampleNumericHistogramEntry!\]", numeric);
        Assert.DoesNotContain("note", numeric);
        Assert.DoesNotContain("taken", numeric);
        Assert.Equal("PRICE, TEMP, HITS, RATIO", Values(schema, "enum SampleNumericField"));

        Assert.Contains("key: String!", Block(schema, "type SampleHistogramEntry"));
        Assert.Contains("count: Long!", Block(schema, "type SampleHistogramEntry"));
        Assert.Contains("center: Float!", Block(schema, "type SampleNumericHistogramEntry"));
        Assert.Contains("weight: Float", Block(schema, "type SampleNumericHistogramEntry"));
    }

    [Fact]
    public async Task A_dictionary_has_no_single_number_to_compare_with_or_to_sort_by()
    {
        var functions = Values(await SchemaAsync(), "enum AthenaAggregateFunction");

        Assert.DoesNotContain("HISTOGRAM", functions);
        Assert.DoesNotContain("NUMERIC_HISTOGRAM", functions);
    }

    [Fact]
    public async Task The_server_may_take_the_arguments_and_the_functions_away()
    {
        var schema = await SchemaAsync();

        // No buckets of equal width: no argument, no field, no types.
        var plain = Block(schema, "plainAggregate(", ')');

        Assert.DoesNotContain("valueBuckets", plain);
        Assert.DoesNotContain("buckets", Block(schema, "type PlainAggregate "));
        Assert.DoesNotContain("PlainValueBucketInput", schema);
        Assert.Contains("histogram:", Block(schema, "type PlainAggregate "));

        // Only the histogram of the values, and only the one of numbers.
        var counted = Block(schema, "type CountedAggregate ");

        Assert.Contains("histogram:", counted);
        Assert.DoesNotContain("numericHistogram", counted);
        Assert.DoesNotContain("sum:", counted);
        Assert.Contains("valueBuckets", Block(schema, "countedAggregate(", ')'));

        var numeric = Block(schema, "type NumbersAggregate ");

        Assert.Contains("numericHistogram:", numeric);
        Assert.DoesNotContain("histogram: ", numeric.Replace("numericHistogram", string.Empty));

        // The numbers only: a text column offers no histogram of buckets and no bucket key.
        Assert.Equal("PRICE, TEMP, HITS", Values(schema, "enum NarrowBucketField"));
    }

    [Fact]
    public async Task A_request_beyond_the_server_fails_the_validation()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            "{ plainAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 10, count: 2 }]) { count } }",
            _runner);

        Assert.Contains("\"errors\"", json);

        json = await TestGateway.ExecuteAsync<Query>("{ countedAggregate { numericHistogram { price(buckets: 3) { center } } } }", _runner);

        Assert.Contains("\"errors\"", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public void Every_function_has_a_flag_and_the_new_ones_are_in_all()
    {
        Assert.Equal(268435456, (int)AthenaAggregateFunctions.Histogram);
        Assert.Equal(536870912, (int)AthenaAggregateFunctions.NumericHistogram);
        Assert.Equal(AthenaAggregateFunctions.Histogram | AthenaAggregateFunctions.NumericHistogram, AthenaAggregateFunctions.Histograms);
        Assert.Equal(1073741823, (int)AthenaAggregateFunctions.All);

        foreach (var function in new[] { AthenaAggregateFunction.Histogram, AthenaAggregateFunction.NumericHistogram })
        {
            var flag = (AthenaAggregateFunctions)(1 << (int)function);

            Assert.Equal(function.ToString(), flag.ToString());
            Assert.True(AthenaAggregateFunctions.All.HasFlag(flag));
        }
    }

    [Fact]
    public void The_most_buckets_have_to_make_a_histogram()
    {
        var error = Assert.ThrowsAny<Exception>(() => AthenaAggregationModel.Create(typeof(Sample), new AthenaAggregationSettings { MaxBuckets = 1 }));

        Assert.Contains("MaxBuckets", error.Message);
        Assert.Contains("at least 2", error.Message);
    }

    // ---- rights and masks

    [Fact]
    public async Task The_column_and_the_weight_need_the_right_to_be_read_and_a_key_the_right_to_group()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddScoped<IAthenaColumnAuthorizer, DenyHitsAndZone>());

        var json = (await executor.ExecuteAsync("{ samplesAggregate { histogram { hits { key } } } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);

        json = (await executor.ExecuteAsync("{ samplesAggregate { numericHistogram { price(buckets: 3, weight: HITS) { center } } } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);

        json = (await executor.ExecuteAsync("{ samplesAggregate(valueBuckets: [{ field: HITS, low: 0, high: 1, count: 2 }]) { count } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);

        // Hits are forbidden as a key only: the histogram of the same column is fine.
        json = (await executor.ExecuteAsync("{ samplesAggregate { histogram { price { key } } } }")).ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task A_masked_column_is_put_into_buckets_and_counted_by_what_the_user_sees()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddScoped<IAthenaColumnMasker, MaskHits>());

        var json = (await executor.ExecuteAsync(
            """
            {
              samplesAggregate(valueBuckets: [{ field: HITS, low: 0, high: 5, count: 5 }]) {
                buckets { hits }
                histogram { hits { key } }
                numericHistogram { price(buckets: 3, weight: HITS) { center } }
              }
            }
            """)).ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Contains("""width_bucket(CAST((IF(false, "hits")) AS double), 0, 5, 5)""", _runner.Sql);
        Assert.Contains("""histogram(CAST((IF(false, "hits")) AS varchar))""", _runner.Sql);
        Assert.Contains("""numeric_histogram(3, CAST("price" AS double), CAST((IF(false, "hits")) AS double))""", _runner.Sql);
    }

    // ---- pages of groups

    [Fact]
    public async Task The_groups_of_a_connection_follow_one_another_by_the_bucket()
    {
        var json = await ExecuteAsync(
            """
            {
              pagedAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 100, count: 4 }], first: 2) {
                nodes { buckets { price } count }
                edges { cursor }
              }
            }
            """);

        // The bucket is what the page is ordered by and the cursor holds: a number, with the rows without a value last.
        Assert.Contains("width_bucket(CAST(\"price\" AS double), 0, 100, 4) AS \"athena_o0\"", _runner.Sql);
        Assert.Contains("""ORDER BY "athena_o0" ASC""", _runner.Sql);
        Assert.Equal(JsonValueKind.String, JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("pagedAggregate").GetProperty("edges")[0].GetProperty("cursor").ValueKind);
    }

    [Fact]
    public async Task The_page_after_a_bucket_goes_on_with_the_greater_buckets_and_the_group_without_a_value()
    {
        var cursor = Convert.ToBase64String("[2]"u8);

        await ExecuteAsync(
            $$"""{ pagedAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 100, count: 4 }], first: 2, after: "{{cursor}}") { nodes { count } } }""");

        // The bucket of a row without a value is null: the rows behind the cursor are the greater numbers and those.
        Assert.Contains("""("athena_o0" > 2 OR "athena_o0" IS NULL)""", _runner.Sql);

        _runner.Statements.Clear();

        // The same when the client orders the groups by the bucket.
        await ExecuteAsync(
            $$"""{ pagedAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 100, count: 4 }], order: [{ key: PRICE, direction: ASC }], first: 2, after: "{{cursor}}") { nodes { count } } }""");

        Assert.Contains("""("athena_o0" > 2 OR "athena_o0" IS NULL)""", _runner.Sql);
    }

    [Fact]
    public async Task A_key_that_is_not_among_the_keys_of_the_request_cannot_order_the_groups()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            "{ samplesAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 10, count: 2 }], order: [{ key: ZONE }]) { count } }",
            _runner);

        Assert.Contains("`ZONE`, which is not part of `groupBy`, `timeBuckets` or `valueBuckets`", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the description of the server

    [Fact]
    public void The_description_groups_by_the_bucket_and_has_both_histograms()
    {
        var builder = new AthenaAggregateBuilder<Sample, SampleBuckets>()
            .KeyOfBuckets(r => r.Bucket, s => s.Price, 0, 100, 4)
            .Histogram(r => r.Notes, s => s.Note)
            .NumericHistogram(r => r.Spread, 5, s => s.Temp)
            .NumericHistogram(r => r.Weighted, 5, s => s.Price, s => s.Hits);

        Assert.Equal(
            [
                """width_bucket(CAST("price" AS double), 0, 100, 4)""",
                """histogram("note")""",
                """numeric_histogram(5, IF(is_finite(CAST("temp" AS double)), CAST("temp" AS double)))""",
                """numeric_histogram(5, CAST("price" AS double), CAST("hits" AS double))"""
            ],
            builder.Items.Select(i => i.Sql));
        Assert.True(builder.Items[0].IsKey);
        Assert.False(builder.Items[1].IsKey);
    }

    [Fact]
    public void The_description_checks_its_arguments()
    {
        var builder = new AthenaAggregateBuilder<Sample, SampleBuckets>();

        Assert.Contains("is not a number", Assert.Throws<ArgumentException>(() => builder.KeyOfBuckets(r => r.Bucket, s => s.Note, 0, 1, 2)).Message);
        Assert.Contains("is not a number", Assert.Throws<ArgumentException>(() => builder.NumericHistogram(r => r.Spread, 5, s => s.Zone)).Message);
        Assert.Contains("is not a number", Assert.Throws<ArgumentException>(() => builder.NumericHistogram(r => r.Spread, 5, s => s.Price, s => s.Note)).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.NumericHistogram(r => r.Spread, 1, s => s.Price));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.NumericHistogram(r => r.Spread, 1, s => s.Price, s => s.Hits));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.KeyOfBuckets(r => r.Bucket, s => s.Price, 5, 5, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.KeyOfBuckets(r => r.Bucket, s => s.Price, 6, 5, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.KeyOfBuckets(r => r.Bucket, s => s.Price, double.NaN, 5, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.KeyOfBuckets(r => r.Bucket, s => s.Price, 0, double.PositiveInfinity, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.KeyOfBuckets(r => r.Bucket, s => s.Price, 0, 5, 0));
        Assert.Empty(builder.Items);
    }

    [Fact]
    public async Task The_description_reads_the_dictionaries_and_the_bucket_of_a_group()
    {
        var runner = new FakeRunner
        {
            Handler = _ => new AthenaResultSet(
                ["bucket", "notes", "spread", "weighted"],
                [["2", """{"b":2,"a":5}""", """{"10.5":2.0,"2.5":1.0,"1.0E-7":0.5}""", """{"3.0":null}"""], [null, null, null, null]])
        };

        var json = await TestGateway.ExecuteAsync<Query>("{ sampleBuckets { bucket notes { key value } spread { key value } weighted { key value } } }", runner);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            """
            SELECT width_bucket(CAST("price" AS double), 0, 100, 4) AS "bucket", CAST(histogram("note") AS JSON) AS "notes", CAST(numeric_histogram(5, IF(is_finite(CAST("temp" AS double)), CAST("temp" AS double))) AS JSON) AS "spread", CAST(numeric_histogram(5, CAST("price" AS double), CAST("hits" AS double)) AS JSON) AS "weighted" FROM "samples" GROUP BY width_bucket(CAST("price" AS double), 0, 100, 4) LIMIT 100
            """.Trim(),
            runner.Sql);

        var first = Group(json, 0);

        Assert.Equal(2, first.GetProperty("bucket").GetInt64());
        Assert.Equal(["a", "b"], first.GetProperty("notes").EnumerateArray().Select(e => e.GetProperty("key").GetString()).Order());
        Assert.Equal(3, first.GetProperty("spread").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, Group(json, 1).GetProperty("bucket").ValueKind);
        Assert.Equal(JsonValueKind.Null, Group(json, 1).GetProperty("spread").ValueKind);
    }

    // ---- the related rows have them too

    [Fact]
    public async Task The_aggregate_of_the_related_rows_has_the_histograms()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"")
                ? new AthenaResultSet(["id"], [["z-1"]])
                : new AthenaResultSet(["athena_pk0", "numerichistogram_price_3", "histogram_note_100"], [["z-1", """{"1.5":2.0}""", """{"x":4}"""]])
        };

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ zones { id stats { numericHistogram { price(buckets: 3) { center weight } } histogram { note { key count } } } } }",
            runner);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Contains("\"center\": 1.5", json);
        Assert.Contains("\"count\": 4", json);
        Assert.Contains(
            """SELECT "zone" AS "athena_pk0", CAST(numeric_histogram(3, CAST("price" AS double)) AS JSON) AS "numerichistogram_price_3", CAST(map_from_entries(slice(array_sort(map_entries(histogram(CAST("note" AS varchar)))), 1, 100)) AS JSON) AS "histogram_note_100" FROM "samples" WHERE "zone" IN ('z-1') GROUP BY "zone" LIMIT 1001""",
            runner.Statements);
    }

    // ---- the edges of what is allowed

    [Fact]
    public async Task The_smallest_and_the_biggest_numbers_the_server_allows_are_allowed()
    {
        await ExecuteAsync("{ samplesAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 10, count: 1 }, { field: TEMP, low: 0, high: 10, count: 100 }]) { count } }");

        Assert.Contains("""width_bucket(CAST("price" AS double), 0, 10, 1)""", _runner.Sql);
        Assert.Contains("""width_bucket(IF(is_nan(CAST("temp" AS double)), NULL, CAST("temp" AS double)), 0, 10, 100)""", _runner.Sql);

        _runner.Statements.Clear();

        await ExecuteAsync(
            """
            {
              samplesAggregate {
                histogram { note(limit: 1) { key } hits(limit: 100) { key } }
                numericHistogram { price(buckets: 2) { center } hits(buckets: 100) { center } }
              }
            }
            """);

        Assert.Contains("1, 1)) AS JSON) AS \"histogram_note_1\"", _runner.Sql);
        Assert.Contains("1, 100)) AS JSON) AS \"histogram_hits_100\"", _runner.Sql);
        Assert.Contains("""numeric_histogram(2, CAST("price" AS double))""", _runner.Sql);
        Assert.Contains("""numeric_histogram(100, CAST("hits" AS double))""", _runner.Sql);
    }

    [Fact]
    public async Task A_bound_that_is_too_big_for_a_double_is_refused()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            "{ samplesAggregate(valueBuckets: [{ field: PRICE, low: 0, high: 1e999, count: 4 }]) { count } }",
            _runner);

        Assert.Contains("\"errors\"", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Fields_with_one_name_cannot_allow_different_numbers_of_buckets_or_buckets_of_different_columns()
    {
        var count = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<TwinCountQuery>(_runner));
        var columns = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<TwinColumnsQuery>(_runner));

        Assert.Contains("allow different things", count.Message);
        Assert.Contains("allow different things", columns.Message);
    }

    [Fact]
    public async Task A_weight_that_is_not_a_number_follows_the_handling_of_numbers_that_are_not_finite()
    {
        var runner = new FakeRunner { Handler = _ => new AthenaResultSet(["numerichistogram_price_3"], [["""{"1.5":"NaN","2.5":1.0}"""]]) };

        var failed = await TestGateway.ExecuteAsync<Query>("{ samplesAggregate { numericHistogram { price(buckets: 3) { center weight } } } }", runner);

        Assert.Contains(AthenaErrorCodes.InvalidValue, failed);

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ samplesAggregate { numericHistogram { price(buckets: 3) { center weight } } } }",
            runner,
            o => o.NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull);

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal(
            [(1.5, JsonValueKind.Null), (2.5, JsonValueKind.Number)],
            Group(json, 0).GetProperty("numericHistogram").GetProperty("price").EnumerateArray()
                .Select(e => (e.GetProperty("center").GetDouble(), e.GetProperty("weight").ValueKind)));
    }

    // ---- the list of the engine functions the library writes

    [Fact]
    public void The_functions_are_in_the_built_in_list()
    {
        foreach (var function in new[] { "histogram", "numeric_histogram", "width_bucket" })
        {
            Assert.Contains(function, AthenaSqlSources.BuiltInFunctions);
        }
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    private async Task<string> SchemaAsync()
        => (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

    private static JsonElement Group(string json, int index)
    {
        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        var list = data.EnumerateObject().First().Value;

        return list[index].Clone();
    }

    private static string Block(string schema, string start, char end = '}')
    {
        var index = schema.IndexOf(start, StringComparison.Ordinal);
        Assert.True(index >= 0, $"`{start}` is not in the schema.");

        var block = schema[(index + start.Length)..];
        return block[..block.IndexOf(end)].TrimStart(' ', '{').Trim();
    }

    private static string Values(string schema, string start)
        => string.Join(", ", Block(schema, start + " ").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    private sealed class DenyHitsAndZone : IAthenaColumnAuthorizer
    {
        // Hits cannot be read as a value of a function and cannot be a key: both are checked, the histogram of the price may be read.
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(Sample.Hits);
    }

    private sealed class MaskHits : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => property.Name == nameof(Sample.Hits) ? AthenaColumnMask.Null : null;
    }

    public class Query
    {
        [UseAthenaAggregation<Sample>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetSamplesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sample>("samples").ExecuteAsync(ct);

        [UseAthenaAggregation<Sample>(Name = "Keyed", DefaultGroupBy = [nameof(Sample.Zone)])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetKeyedAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sample>("samples").ExecuteAsync(ct);

        [UseAthenaAggregation<Sample>(Name = "Plain", ValueBuckets = false, MaxBuckets = 5, Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Histograms)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPlainAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sample>("samples").ExecuteAsync(ct);

        [UseAthenaAggregation<Sample>(Name = "Counted", Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Histogram)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetCountedAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sample>("samples").ExecuteAsync(ct);

        [UseAthenaAggregation<Sample>(Name = "Numbers", Functions = AthenaAggregateFunctions.NumericHistogram)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetNumbersAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sample>("samples").ExecuteAsync(ct);

        [UseAthenaAggregation<Sample>(
            Name = "Narrow",
            MaxBuckets = 5,
            MaxGroupKeys = 2,
            GroupByFields = [nameof(Sample.Price), nameof(Sample.Temp), nameof(Sample.Zone), nameof(Sample.Hits)])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetNarrowAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sample>("samples").ExecuteAsync(ct);

        [UseAthenaAggregation<Sample>(Name = "Paged", Connection = true)]
        public Task<Connection<AthenaAggregateRow>> GetPagedAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sample>("samples").ToConnectionAsync(context, ct);

        public IExecutable<SampleBuckets> GetSampleBuckets(IResolverContext context)
            => context.AthenaAggregate<Sample, SampleBuckets>("samples", g => g
                .KeyOfBuckets(s => s.Bucket, r => r.Price, 0, 100, 4)
                .Histogram(s => s.Notes, r => r.Note)
                .NumericHistogram(s => s.Spread, 5, r => r.Temp)
                .NumericHistogram(s => s.Weighted, 5, r => r.Price, r => r.Hits));

        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    // Two fields with the name of one type that allow different things.
    public class TwinCountQuery
    {
        [UseAthenaAggregation<Sample>(Name = "Twin", MaxBuckets = 5)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetFirstAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sample>("samples").ExecuteAsync(ct);

        [UseAthenaAggregation<Sample>(Name = "Twin", MaxBuckets = 6)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetSecondAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sample>("samples").ExecuteAsync(ct);
    }

    public class TwinColumnsQuery
    {
        [UseAthenaAggregation<Sample>(Name = "Twin")]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetFirstAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sample>("samples").ExecuteAsync(ct);

        [UseAthenaAggregation<Sample>(Name = "Twin", ValueBuckets = false)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetSecondAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sample>("samples").ExecuteAsync(ct);
    }

    public class Sample
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }

        public decimal Price { get; set; }

        public double? Temp { get; set; }

        public int? Hits { get; set; }

        public float? Ratio { get; set; }

        public string? Note { get; set; }

        public DateOnly Taken { get; set; }
    }

    public class SampleBuckets
    {
        public long? Bucket { get; set; }

        public Dictionary<string, long>? Notes { get; set; }

        public Dictionary<double, double>? Spread { get; set; }

        public Dictionary<double, double?>? Weighted { get; set; }
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelationAggregate<Sample>("samples", nameof(Id), nameof(Sample.Zone))]
        public AthenaAggregateRow? Stats { get; set; }
    }
}

using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// TYPE-12: interval day to second as TimeSpan
public class IntervalTests
{
    private static readonly TimeSpan s_longest = TimeSpan.FromDays(10675199) + new TimeSpan(2, 48, 5) + TimeSpan.FromMilliseconds(477);

    private readonly FakeRunner _runner = new()
    {
        ResultSet = new AthenaResultSet(["id", "span", "limit"], [["j-1", "1 02:03:04.567", "0 00:30:00.000"]])
    };

    // ---- reading the text of the engine

    [Theory]
    [InlineData("0 00:00:00.000", 0L)]
    [InlineData("1 02:03:04.567", 93_784_567L)]
    [InlineData("-1 02:03:04.567", -93_784_567L)]
    [InlineData("-0 00:00:00.001", -1L)]
    [InlineData("0 00:00:00.001", 1L)]
    [InlineData("0 01:30:00.000", 5_400_000L)]
    [InlineData("3 23:59:59.999", 345_599_999L)]
    // The fraction is as long as it is: a part of a second, not a number of milliseconds.
    [InlineData("0 00:00:00.5", 500L)]
    [InlineData("0 00:00:01", 1000L)]
    [InlineData("0 0:00:01.000", 1000L)]
    public void The_text_of_the_engine_is_read_as_milliseconds(string text, long milliseconds)
    {
        var value = (TimeSpan)AthenaRowMapper.ConvertValue(text, typeof(TimeSpan));

        Assert.Equal(milliseconds * TimeSpan.TicksPerMillisecond, value.Ticks);
    }

    [Fact]
    public void A_fraction_of_seven_digits_is_read_to_the_tick()
    {
        Assert.Equal(1_234_567, ((TimeSpan)AthenaRowMapper.ConvertValue("0 00:00:00.1234567", typeof(TimeSpan))).Ticks);
    }

    [Fact]
    public void The_longest_interval_that_fits_is_read_and_one_millisecond_more_is_not()
    {
        Assert.Equal(s_longest, AthenaRowMapper.ConvertValue("10675199 02:48:05.477", typeof(TimeSpan)));
        Assert.Equal(-s_longest, AthenaRowMapper.ConvertValue("-10675199 02:48:05.477", typeof(TimeSpan)));

        Assert.Throws<OverflowException>(() => AthenaRowMapper.ConvertValue("10675199 02:48:05.478", typeof(TimeSpan)));
        Assert.Throws<OverflowException>(() => AthenaRowMapper.ConvertValue("-10675199 02:48:05.478", typeof(TimeSpan)));
        Assert.Throws<OverflowException>(() => AthenaRowMapper.ConvertValue("10675200 00:00:00.000", typeof(TimeSpan)));
        Assert.Throws<OverflowException>(() => AthenaRowMapper.ConvertValue("106751991167 07:12:55.807", typeof(TimeSpan)));
        Assert.Throws<OverflowException>(() => AthenaRowMapper.ConvertValue("999999999999999999 00:00:00.000", typeof(TimeSpan)));
        // more digits than a count of days can have
        Assert.Throws<OverflowException>(() => AthenaRowMapper.ConvertValue("1000000000000000000 00:00:00.000", typeof(TimeSpan)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    // interval year to month counts in months: a TimeSpan has none
    [InlineData("1-2")]
    [InlineData("-1-2")]
    [InlineData("1 24:00:00.000")]
    [InlineData("1 25:00:00.000")]
    [InlineData("1 00:60:00.000")]
    [InlineData("1 00:00:60.000")]
    [InlineData("1 00:00:00.12345678")]
    [InlineData("1 00:00:00.")]
    [InlineData("+1 00:00:00.000")]
    [InlineData(" 1 00:00:00.000")]
    [InlineData("1 00:00:00.000 ")]
    [InlineData("1  00:00:00.000")]
    public void Text_that_is_no_interval_is_not_read(string text)
    {
        Assert.Throws<FormatException>(() => AthenaRowMapper.ConvertValue(text, typeof(TimeSpan)));
    }

    [Theory]
    [InlineData("00:05:00", 300_000L)]
    [InlineData("1.02:03:04.5670000", 93_784_567L)]
    [InlineData("-00:00:01", -1000L)]
    public void A_column_of_text_that_holds_a_timespan_as_dotnet_writes_it_is_still_read(string text, long milliseconds)
    {
        Assert.Equal(milliseconds * TimeSpan.TicksPerMillisecond, ((TimeSpan)AthenaRowMapper.ConvertValue(text, typeof(TimeSpan))).Ticks);
    }

    [Fact]
    public void A_timespan_is_a_plain_column_that_is_selected_as_it_is()
    {
        Assert.Equal(AthenaColumnKind.Scalar, AthenaRowMapper.GetKind(typeof(TimeSpan)));
        Assert.Equal(AthenaColumnKind.Scalar, AthenaRowMapper.GetKind(typeof(TimeSpan?)));
    }

    // ---- rows

    [Fact]
    public void A_row_is_read_with_its_intervals()
    {
        var jobs = AthenaRowMapper.Map<Job>(new AthenaResultSet(
            ["id", "span", "limit"],
            [["a", "1 02:03:04.567", "-0 00:00:00.001"], ["b", null, "0 00:00:00.000"]]));

        Assert.Equal(new TimeSpan(1, 2, 3, 4, 567), jobs[0].Span);
        Assert.Equal(TimeSpan.FromMilliseconds(-1), jobs[0].Limit);
        Assert.Null(jobs[1].Span);
        Assert.Equal(TimeSpan.Zero, jobs[1].Limit);
    }

    [Fact]
    public void A_converter_of_the_property_goes_before_the_interval()
    {
        var rows = AthenaRowMapper.Map<Counted>(new AthenaResultSet(["id", "age"], [["a", "90"]]));

        Assert.Equal(TimeSpan.FromSeconds(90), rows[0].Age);
    }

    [Fact]
    public void An_interval_beyond_a_timespan_is_a_value_out_of_range_and_the_message_has_not_the_value()
    {
        var result = new AthenaResultSet(["id", "span"], [["a", "10675200 00:00:00.000"]])
        {
            ColumnInfo = [new AthenaColumnInfo("id", "varchar", 0, 0, true), new AthenaColumnInfo("span", "interval day to second", 0, 0, true)]
        };

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Job>(result)).Errors[0];

        Assert.Equal(AthenaErrorCodes.ValueOutOfRange, error.Code);
        Assert.Equal("The value of `span` in row 1 does not fit into TimeSpan. The column is interval day to second in Athena.", error.Message);
        Assert.DoesNotContain("10675200", error.Message);
    }

    [Fact]
    public void A_column_of_months_is_refused_and_says_what_it_is()
    {
        var result = new AthenaResultSet(["id", "span"], [["a", "1-2"]])
        {
            ColumnInfo = [new AthenaColumnInfo("id", "varchar", 0, 0, true), new AthenaColumnInfo("span", "interval year to month", 0, 0, true)]
        };

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Job>(result)).Errors[0];

        Assert.Equal(AthenaErrorCodes.InvalidValue, error.Code);
        Assert.Equal("The value of `span` in row 1 cannot be read as TimeSpan. The column is interval year to month in Athena.", error.Message);
        Assert.DoesNotContain("1-2", error.Message);
    }

    [Fact]
    public void An_interval_that_cannot_be_read_becomes_null_when_the_settings_allow_it_and_is_counted()
    {
        using var probe = MetricsProbe.Start();
        var options = new AthenaOptions { InvalidValueHandling = AthenaInvalidValueHandling.UseNull };

        var jobs = AthenaRowMapper.Map<Job>(
            new AthenaResultSet(["id", "span", "limit"], [["a", "1-2", "0 00:00:01.000"], ["b", "10675200 00:00:00.000", "0 00:00:02.000"], ["c", "0 00:00:03.000", "0 00:00:03.000"]]),
            options);

        Assert.Null(jobs[0].Span);
        Assert.Null(jobs[1].Span);
        Assert.Equal(TimeSpan.FromSeconds(3), jobs[2].Span);
        Assert.Equal(2, probe.Sum("athena.values.replaced"));
    }

    [Fact]
    public void An_interval_that_cannot_be_read_into_a_property_that_has_to_have_a_value_stays_an_error_and_null_follows_the_null_rules()
    {
        var options = new AthenaOptions { InvalidValueHandling = AthenaInvalidValueHandling.UseNull };

        // The invalid value became null, and a property of TimeSpan does not take null.
        var error = Assert.ThrowsAny<GraphQLException>(
            () => AthenaRowMapper.Map<Job>(new AthenaResultSet(["id", "limit"], [["a", "1-2"]]), options)).Errors[0];

        Assert.Equal(AthenaErrorCodes.NullValue, error.Code);

        // With UseDefault the property keeps what it has.
        var kept = AthenaRowMapper.Map<Job>(
            new AthenaResultSet(["id", "limit"], [["a", "1-2"]]),
            new AthenaOptions { InvalidValueHandling = AthenaInvalidValueHandling.UseNull, NullHandling = AthenaNullHandling.UseDefault });

        Assert.Equal(TimeSpan.Zero, kept.Single().Limit);
    }

    // ---- intervals inside complex values

    [Fact]
    public async Task An_interval_in_a_collection_is_turned_into_text_because_the_engine_cannot_cast_it_to_json()
    {
        var runner = new FakeRunner();

        await TestGateway.ExecuteAsync<Query>("{ jobs { splits marks { key value } stage { gap } } }", runner);

        Assert.Equal(
            "SELECT "
            + """CAST(transform("splits", x0 -> CAST(x0 AS varchar)) AS JSON) AS "splits", """
            + """CAST(transform_values("marks", (k0, v0) -> CAST(v0 AS varchar)) AS JSON) AS "marks", """
            + """CAST(IF("stage" IS NULL, NULL, map_from_entries(ARRAY[ROW('gap', CAST(CAST("stage"."gap" AS varchar) AS JSON))])) AS JSON) AS "stage" """
            + """FROM "jobs" LIMIT 100""",
            runner.Sql);
    }

    [Fact]
    public void Intervals_in_collections_are_read_from_the_text_of_the_engine()
    {
        var jobs = AthenaRowMapper.Map<Job>(new AthenaResultSet(
            ["id", "splits", "marks", "stage"],
            [["a", """["0 00:01:00.000",null,"-1 00:00:00.000"]""", """{"start":"0 00:00:30.500"}""", """{"gap":"2 00:00:00.000"}"""]]));

        var job = Assert.Single(jobs);

        Assert.Equal([TimeSpan.FromMinutes(1), null, TimeSpan.FromDays(-1)], job.Splits);
        Assert.Equal(TimeSpan.FromMilliseconds(30500), job.Marks!["start"]);
        Assert.Equal(TimeSpan.FromDays(2), job.Stage!.Gap);
    }

    // ---- literals

    [Theory]
    [InlineData(0L, "INTERVAL '0 00:00:00.000' DAY TO SECOND")]
    [InlineData(1L, "INTERVAL '0 00:00:00.001' DAY TO SECOND")]
    [InlineData(-1L, "INTERVAL '-0 00:00:00.001' DAY TO SECOND")]
    [InlineData(93_784_567L, "INTERVAL '1 02:03:04.567' DAY TO SECOND")]
    [InlineData(-93_784_567L, "INTERVAL '-1 02:03:04.567' DAY TO SECOND")]
    [InlineData(86_400_000L, "INTERVAL '1 00:00:00.000' DAY TO SECOND")]
    [InlineData(3_599_999L, "INTERVAL '0 00:59:59.999' DAY TO SECOND")]
    [InlineData(900_000_000L, "INTERVAL '10 10:00:00.000' DAY TO SECOND")]
    public void A_timespan_is_written_as_an_interval_literal_of_whole_milliseconds(long milliseconds, string expected)
    {
        var value = TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond);

        Assert.Equal(expected, PrestoSqlFormatter.FormatValue(value));
    }

    [Fact]
    public void The_longest_values_that_the_engine_takes_are_written_in_full()
    {
        Assert.Equal("INTERVAL '10675199 02:48:05.477' DAY TO SECOND", PrestoSqlFormatter.FormatValue(s_longest));
        Assert.Equal("INTERVAL '-10675199 02:48:05.477' DAY TO SECOND", PrestoSqlFormatter.FormatValue(-s_longest));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(9_999)]
    [InlineData(10_001)]
    public void A_part_smaller_than_a_millisecond_is_refused_and_not_cut(long ticks)
    {
        var error = Assert.Throws<NotSupportedException>(() => PrestoSqlFormatter.FormatValue(TimeSpan.FromTicks(ticks)));

        Assert.Contains("smaller than a millisecond", error.Message);
        Assert.Throws<NotSupportedException>(() => PrestoSqlFormatter.FormatValue(TimeSpan.MaxValue));
        Assert.Throws<NotSupportedException>(() => PrestoSqlFormatter.FormatValue(TimeSpan.MinValue));
    }

    [Fact]
    public void What_is_written_is_read_back_the_same()
    {
        foreach (var milliseconds in new long[] { 0, 1, -1, 999, 1000, 59_999, 86_399_999, 86_400_000, -86_400_001, 123_456_789_012, -987_654_321_098 })
        {
            var value = TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond);
            var literal = PrestoSqlFormatter.FormatValue(value);
            var text = literal["INTERVAL '".Length..^"' DAY TO SECOND".Length];

            Assert.Equal(value, AthenaRowMapper.ConvertValue(text, typeof(TimeSpan)));
        }
    }

    [Fact]
    public void A_list_of_intervals_is_written_as_a_list_of_literals()
    {
        Assert.Equal(
            "(INTERVAL '0 01:00:00.000' DAY TO SECOND, INTERVAL '0 02:00:00.000' DAY TO SECOND)",
            PrestoSqlFormatter.FormatList(new[] { TimeSpan.FromHours(1), TimeSpan.FromHours(2) }));
    }

    [Fact]
    public void An_interval_literal_stays_in_the_text_of_the_statement_for_execution_parameters()
    {
        var literal = PrestoSqlFormatter.FormatValue(new TimeSpan(1, 2, 3, 4, 567));
        var sql = $"""SELECT "id" FROM "jobs" WHERE "span" > {literal} AND "id" = 'j-1'""";

        var statement = PrestoSqlAntlrProcessor.ValidateAndParameterize(sql, parameterizeTypedLiterals: true);

        Assert.Equal($"""SELECT "id" FROM "jobs" WHERE "span" > {literal} AND "id" = ?""", statement.Sql);
        Assert.Equal(["'j-1'"], statement.Parameters);
    }

    [Fact]
    public async Task The_gateway_sends_the_interval_of_a_filter_in_the_text_and_the_rest_as_parameters()
    {
        var json = await ExecuteAsync(
            """{ jobs(where: { id: { eq: "j-1" }, span: { gt: "PT1H" } }) { id } }""",
            o =>
            {
                o.UseExecutionParameters = true;
                o.ParameterizeTypedLiterals = true;
            });

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT "id" FROM "jobs" WHERE "id" = ? AND "span" > INTERVAL '0 01:00:00.000' DAY TO SECOND LIMIT 100""",
            _runner.Sql);
        Assert.Equal(["'j-1'"], _runner.Parameters);
    }

    // ---- GraphQL

    [Fact]
    public async Task An_interval_is_a_duration_in_the_schema_and_in_the_response()
    {
        var executor = await BuildAsync();

        var sdl = executor.Schema.ToString();

        Assert.Contains("span: Duration", sdl);
        Assert.Contains("input DurationOperationFilterInput", sdl);
        Assert.Contains("span: DurationOperationFilterInput", sdl);
        Assert.Contains("span: SortEnumType", sdl);

        var json = (await executor.ExecuteAsync("{ jobs { id span limit } }")).ToJson();

        Assert.Contains("\"span\": \"P1DT2H3M4.567S\"", json);
        Assert.Contains("\"limit\": \"PT30M\"", json);
        Assert.Equal("""SELECT "id", "span", "limit" FROM "jobs" LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData("0 00:00:00.000", "PT0S")]
    [InlineData("-0 00:00:00.001", "-PT0.001S")]
    [InlineData("-1 00:00:00.000", "-P1D")]
    [InlineData("10675199 02:48:05.477", "P10675199DT2H48M5.477S")]
    public async Task The_response_has_the_form_of_the_duration_scalar(string raw, string expected)
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "span", "limit"], [["a", raw, "0 00:00:00.000"]]) };

        var json = await TestGateway.ExecuteAsync<Query>("{ jobs { span } }", runner);

        Assert.Contains($"\"span\": \"{expected}\"", json);
    }

    [Theory]
    [InlineData("eq: \"PT1H\"", "\"span\" = INTERVAL '0 01:00:00.000' DAY TO SECOND")]
    [InlineData("neq: \"PT1H\"", "\"span\" <> INTERVAL '0 01:00:00.000' DAY TO SECOND")]
    [InlineData("gt: \"P1DT2H3M4.567S\"", "\"span\" > INTERVAL '1 02:03:04.567' DAY TO SECOND")]
    [InlineData("gte: \"PT0.001S\"", "\"span\" >= INTERVAL '0 00:00:00.001' DAY TO SECOND")]
    [InlineData("lt: \"-PT1S\"", "\"span\" < INTERVAL '-0 00:00:01.000' DAY TO SECOND")]
    [InlineData("lte: \"P30D\"", "\"span\" <= INTERVAL '30 00:00:00.000' DAY TO SECOND")]
    [InlineData("ngt: \"PT1H\"", "NOT (\"span\" > INTERVAL '0 01:00:00.000' DAY TO SECOND)")]
    [InlineData("in: [\"PT1H\", \"PT2H\"]", "\"span\" IN (INTERVAL '0 01:00:00.000' DAY TO SECOND, INTERVAL '0 02:00:00.000' DAY TO SECOND)")]
    [InlineData("nin: [\"PT1H\"]", "\"span\" NOT IN (INTERVAL '0 01:00:00.000' DAY TO SECOND)")]
    [InlineData("neqOrNull: \"PT1H\"", "(\"span\" IS NULL OR \"span\" <> INTERVAL '0 01:00:00.000' DAY TO SECOND)")]
    [InlineData("eq: null", "\"span\" IS NULL")]
    public async Task A_filter_compares_the_column_with_an_interval_literal(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ jobs(where: {{ span: {{ {where} }} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "jobs" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_filter_on_a_property_that_cannot_be_null_has_the_same_literal()
    {
        await ExecuteAsync("""{ jobs(where: { limit: { lte: "PT45M" } }) { id } }""");

        Assert.Equal("""SELECT "id" FROM "jobs" WHERE "limit" <= INTERVAL '0 00:45:00.000' DAY TO SECOND LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData("PT0.0005S")]
    [InlineData("PT0.0010001S")]
    [InlineData("P10675199DT2H48M5.4775807S")]
    public async Task A_value_with_a_part_smaller_than_a_millisecond_is_an_error_and_no_query_runs(string duration)
    {
        var json = await ExecuteAsync($$"""{ jobs(where: { span: { gt: "{{duration}}" } }) { id } }""");

        Assert.Contains("smaller than a millisecond", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    // beyond a TimeSpan: the scalar refuses it
    [InlineData("P10675200D")]
    [InlineData("P10675199DT2H48M5.478S")]
    // not a duration
    [InlineData("00:05:00")]
    [InlineData("pt1h")]
    [InlineData("1 day")]
    [InlineData("PT1S' OR '1'='1")]
    public async Task A_value_that_is_no_duration_of_a_timespan_never_reaches_the_query(string duration)
    {
        var json = await ExecuteAsync($$"""{ jobs(where: { span: { gt: "{{duration.Replace("'", "\\'")}}" } }) { id } }""");

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    // The scalar counts a year as 365 days, a month as 30 and a week as 7: the length is what the scalar says.
    [InlineData("P1Y", "365 00:00:00.000")]
    [InlineData("P1M", "30 00:00:00.000")]
    [InlineData("P1W", "7 00:00:00.000")]
    [InlineData("P1Y2M3DT4H5M6.789S", "428 04:05:06.789")]
    [InlineData("PT36H", "1 12:00:00.000")]
    [InlineData("P-1D", "-1 00:00:00.000")]
    [InlineData("P10675199DT2H48M5.477S", "10675199 02:48:05.477")]
    public async Task A_duration_is_counted_by_the_scalar_and_written_in_days_and_milliseconds(string duration, string text)
    {
        var json = await ExecuteAsync($$"""{ jobs(where: { span: { gt: "{{duration}}" } }) { id } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "jobs" WHERE "span" > INTERVAL '{text}' DAY TO SECOND LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task An_interval_is_sorted_by_the_engine()
    {
        await ExecuteAsync("{ jobs(order: [{ span: DESC_NULLS_FIRST }, { limit: ASC }]) { id } }");

        Assert.Equal("""SELECT "id" FROM "jobs" ORDER BY "span" DESC NULLS FIRST, "limit" ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_condition_written_in_code_has_the_literal_too()
    {
        await ExecuteAsync("{ known { id } }");

        Assert.Equal(
            """SELECT "id" FROM "jobs" WHERE "span" > INTERVAL '0 00:10:00.000' DAY TO SECOND AND "span" IN (INTERVAL '0 00:01:00.000' DAY TO SECOND, INTERVAL '0 00:02:00.000' DAY TO SECOND) LIMIT 100""",
            _runner.Sql);
    }

    // ---- cursors

    [Fact]
    public void A_cursor_over_an_interval_compares_the_column_with_the_literal()
    {
        var item = new AthenaSortItem(AthenaEntityMap.For<Job>().FindByColumn("span")!, Descending: false);

        Assert.Equal(
            """("span" > INTERVAL '-0 00:00:00.001' DAY TO SECOND OR "span" IS NULL)""",
            AthenaCursor.CreatePredicate([item], [TimeSpan.FromMilliseconds(-1)]));
        Assert.Equal(
            """("span" < INTERVAL '1 00:00:00.000' DAY TO SECOND OR "span" IS NULL)""",
            AthenaCursor.CreatePredicate([item with { Descending = true }], [TimeSpan.FromDays(1)]));
        Assert.Equal(
            """("span" < INTERVAL '0 00:00:01.000' DAY TO SECOND)""",
            AthenaCursor.CreatePredicate([item], [TimeSpan.FromSeconds(1)], backward: true));
    }

    [Fact]
    public void A_cursor_keeps_the_interval_of_the_row_it_points_at()
    {
        var map = AthenaEntityMap.For<Job>();
        var items = new[] { new AthenaSortItem(map.FindByColumn("span")!, Descending: false), new AthenaSortItem(map.FindByColumn("id")!, Descending: false) };

        var cursor = AthenaCursor.Encode(new Job { Id = "a", Span = new TimeSpan(1, 2, 3, 4, 567) }, items);
        var values = AthenaCursor.Decode(cursor, items);

        Assert.Equal(new TimeSpan(1, 2, 3, 4, 567), values[0]);
        Assert.Equal("a", values[1]);

        var none = AthenaCursor.Decode(AthenaCursor.Encode(new Job { Id = "b" }, items), items);

        Assert.Null(none[0]);
    }

    // ---- aggregation

    [Fact]
    public async Task An_interval_is_a_key_and_has_a_least_and_a_greatest_but_no_sum_or_average()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(["k_span", "count", "min_span", "max_span"], [["0 00:01:00.000", "2", "-0 00:00:00.001", "1 00:00:00.000"]])
        };

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ jobsAggregate(groupBy: [SPAN]) { keys { span } count min { span } max { span } } }",
            runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT "span" AS "k_span", count(*) AS "count", min("span") AS "min_span", max("span") AS "max_span" FROM "jobs" GROUP BY "span" LIMIT 100""",
            runner.Sql);
        Assert.Contains("\"span\": \"PT1M\"", json);
        Assert.Contains("\"span\": \"-PT0.001S\"", json);
        Assert.Contains("\"span\": \"P1D\"", json);

        Assert.Contains("errors", await TestGateway.ExecuteAsync<Query>("{ jobsAggregate { sum { span } } }", runner));
        Assert.Contains("errors", await TestGateway.ExecuteAsync<Query>("{ jobsAggregate { avg { span } } }", runner));
        Assert.Contains("errors", await TestGateway.ExecuteAsync<Query>("{ jobsAggregate { approxPercentile(percentile: 0.5) { span } } }", runner));
        Assert.DoesNotContain("\"errors\"", await TestGateway.ExecuteAsync<Query>("{ jobsAggregate { sum { attempts } } }", runner));
    }

    [Fact]
    public async Task The_intervals_of_a_group_are_gathered_through_text_because_the_engine_does_not_cast_them_to_json()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(
                ["arrayagg_span_limit_asc_5", "listagg_span_limit_asc_207C20"],
                [["[\"0 00:01:00.000\",\"-1 00:00:00.000\"]", "0 00:01:00.000 | -1 00:00:00.000"]])
        };

        var json = await TestGateway.ExecuteAsync<Query>(
            """{ jobsAggregate { arrayAgg { span(orderBy: LIMIT, limit: 5) } listAgg { span(orderBy: LIMIT, separator: " | ") } } }""",
            runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT CAST(transform(slice(array_agg("span" ORDER BY "limit" ASC) FILTER (WHERE "span" IS NOT NULL), 1, 5), x0 -> CAST(x0 AS varchar)) AS JSON) AS "arrayagg_span_limit_asc_5", listagg (CAST("span" AS varchar), ' | ' ON OVERFLOW TRUNCATE '...' WITH COUNT) WITHIN GROUP (ORDER BY "limit" ASC) AS "listagg_span_limit_asc_207C20" FROM "jobs" LIMIT 100""",
            runner.Sql);
        Assert.Contains("\"PT1M\"", json);
        Assert.Contains("\"-P1D\"", json);
        Assert.Contains("\"0 00:01:00.000 | -1 00:00:00.000\"", json);
    }

    // ---- the table check

    [Theory]
    [InlineData("interval day to second")]
    [InlineData("INTERVAL DAY TO SECOND")]
    // text that holds a TimeSpan is read as well
    [InlineData("string")]
    [InlineData("varchar(20)")]
    public async Task A_column_that_holds_intervals_fits_a_timespan_property(string type)
    {
        Assert.Empty(await CheckAsync(type));
    }

    [Theory]
    [InlineData("interval year to month", "the column is an interval year to month value, the property expects interval or text.")]
    [InlineData("bigint", "the column is an integer value, the property expects interval or text.")]
    [InlineData("double", "the column is a floating value, the property expects interval or text.")]
    [InlineData("time", "the column is a time value, the property expects interval or text.")]
    public async Task A_column_that_cannot_hold_a_timespan_is_found(string type, string reason)
    {
        var finding = Assert.Single(await CheckAsync(type));

        Assert.EndsWith(reason, finding);
    }

    // ---- rows without a class of their own

    [Fact]
    public void A_query_over_rows_takes_an_interval_as_text_or_as_a_timespan()
    {
        var definition = new AthenaTableDefinition(
            new AthenaTable("jobs"),
            [new AthenaColumnDefinition("id", AthenaDataType.Of(AthenaTypeKind.Varchar)), new AthenaColumnDefinition("span", AthenaDataType.Of(AthenaTypeKind.IntervalDayToSecond))]);
        var factory = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddSingleton(Substitute.For<IAmazonAthena>())
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .BuildServiceProvider()
            .CreateScope()
            .ServiceProvider
            .GetRequiredService<IAthenaRowQueryFactory>();

        var query = factory.Create(definition)
            .Where("span", AthenaRowOperator.Greater, "0 01:00:00.000")
            .Where("span", AthenaRowOperator.Less, TimeSpan.FromDays(1))
            .Where("span", AthenaRowOperator.NotEqual, "00:05:00");

        Assert.Equal(
            """SELECT "id", "span" FROM "jobs" WHERE "span" > INTERVAL '0 01:00:00.000' DAY TO SECOND AND "span" < INTERVAL '1 00:00:00.000' DAY TO SECOND AND "span" <> INTERVAL '0 00:05:00.000' DAY TO SECOND LIMIT 100""",
            query.Print());
        Assert.Throws<ArgumentException>(() => factory.Create(definition).Where("span", AthenaRowOperator.Greater, "tomorrow"));
    }

    // ---- support

    private async Task<IRequestExecutor> BuildAsync(Action<AthenaOptions>? configure = null)
        => await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddAthenaSorting());

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
        => (await (await BuildAsync(configure)).ExecuteAsync(query)).ToJson();

    private static async Task<IReadOnlyList<string>> CheckAsync(string type)
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetTableMetadataResponse
            {
                TableMetadata = new TableMetadata
                {
                    Name = "jobs",
                    Columns = [new Column { Name = "id", Type = "string" }, new Column { Name = "span", Type = type }]
                }
            });

        return await new AthenaTableChecker(
            athena,
            Options.Create(new AthenaOptions { Database = "zoo" }),
            [new AthenaTableRegistration(typeof(Timed), new AthenaTable("jobs"), false)]).CheckAsync();
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Job> GetJobs(IResolverContext context) => context.AthenaQuery<Job>("jobs");

        public IExecutable<Job> GetKnown(IResolverContext context)
            => context.AthenaQuery<Job>("jobs")
                .Where(j => j.Span > TimeSpan.FromMinutes(10))
                .WhereIn(j => j.Span, new TimeSpan?[] { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2) });

        [UseAthenaAggregation<Job>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetJobsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Job>("jobs").ExecuteAsync(ct);
    }

    public class Job
    {
        public string Id { get; set; } = string.Empty;

        public TimeSpan? Span { get; set; }

        public TimeSpan Limit { get; set; }

        public int Attempts { get; set; }

        public List<TimeSpan?>? Splits { get; set; }

        public Dictionary<string, TimeSpan?>? Marks { get; set; }

        public Stage? Stage { get; set; }
    }

    public class Stage
    {
        public TimeSpan Gap { get; set; }
    }

    public class Counted
    {
        public string Id { get; set; } = string.Empty;

        [AthenaConverter(typeof(SecondsConverter))]
        public TimeSpan Age { get; set; }
    }

    public sealed class SecondsConverter : AthenaValueConverter<TimeSpan, long>
    {
        public override TimeSpan FromStored(long stored) => TimeSpan.FromSeconds(stored);

        public override long ToStored(TimeSpan model) => (long)model.TotalSeconds;
    }

    public class Timed
    {
        public string Id { get; set; } = string.Empty;

        public TimeSpan? Span { get; set; }
    }
}

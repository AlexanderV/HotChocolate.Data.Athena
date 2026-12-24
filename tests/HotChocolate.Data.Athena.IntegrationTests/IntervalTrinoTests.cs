using System.Text.Json;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// TYPE-12: interval day to second as TimeSpan on a real engine (Trino 435; Athena was not run).
// intervals12 has four rows:
//   j-1: span 1 02:03:04.567, gap 0 00:30:00.000, splits [1 minute, NULL, -1 day], marks {start: 30.5 seconds}, stage (gap 2 days)
//   j-2: span -0 00:00:00.001, gap 0, no splits, marks {a: NULL}, no stage
//   j-3: no span, gap 10675199 02:48:05.477 (the longest a TimeSpan holds), no collections
//   j-4: span 0, gap -10675199 02:48:05.477
[Collection(TrinoCollection.Name)]
public class IntervalTrinoTests(TrinoFixture trino)
{
    private const string Table = "memory.default.intervals12";
    private const string Longest = "P10675199DT2H48M5.477S";

    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private static TrinoFixture? s_prepared;

    public class Stint
    {
        public string Id { get; set; } = string.Empty;

        public TimeSpan? Span { get; set; }

        public TimeSpan Gap { get; set; }

        public List<TimeSpan?>? Splits { get; set; }

        public Dictionary<string, TimeSpan?>? Marks { get; set; }

        public Phase? Stage { get; set; }
    }

    public class Phase
    {
        public TimeSpan Gap { get; set; }
    }

    // The way an interval reaches Athena, where DDL has no such type: an expression of the query.
    public class Timing
    {
        public string Id { get; set; } = string.Empty;

        public string? Text { get; set; }

        [AthenaExpression("parse_duration(\"text\")")]
        public TimeSpan? Elapsed { get; set; }
    }

    [ExtendObjectType(typeof(Query))]
    public class Fields
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Timing> GetTimings(IResolverContext context) => context.AthenaQuery<Timing>("memory.default.timings12");

        [UseFiltering]
        [UseSorting]
        public IExecutable<Stint> GetStints(IResolverContext context) => context.AthenaQuery<Stint>(Table);

        [UsePaging]
        [UseSorting]
        public Task<Connection<Stint>> GetStintPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Stint>(Table).ToConnectionAsync(context, cancellationToken);

        [UseAthenaAggregation<Stint>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetStintsAggregate(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Stint>(Table).ExecuteAsync(cancellationToken);
    }

    private async Task<JsonElement> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        await PrepareAsync();

        return await trino.ExecuteAsync(query, configure, configureSchema: schema => schema.AddTypeExtension<Fields>());
    }

    private async Task PrepareAsync()
    {
        await s_gate.WaitAsync();

        try
        {
            if (ReferenceEquals(s_prepared, trino))
            {
                return;
            }

            await trino.Runner.ExecuteAsync(new AthenaStatement(
                """
                CREATE TABLE IF NOT EXISTS memory.default.intervals12 (
                    id varchar, span interval day to second, gap interval day to second,
                    splits array(interval day to second), marks map(varchar, interval day to second),
                    stage row(gap interval day to second))
                """,
                []));

            const string Day = "interval day to second";

            await Insert(
                """
                ('j-1', INTERVAL '1 02:03:04.567' DAY TO SECOND, INTERVAL '0 00:30:00.000' DAY TO SECOND,
                 ARRAY[INTERVAL '0 00:01:00.000' DAY TO SECOND, NULL, INTERVAL '-1 00:00:00.000' DAY TO SECOND],
                 MAP(ARRAY['start'], ARRAY[INTERVAL '0 00:00:30.500' DAY TO SECOND]),
                 CAST(ROW(INTERVAL '2 00:00:00.000' DAY TO SECOND) AS ROW(gap interval day to second)))
                """);
            await Insert(
                $"""
                ('j-2', INTERVAL '-0 00:00:00.001' DAY TO SECOND, INTERVAL '0 00:00:00.000' DAY TO SECOND,
                 CAST(ARRAY[] AS array({Day})), MAP(ARRAY['a'], ARRAY[CAST(NULL AS {Day})]), NULL)
                """);
            await Insert(
                $"""
                ('j-3', NULL, INTERVAL '10675199 02:48:05.477' DAY TO SECOND, NULL, NULL, NULL)
                """);
            await Insert(
                $"""
                ('j-4', INTERVAL '0 00:00:00.000' DAY TO SECOND, INTERVAL '-10675199 02:48:05.477' DAY TO SECOND, NULL, NULL, NULL)
                """);

            await trino.Runner.ExecuteAsync(new AthenaStatement("CREATE TABLE IF NOT EXISTS memory.default.timings12 (id varchar, text varchar)", []));
            await trino.Runner.ExecuteAsync(new AthenaStatement(
                "INSERT INTO memory.default.timings12 VALUES ('t-1', '90s'), ('t-2', '1.5d'), ('t-3', '250ms'), ('t-4', NULL)", []));

            s_prepared = trino;
        }
        finally
        {
            s_gate.Release();
        }

        Task Insert(string values) => trino.Runner.ExecuteAsync(new AthenaStatement($"INSERT INTO memory.default.intervals12 VALUES {values}", []));
    }

    private async Task<string> RowsAsync(string where)
    {
        var data = await ExecuteAsync($"{{ stints(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        return string.Join(",", data.GetProperty("stints").EnumerateArray().Select(s => s.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task The_intervals_are_read_as_durations_and_a_missing_one_is_null()
    {
        var data = await ExecuteAsync("{ stints(order: [{ id: ASC }]) { id span gap } }");
        var rows = data.GetProperty("stints");

        Assert.Equal("P1DT2H3M4.567S", rows[0].GetProperty("span").GetString());
        Assert.Equal("PT30M", rows[0].GetProperty("gap").GetString());
        Assert.Equal("-PT0.001S", rows[1].GetProperty("span").GetString());
        Assert.Equal("PT0S", rows[1].GetProperty("gap").GetString());
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("span").ValueKind);
        Assert.Equal(Longest, rows[2].GetProperty("gap").GetString());
        Assert.Equal("PT0S", rows[3].GetProperty("span").GetString());
        Assert.Equal("-" + Longest, rows[3].GetProperty("gap").GetString());
    }

    [Fact]
    public async Task Intervals_in_collections_maps_and_rows_are_read()
    {
        var data = await ExecuteAsync("{ stints(order: [{ id: ASC }]) { id splits marks { key value } stage { gap } } }");
        var rows = data.GetProperty("stints");

        Assert.Equal(
            ["PT1M", null, "-P1D"],
            rows[0].GetProperty("splits").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal("start=PT30.5S", string.Join(",", rows[0].GetProperty("marks").EnumerateArray().Select(m => $"{m.GetProperty("key").GetString()}={m.GetProperty("value").GetString()}")));
        Assert.Equal("P2D", rows[0].GetProperty("stage").GetProperty("gap").GetString());

        Assert.Empty(rows[1].GetProperty("splits").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("marks")[0].GetProperty("value").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("stage").ValueKind);
    }

    [Theory]
    [InlineData("""span: { eq: "P1DT2H3M4.567S" }""", "j-1")]
    [InlineData("""span: { eq: "-PT0.001S" }""", "j-2")]
    [InlineData("""span: { eq: "PT0S" }""", "j-4")]
    [InlineData("""span: { gt: "PT0S" }""", "j-1")]
    [InlineData("""span: { lt: "PT0S" }""", "j-2")]
    [InlineData("""span: { gte: "-PT0.001S", lte: "PT0S" }""", "j-2,j-4")]
    [InlineData("""span: { in: ["PT0S", "-PT0.001S"] }""", "j-2,j-4")]
    [InlineData("""span: { nin: ["PT0S", "-PT0.001S"] }""", "j-1")]
    [InlineData("""span: { eq: null }""", "j-3")]
    [InlineData("""span: { neqOrNull: "PT0S" }""", "j-1,j-2,j-3")]
    [InlineData("""span: { gt: "PT26H" }""", "j-1")]
    [InlineData("""span: { gt: "P1DT2H3M4.566S", lt: "P1DT2H3M4.568S" }""", "j-1")]
    [InlineData("""span: { gt: "P1DT2H3M4.567S" }""", "")]
    [InlineData($$"""gap: { gte: "{{Longest}}" }""", "j-3")]
    [InlineData($$"""gap: { lte: "-{{Longest}}" }""", "j-4")]
    [InlineData("""gap: { lt: "PT0S" }""", "j-4")]
    public async Task A_filter_with_a_duration_compares_exactly(string where, string expected)
        => Assert.Equal(expected, await RowsAsync(where));

    [Theory]
    [InlineData("{ span: ASC_NULLS_FIRST }", "j-3,j-2,j-4,j-1")]
    [InlineData("{ span: ASC_NULLS_LAST }", "j-2,j-4,j-1,j-3")]
    [InlineData("{ span: DESC_NULLS_FIRST }", "j-3,j-1,j-4,j-2")]
    [InlineData("{ span: DESC_NULLS_LAST }", "j-1,j-4,j-2,j-3")]
    [InlineData("{ gap: ASC }", "j-4,j-2,j-1,j-3")]
    [InlineData("{ gap: DESC }", "j-3,j-1,j-2,j-4")]
    public async Task Rows_are_sorted_by_the_length_and_not_by_the_text(string order, string expected)
    {
        var data = await ExecuteAsync($"{{ stints(order: [{order}]) {{ id }} }}");

        Assert.Equal(expected, string.Join(",", data.GetProperty("stints").EnumerateArray().Select(s => s.GetProperty("id").GetString())));
    }

    [Theory]
    [InlineData("{ span: ASC_NULLS_FIRST }", "j-3,j-2,j-4,j-1")]
    [InlineData("{ span: ASC_NULLS_LAST }", "j-2,j-4,j-1,j-3")]
    [InlineData("{ span: DESC_NULLS_LAST }", "j-1,j-4,j-2,j-3")]
    [InlineData("{ gap: DESC }", "j-3,j-1,j-2,j-4")]
    public async Task Pages_with_cursors_walk_the_rows_by_an_interval_both_ways(string order, string expected)
    {
        Assert.Equal(expected, string.Join(",", await WalkAsync(order, backward: false)));
        Assert.Equal(expected, string.Join(",", await WalkAsync(order, backward: true)));
    }

    private async Task<List<string>> WalkAsync(string order, bool backward)
    {
        var ids = new List<string>();
        string? cursor = null;

        for (var page = 0; page < 10; page++)
        {
            var position = cursor is null ? "" : backward ? $", before: \"{cursor}\"" : $", after: \"{cursor}\"";
            var data = await ExecuteAsync(
                $"{{ stintPages({(backward ? "last" : "first")}: 1{position}, order: [{order}]) "
                + "{ nodes { id } pageInfo { hasNextPage hasPreviousPage startCursor endCursor } } }");
            var connection = data.GetProperty("stintPages");
            var rows = connection.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetString()!).ToList();
            var info = connection.GetProperty("pageInfo");

            ids.InsertRange(backward ? 0 : ids.Count, rows);

            if (!info.GetProperty(backward ? "hasPreviousPage" : "hasNextPage").GetBoolean())
            {
                return ids;
            }

            cursor = info.GetProperty(backward ? "startCursor" : "endCursor").GetString();
        }

        throw new InvalidOperationException("The pages do not end.");
    }

    [Fact]
    public async Task Groups_count_and_extremes_work_on_intervals()
    {
        var data = await ExecuteAsync(
            """
            {
              stintsAggregate { count min { gap span } max { gap span } }
              byGap: stintsAggregate(groupBy: [SPAN], order: [{ key: SPAN }]) { keys { span } count }
            }
            """);

        var totals = data.GetProperty("stintsAggregate")[0];

        Assert.Equal(4, totals.GetProperty("count").GetInt32());
        Assert.Equal("-" + Longest, totals.GetProperty("min").GetProperty("gap").GetString());
        Assert.Equal(Longest, totals.GetProperty("max").GetProperty("gap").GetString());
        Assert.Equal("-PT0.001S", totals.GetProperty("min").GetProperty("span").GetString());
        Assert.Equal("P1DT2H3M4.567S", totals.GetProperty("max").GetProperty("span").GetString());

        Assert.Equal(
            ["-PT0.001S:1", "PT0S:1", "P1DT2H3M4.567S:1", ":1"],
            data.GetProperty("byGap").EnumerateArray().Select(g => $"{g.GetProperty("keys").GetProperty("span").GetString()}:{g.GetProperty("count").GetInt32()}"));
    }

    [Fact]
    public async Task An_expression_that_makes_an_interval_is_read_filtered_and_sorted()
    {
        var data = await ExecuteAsync(
            """
            {
              all: timings(order: [{ id: ASC }]) { id elapsed }
              long: timings(where: { elapsed: { gt: "PT1H" } }) { id }
              sorted: timings(order: [{ elapsed: DESC_NULLS_LAST }]) { id }
            }
            """);

        Assert.Equal(
            ["t-1=PT1M30S", "t-2=P1DT12H", "t-3=PT0.25S", "t-4="],
            data.GetProperty("all").EnumerateArray().Select(t => $"{t.GetProperty("id").GetString()}={t.GetProperty("elapsed").GetString()}"));
        Assert.Equal(["t-2"], data.GetProperty("long").EnumerateArray().Select(t => t.GetProperty("id").GetString()));
        Assert.Equal(["t-2", "t-1", "t-3", "t-4"], data.GetProperty("sorted").EnumerateArray().Select(t => t.GetProperty("id").GetString()));
        Assert.Contains(
            """SELECT "id" FROM "memory"."default"."timings12" WHERE (parse_duration("text")) > INTERVAL '0 01:00:00.000' DAY TO SECOND LIMIT 100""",
            trino.Runner.Statements);
    }

    [Fact]
    public async Task The_intervals_of_a_group_are_gathered_in_a_list_and_in_a_text()
    {
        var data = await ExecuteAsync(
            """
            {
              stintsAggregate {
                arrayAgg { gap(orderBy: GAP) span(orderBy: GAP, direction: DESC) }
                listAgg { span(orderBy: GAP, separator: " | ") }
              }
            }
            """);

        var group = data.GetProperty("stintsAggregate")[0];
        var list = group.GetProperty("arrayAgg");

        Assert.Equal(["-" + Longest, "PT0S", "PT30M", Longest], list.GetProperty("gap").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(["P1DT2H3M4.567S", "-PT0.001S", "PT0S"], list.GetProperty("span").EnumerateArray().Select(v => v.GetString()));

        // The text is what the engine writes for an interval, not a duration.
        Assert.Equal("0 00:00:00.000 | -0 00:00:00.001 | 1 02:03:04.567", group.GetProperty("listAgg").GetProperty("span").GetString());
    }

    // What the library writes for a TimeSpan is what the engine reads back as the same length.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(999)]
    [InlineData(1000)]
    [InlineData(86_399_999)]
    [InlineData(86_400_000)]
    [InlineData(-86_400_001)]
    [InlineData(93_784_567)]
    [InlineData(922_337_203_685_477)]
    [InlineData(-922_337_203_685_477)]
    public async Task A_literal_the_library_writes_is_read_back_as_the_same_length(long milliseconds)
    {
        var value = TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond);

        var result = await trino.Runner.ExecuteAsync(new AthenaStatement($"SELECT {PrestoSqlFormatter.FormatValue(value)}", []));

        Assert.Equal(value, AthenaRowMapper.ConvertValue(result.Rows[0][0]!, typeof(TimeSpan)));
    }

    [Fact]
    public async Task The_engine_cuts_a_part_smaller_than_a_millisecond_and_the_library_refuses_to_write_it()
    {
        var result = await trino.Runner.ExecuteAsync(new AthenaStatement("SELECT INTERVAL '1 02:03:04.5678' DAY TO SECOND", []));

        Assert.Equal("1 02:03:04.567", result.Rows[0][0]);

        Assert.Throws<NotSupportedException>(() => PrestoSqlFormatter.FormatValue(TimeSpan.FromTicks(5678)));
    }

    [Fact]
    public async Task An_interval_beyond_a_timespan_and_an_interval_of_months_are_errors_that_name_the_column()
    {
        var tooLong = await trino.Runner.ExecuteAsync(new AthenaStatement("SELECT 'x' AS id, INTERVAL '10675199 02:48:05.478' DAY TO SECOND AS gap", []));
        var tooLongTyped = tooLong with
        {
            ColumnInfo = [new AthenaColumnInfo("id", "varchar", 0, 0, true), new AthenaColumnInfo("gap", "interval day to second", 0, 0, true)]
        };

        Assert.Equal(AthenaErrorCodes.ValueOutOfRange, Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Stint>(tooLongTyped)).Errors[0].Code);

        var months = await trino.Runner.ExecuteAsync(new AthenaStatement("SELECT 'x' AS id, INTERVAL '1-2' YEAR TO MONTH AS gap", []));
        var monthsTyped = months with
        {
            ColumnInfo = [new AthenaColumnInfo("id", "varchar", 0, 0, true), new AthenaColumnInfo("gap", "interval year to month", 0, 0, true)]
        };

        Assert.Equal("1-2", months.Rows[0][1]);
        Assert.Equal(AthenaErrorCodes.InvalidValue, Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Stint>(monthsTyped)).Errors[0].Code);
    }

    [Fact]
    public async Task A_cast_of_an_interval_to_json_does_not_exist_so_the_nested_values_go_through_text()
    {
        var error = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => trino.Runner.ExecuteAsync(new AthenaStatement("SELECT CAST(INTERVAL '1' DAY AS JSON)", [])));

        Assert.Contains("Cannot cast interval day to second to json", error.Message);
    }

    [Fact]
    public async Task Interval_literals_stay_in_the_text_when_the_typed_literals_become_parameters()
    {
        await PrepareAsync();
        var before = trino.Runner.Parameterized;

        var data = await ExecuteAsync(
            """{ stints(where: { id: { eq: "j-1" }, span: { gt: "PT1H" } }) { id } }""",
            o =>
            {
                o.UseExecutionParameters = true;
                o.ParameterizeTypedLiterals = true;
            });

        Assert.Equal("j-1", data.GetProperty("stints")[0].GetProperty("id").GetString());
        Assert.True(trino.Runner.Parameterized > before, "The statement carried no parameters.");
        Assert.Contains("INTERVAL '0 01:00:00.000' DAY TO SECOND", trino.Runner.Statements[^1]);
    }

    [Fact]
    public async Task A_row_query_without_a_class_reads_the_intervals_of_the_table_as_timespans()
    {
        await PrepareAsync();

        var columns = await trino.Runner.ExecuteAsync(new AthenaStatement("SHOW COLUMNS FROM memory.default.intervals12", []));
        var definition = new AthenaTableDefinition(
            new AthenaTable("intervals12", "default", "memory"),
            columns.Rows.Select(row => new AthenaColumnDefinition(row[0]!, AthenaDataType.Parse(row[1]!))));

        Assert.Empty(definition.Unsupported);

        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(trino.Runner)
            .AddSingleton<IAthenaTableCatalog>(new NoCatalog())
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .BuildServiceProvider();
        var query = services.CreateScope().ServiceProvider.GetRequiredService<IAthenaRowQueryFactory>().Create(definition);

        var rows = await query.OrderBy("id").ToListAsync();

        Assert.Equal(new TimeSpan(1, 2, 3, 4, 567), rows[0]["span"]);
        Assert.Equal([TimeSpan.FromMinutes(1), null, TimeSpan.FromDays(-1)], Assert.IsType<List<TimeSpan?>>(rows[0]["splits"]));
        Assert.Equal(TimeSpan.FromMilliseconds(30500), Assert.IsType<Dictionary<string, TimeSpan?>>(rows[0]["marks"])["start"]);
        Assert.Null(rows[2]["span"]);

        var big = (await query.Where("gap", AthenaRowOperator.GreaterOrEqual, TimeSpan.FromDays(10675199)).ToListAsync()).Select(r => (string)r["id"]!);
        var small = (await query.Where("span", AthenaRowOperator.Less, TimeSpan.Zero).ToListAsync()).Select(r => (string)r["id"]!);

        Assert.Equal(["j-3"], big);
        Assert.Equal(["j-2"], small);
    }

    private sealed class NoCatalog : IAthenaTableCatalog
    {
        public Task<AthenaTableDefinition> GetTableAsync(AthenaTable table, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<AthenaTableDefinition>> ListTablesAsync(string? database = null, string? catalog = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListDatabasesAsync(string? catalog = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Invalidate()
        {
        }
    }
}

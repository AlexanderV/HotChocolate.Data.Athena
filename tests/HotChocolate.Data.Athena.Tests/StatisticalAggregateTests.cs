using System.Reflection;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// AGG-13
public class StatisticalAggregateTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("k_sensor")
            ? new AthenaResultSet(
                ["k_sensor", "stddevsamp_pressure", "stddevpop_pressure", "varsamp_hits", "varpop_hits", "skewness_temp", "kurtosis_temp", "geometricmean_pressure", "corr_pressure_hits", "regrslope_pressure_hits", "regrslope_temp_hits"],
                [["a", "1.5", "1.25", "2.5", "2", "0.5", "-1.2", "3.5", "0.99", "2", "-0.5"], ["b", null, "0", null, "0", null, null, "4", null, null, null]])
            : sql.Contains("AS \"correlation\"")
                ? new AthenaResultSet(["sensor", "correlation", "covariancepop", "covariance", "slope", "intercept"], [["a", "0.9", "1", "2", "3", "4"]])
                : new AthenaResultSet(
                    ["sensor", "spread", "spreadpop", "variance", "variancepop", "skew", "kurt", "geomean"],
                    [["a", "1.5", "1.25", "2.5", "2", "0.5", "-1.2", "3.5"], ["b", null, "0", null, "0", null, null, "4"]])
    };

    // ---- the server describes them

    [Fact]
    public async Task The_statistics_of_one_column_are_computed_in_the_description()
    {
        var json = await ExecuteAsync("{ sensorSpread { sensor spread spreadPop variance variancePop skew kurt geoMean } }");

        Assert.Equal(
            """
            SELECT "sensor" AS "sensor", stddev_samp("pressure") AS "spread", stddev_pop("pressure") AS "spreadpop", var_samp("hits") AS "variance", var_pop("temp") AS "variancepop", skewness("temp") AS "skew", kurtosis("temp") AS "kurt", geometric_mean(CAST("pressure" AS double)) AS "geomean" FROM "readings" GROUP BY "sensor" LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"spread\": 1.5", json);
        Assert.Contains("\"spread\": null", json);
    }

    [Fact]
    public async Task The_statistics_of_two_columns_are_computed_in_the_description_as_doubles()
    {
        await ExecuteAsync("{ sensorLines { sensor correlation covariancePop covariance slope intercept } }");

        // The engine answers with a real, seven digits, when it gets an integer or a decimal: both columns are cast.
        Assert.Equal(
            """
            SELECT "sensor" AS "sensor", corr(CAST("pressure" AS double), CAST("hits" AS double)) AS "correlation", covar_pop(CAST("pressure" AS double), CAST("hits" AS double)) AS "covariancepop", covar_samp(CAST("pressure" AS double), CAST("hits" AS double)) AS "covariance", regr_slope(CAST("temp" AS double), CAST("hits" AS double)) AS "slope", regr_intercept(CAST("temp" AS double), CAST("hits" AS double)) AS "intercept" FROM "readings" GROUP BY "sensor" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task A_group_can_be_kept_by_a_statistic()
    {
        await ExecuteAsync("{ sensorVolatile { sensor } }");

        Assert.EndsWith("""GROUP BY "sensor" HAVING stddev_samp("pressure") > 2 LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public void A_column_that_is_not_a_number_is_refused()
    {
        Check(r => r.Id);
        Check(r => r.Note);
        Check(r => r.Taken);

        static void Check(System.Linq.Expressions.Expression<Func<Reading, object?>> source)
        {
            var builder = new AthenaAggregateBuilder<Reading, SensorSpread>();

            Assert.Contains("is not a number", Assert.Throws<ArgumentException>(() => builder.StddevSamp(s => s.Spread, source)).Message);
            Assert.Contains("is not a number", Assert.Throws<ArgumentException>(() => builder.GeometricMean(s => s.Spread, source)).Message);
            Assert.Contains("is not a number", Assert.Throws<ArgumentException>(() => builder.Corr(s => s.Spread, r => r.Hits, source)).Message);
            Assert.Contains("is not a number", Assert.Throws<ArgumentException>(() => builder.RegrSlope(s => s.Spread, source, r => r.Hits)).Message);
        }
    }

    // ---- the client shapes them

    [Fact]
    public async Task The_client_asks_for_the_statistics_of_a_column()
    {
        var json = await ExecuteAsync(
            """
            {
              readingsAggregate(groupBy: [SENSOR]) {
                keys { sensor }
                stddevSamp { pressure }
                stddevPop { pressure }
                varSamp { hits }
                varPop { hits }
                skewness { temp }
                kurtosis { temp }
                geometricMean { pressure }
              }
            }
            """);

        Assert.Equal(
            """
            SELECT "sensor" AS "k_sensor", stddev_samp("pressure") AS "stddevsamp_pressure", stddev_pop("pressure") AS "stddevpop_pressure", var_samp("hits") AS "varsamp_hits", var_pop("hits") AS "varpop_hits", skewness("temp") AS "skewness_temp", kurtosis("temp") AS "kurtosis_temp", geometric_mean(CAST("pressure" AS double)) AS "geometricmean_pressure" FROM "readings" GROUP BY "sensor" LIMIT 100
            """.Trim(),
            _runner.Sql);

        var a = Group(json, 0);

        Assert.Equal(1.5, a.GetProperty("stddevSamp").GetProperty("pressure").GetDouble());
        Assert.Equal(1.25, a.GetProperty("stddevPop").GetProperty("pressure").GetDouble());
        Assert.Equal(2.5, a.GetProperty("varSamp").GetProperty("hits").GetDouble());
        Assert.Equal(-1.2, a.GetProperty("kurtosis").GetProperty("temp").GetDouble());
        Assert.Equal(3.5, a.GetProperty("geometricMean").GetProperty("pressure").GetDouble());

        // The sample statistics of a group of one value are null, the population ones are 0.
        var b = Group(json, 1);

        Assert.Equal(System.Text.Json.JsonValueKind.Null, b.GetProperty("stddevSamp").GetProperty("pressure").ValueKind);
        Assert.Equal(0, b.GetProperty("stddevPop").GetProperty("pressure").GetDouble());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, b.GetProperty("skewness").GetProperty("temp").ValueKind);
    }

    [Fact]
    public async Task The_client_names_the_second_column_of_a_function_of_two()
    {
        var json = await ExecuteAsync(
            """
            {
              readingsAggregate(groupBy: [SENSOR]) {
                keys { sensor }
                corr { pressure(x: HITS) }
                regrSlope { pressure(x: HITS) temp(x: HITS) }
              }
            }
            """);

        Assert.Equal(
            """
            SELECT "sensor" AS "k_sensor", corr(CAST("pressure" AS double), CAST("hits" AS double)) AS "corr_pressure_hits", regr_slope(CAST("pressure" AS double), CAST("hits" AS double)) AS "regrslope_pressure_hits", regr_slope(CAST("temp" AS double), CAST("hits" AS double)) AS "regrslope_temp_hits" FROM "readings" GROUP BY "sensor" LIMIT 100
            """.Trim(),
            _runner.Sql);

        var a = Group(json, 0);

        Assert.Equal(0.99, a.GetProperty("corr").GetProperty("pressure").GetDouble());
        Assert.Equal(2, a.GetProperty("regrSlope").GetProperty("pressure").GetDouble());
        Assert.Equal(-0.5, a.GetProperty("regrSlope").GetProperty("temp").GetDouble());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, Group(json, 1).GetProperty("corr").GetProperty("pressure").ValueKind);
    }

    [Fact]
    public async Task The_same_field_with_two_other_columns_is_two_values_and_the_column_may_be_a_variable()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);
        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument(
                    """
                    query($x: ReadingNumericField!) {
                      readingsAggregate(groupBy: [SENSOR]) {
                        covarPop { pressure(x: $x) byTemp: pressure(x: TEMP) }
                        covarSamp { hits(x: PRESSURE) }
                        regrIntercept { temp(x: HITS) }
                      }
                    }
                    """)
                .SetVariableValues(new Dictionary<string, object?> { ["x"] = "HITS" })
                .Build());

        Assert.DoesNotContain("\"errors\"", result.ToJson());
        Assert.Equal(
            """
            SELECT "sensor" AS "k_sensor", covar_pop(CAST("pressure" AS double), CAST("hits" AS double)) AS "covarpop_pressure_hits", covar_pop(CAST("pressure" AS double), CAST("temp" AS double)) AS "covarpop_pressure_temp", covar_samp(CAST("hits" AS double), CAST("pressure" AS double)) AS "covarsamp_hits_pressure", regr_intercept(CAST("temp" AS double), CAST("hits" AS double)) AS "regrintercept_temp_hits" FROM "readings" GROUP BY "sensor" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task A_group_is_kept_and_sorted_by_a_statistic()
    {
        await ExecuteAsync(
            """
            {
              readingsAggregate(
                groupBy: [SENSOR]
                having: [{ function: STDDEV_SAMP, field: PRESSURE, gt: 2 }, { function: GEOMETRIC_MEAN, field: HITS, lte: 100 }]
                order: [{ function: VAR_POP, field: HITS, direction: DESC }, { function: KURTOSIS, field: TEMP }]
              ) { keys { sensor } }
            }
            """);

        Assert.Equal(
            """
            SELECT "sensor" AS "k_sensor" FROM "readings" GROUP BY "sensor" HAVING stddev_samp("pressure") > 2 AND geometric_mean(CAST("hits" AS double)) <= 100 ORDER BY var_pop("hits") DESC, kurtosis("temp") ASC LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task A_statistic_over_the_rows_that_satisfy_a_condition_is_a_value_of_its_own()
    {
        await ExecuteAsync(
            """
            {
              readingsAggregate(groupBy: [SENSOR]) {
                stddevSamp { pressure pressureHigh: pressure(where: { hits: { gt: 3 } }) }
                corr { pressure(x: HITS, where: { hits: { gt: 3 } }) }
              }
            }
            """);

        var sql = _runner.Sql!;

        Assert.Contains("""stddev_samp("pressure") AS "stddevsamp_pressure",""", sql);
        Assert.Matches("""stddev_samp\("pressure"\) FILTER \(WHERE "hits" > 3\) AS "stddevsamp_pressure_[^"]+",""", sql);
        Assert.Matches(@"corr\(CAST\(""pressure"" AS double\), CAST\(""hits"" AS double\)\) FILTER \(WHERE ""hits"" > 3\) AS ""corr_pressure_hits_[^""]+""", sql);
    }

    [Fact]
    public async Task The_value_of_a_field_with_a_condition_is_read_from_its_own_column()
    {
        // 1 for the column of the field without a condition, 2 for the one with it.
        var runner = new FakeRunner
        {
            Handler = sql =>
            {
                var aliases = System.Text.RegularExpressions.Regex.Matches(sql, "AS \"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();

                return new AthenaResultSet(aliases, [[.. aliases.Select(a => a is "stddevsamp_pressure" or "corr_pressure_hits" ? "1" : "2")]]);
            }
        };

        var json = await TestGateway.ExecuteAsync<Query>(
            """
            {
              readingsAggregate {
                stddevSamp { pressure high: pressure(where: { hits: { gt: 3 } }) }
                corr { pressure(x: HITS) late: pressure(x: HITS, where: { hits: { gt: 3 } }) }
              }
            }
            """,
            runner);

        Assert.False(json.Contains("\"errors\""), json);

        var group = Group(json, 0);

        Assert.Equal(1, group.GetProperty("stddevSamp").GetProperty("pressure").GetDouble());
        Assert.Equal(2, group.GetProperty("stddevSamp").GetProperty("high").GetDouble());
        Assert.Equal(1, group.GetProperty("corr").GetProperty("pressure").GetDouble());
        Assert.Equal(2, group.GetProperty("corr").GetProperty("late").GetDouble());
    }

    // ---- what the schema offers

    [Fact]
    public async Task Only_numeric_columns_get_statistics_and_the_functions_of_two_are_not_in_having_or_order()
    {
        var schema = await SchemaAsync<Query>();
        var group = Block(schema, "type ReadingAggregate ");

        foreach (var function in new[] { "stddevSamp", "stddevPop", "varSamp", "varPop", "skewness", "kurtosis", "geometricMean", "corr", "covarPop", "covarSamp", "regrSlope", "regrIntercept" })
        {
            Assert.Contains($"{function}: Reading{char.ToUpperInvariant(function[0])}{function[1..]}Fields!", group);
        }

        // Every value is a double, the columns are the numeric ones in the order of the entity.
        var fields = Block(schema, "type ReadingStddevSampFields");

        Assert.Matches(@"(?s)pressure(\(.*?\))?: Float", fields);
        Assert.Matches(@"(?s)temp(\(.*?\))?: Float", fields);
        Assert.Matches(@"(?s)hits(\(.*?\))?: Float", fields);
        Assert.DoesNotContain("note", fields);
        Assert.DoesNotContain("sensor", fields);
        Assert.DoesNotContain("taken", fields);

        // The second column is a number too.
        var corr = Block(schema, "type ReadingCorrFields");

        Assert.Matches(@"(?s)pressure\(.*?x: ReadingNumericField!.*?\): Float", corr);
        Assert.Matches(@"(?s)hits\(.*?x: ReadingNumericField!.*?\): Float", corr);
        Assert.Equal("PRESSURE, TEMP, HITS", Values(schema, "enum ReadingNumericField"));

        // `having` and `order` name one column: the single statistics are there, the pairs are not. The enum keeps its name.
        var functions = Values(schema, "enum AthenaAggregateFunction");

        Assert.Equal(
            "COUNT, COUNT_DISTINCT, APPROX_DISTINCT, SUM, AVG, MIN, MAX, APPROX_PERCENTILE, STDDEV_SAMP, STDDEV_POP, VAR_SAMP, VAR_POP, SKEWNESS, KURTOSIS, GEOMETRIC_MEAN",
            functions);
    }

    [Fact]
    public async Task An_entity_without_numeric_columns_has_no_statistics()
    {
        var schema = await SchemaAsync<Query>();
        var group = Block(schema, "type NoteAggregate ");

        Assert.DoesNotContain("stddevSamp", group);
        Assert.DoesNotContain("corr", group);
        Assert.DoesNotContain("STDDEV_SAMP", Values(schema, "enum NoteAggregateFunction"));
    }

    [Fact]
    public async Task The_server_allows_the_functions_one_by_one_or_by_group()
    {
        var schema = await SchemaAsync<Query>();

        var some = Block(schema, "type PickedAggregate ");

        Assert.Contains("stddevPop", some);
        Assert.Contains("corr", some);
        Assert.DoesNotContain("stddevSamp", some);
        Assert.DoesNotContain("regrSlope", some);
        Assert.DoesNotContain("count", some);
        Assert.Equal("STDDEV_POP", Values(schema, "enum PickedAggregateFunction"));

        // The second column is a number among the values the server allows: the text column is one of them, but not a choice here.
        Assert.Equal("PRESSURE, HITS, NOTE", Values(schema, "enum PickedValueField"));
        Assert.Equal("PRESSURE, HITS", Values(schema, "enum PickedNumericField"));
        Assert.Matches(@"(?s)pressure\(.*?x: PickedNumericField!", Block(schema, "type PickedCorrFields"));
        Assert.DoesNotContain("note", Block(schema, "type PickedCorrFields"));

        var statistics = Block(schema, "type OnlyStatisticsAggregate ");

        Assert.Equal(7, new[] { "stddevSamp", "stddevPop", "varSamp", "varPop", "skewness", "kurtosis", "geometricMean" }.Count(f => statistics.Contains(f + ":")));
        Assert.DoesNotContain("corr", statistics);

        var correlations = Block(schema, "type OnlyCorrelationsAggregate ");

        Assert.Equal(5, new[] { "corr", "covarPop", "covarSamp", "regrSlope", "regrIntercept" }.Count(f => correlations.Contains(f + ":")));
        Assert.DoesNotContain("stddev", correlations);

        // Nothing is left for `having` and `order` of a field that allows only the functions of two columns.
        Assert.DoesNotContain("having", Block(schema, "onlyCorrelationsAggregate(", ')'));
    }

    [Fact]
    public async Task A_request_beyond_the_functions_of_the_server_fails_the_validation()
    {
        var json = await TestGateway.ExecuteAsync<Query>("{ pickedAggregate { stddevSamp { pressure } } }", _runner);

        Assert.Contains("\"errors\"", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public void Every_function_has_the_flag_of_its_place()
    {
        foreach (var function in Enum.GetValues<AthenaAggregateFunction>())
        {
            var flag = (AthenaAggregateFunctions)(1 << (int)function);

            Assert.True(Enum.IsDefined(flag), $"{function} has no flag.");
            Assert.Equal(function.ToString(), flag.ToString());
            Assert.True(AthenaAggregateFunctions.All.HasFlag(flag));
        }

        Assert.Equal(1 << Enum.GetValues<AthenaAggregateFunction>().Length, (int)AthenaAggregateFunctions.All + 1);
    }

    // ---- rights and masks

    [Fact]
    public async Task The_second_column_needs_the_right_to_be_read()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddScoped<IAthenaColumnAuthorizer, DenyHits>());

        var json = (await executor.ExecuteAsync("{ readingsAggregate { corr { pressure(x: HITS) } } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);

        json = (await executor.ExecuteAsync("{ readingsAggregate { varPop { hits } } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);

        json = (await executor.ExecuteAsync("{ readingsAggregate(having: [{ function: KURTOSIS, field: HITS, gt: 1 }]) { count } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_masked_column_is_computed_by_what_the_user_sees()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddScoped<IAthenaColumnMasker, MaskHits>());

        var json = (await executor.ExecuteAsync(
            "{ readingsAggregate { corr { pressure(x: HITS) } stddevSamp { hits } geometricMean { hits } } }")).ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            """
            SELECT corr(CAST("pressure" AS double), CAST((IF(false, "hits")) AS double)) AS "corr_pressure_hits", stddev_samp((IF(false, "hits"))) AS "stddevsamp_hits", geometric_mean(CAST((IF(false, "hits")) AS double)) AS "geometricmean_hits" FROM "readings" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    // ---- the relation aggregates are the same fields

    [Fact]
    public async Task The_aggregate_of_the_related_rows_has_them_too()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"sensors\"")
                ? new AthenaResultSet(["id"], [["s-1"], ["s-2"]])
                : new AthenaResultSet(["athena_pk0", "stddevsamp_pressure", "corr_pressure_hits"], [["s-1", "0.5", "0.9"]])
        };

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ sensors { id stats { stddevSamp { pressure } corr { pressure(x: HITS) } } } }",
            runner);

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Contains(
            """SELECT "sensor" AS "athena_pk0", stddev_samp("pressure") AS "stddevsamp_pressure", corr(CAST("pressure" AS double), CAST("hits" AS double)) AS "corr_pressure_hits" FROM "readings" WHERE "sensor" IN ('s-1', 's-2') GROUP BY "sensor" LIMIT 1001""",
            runner.Statements);
        Assert.Contains("\"pressure\": 0.5", json);
        Assert.Contains("\"pressure\": 0.9", json);
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    private async Task<string> SchemaAsync<TQuery>() where TQuery : class
        => (await TestGateway.CreateExecutorAsync<TQuery>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

    private static System.Text.Json.JsonElement Group(string json, int index)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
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

    private sealed class DenyHits : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => !(property.Name == nameof(Reading.Hits) && usage == AthenaColumnUsage.Aggregate);
    }

    private sealed class MaskHits : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => property.Name == nameof(Reading.Hits) ? AthenaColumnMask.Null : null;
    }

    public class Query
    {
        public IExecutable<SensorSpread> GetSensorSpread(IResolverContext context)
            => context.AthenaAggregate<Reading, SensorSpread>("readings", g => g
                .Key(s => s.Sensor, r => r.Sensor)
                .StddevSamp(s => s.Spread, r => r.Pressure)
                .StddevPop(s => s.SpreadPop, r => r.Pressure)
                .VarSamp(s => s.Variance, r => r.Hits)
                .VarPop(s => s.VariancePop, r => r.Temp)
                .Skewness(s => s.Skew, r => r.Temp)
                .Kurtosis(s => s.Kurt, r => r.Temp)
                .GeometricMean(s => s.GeoMean, r => r.Pressure));

        public IExecutable<SensorLines> GetSensorLines(IResolverContext context)
            => context.AthenaAggregate<Reading, SensorLines>("readings", g => g
                .Key(s => s.Sensor, r => r.Sensor)
                .Corr(s => s.Correlation, r => r.Pressure, r => r.Hits)
                .CovarPop(s => s.CovariancePop, r => r.Pressure, r => r.Hits)
                .CovarSamp(s => s.Covariance, r => r.Pressure, r => r.Hits)
                .RegrSlope(s => s.Slope, r => r.Temp, r => r.Hits)
                .RegrIntercept(s => s.Intercept, r => r.Temp, r => r.Hits));

        public IExecutable<SensorSpread> GetSensorVolatile(IResolverContext context)
            => context.AthenaAggregate<Reading, SensorSpread>("readings", g => g
                .Key(s => s.Sensor, r => r.Sensor)
                .StddevSamp(s => s.Spread, r => r.Pressure)
                .Having(s => s.Spread, AthenaComparison.GreaterThan, 2));

        [UseAthenaAggregation<Reading>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetReadingsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Reading>("readings").ExecuteAsync(ct);

        [UseAthenaAggregation<Reading>(
            Name = "Picked",
            Functions = AthenaAggregateFunctions.StddevPop | AthenaAggregateFunctions.Corr,
            AggregateFields = [nameof(Reading.Pressure), nameof(Reading.Hits), nameof(Reading.Note)])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPickedAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Reading>("readings").ExecuteAsync(ct);

        [UseAthenaAggregation<Reading>(Name = "OnlyStatistics", Functions = AthenaAggregateFunctions.Statistics)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetOnlyStatisticsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Reading>("readings").ExecuteAsync(ct);

        [UseAthenaAggregation<Reading>(Name = "OnlyCorrelations", Functions = AthenaAggregateFunctions.Correlations)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetOnlyCorrelationsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Reading>("readings").ExecuteAsync(ct);

        [UseAthenaAggregation<Note>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetNotesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Note>("notes").ExecuteAsync(ct);

        public IExecutable<Sensor> GetSensors(IResolverContext context) => context.AthenaQuery<Sensor>("sensors");
    }

    public class Reading
    {
        public string Id { get; set; } = string.Empty;

        public string? Sensor { get; set; }

        public decimal Pressure { get; set; }

        public double? Temp { get; set; }

        public int? Hits { get; set; }

        public string? Note { get; set; }

        public DateOnly Taken { get; set; }
    }

    public class Note
    {
        public string Id { get; set; } = string.Empty;

        public string? Text { get; set; }
    }

    public class Sensor
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelationAggregate<Reading>("readings", nameof(Id), nameof(Reading.Sensor))]
        public AthenaAggregateRow? Stats { get; set; }
    }

    public class SensorSpread
    {
        public string? Sensor { get; set; }

        public double? Spread { get; set; }

        public double? SpreadPop { get; set; }

        public double? Variance { get; set; }

        public double? VariancePop { get; set; }

        public double? Skew { get; set; }

        public double? Kurt { get; set; }

        public double? GeoMean { get; set; }
    }

    public class SensorLines
    {
        public string? Sensor { get; set; }

        public double? Correlation { get; set; }

        public double? CovariancePop { get; set; }

        public double? Covariance { get; set; }

        public double? Slope { get; set; }

        public double? Intercept { get; set; }
    }
}

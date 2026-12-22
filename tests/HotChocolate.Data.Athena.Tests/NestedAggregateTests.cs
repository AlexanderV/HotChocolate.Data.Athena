using System.Reflection;
using System.Text.Json;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// MIX-02: group by and aggregate the fields of a column that holds a row.
public class NestedAggregateTests
{
    private readonly FakeRunner _runner;

    // What the engine answers, when a test cares about the rows.
    private Func<string, AthenaResultSet>? _result;

    public NestedAggregateTests() => _runner = new FakeRunner { Handler = sql => _result?.Invoke(sql) ?? new AthenaResultSet([], []) };

    // ---- the schema

    [Fact]
    public async Task The_fields_of_a_row_are_keys_and_values_of_the_aggregation()
    {
        var schema = await SchemaAsync();

        var keys = Values(schema, "enum ShipmentField");

        foreach (var name in new[] { "ORIGIN_CITY", "ORIGIN_ZIP", "ORIGIN_COUNTRY", "ORIGIN_MOVED", "ORIGIN_GEO_LAT", "ORIGIN_GEO_LON", "TARGET_CITY", "SPOT_X", "ID", "LEVEL" })
        {
            Assert.Contains(name, keys);
        }

        // A row is no value, and neither are the fields the engine does not group by.
        foreach (var name in new[] { "ORIGIN", "ORIGIN_EXTRA", "ORIGIN_GEO", "STOPS", "LABELS", "LABELS_TAGS" })
        {
            Assert.DoesNotContain(name, keys.Split(", "));
        }

        var group = Block(schema, "type ShipmentAggregateKeys");

        Assert.Contains("originCity: String", group);
        Assert.Contains("originZip: Int", group);
        Assert.Contains("originGeoLat: Float", group);
        Assert.Contains("originMoved:", group);

        // Only what the function applies to: a text is not summed.
        var sum = Block(schema, "type ShipmentSumFields");

        Assert.Contains("originZip", sum);
        Assert.Contains("originGeoLat", sum);
        Assert.DoesNotContain("originCity", sum);
        Assert.Contains("originCity", Block(schema, "type ShipmentMaxFields"));
    }

    [Fact]
    public async Task A_row_that_holds_itself_is_followed_once_and_a_type_of_row_may_be_used_twice()
    {
        var keys = Values(await SchemaAsync(), "enum ShipmentField").Split(", ");

        Assert.Contains("CHAIN_NAME", keys);
        Assert.DoesNotContain("CHAIN_NEXT_NAME", keys);
        Assert.Contains("ROUTE_FROM_LAT", keys);
        Assert.Contains("ROUTE_TO_LAT", keys);
        Assert.DoesNotContain(keys, key => key.StartsWith("HOLLOW", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_row_the_library_cannot_map_has_no_fields_in_the_aggregation()
    {
        var schema = await SchemaAsync(typeof(FragileQuery));

        Assert.Contains("ID", Values(schema, "enum FragileField"));
        Assert.DoesNotContain("BROKEN", schema);
    }

    [Fact]
    public async Task What_a_row_does_not_hold_as_a_plain_value_is_not_offered()
    {
        var schema = await SchemaAsync();
        var keys = Values(schema, "enum ShipmentField").Split(", ");

        // A converter and an expression do not work on the field of a row, and the arrays of a row are not grouped by.
        Assert.DoesNotContain("CLOCK_AGE", keys);
        Assert.DoesNotContain("ORIGIN_UPPER", keys);
        Assert.DoesNotContain("LABELS_TAGS", keys);
        Assert.DoesNotContain("TAGGED_TAGS", keys);
        Assert.DoesNotContain("labelsTags", schema);
        Assert.DoesNotContain("taggedTags", schema);
        Assert.DoesNotContain("enum ShipmentElementField", schema);
    }

    [Fact]
    public async Task The_pair_of_a_dictionary_of_a_field_of_a_row_has_a_name_of_its_own()
    {
        var schema = await SchemaAsync();

        Assert.Matches(@"(?s)originCity\(.*?key: ShipmentField!.*?\): \[ShipmentOriginCityMapEntry!\]", Block(schema, "type ShipmentMapAggFields"));
        Assert.Contains("type ShipmentOriginGeoLatMapEntry", schema);

        await ExecuteAsync("{ shipmentsAggregate { mapAgg { originCity(key: ORIGIN_ZIP, limit: 3) { key value } } } }");

        Assert.Contains("""map_agg(CAST(("origin"."zip_code") AS varchar), ("origin"."city"))""", _runner.Sql);
    }

    [Fact]
    public async Task Two_values_of_the_enum_with_one_name_are_an_error_of_the_schema()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaAsync(typeof(CasedQuery)));

        Assert.Contains("`AbCd` and `Ab.CD` are both called `AB_CD`", error.Message);
    }

    [Fact]
    public async Task Two_fields_that_allow_different_rows_cannot_share_a_type()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaAsync(typeof(TwinQuery)));

        // Both keys are called `City` by their property: the rows tell them apart.
        Assert.Contains("allow different things", error.Message);
    }

    [Fact]
    public async Task The_settings_name_a_field_of_a_row_by_the_names_of_its_properties()
    {
        var schema = await SchemaAsync();

        Assert.Equal("ORIGIN_CITY, TARGET_CITY", Values(schema, "enum NarrowKeyField"));
        Assert.Equal("ORIGIN_ZIP", Values(schema, "enum NarrowValueField"));
    }

    [Fact]
    public async Task A_field_that_is_not_there_is_an_error_of_the_schema()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaAsync(typeof(WrongQuery)));

        Assert.Contains("Origin.Missing", error.Message);
    }

    [Fact]
    public async Task Two_fields_with_one_name_are_an_error_of_the_schema()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaAsync(typeof(ClashQuery)));

        Assert.Contains("Origin.City", error.Message);
        Assert.Contains("OriginCity", error.Message);
        Assert.Contains("originCity", error.Message);
    }

    // ---- the keys

    [Fact]
    public async Task The_groups_are_made_by_a_field_of_a_row()
    {
        _result = _ => new AthenaResultSet(["k_origin.city", "count"], [["Kyiv", "2"], ["Lviv", "1"], [null, "1"]]);

        var json = await ExecuteAsync("{ shipmentsAggregate(groupBy: [ORIGIN_CITY], order: [{ key: ORIGIN_CITY }]) { keys { originCity } count } }");

        Assert.Equal(
            """SELECT ("origin"."city") AS "k_origin.city", count(*) AS "count" FROM "shipments" GROUP BY ("origin"."city") ORDER BY ("origin"."city") ASC LIMIT 100""",
            _runner.Sql);
        Assert.Contains("\"originCity\": \"Kyiv\"", json);
        Assert.Contains("\"originCity\": null", json);
        Assert.Contains("\"count\": 2", json);
    }

    [Fact]
    public async Task A_row_in_a_row_and_a_row_without_field_names_are_keys_too()
    {
        await ExecuteAsync("{ shipmentsAggregate(groupBy: [ORIGIN_GEO_LAT, SPOT_Y, ORIGIN_ZIP]) { keys { originGeoLat spotY originZip } } }");

        Assert.Equal(
            """SELECT ("origin"."geo"."lat") AS "k_origin.geo.lat", ("spot"[2]) AS "k_spot.y", ("origin"."zip_code") AS "k_origin.zip_code" FROM "shipments" GROUP BY ("origin"."geo"."lat"), ("spot"[2]), ("origin"."zip_code") LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_field_of_a_row_that_is_char_is_grouped_without_its_padding()
    {
        await ExecuteAsync("{ shipmentsAggregate(groupBy: [ORIGIN_COUNTRY]) { keys { originCountry } } }");

        Assert.Contains("""GROUP BY rtrim(("origin"."country"))""", _runner.Sql);
    }

    [Fact]
    public async Task The_keys_of_one_row_are_told_apart_from_the_keys_of_another()
    {
        await ExecuteAsync("{ shipmentsAggregate(groupBy: [ORIGIN_CITY, TARGET_CITY]) { keys { originCity targetCity } } }");

        Assert.Contains(""""("origin"."city") AS "k_origin.city", ("target"."city") AS "k_target.city"""", _runner.Sql);
    }

    [Fact]
    public async Task The_default_keys_may_be_fields_of_a_row()
    {
        await ExecuteAsync("{ narrowAggregate { keys { originCity } count } }");

        Assert.Contains("""GROUP BY ("origin"."city")""", _runner.Sql);
    }

    [Fact]
    public async Task A_field_of_a_row_is_a_bucket_of_time()
    {
        await ExecuteAsync("{ shipmentsAggregate(timeBuckets: [{ field: ORIGIN_MOVED, unit: DAY }]) { keys { originMoved } count } }");

        Assert.Contains("""date_trunc('day', ("origin"."moved"))""", _runner.Sql);
    }

    [Fact]
    public async Task Subtotals_and_sets_name_the_fields_of_a_row()
    {
        await ExecuteAsync("{ shipmentsAggregate(groupBy: [ORIGIN_CITY, LEVEL], grouping: ROLLUP) { keys { originCity level } rolledUp { originCity level } count } }");

        // An expression cannot be a key of ROLLUP: it is computed in a derived table and grouped by its name there.
        Assert.Equal(
            """SELECT "athena_g1" AS "k_origin.city", "level" AS "k_level", grouping ("athena_g1") = 1 AS "g_origin.city", grouping ("level") = 1 AS "g_level", count(*) AS "count" FROM (SELECT *, ("origin"."city") AS "athena_g1" FROM "shipments") GROUP BY ROLLUP ("athena_g1", "level") LIMIT 100""",
            _runner.Sql);

        await ExecuteAsync("{ shipmentsAggregate(groupBy: [ORIGIN_CITY, LEVEL], groupingSets: [[ORIGIN_CITY], [LEVEL], []]) { keys { originCity level } count } }");

        Assert.Contains("GROUPING SETS", _runner.Sql);
    }

    [Fact]
    public async Task The_filter_of_the_rows_and_the_groups_name_the_same_row()
    {
        await ExecuteAsync(
            """{ shipmentsAggregate(where: { origin: { city: { eq: "Kyiv" } } }, groupBy: [ORIGIN_CITY]) { keys { originCity } count } }""");

        Assert.Contains("""WHERE "origin"."city" = 'Kyiv' GROUP BY ("origin"."city")""", _runner.Sql);
    }

    // ---- the values

    [Fact]
    public async Task A_field_of_a_row_is_summed_and_averaged_and_has_a_minimum()
    {
        _result = _ => new AthenaResultSet(["sum_origin.zip_code", "avg_origin.geo.lat", "max_origin.city"], [["30", "1.5", "Lviv"]]);

        var json = await ExecuteAsync(
            "{ shipmentsAggregate { sum { originZip } avg { originGeoLat } max { originCity } countDistinct { originCity } } }");

        Assert.Contains(""""sum(("origin"."zip_code")) AS "sum_origin.zip_code"""", _runner.Sql);
        Assert.Contains(""""avg(("origin"."geo"."lat")) AS "avg_origin.geo.lat"""", _runner.Sql);
        Assert.Contains(""""max(("origin"."city")) AS "max_origin.city"""", _runner.Sql);
        Assert.Contains(""""count(DISTINCT ("origin"."city")) AS "countdistinct_origin.city"""", _runner.Sql);
        Assert.Contains("\"originZip\": 30", json);
        Assert.Contains("\"originGeoLat\": 1.5", json);
        Assert.Contains("\"originCity\": \"Lviv\"", json);
    }

    [Fact]
    public async Task The_groups_are_filtered_and_sorted_by_what_a_row_holds()
    {
        await ExecuteAsync(
            """
            { shipmentsAggregate(
                groupBy: [TARGET_CITY],
                having: [{ function: SUM, field: ORIGIN_ZIP, gt: 5 }],
                order: [{ function: AVG, field: ORIGIN_GEO_LAT, direction: DESC }, { key: TARGET_CITY }]) { keys { targetCity } count } }
            """);

        Assert.Contains("""HAVING sum(("origin"."zip_code")) > 5""", _runner.Sql);
        Assert.Contains("""ORDER BY avg(("origin"."geo"."lat")) DESC, ("target"."city") ASC""", _runner.Sql);
    }

    [Fact]
    public async Task A_function_that_takes_a_column_takes_a_field_of_a_row()
    {
        var json = await ExecuteAsync(
            """{ shipmentsAggregate { maxBy { originCity(by: ORIGIN_ZIP) } arrayAgg { originCity(orderBy: ORIGIN_ZIP, direction: DESC, limit: 3) } approxPercentile(percentile: 0.9) { originZip } } }""");

        Assert.False(json.Contains("errors"), json);

        Assert.Contains("""max_by(("origin"."city"), ("origin"."zip_code"))""", _runner.Sql);
        Assert.Contains("""array_agg(("origin"."city") ORDER BY ("origin"."zip_code") DESC)""", _runner.Sql);
        Assert.Contains("""approx_percentile(("origin"."zip_code"), 0.9)""", _runner.Sql);
    }

    // ---- rights and masks

    [Fact]
    public async Task The_column_that_holds_the_row_needs_the_right_to_be_grouped_by()
    {
        var json = await ExecuteAsync(
            "{ shipmentsAggregate(groupBy: [ORIGIN_CITY]) { keys { originCity } count } }",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Group, nameof(Shipment.Origin))));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);

        // The other row is not forbidden, and the same row may be aggregated.
        await ExecuteAsync(
            "{ shipmentsAggregate(groupBy: [TARGET_CITY]) { keys { targetCity } sum { originZip } } }",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Group, nameof(Shipment.Origin))));

        Assert.Contains("""GROUP BY ("target"."city")""", _runner.Sql);
    }

    [Fact]
    public async Task The_column_that_holds_the_row_needs_the_right_to_be_aggregated()
    {
        var json = await ExecuteAsync(
            "{ shipmentsAggregate { sum { originZip } } }",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Aggregate, nameof(Shipment.Origin))));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);

        json = await ExecuteAsync(
            "{ shipmentsAggregate(having: [{ function: MAX, field: ORIGIN_ZIP, gt: 1 }]) { count } }",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Aggregate, nameof(Shipment.Origin))));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
    }

    [Fact]
    public async Task A_masked_row_is_grouped_and_aggregated_by_the_fields_of_its_mask()
    {
        await ExecuteAsync(
            "{ shipmentsAggregate(groupBy: [ORIGIN_CITY]) { keys { originCity } sum { originZip } } }",
            services => services.AddScoped<IAthenaColumnMasker>(_ => new OriginMasker()));

        // The mask is a NULL of the type of the row: the user sees one group with no city, whatever the rows hold.
        Assert.Contains(""""((IF(false, "origin"))."city") AS "k_origin.city"""", _runner.Sql);
        Assert.Contains("""sum(((IF(false, "origin"))."zip_code"))""", _runner.Sql);
        Assert.DoesNotContain("(\"origin\".", _runner.Sql);
    }

    // ---- the aggregates of the server

    [Fact]
    public async Task An_aggregate_of_the_server_reads_the_fields_of_a_row()
    {
        await ExecuteAsync("{ cityStats { city zips maxLat count } }");

        Assert.Contains(""""("origin"."city") AS "city"""", _runner.Sql);
        Assert.Contains(""""sum(("origin"."zip_code")) AS "zips"""", _runner.Sql);
        Assert.Contains(""""max(("origin"."geo"."lat")) AS "maxlat"""", _runner.Sql);
        Assert.Contains("""GROUP BY ("origin"."city")""", _runner.Sql);
    }

    [Fact]
    public void An_expression_that_does_not_end_in_a_field_of_a_row_is_refused()
    {
        var builder = new AthenaAggregateBuilder<Shipment, CityStats>();

        Assert.Throws<ArgumentException>(() => builder.Key(s => s.City, x => x.Origin!.City!.Substring(1)));
        Assert.Throws<ArgumentException>(() => builder.Key(s => s.City, x => x.Level.ToString().Substring(1)));
        Assert.Throws<ArgumentException>(() => builder.Key(s => s.City, x => x.Origin!.Extra.ToString()!));

        // A field that is not a column and a member of something that is no row.
        var hidden = Assert.Throws<ArgumentException>(() => builder.Key(s => s.City, x => x.Hollow!.Hidden));
        var plain = Assert.Throws<ArgumentException>(() => builder.Key(s => s.Count, x => x.Id.Length));

        Assert.Contains("not mapped", hidden.Message);
        Assert.Contains("not a row", plain.Message);

        // A member of the test is not a member of the entity, whatever it is called.
        Assert.Throws<ArgumentException>(() => builder.Key(s => s.City, x => Origin!.City));

        var computed = Assert.Throws<ArgumentException>(() => builder.Key(s => s.City, x => x.Origin!.Upper));

        Assert.Contains("expression", computed.Message);
    }

    [Fact]
    public void A_field_of_a_row_with_a_converter_is_refused_in_the_aggregate_of_the_server()
    {
        var builder = new AthenaAggregateBuilder<Shipment, CityStats>();

        var error = Assert.Throws<ArgumentException>(() => builder.Sum(s => s.Zips, x => x.Clock!.Age));

        Assert.Contains("converter", error.Message);
    }

    [Fact]
    public void A_field_of_a_masked_row_is_masked_too()
    {
        var map = AthenaEntityMap.For<Shipment>();
        var origin = map.GetColumn((Shipment s) => s.Origin);
        var fields = AthenaRowFields.Follow(origin, [typeof(Stop).GetProperty(nameof(Stop.City))!], ["Origin", "City"], out _)!;

        Assert.False(AthenaRowFields.Column(origin, origin, fields).IsMasked);
        Assert.True(AthenaRowFields.Column(origin, origin with { IsMasked = true }, fields).IsMasked);
    }

    // ---- support

    // Not a column of the entity, though it is called as one.
    private Stop? Origin => null;

    private async Task<string> SchemaAsync(Type? query = null)
        => (await CreateExecutorAsync(query ?? typeof(Query))).Schema.ToString().ReplaceLineEndings("\n");

    private async Task<string> ExecuteAsync(string query, Action<IServiceCollection>? services = null)
        => (await (await CreateExecutorAsync(typeof(Query), services)).ExecuteAsync(query)).ToJson();

    private Task<IRequestExecutor> CreateExecutorAsync(Type query, Action<IServiceCollection>? services = null)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);

        services?.Invoke(collection);

        return TestGateway.BuildAsync(collection
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .AddQueryType(query)
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering()
            .AddAthenaSorting());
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

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Shipment> GetShipments(IResolverContext context) => context.AthenaQuery<Shipment>("shipments");

        [UseAthenaAggregation<Shipment>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetShipmentsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Shipment>("shipments").ExecuteAsync(ct);

        [UseAthenaAggregation<Shipment>(
            Name = "Narrow",
            GroupByFields = ["Origin.City", "Target.City"],
            AggregateFields = ["Origin.Zip"],
            DefaultGroupBy = ["Origin.City"])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetNarrowAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Shipment>("shipments").ExecuteAsync(ct);

        public IExecutable<CityStats> GetCityStats(IResolverContext context)
            => context.AthenaAggregate<Shipment, CityStats>("shipments", g => g
                .Key(s => s.City, x => x.Origin!.City)
                .Sum(s => s.Zips, x => x.Origin!.Zip)
                .Max(s => s.MaxLat, x => x.Origin!.Geo!.Lat)
                .Count(s => s.Count));
    }

    public class WrongQuery
    {
        [UseAthenaAggregation<Shipment>(GroupByFields = ["Origin.Missing"])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetShipmentsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Shipment>("shipments").ExecuteAsync(ct);
    }

    public class FragileQuery
    {
        [UseAthenaAggregation<Fragile>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetFragileAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Fragile>("fragile").ExecuteAsync(ct);
    }

    public class CasedQuery
    {
        [UseAthenaAggregation<Cased>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetCasedAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Cased>("cased").ExecuteAsync(ct);
    }

    // Two fields with the name of one type, and a field of two rows that is called `City` in both.
    public class TwinQuery
    {
        [UseAthenaAggregation<Twin>(Name = "Twin", GroupByFields = ["Origin.City"])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetOriginAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Twin>("twins").ExecuteAsync(ct);

        [UseAthenaAggregation<Twin>(Name = "Twin", GroupByFields = ["Target.City"])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetTargetAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Twin>("twins").ExecuteAsync(ct);
    }

    public class ClashQuery
    {
        [UseAthenaAggregation<Clash>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetClashesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Clash>("clashes").ExecuteAsync(ct);
    }

    public class Shipment
    {
        public string Id { get; set; } = string.Empty;

        public int Level { get; set; }

        public Stop? Origin { get; set; }

        public Stop? Target { get; set; }

        public Spot? Spot { get; set; }

        public List<Stop>? Stops { get; set; }

        public Tagged? Labels { get; set; }

        public Clocked? Clock { get; set; }

        public Chain? Chain { get; set; }

        public Pair? Route { get; set; }

        public Hollow? Hollow { get; set; }

        public Tagged? Tagged { get; set; }
    }

    public class Clash
    {
        public string Id { get; set; } = string.Empty;

        public string? OriginCity { get; set; }

        public Stop? Origin { get; set; }
    }

    public class Stop
    {
        public string? City { get; set; }

        [AthenaColumn("zip_code")]
        public int Zip { get; set; }

        [AthenaColumn(FixedLength = true)]
        public string? Country { get; set; }

        public DateTime? Moved { get; set; }

        public Geo? Geo { get; set; }

        public JsonElement? Extra { get; set; }

        [AthenaExpression("upper(1)")]
        public string? Upper { get; set; }
    }

    public class Twin
    {
        public string Id { get; set; } = string.Empty;

        public Stop? Origin { get; set; }

        public Stop? Target { get; set; }
    }

    // Two names that differ in case: both are the value `ID`.
    public class Fragile
    {
        public string Id { get; set; } = string.Empty;

        public Broken? Broken { get; set; }
    }

    // Two names that are written differently and are one value of the enum: `AB_CD`.
    public class Cased
    {
        public string Id { get; set; } = string.Empty;

        public Ab? Ab { get; set; }

        public string? AbCd { get; set; }
    }

    public class Ab
    {
        // ReSharper disable once InconsistentNaming
        public string? CD { get; set; }
    }

    // A row that holds itself: it is followed once.
    public class Chain
    {
        public string? Name { get; set; }

        public Chain? Next { get; set; }
    }

    // One type of row in two fields: both are there.
    public class Pair
    {
        public Geo? From { get; set; }

        public Geo? To { get; set; }
    }

    // A row with nothing the engine can group by.
    public class Hollow
    {
        public object? Anything { get; set; }

        [AthenaIgnore]
        public string? Hidden { get; set; }
    }

    // A row the library cannot map: its arguments belong to no expression.
    public class Broken
    {
        [AthenaArgument("limit", typeof(int))]
        public int? Limit { get; set; }
    }

    public class Geo
    {
        public double Lat { get; set; }

        public double? Lon { get; set; }
    }

    [AthenaRow(Positional = true)]
    public class Spot
    {
        public double X { get; set; }

        public double Y { get; set; }
    }

    public class Tagged
    {
        public List<string>? Tags { get; set; }
    }

    public class Clocked
    {
        [AthenaConverter(typeof(SecondsConverter))]
        public TimeSpan Age { get; set; }
    }

    public sealed class SecondsConverter : AthenaValueConverter<TimeSpan, long>
    {
        public override TimeSpan FromStored(long stored) => TimeSpan.FromSeconds(stored);

        public override long ToStored(TimeSpan model) => (long)model.TotalSeconds;
    }

    public class CityStats
    {
        public string? City { get; set; }

        public long? Zips { get; set; }

        public double? MaxLat { get; set; }

        public long Count { get; set; }
    }

    private sealed class Forbid(AthenaColumnUsage usage, string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo info, AthenaColumnUsage used) => !(used == usage && info.Name == property);
    }

    private sealed class OriginMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => entityType == typeof(Shipment) && property.Name == nameof(Shipment.Origin) ? AthenaColumnMask.Null : null;
    }
}

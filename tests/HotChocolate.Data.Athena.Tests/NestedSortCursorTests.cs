using System.Text;
using System.Text.Json;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using GreenDonut.Data;
using HotChocolate.Data;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// MIX-08: cursor pages ordered by the fields of a column that holds a row.
public class NestedSortCursorTests
{
    private static readonly byte[] s_signing = "0123456789abcdef0123456789abcdef"u8.ToArray();

    private FakeRunner _runner = Runner(["id", "origin.city"], ["p-1", "Kyiv"], ["p-2", "Lviv"], ["p-3", null]);

    // ---- the first page

    [Fact]
    public async Task The_first_page_reads_the_field_of_the_row_and_its_cursors_hold_the_value()
    {
        var json = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { city: ASC } }]) { edges { cursor node { id } } pageInfo { hasNextPage } } }""");

        Assert.Equal(["""SELECT "id", "origin"."city" AS "origin.city" FROM "parcels" ORDER BY ("origin"."city") ASC, "id" ASC LIMIT 3"""], _runner.Statements);

        // The key is the field of the row and then the key of the entity, both in the cursor.
        Assert.Equal("""["Kyiv","p-1"]""", Decode(Edges(json)[0].GetProperty("cursor").GetString()!));
        Assert.Equal("""["Lviv","p-2"]""", Decode(Edges(json)[1].GetProperty("cursor").GetString()!));
        Assert.Contains("\"hasNextPage\": true", json);
    }

    [Fact]
    public async Task A_row_without_a_value_has_null_in_its_cursor()
    {
        var json = await ExecuteAsync("""{ parcels(first: 3, order: [{ origin: { city: ASC } }]) { edges { cursor } } }""");

        Assert.Equal("""[null,"p-3"]""", Decode(Edges(json)[2].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task A_field_of_a_row_of_a_row_is_read_and_ordered_too()
    {
        Rows(["id", "origin.geo.lat"], ["p-1", "1.5"], ["p-2", "2.25"]);

        var json = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { geo: { lat: DESC } } }]) { edges { cursor } } }""");

        Assert.Equal(
            ["""SELECT "id", "origin"."geo"."lat" AS "origin.geo.lat" FROM "parcels" ORDER BY ("origin"."geo"."lat") DESC, "id" ASC LIMIT 3"""],
            _runner.Statements);
        Assert.Equal("""[2.25,"p-2"]""", Decode(Edges(json)[1].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task A_row_that_is_selected_too_is_paged_by_its_field_all_the_same()
    {
        Rows(["id", "origin", "origin.city"], ["p-1", """{"city":"Kyiv","zip_code":1}""", "Kyiv"], ["p-2", """{"city":"Lviv","zip_code":2}""", "Lviv"]);

        var json = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { city: ASC } }]) { edges { cursor node { id origin { city } } } } }""");

        // The row is selected under its own name, so the key is sorted by the name of its select item.
        Assert.Equal(
            ["""SELECT "id", CAST(IF("origin" IS NULL, NULL, map_from_entries(ARRAY[ROW('city', CAST("origin"."city" AS JSON))])) AS JSON) AS "origin", "origin"."city" AS "origin.city" FROM "parcels" ORDER BY "origin.city" ASC, "id" ASC LIMIT 3"""],
            _runner.Statements);
        Assert.Equal("""["Lviv","p-2"]""", Decode(Edges(json)[1].GetProperty("cursor").GetString()!));
        Assert.Contains("\"city\": \"Kyiv\"", json);

        // The condition of the next page is on the column, which the output names do not hide.
        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ parcels(first: 2, after: "{{Encode("""["Lviv","p-2"]""")}}", order: [{ origin: { city: ASC } }]) { nodes { id origin { city } } } }""");

        Assert.Contains("""WHERE ((("origin"."city") > 'Lviv' OR ("origin"."city") IS NULL) OR""", _runner.Sql);
    }

    // ---- the next pages

    [Fact]
    public async Task The_page_after_a_cursor_continues_behind_the_value_of_the_field_and_the_key()
    {
        await ExecuteAsync($$"""{ parcels(first: 2, after: "{{Encode("""["Kyiv","p-1"]""")}}", order: [{ origin: { city: ASC } }]) { nodes { id } } }""");

        Assert.Equal(
            [
                """SELECT "id", "origin"."city" AS "origin.city" FROM "parcels" WHERE ((("origin"."city") > 'Kyiv' OR ("origin"."city") IS NULL) OR (("origin"."city") = 'Kyiv' AND "id" > 'p-1')) ORDER BY ("origin"."city") ASC, "id" ASC LIMIT 3"""
            ],
            _runner.Statements);
    }

    [Fact]
    public async Task The_page_after_a_row_without_a_value_continues_among_the_rows_without_one()
    {
        await ExecuteAsync($$"""{ parcels(first: 2, after: "{{Encode("""[null,"p-3"]""")}}", order: [{ origin: { city: ASC } }]) { nodes { id } } }""");

        Assert.Equal(
            [
                """SELECT "id", "origin"."city" AS "origin.city" FROM "parcels" WHERE (("origin"."city") IS NULL AND "id" > 'p-3') ORDER BY ("origin"."city") ASC, "id" ASC LIMIT 3"""
            ],
            _runner.Statements);
    }

    [Fact]
    public async Task A_number_in_a_cursor_is_a_number_in_the_condition()
    {
        await ExecuteAsync($$"""{ parcels(first: 2, after: "{{Encode("""[1.5,"p-1"]""")}}", order: [{ origin: { geo: { lat: ASC } } }]) { nodes { id } } }""");

        Assert.Contains("""("origin"."geo"."lat") > 1.5""", _runner.Sql);
    }

    [Fact]
    public async Task A_column_of_the_row_with_a_name_of_its_own_is_read_by_that_name()
    {
        Rows(["id", "origin.zip_code"], ["p-1", "10"], ["p-2", "20"]);

        var json = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { zip: ASC } }]) { edges { cursor } } }""");

        Assert.Equal("""[20,"p-2"]""", Decode(Edges(json)[1].GetProperty("cursor").GetString()!));

        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ parcels(first: 2, after: "{{Encode("""[20,"p-2"]""")}}", order: [{ origin: { zip: ASC } }]) { nodes { id } } }""");

        Assert.Contains("""("origin"."zip_code") > 20""", _runner.Sql);
    }

    [Fact]
    public async Task A_field_that_cannot_be_null_has_null_in_the_cursor_where_the_row_has_none()
    {
        // The row `origin` is null: its field has no value though the property is a number that cannot be.
        Rows(["id", "origin.geo.lat"], ["p-1", "1.5"], ["p-2", null]);

        var json = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { geo: { lat: ASC } } }]) { edges { cursor } } }""");

        Assert.Equal("""[null,"p-2"]""", Decode(Edges(json)[1].GetProperty("cursor").GetString()!));

        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ parcels(first: 2, after: "{{Encode("""[null,"p-2"]""")}}", order: [{ origin: { geo: { lat: ASC } } }]) { nodes { id } } }""");

        Assert.Contains("""(("origin"."geo"."lat") IS NULL AND "id" > 'p-2')""", _runner.Sql);
    }

    [Fact]
    public async Task The_select_item_of_the_key_is_found_whatever_the_case_the_engine_answers_in()
    {
        Rows(["ID", "ORIGIN.CITY"], ["p-1", "Kyiv"], ["p-2", "Lviv"]);

        var json = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { city: ASC } }]) { edges { cursor } } }""");

        Assert.Equal("""["Lviv","p-2"]""", Decode(Edges(json)[1].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task A_result_without_the_select_item_of_the_key_has_the_value_the_row_of_the_entity_holds()
    {
        // The engine answers with the row itself: the field is read from the entity.
        Rows(["id", "origin"], ["p-1", """{"city":"Kyiv","zip_code":1}"""]);

        var json = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { city: ASC } }]) { edges { cursor } } }""");

        Assert.Equal("""["Kyiv","p-1"]""", Decode(Edges(json)[0].GetProperty("cursor").GetString()!));
    }

    // ---- the order of the client

    [Fact]
    public async Task A_descending_order_goes_down_from_the_cursor()
    {
        await ExecuteAsync($$"""{ parcels(first: 2, after: "{{Encode("""["Kyiv","p-1"]""")}}", order: [{ origin: { city: DESC } }]) { nodes { id } } }""");

        Assert.Contains("""ORDER BY ("origin"."city") DESC""", _runner.Sql);
        Assert.Contains("""(("origin"."city") < 'Kyiv' OR""", _runner.Sql);
    }

    [Fact]
    public async Task The_pages_backwards_go_the_other_way_and_their_cursors_are_the_same()
    {
        // The engine goes down from the cursor: the last rows before it come first.
        Rows(["id", "origin.city"], ["p-2", "Lviv"], ["p-1", "Kyiv"]);

        var json = await ExecuteAsync($$"""{ parcels(last: 2, before: "{{Encode("""["Nord","p-9"]""")}}", order: [{ origin: { city: ASC } }]) { edges { cursor } } }""");

        Assert.Equal(
            [
                """SELECT "id", "origin"."city" AS "origin.city" FROM "parcels" WHERE (("origin"."city") < 'Nord' OR (("origin"."city") = 'Nord' AND "id" < 'p-9')) ORDER BY ("origin"."city") DESC NULLS FIRST, "id" DESC LIMIT 3"""
            ],
            _runner.Statements);

        // The rows come back in the order of the client, whatever the order of the statement.
        Assert.Equal(["""["Kyiv","p-1"]""", """["Lviv","p-2"]"""], Edges(json).Select(e => Decode(e.GetProperty("cursor").GetString()!)));
    }

    [Fact]
    public async Task A_field_of_a_row_may_be_one_of_several_keys_of_the_order()
    {
        Rows(["id", "origin.city", "level", "origin.zip_code"], ["p-1", "Kyiv", "0", "10"], ["p-2", "Kyiv", "0", "20"]);

        var json = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { city: ASC } }, { level: DESC }, { origin: { zip: ASC } }]) { edges { cursor } } }""");

        Assert.Contains("""ORDER BY ("origin"."city") ASC, "level" DESC, ("origin"."zip_code") ASC, "id" ASC""", _runner.Sql);
        Assert.Equal("""["Kyiv",0,10,"p-1"]""", Decode(Edges(json)[0].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task A_key_of_several_columns_comes_behind_the_field_of_the_row()
    {
        Rows(["id", "zone", "origin.city"], ["p-1", "z-1", "Kyiv"], ["p-2", "z-1", "Lviv"]);

        var json = await ExecuteAsync("""{ keyedParcels(first: 2, order: [{ origin: { city: ASC } }]) { edges { cursor } } }""");

        Assert.Contains("""ORDER BY ("origin"."city") ASC, "zone" ASC, "id" ASC LIMIT 3""", _runner.Sql);
        Assert.Equal("""["Lviv","z-1","p-2"]""", Decode(Edges(json, "keyedParcels")[1].GetProperty("cursor").GetString()!));

        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ keyedParcels(first: 2, after: "{{Encode("""["Lviv","z-1","p-2"]""")}}", order: [{ origin: { city: ASC } }]) { nodes { id } } }""");

        Assert.Contains("""(("origin"."city") = 'Lviv' AND ("zone" > 'z-1' OR "zone" IS NULL))""", _runner.Sql);
        Assert.Contains("""(("origin"."city") = 'Lviv' AND "zone" = 'z-1' AND "id" > 'p-2')""", _runner.Sql);
    }

    // ---- what the cursor is checked against

    [Fact]
    public async Task A_value_of_another_type_is_not_a_cursor_of_the_field_of_the_row()
    {
        var json = await ExecuteAsync($$"""{ parcels(first: 2, after: "{{Encode("""["abc","p-1"]""")}}", order: [{ origin: { geo: { lat: ASC } } }]) { nodes { id } } }""");

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_cursor_of_another_number_of_values_is_not_a_cursor_of_the_order()
    {
        // The cursor of the order by the id only.
        var json = await ExecuteAsync($$"""{ parcels(first: 2, after: "{{Encode("""["p-1"]""")}}", order: [{ origin: { city: ASC } }]) { nodes { id } } }""");

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_signed_cursor_is_bound_to_the_field_of_the_row_it_was_made_for()
    {
        var first = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { city: ASC } }]) { edges { cursor } } }""", Signed);
        var cursor = Edges(first)[0].GetProperty("cursor").GetString()!;

        _runner.Statements.Clear();

        // The same order goes on from it.
        await ExecuteAsync($$"""{ parcels(first: 2, after: "{{cursor}}", order: [{ origin: { city: ASC } }]) { nodes { id } } }""", Signed);
        Assert.Contains("""> 'Kyiv'""", _runner.Sql);

        // Another field of the row, another direction and no order are not the order of the cursor.
        foreach (var other in new[] { "order: [{ origin: { zip: ASC } }]", "order: [{ origin: { city: DESC } }]", "order: [{ id: ASC }]", "order: [{ target: { city: ASC } }]" })
        {
            _runner.Statements.Clear();

            var json = await ExecuteAsync($$"""{ parcels(first: 2, after: "{{cursor}}", {{other}}) { nodes { id } } }""", Signed);

            Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
            Assert.Empty(_runner.Statements);
        }
    }

    [Fact]
    public async Task The_cursor_of_a_page_is_not_the_cursor_of_a_page_of_another_order_without_a_key_too()
    {
        // An unsigned cursor holds values and the number of them is what tells the orders apart.
        var first = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { city: ASC } }]) { edges { cursor } } }""");
        var cursor = Edges(first)[0].GetProperty("cursor").GetString()!;

        _runner.Statements.Clear();

        var json = await ExecuteAsync($$"""{ parcels(first: 2, after: "{{cursor}}") { nodes { id } } }""");

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
    }

    // ---- what the order is not for

    [Fact]
    public async Task The_total_count_is_the_count_of_the_rows_whatever_the_order()
    {
        var json = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { city: ASC } }]) { totalCount } }""");

        Assert.Contains("\"totalCount\": 5", json);
        Assert.Contains("SELECT count(*) FROM \"parcels\"", _runner.Statements);
    }

    [Fact]
    public async Task A_masked_row_is_ordered_by_what_the_client_sees_of_it()
    {
        // The engine answers with what the mask makes of the field: nothing.
        Rows(["id", "origin.city"], ["p-1", null], ["p-2", null]);

        var json = await ExecuteAsync(
            """{ parcels(first: 2, order: [{ origin: { city: ASC } }]) { edges { cursor } } }""",
            services: s => s.AddSingleton<IAthenaColumnMasker, OriginMasker>());

        Assert.Contains("(IF(false, \"origin\")).\"city\" AS \"origin.city\"", _runner.Sql);
        Assert.Equal("""[null,"p-1"]""", Decode(Edges(json)[0].GetProperty("cursor").GetString()!));

        // The next page compares what the mask makes of the field, never the value of the column.
        _runner.Statements.Clear();
        await ExecuteAsync(
            $$"""{ parcels(first: 2, after: "{{Encode("""[null,"p-1"]""")}}", order: [{ origin: { city: ASC } }]) { nodes { id } } }""",
            services: s => s.AddSingleton<IAthenaColumnMasker, OriginMasker>());

        Assert.Contains("""WHERE (((IF(false, "origin"))."city") IS NULL AND "id" > 'p-1')""", _runner.Sql);
        Assert.DoesNotContain("\"origin\".\"city\"", _runner.Sql);
    }

    [Fact]
    public async Task The_pages_by_offset_are_not_affected()
    {
        await ExecuteAsync("""{ parcelPage(take: 2, order: [{ origin: { city: ASC } }]) { items { id } } }""");

        Assert.Equal(["""SELECT "id" FROM "parcels" ORDER BY ("origin"."city") ASC LIMIT 3"""], _runner.Statements);
    }

    // ---- the connection of the rows of every parent

    [Fact]
    public async Task The_connection_of_the_rows_of_a_parent_is_ordered_by_a_field_of_a_row_and_pages_on()
    {
        _runner = new FakeRunner
        {
            Handler = sql => sql.Contains("FROM \"zones\"", StringComparison.Ordinal)
                ? new AthenaResultSet(["id"], [["z-1"], ["z-2"]])
                : new AthenaResultSet(["id", "zone", "origin.city"], [["p-1", "z-1", "Kyiv"], ["p-2", "z-1", "Lviv"], ["p-3", "z-2", "Odesa"]])
        };

        var json = await ExecuteAsync("""{ zones { id parcels(first: 1, order: [{ origin: { city: ASC } }]) { edges { cursor node { id } } } } }""");

        var statement = _runner.Statements.Last(sql => sql.Contains("\"parcels\"", StringComparison.Ordinal));

        Assert.Contains("""row_number() OVER (PARTITION BY "zone" ORDER BY ("origin"."city") ASC, "id" ASC)""", statement);

        using var document = JsonDocument.Parse(json);
        var zones = document.RootElement.GetProperty("data").GetProperty("zones");

        Assert.Equal("""["Kyiv","p-1"]""", Decode(zones[0].GetProperty("parcels").GetProperty("edges")[0].GetProperty("cursor").GetString()!));
        Assert.Equal("""["Odesa","p-3"]""", Decode(zones[1].GetProperty("parcels").GetProperty("edges")[0].GetProperty("cursor").GetString()!));

        // The next page of every parent is behind the cursor.
        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ zones { id parcels(first: 1, after: "{{Encode("""["Kyiv","p-1"]""")}}", order: [{ origin: { city: ASC } }]) { nodes { id } } } }""");

        Assert.Contains(
            """((("origin"."city") > 'Kyiv' OR ("origin"."city") IS NULL) OR (("origin"."city") = 'Kyiv' AND "id" > 'p-1'))""",
            _runner.Statements.Last(sql => sql.Contains("\"parcels\"", StringComparison.Ordinal)));
    }

    // ---- the snapshot of a cursor (MIX-06)

    [Fact]
    public async Task The_pages_of_one_cursor_read_one_snapshot_whatever_the_field_of_the_row_they_follow()
    {
        _runner = new FakeRunner
        {
            Handler = sql => sql.Contains("$history", StringComparison.Ordinal)
                ? new AthenaResultSet(["made_current_at", "snapshot_id", "parent_id", "is_current_ancestor"], [["2024-01-15 10:00:00.000 UTC", "4001", null, "true"]])
                : new AthenaResultSet(["id", "origin.geo.lat"], [["p-1", "1.5"], ["p-2", null], ["p-3", "3"]])
        };

        void Pinned(AthenaOptions options)
        {
            Signed(options);
            options.SnapshotCursors = true;
        }

        var first = await ExecuteAsync("""{ parcels(first: 2, order: [{ origin: { geo: { lat: ASC } } }]) { edges { cursor } } }""", Pinned);

        Assert.Contains("""FOR VERSION AS OF 4001 ORDER BY ("origin"."geo"."lat") ASC, "id" ASC LIMIT 3""", _runner.Sql);

        // The snapshot is the last value of the cursor, behind the value of the field and the key; the next page obeys it.
        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ parcels(first: 2, after: "{{Edges(first)[0].GetProperty("cursor").GetString()}}", order: [{ origin: { geo: { lat: ASC } } }]) { nodes { id } } }""", Pinned);

        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("$history", StringComparison.Ordinal));
        Assert.Contains("""FOR VERSION AS OF 4001 WHERE ((("origin"."geo"."lat") > 1.5 OR""", _runner.Sql);

        // The cursor of the row without a value goes on the same way: the field cannot be null in the entity, but the cursor can.
        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ parcels(first: 2, after: "{{Edges(first)[1].GetProperty("cursor").GetString()}}", order: [{ origin: { geo: { lat: ASC } } }]) { nodes { id } } }""", Pinned);

        Assert.Contains("""FOR VERSION AS OF 4001 WHERE (("origin"."geo"."lat") IS NULL AND "id" > 'p-2')""", _runner.Sql);
    }

    // ---- the value a key has

    [Fact]
    public void The_value_of_a_key_is_read_from_the_properties_that_lead_to_it_where_the_query_did_not_read_it()
    {
        var item = Item(typeof(Parcel).GetProperty(nameof(Parcel.Origin))!, typeof(Stop).GetProperty(nameof(Stop.City))!);

        Assert.Equal("Kyiv", item.ReadValue(new Parcel { Origin = new Stop { City = "Kyiv" } }));
        Assert.Null(item.ReadValue(new Parcel { Origin = new Stop() }));

        // A row that is null has no field.
        Assert.Null(item.ReadValue(new Parcel()));
    }

    [Fact]
    public void The_value_of_a_field_of_a_row_may_be_null_though_the_property_is_a_number_that_cannot()
    {
        var path = new[] { typeof(Parcel).GetProperty(nameof(Parcel.Origin))!, typeof(Stop).GetProperty(nameof(Stop.Geo))!, typeof(Geo).GetProperty(nameof(Geo.Lat))! };

        Assert.Equal(typeof(double?), Item(path).ValueType);
        Assert.Equal(typeof(double?), Item(typeof(Parcel).GetProperty(nameof(Parcel.Origin))!, typeof(Stop).GetProperty(nameof(Stop.Geo))!, typeof(Geo).GetProperty(nameof(Geo.Lon))!).ValueType);
        Assert.Equal(typeof(string), Item(typeof(Parcel).GetProperty(nameof(Parcel.Origin))!, typeof(Stop).GetProperty(nameof(Stop.City))!).ValueType);

        // A column of the entity is what the property is.
        Assert.Equal(typeof(int), new AthenaSortItem(AthenaEntityMap.For<Parcel>().Columns.Single(c => c.Property.Name == nameof(Parcel.Level)), Descending: false).ValueType);
    }

    private static AthenaSortItem Item(params System.Reflection.PropertyInfo[] path)
        => new(new AthenaColumn(path[^1], "origin." + path[^1].Name, IsPartition: false, AthenaColumnKind.Scalar), Descending: false) { Path = path };

    // ---- the pages of a DataLoader

    [Fact]
    public async Task The_pages_of_a_data_loader_hold_the_field_of_the_row_too()
    {
        var factory = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .BuildServiceProvider()
            .GetRequiredService<IAthenaQueryFactory>();

        var sorting = new SortDefinition<Parcel>().AddAscending(p => p.Origin!.City).AddAscending(p => p.Id);
        var page = await factory.Query<Parcel>("parcels").With(new QueryContext<Parcel>(null, null, sorting)).ToPageAsync(new PagingArguments(first: 2));

        Assert.Equal("""["Lviv","p-2"]""", Decode(page.CreateCursor(page.Last!.Value)));
    }

    // What the engine answers to the pages of the test: the rows, and 5 for a count.
    private static FakeRunner Runner(string[] columns, params string?[][] rows)
        => new()
        {
            Handler = sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
                ? new AthenaResultSet(["_col0"], [["5"]])
                : new AthenaResultSet(columns, rows)
        };

    private void Rows(string[] columns, params string?[][] rows) => _runner = Runner(columns, rows);

    private static void Signed(AthenaOptions options) => options.CursorSigningKey = s_signing;

    private static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    private static string Decode(string cursor) => Encoding.UTF8.GetString(Convert.FromBase64String(cursor));

    private static JsonElement[] Edges(string json, string field = "parcels")
    {
        using var document = JsonDocument.Parse(json);

        return [.. document.RootElement.GetProperty("data").GetProperty(field).GetProperty("edges").EnumerateArray().Select(e => e.Clone())];
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);

        services?.Invoke(collection);

        var executor = await TestGateway.BuildAsync(collection
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering()
            .AddAthenaSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UsePaging(IncludeTotalCount = true)]
        [UseSorting]
        public Task<Connection<Parcel>> GetParcels(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Parcel>("parcels").ToConnectionAsync(context, p => p.Id, cancellationToken);

        [UsePaging]
        [UseSorting]
        public Task<Connection<Parcel>> GetKeyedParcels(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Parcel>("parcels").ToConnectionAsync(context, p => new { p.Zone, p.Id }, cancellationToken);

        [UseOffsetPaging]
        [UseSorting]
        public Task<CollectionSegment<Parcel>> GetParcelPage(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Parcel>("parcels").ToCollectionSegmentAsync(context, cancellationToken);

        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class Parcel
    {
        public string Id { get; set; } = string.Empty;

        public int Level { get; set; }

        public string? Zone { get; set; }

        public Stop? Origin { get; set; }

        public Stop? Target { get; set; }
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("parcels", nameof(Id), nameof(Parcel.Zone), AllowFullScan = true)]
        [UsePaging]
        [UseSorting]
        public Connection<Parcel> Parcels { get; set; } = null!;
    }

    private sealed class OriginMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, System.Reflection.PropertyInfo property)
            => entityType == typeof(Parcel) && property.Name == nameof(Parcel.Origin) ? AthenaColumnMask.Null : null;
    }

    public class Stop
    {
        public string? City { get; set; }

        [AthenaColumn("zip_code")]
        public int Zip { get; set; }

        public Geo? Geo { get; set; }
    }

    public class Geo
    {
        public double Lat { get; set; }

        public double? Lon { get; set; }
    }
}

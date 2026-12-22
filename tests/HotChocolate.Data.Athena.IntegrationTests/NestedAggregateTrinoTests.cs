using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// MIX-02: group by and aggregate the fields of a column that holds a row.
[Collection(TrinoCollection.Name)]
public class NestedAggregateTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_groups_are_made_by_a_field_of_a_row()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregate(groupBy: [ADDRESS_CITY], order: [{ key: ADDRESS_CITY }]) { keys { addressCity } count sum { addressZip } max { addressCity } } }");

        // The order that has no address is a group of its own (a row that is NULL has NULL fields), NULL comes last.
        Assert.Equal(
            "Kyiv=2/2003, Lviv=1/79000, Odesa=1/65000, =1/",
            Groups(data, "ordersAggregate", g => g.GetProperty("keys").GetProperty("addressCity"), g => g.GetProperty("sum").GetProperty("addressZip")));
    }

    [Fact]
    public async Task A_row_in_a_row_is_a_key_and_a_value()
    {
        var data = await trino.ExecuteAsync(
            "{ routesAggregate(groupBy: [LEG_FROM_STOP_CITY], order: [{ key: LEG_FROM_STOP_CITY }]) { keys { legFromStopCity } count sum { legKm } min { legFromStopZip } } }");

        Assert.Equal(
            "Kyiv=1/120.5, Lviv=1/540, =2/10",
            Groups(data, "routesAggregate", g => g.GetProperty("keys").GetProperty("legFromStopCity"), g => g.GetProperty("sum").GetProperty("legKm")));

        var kyiv = data.GetProperty("routesAggregate").EnumerateArray().Single(g => g.GetProperty("keys").GetProperty("legFromStopCity").GetString() == "Kyiv");

        Assert.Equal(1001, kyiv.GetProperty("min").GetProperty("legFromStopZip").GetInt32());
    }

    [Fact]
    public async Task A_field_of_a_row_that_is_char_is_grouped_without_its_padding()
    {
        var data = await trino.ExecuteAsync(
            "{ placesAggregate(groupBy: [ORIGIN_COUNTRY], order: [{ key: ORIGIN_COUNTRY }]) { keys { originCountry } count } }");

        Assert.Equal(
            "PL=1, UA=1, =2",
            string.Join(", ", data.GetProperty("placesAggregate").EnumerateArray().Select(g => $"{g.GetProperty("keys").GetProperty("originCountry").GetString()}={g.GetProperty("count").GetInt64()}")));
    }

    [Fact]
    public async Task The_groups_are_filtered_and_sorted_by_what_a_row_holds()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ordersAggregate(
                groupBy: [ADDRESS_CITY],
                having: [{ function: SUM, field: ADDRESS_ZIP, gt: 2000 }],
                order: [{ function: SUM, field: ADDRESS_ZIP, direction: DESC }]) { keys { addressCity } sum { addressZip } }
            }
            """);

        Assert.Equal(
            "Lviv=79000, Odesa=65000, Kyiv=2003",
            string.Join(", ", data.GetProperty("ordersAggregate").EnumerateArray().Select(g => $"{g.GetProperty("keys").GetProperty("addressCity").GetString()}={g.GetProperty("sum").GetProperty("addressZip").GetInt64()}")));
    }

    [Fact]
    public async Task The_subtotals_of_a_field_of_a_row_have_a_row_of_their_own()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregate(groupBy: [ADDRESS_CITY], grouping: ROLLUP) { keys { addressCity } rolledUp { addressCity } count } }");

        var rows = data.GetProperty("ordersAggregate").EnumerateArray().ToList();

        // 4 groups and the total, and only the total is rolled up.
        Assert.Equal(5, rows.Count);

        var total = rows.Single(r => r.GetProperty("rolledUp").GetProperty("addressCity").GetBoolean());

        Assert.Equal(5, total.GetProperty("count").GetInt64());
        Assert.Equal(JsonValueKind.Null, total.GetProperty("keys").GetProperty("addressCity").ValueKind);

        // The order that has no address is a group, but it is not a subtotal.
        var none = rows.Single(r => !r.GetProperty("rolledUp").GetProperty("addressCity").GetBoolean() && r.GetProperty("keys").GetProperty("addressCity").ValueKind == JsonValueKind.Null);

        Assert.Equal(1, none.GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task The_sets_may_name_the_fields_of_a_row()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregate(groupingSets: [[ADDRESS_CITY], []]) { keys { addressCity } count } }");

        Assert.Equal(5, data.GetProperty("ordersAggregate").GetArrayLength());
    }

    [Fact]
    public async Task The_filter_and_the_groups_name_the_same_row()
    {
        var data = await trino.ExecuteAsync(
            """{ ordersAggregate(where: { address: { zip: { gt: 1500 } } }, groupBy: [ADDRESS_CITY], order: [{ key: ADDRESS_CITY }]) { keys { addressCity } count } }""");

        Assert.Equal(
            "Lviv=1, Odesa=1",
            string.Join(", ", data.GetProperty("ordersAggregate").EnumerateArray().Select(g => $"{g.GetProperty("keys").GetProperty("addressCity").GetString()}={g.GetProperty("count").GetInt64()}")));
    }

    [Fact]
    public async Task A_masked_row_is_one_group_without_a_city()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregate(groupBy: [ADDRESS_CITY]) { keys { addressCity } count sum { addressZip } } }",
            configureServices: s => s.AddAthenaColumnMask<Order, Address?>(o => o.Address, AthenaColumnMask.Null));

        var groups = data.GetProperty("ordersAggregate");

        Assert.Equal(1, groups.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, groups[0].GetProperty("keys").GetProperty("addressCity").ValueKind);
        Assert.Equal(5, groups[0].GetProperty("count").GetInt64());
        Assert.Equal(JsonValueKind.Null, groups[0].GetProperty("sum").GetProperty("addressZip").ValueKind);
    }

    [Fact]
    public async Task An_aggregate_of_the_server_reads_the_fields_of_a_row()
    {
        var data = await trino.ExecuteAsync("{ cityTotals { city zips count } }");

        Assert.Equal(
            "=1/, Kyiv=2/2003, Lviv=1/79000, Odesa=1/65000",
            string.Join(", ", data.GetProperty("cityTotals").EnumerateArray()
                .Select(g => $"{g.GetProperty("city").GetString()}={g.GetProperty("count").GetInt64()}/{(g.GetProperty("zips").ValueKind == JsonValueKind.Null ? string.Empty : g.GetProperty("zips").GetInt64().ToString())}")
                .Order(StringComparer.Ordinal)));
    }

    private static string Groups(JsonElement data, string field, Func<JsonElement, JsonElement> key, Func<JsonElement, JsonElement> value)
        => string.Join(
            ", ",
            data.GetProperty(field).EnumerateArray()
                .Select(g => $"{(key(g).ValueKind == JsonValueKind.Null ? string.Empty : key(g).GetString())}={g.GetProperty("count").GetInt64()}{(value(g).ValueKind == JsonValueKind.Null ? "/" : "/" + value(g).GetRawText().Trim('"'))}"));
}

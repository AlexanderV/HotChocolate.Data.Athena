using System.Globalization;
using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-24
[Collection(TrinoCollection.Name)]
public class MapAggregateTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_values_of_a_group_come_as_entries_in_the_order_of_the_keys()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupBy: [ACCOUNT], order: [{ key: ACCOUNT }]) {
                keys { account }
                mapAgg {
                  qty(key: ID) { key value }
                  amount(key: ID) { key value }
                  note(key: ID) { key value }
                  day(key: ID, limit: 2) { key value }
                }
              }
            }
            """);

        var groups = data.GetProperty("ledgerAggregate").EnumerateArray().ToArray();

        Assert.Equal("l-1=1, l-2=2, l-3=1, l-4=3", Entries(groups[0], "qty"));
        Assert.Equal("l-5=4, l-6=6", Entries(groups[1], "qty"));
        Assert.Equal("l-1=10.00, l-2=20.00, l-3=-5.00, l-4=30.00", Entries(groups[0], "amount", "0.00"));

        // A value that is null stays an entry.
        Assert.Equal("l-1=first, l-2=second, l-3=, l-4=fourth", Entries(groups[0], "note"));

        // `limit` keeps the first entries by the key.
        Assert.Equal("l-1=2024-01-01, l-2=2024-01-02", Entries(groups[0], "day"));
    }

    [Fact]
    public async Task The_keys_of_other_types_are_text_and_a_key_that_repeats_has_one_entry()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupBy: [ACCOUNT], order: [{ key: ACCOUNT }]) {
                mapAgg {
                  byDay: qty(key: DAY, where: { kind: { eq: "sale" } }) { key }
                  byOk: qty(key: OK) { key }
                }
              }
            }
            """);

        var a = data.GetProperty("ledgerAggregate")[0].GetProperty("mapAgg");

        // The sales of `a` are on three days; the days and the flags are written as text.
        Assert.Equal("2024-01-01, 2024-01-02, 2024-01-03", string.Join(", ", a.GetProperty("byDay").EnumerateArray().Select(e => e.GetProperty("key").GetString())));
        Assert.Equal("false, true", string.Join(", ", a.GetProperty("byOk").EnumerateArray().Select(e => e.GetProperty("key").GetString())));
    }

    [Fact]
    public async Task A_group_without_rows_that_satisfy_the_condition_has_no_dictionary()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupBy: [ACCOUNT], order: [{ key: ACCOUNT }]) {
                mapAgg { qty(key: ID, where: { kind: { eq: "refund" } }) { key value } }
              }
            }
            """);

        var groups = data.GetProperty("ledgerAggregate").EnumerateArray().ToArray();

        Assert.Equal("l-3=1", Entries(groups[0], "qty"));
        // The engine gives NULL for no rows, not an empty map.
        Assert.Equal(JsonValueKind.Null, groups[1].GetProperty("mapAgg").GetProperty("qty").ValueKind);
    }

    private static string Entries(JsonElement group, string name, string format = "0")
        => string.Join(", ", group.GetProperty("mapAgg").GetProperty(name).EnumerateArray().Select(e =>
            $"{e.GetProperty("key").GetString()}="
            + e.GetProperty("value") switch
            {
                { ValueKind: JsonValueKind.Null } => string.Empty,
                { ValueKind: JsonValueKind.Number } number => number.GetDecimal().ToString(format, CultureInfo.InvariantCulture),
                var text => text.GetString()
            }));
}

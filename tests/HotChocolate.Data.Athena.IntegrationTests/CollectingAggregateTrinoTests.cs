using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-08
[Collection(TrinoCollection.Name)]
public class CollectingAggregateTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Lists_a_text_and_a_map_are_gathered_by_the_description()
    {
        var data = await trino.ExecuteAsync(
            "{ ledgerCollected { account topIds days notes amounts { key value } notes2 } }");

        Assert.Equal(
            [
                "a top=l-4,l-2 days=2024-01-02,2024-01-01,2024-01-02,2024-01-03 notes=first | second | fourth"
                    + " amounts=l-1:10.00,l-2:20.00,l-3:-5.00,l-4:30.00 notes2=first,second,fourth",
                "b top=l-6,l-5 days=2024-01-01,2024-01-03 notes=b1 | b2 amounts=l-5:40.00,l-6:60.00 notes2=b1,b2"
            ],
            data.GetProperty("ledgerCollected").EnumerateArray()
                .Select(g => $"{g.GetProperty("account").GetString()} top={Join(g, "topIds")} days={Join(g, "days")}"
                    + $" notes={g.GetProperty("notes").GetString()}"
                    + $" amounts={string.Join(",", g.GetProperty("amounts").EnumerateArray().Select(e => $"{e.GetProperty("key").GetString()}:{e.GetProperty("value").GetRawText()}").Order(StringComparer.Ordinal))}"
                    + $" notes2={Join(g, "notes2")}")
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_client_gathers_the_values_of_a_group()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupBy: [ACCOUNT], order: [{ key: ACCOUNT }]) {
                keys { account }
                arrayAgg {
                  top: id(orderBy: AMOUNT, direction: DESC, limit: 2)
                  day(orderBy: AMOUNT)
                  note(orderBy: AMOUNT)
                  all: id(limit: 1)
                }
                listAgg { note(orderBy: AMOUNT, separator: " | ") qty(separator: "+") }
              }
            }
            """);

        Assert.Equal(
            [
                "a top=l-4,l-2 day=2024-01-02,2024-01-01,2024-01-02,2024-01-03 note=first,second,fourth all=1 text=first | second | fourth qty=1+1+2+3",
                "b top=l-6,l-5 day=2024-01-01,2024-01-03 note=b1,b2 all=1 text=b1 | b2 qty=4+6"
            ],
            data.GetProperty("ledgerAggregate").EnumerateArray().Select(g =>
            {
                var array = g.GetProperty("arrayAgg");
                var list = g.GetProperty("listAgg");

                return $"{g.GetProperty("keys").GetProperty("account").GetString()} top={Join(array, "top")} day={Join(array, "day")}"
                    + $" note={Join(array, "note")} all={array.GetProperty("all").GetArrayLength()}"
                    + $" text={list.GetProperty("note").GetString()} qty={list.GetProperty("qty").GetString()}";
            }));
    }

    [Fact]
    public async Task A_group_without_values_has_no_list()
    {
        // Every row of the account `zzz` is filtered away: no group at all. Totals over an empty table are one group.
        var data = await trino.ExecuteAsync(
            """{ ledgerAggregate(where: { account: { eq: "zzz" } }) { arrayAgg { id } listAgg { id } } }""");

        var group = data.GetProperty("ledgerAggregate")[0];

        Assert.Equal(JsonValueKind.Null, group.GetProperty("arrayAgg").GetProperty("id").ValueKind);
        Assert.Equal(JsonValueKind.Null, group.GetProperty("listAgg").GetProperty("id").ValueKind);
    }

    private static string Join(JsonElement group, string name)
        => string.Join(",", group.GetProperty(name).EnumerateArray().Select(e => e.GetString()));
}

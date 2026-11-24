using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-25
[Collection(TrinoCollection.Name)]
public class RolledUpTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task A_subtotal_is_told_from_a_group_whose_key_is_null()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupBy: [NOTE], grouping: ROLLUP, order: [{ key: NOTE, nulls: FIRST }]) {
                keys { note }
                rolledUp { note }
                count
              }
            }
            """);

        var rows = data.GetProperty("ledgerAggregate").EnumerateArray()
            .Select(g => $"{g.GetProperty("keys").GetProperty("note").GetString() ?? "null"}"
                + $" rolledUp={g.GetProperty("rolledUp").GetProperty("note").GetBoolean()} count={g.GetProperty("count").GetInt64()}")
            .ToArray();

        // The note of `l-3` is null: it is a group of one row. The total has a null note too, and it is the one that is rolled up.
        Assert.Equal(2, rows.Count(r => r.StartsWith("null", StringComparison.Ordinal)));
        Assert.Contains("null rolledUp=False count=1", rows);
        Assert.Contains("null rolledUp=True count=6", rows);
        Assert.Contains("first rolledUp=False count=1", rows);
    }

    [Fact]
    public async Task The_marks_follow_the_sets_of_keys()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupingSets: [[ACCOUNT, KIND], [ACCOUNT], []], order: [{ key: ACCOUNT, nulls: FIRST }, { key: KIND, nulls: FIRST }]) {
                keys { account kind }
                rolledUp { account kind }
                count
              }
            }
            """);

        Assert.Equal(
            [
                "null/null account=True kind=True 6",
                "a/null account=False kind=True 4",
                "a/refund account=False kind=False 1",
                "a/sale account=False kind=False 3",
                "b/null account=False kind=True 2",
                "b/sale account=False kind=False 2"
            ],
            data.GetProperty("ledgerAggregate").EnumerateArray().Select(g =>
            {
                var keys = g.GetProperty("keys");
                var marks = g.GetProperty("rolledUp");

                return $"{keys.GetProperty("account").GetString() ?? "null"}/{keys.GetProperty("kind").GetString() ?? "null"}"
                    + $" account={marks.GetProperty("account").GetBoolean()} kind={marks.GetProperty("kind").GetBoolean()} {g.GetProperty("count").GetInt64()}";
            }));
    }

    [Fact]
    public async Task The_description_marks_its_subtotals()
    {
        var data = await trino.ExecuteAsync("{ ledgerMarked { note count isTotal } }");

        var rows = data.GetProperty("ledgerMarked").EnumerateArray()
            .Select(g => $"{g.GetProperty("note").GetString() ?? "null"}/{g.GetProperty("count").GetInt64()}/{g.GetProperty("isTotal").GetBoolean()}")
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            ["b1/1/False", "b2/1/False", "first/1/False", "fourth/1/False", "null/1/False", "null/6/True", "second/1/False"],
            rows);
    }
}

using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-23
[Collection(TrinoCollection.Name)]
public class FieldFilterTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task A_sum_sees_only_the_rows_of_its_condition()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupBy: [ACCOUNT], order: [{ key: ACCOUNT }]) {
                keys { account }
                sum {
                  all: qty
                  sales: qty(where: { kind: { eq: "sale" } })
                  refunds: qty(where: { kind: { eq: "refund" } })
                }
              }
            }
            """);

        // `a` has three sales (1 + 2 + 3) and a refund (1), `b` two sales (4 + 6) and no refund.
        Assert.Equal(
            "a all=7 sales=6 refunds=1, b all=10 sales=10 refunds=",
            string.Join(", ", data.GetProperty("ledgerAggregate").EnumerateArray().Select(g =>
            {
                var sum = g.GetProperty("sum");

                return $"{g.GetProperty("keys").GetProperty("account").GetString()}"
                    + $" all={Number(sum, "all")} sales={Number(sum, "sales")} refunds={Number(sum, "refunds")}";
            })));
    }

    [Fact]
    public async Task The_count_takes_a_condition_and_a_group_without_such_rows_counts_zero()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupBy: [ACCOUNT], order: [{ key: ACCOUNT }]) {
                keys { account }
                count
                refunds: count(where: { kind: { eq: "refund" } })
                big: count(where: { or: [{ qty: { gte: 4 } }, { amount: { lt: 0 } }] })
              }
            }
            """);

        Assert.Equal(
            "a 4/1/1, b 2/0/2",
            string.Join(", ", data.GetProperty("ledgerAggregate").EnumerateArray().Select(g =>
                $"{g.GetProperty("keys").GetProperty("account").GetString()} {g.GetProperty("count").GetInt64()}"
                + $"/{g.GetProperty("refunds").GetInt64()}/{g.GetProperty("big").GetInt64()}")));
    }

    [Fact]
    public async Task The_functions_of_two_columns_and_the_collecting_ones_take_a_condition()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupBy: [ACCOUNT], order: [{ key: ACCOUNT }]) {
                keys { account }
                maxBy { note(by: DAY, where: { kind: { eq: "sale" }, qty: { lt: 3 } }) }
                arrayAgg { note(orderBy: DAY, limit: 5, where: { kind: { eq: "sale" } }) }
                listAgg { note(orderBy: DAY, where: { kind: { eq: "sale" } }) }
                approxPercentile(percentile: 0.5) { qty(where: { kind: { eq: "sale" } }) }
                countDistinct { kind(where: { qty: { gte: 4 } }) }
              }
            }
            """);

        var groups = data.GetProperty("ledgerAggregate").EnumerateArray().ToArray();

        // `a`: two sales with a quantity below 3, the newest is `second`; `b` has none.
        Assert.Equal("second", groups[0].GetProperty("maxBy").GetProperty("note").GetString());
        Assert.Equal(JsonValueKind.Null, groups[1].GetProperty("maxBy").GetProperty("note").ValueKind);

        Assert.Equal(["first", "second", "fourth"], groups[0].GetProperty("arrayAgg").GetProperty("note").EnumerateArray().Select(n => n.GetString()));
        Assert.Equal(["b1", "b2"], groups[1].GetProperty("arrayAgg").GetProperty("note").EnumerateArray().Select(n => n.GetString()));

        Assert.Equal("first, second, fourth", groups[0].GetProperty("listAgg").GetProperty("note").GetString());
        Assert.Equal("b1, b2", groups[1].GetProperty("listAgg").GetProperty("note").GetString());

        Assert.Equal(2, groups[0].GetProperty("approxPercentile").GetProperty("qty").GetInt64());

        // Rows with a quantity from 4 up: none in `a`, one kind in `b`.
        Assert.Equal(0, groups[0].GetProperty("countDistinct").GetProperty("kind").GetInt64());
        Assert.Equal(1, groups[1].GetProperty("countDistinct").GetProperty("kind").GetInt64());
    }

    [Fact]
    public async Task The_other_fields_are_not_narrowed_by_the_condition_of_one()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupBy: [KIND], order: [{ key: KIND }]) {
                keys { kind }
                count
                sum { qty(where: { account: { eq: "a" } }) }
              }
            }
            """);

        // Sales: five rows, three of them in `a`; refunds: one row in `a`.
        Assert.Equal(
            "refund count=1 qty=1, sale count=5 qty=6",
            string.Join(", ", data.GetProperty("ledgerAggregate").EnumerateArray().Select(g =>
                $"{g.GetProperty("keys").GetProperty("kind").GetString()} count={g.GetProperty("count").GetInt64()} qty={Number(g.GetProperty("sum"), "qty")}")));
    }

    private static string Number(JsonElement element, string name)
        => element.GetProperty(name) is { ValueKind: not JsonValueKind.Null } value ? value.GetRawText() : string.Empty;
}

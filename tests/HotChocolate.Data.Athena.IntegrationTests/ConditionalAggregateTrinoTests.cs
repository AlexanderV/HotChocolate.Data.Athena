namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-06
[Collection(TrinoCollection.Name)]
public class ConditionalAggregateTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Rows_are_counted_and_summed_under_a_condition()
    {
        var data = await trino.ExecuteAsync(
            "{ ledgerConditions { account count refunds okCount allOk anyRefund saleTotal big } }");

        Assert.Equal(
            [
                "a count=4 refunds=1 ok=3 allOk=False anyRefund=True sales=60.00 big=1",
                "b count=2 refunds=0 ok=1 allOk=False anyRefund=False sales=100.00 big=2"
            ],
            data.GetProperty("ledgerConditions").EnumerateArray()
                .Select(g => $"{g.GetProperty("account").GetString()} count={g.GetProperty("count").GetInt64()}"
                    + $" refunds={g.GetProperty("refunds").GetInt64()} ok={g.GetProperty("okCount").GetInt64()}"
                    + $" allOk={g.GetProperty("allOk").GetBoolean()} anyRefund={g.GetProperty("anyRefund").GetBoolean()}"
                    + $" sales={g.GetProperty("saleTotal").GetRawText()} big={g.GetProperty("big").GetInt64()}")
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_client_asks_for_the_boolean_functions()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupBy: [ACCOUNT], order: [{ key: ACCOUNT }]) {
                keys { account }
                countIf { ok }
                boolAnd { ok }
                boolOr { ok }
              }
            }
            """);

        Assert.Equal(
            "a ok=3 and=False or=True, b ok=1 and=False or=True",
            string.Join(", ", data.GetProperty("ledgerAggregate").EnumerateArray().Select(g =>
                $"{g.GetProperty("keys").GetProperty("account").GetString()} ok={g.GetProperty("countIf").GetProperty("ok").GetInt64()}"
                + $" and={g.GetProperty("boolAnd").GetProperty("ok").GetBoolean()} or={g.GetProperty("boolOr").GetProperty("ok").GetBoolean()}")));
    }

    [Fact]
    public async Task Groups_are_kept_and_sorted_by_the_count_of_a_column()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(
                groupBy: [ACCOUNT]
                having: [{ function: COUNT_IF, field: OK, gte: 2 }]
              ) { keys { account } count }
            }
            """);

        var groups = data.GetProperty("ledgerAggregate");

        Assert.Equal(1, groups.GetArrayLength());
        Assert.Equal("a", groups[0].GetProperty("keys").GetProperty("account").GetString());

        var sorted = await trino.ExecuteAsync(
            "{ ledgerAggregate(groupBy: [ACCOUNT], order: [{ function: BOOL_OR, field: OK }, { key: ACCOUNT, direction: DESC }]) { keys { account } } }");

        Assert.Equal(
            "b,a",
            string.Join(",", sorted.GetProperty("ledgerAggregate").EnumerateArray().Select(g => g.GetProperty("keys").GetProperty("account").GetString())));
    }
}

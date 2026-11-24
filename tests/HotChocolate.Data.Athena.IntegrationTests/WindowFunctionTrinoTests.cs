using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-05
[Collection(TrinoCollection.Name)]
public class WindowFunctionTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Groups_are_ranked_totalled_and_compared_with_their_neighbours()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerWindows(order: [{ account: ASC }, { day: ASC }]) {
                account day total position running previous moving all
              }
            }
            """);

        Assert.Equal(
            [
                "a 2024-01-01 total=10.00 rank=3 running=10.00 previous= moving=10 all=55.00",
                "a 2024-01-02 total=15.00 rank=2 running=25.00 previous=10.00 moving=12.5 all=55.00",
                "a 2024-01-03 total=30.00 rank=1 running=55.00 previous=15.00 moving=22.5 all=55.00",
                "b 2024-01-01 total=40.00 rank=2 running=40.00 previous= moving=40 all=100.00",
                "b 2024-01-03 total=60.00 rank=1 running=100.00 previous=40.00 moving=50 all=100.00"
            ],
            data.GetProperty("ledgerWindows").EnumerateArray().Select(g =>
                $"{g.GetProperty("account").GetString()} {g.GetProperty("day").GetString()}"
                + $" total={Number(g, "total")} rank={g.GetProperty("position").GetInt64()}"
                + $" running={Number(g, "running")} previous={Number(g, "previous")}"
                + $" moving={Number(g, "moving")} all={Number(g, "all")}"));
    }

    [Fact]
    public async Task The_client_sorts_by_the_rank()
    {
        var data = await trino.ExecuteAsync(
            "{ ledgerWindows(order: [{ position: ASC }, { account: ASC }]) { account position } }");

        Assert.Equal(
            "a=1, b=1, a=2, b=2, a=3",
            string.Join(", ", data.GetProperty("ledgerWindows").EnumerateArray().Select(g =>
                $"{g.GetProperty("account").GetString()}={g.GetProperty("position").GetInt64()}")));
    }

    [Fact]
    public async Task A_window_follows_a_rollup_by_a_computed_column()
    {
        var data = await trino.ExecuteAsync("{ ledgerRolledUp { accountUpper count running } }");

        // The grand total has no key: NULLS FIRST puts it before the accounts.
        Assert.Equal(
            "=6/6, A=4/10, B=2/12",
            string.Join(", ", data.GetProperty("ledgerRolledUp").EnumerateArray()
                .Select(g => (Key: g.GetProperty("accountUpper").GetString() ?? string.Empty, g))
                .OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => $"{x.Key}={x.g.GetProperty("count").GetInt64()}/{x.g.GetProperty("running").GetInt64()}")));
    }

    private static string Number(JsonElement group, string name)
        => group.GetProperty(name) is { ValueKind: not JsonValueKind.Null } value ? value.GetRawText().Trim('"') : string.Empty;
}

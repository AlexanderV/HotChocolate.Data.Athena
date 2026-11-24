using System.Globalization;
using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-09
[Collection(TrinoCollection.Name)]
public class ComputedAggregateTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Averages_shares_and_rates_are_computed_from_the_aggregates()
    {
        var data = await trino.ExecuteAsync(
            "{ ledgerRatios(order: [{ account: ASC }]) { account total count average refundRate grand share percent level } }");

        var groups = data.GetProperty("ledgerRatios").EnumerateArray().ToArray();

        Assert.Equal(2, groups.Length);

        Assert.Equal("a", groups[0].GetProperty("account").GetString());
        Assert.Equal(13.75, Double(groups[0], "average"), 6);
        Assert.Equal(0.25, Double(groups[0], "refundRate"), 6);
        Assert.Equal(55.0 / 155.0, Double(groups[0], "share"), 6);
        Assert.Equal(35.5, Double(groups[0], "percent"), 6);
        Assert.Equal("many", groups[0].GetProperty("level").GetString());

        Assert.Equal(50.0, Double(groups[1], "average"), 6);
        Assert.Equal(0.0, Double(groups[1], "refundRate"), 6);
        Assert.Equal(64.5, Double(groups[1], "percent"), 6);
        Assert.Equal("few", groups[1].GetProperty("level").GetString());
    }

    [Fact]
    public async Task A_division_by_zero_is_null()
    {
        // Nothing matches: the totals are one group with no rows, so the divisor is zero and the sum is NULL.
        var data = await trino.ExecuteAsync(
            """{ ledgerRatioTotals(where: { account: { eq: "zzz" } }) { count total average refundRate } }""");

        var group = data.GetProperty("ledgerRatioTotals")[0];

        Assert.Equal(0, group.GetProperty("count").GetInt64());
        Assert.Equal(JsonValueKind.Null, group.GetProperty("average").ValueKind);
        Assert.Equal(JsonValueKind.Null, group.GetProperty("refundRate").ValueKind);
    }

    [Fact]
    public async Task Groups_are_kept_by_a_computed_value()
    {
        var data = await trino.ExecuteAsync("{ ledgerBigAverages { account average } }");

        var groups = data.GetProperty("ledgerBigAverages");

        Assert.Equal(1, groups.GetArrayLength());
        Assert.Equal("b", groups[0].GetProperty("account").GetString());
    }

    [Fact]
    public async Task An_expression_reads_the_key_of_a_rollup()
    {
        var data = await trino.ExecuteAsync("{ ledgerLabels { accountUpper label } }");

        Assert.Equal(
            "=, A=A!, B=B!",
            string.Join(", ", data.GetProperty("ledgerLabels").EnumerateArray()
                .Select(g => $"{g.GetProperty("accountUpper").GetString()}={g.GetProperty("label").GetString()}")
                .Order(StringComparer.Ordinal)));
    }

    private static double Double(JsonElement group, string name)
        => double.Parse(group.GetProperty(name).GetRawText(), CultureInfo.InvariantCulture);
}

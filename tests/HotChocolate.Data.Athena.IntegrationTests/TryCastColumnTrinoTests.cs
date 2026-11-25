using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-15: r-2 holds 'x', 'abc' and '2024-13-45', r-4 holds nothing.
[Collection(TrinoCollection.Name)]
public class TryCastColumnTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task A_value_that_does_not_fit_is_null_and_does_not_fail_the_query()
    {
        var data = await trino.ExecuteAsync("{ dirtyRows(order: [{ id: ASC }]) { id qty price day } }");

        var rows = data.GetProperty("dirtyRows").EnumerateArray()
            .Select(r => $"{r.GetProperty("id").GetString()}:{Show(r.GetProperty("qty"))}/{Show(r.GetProperty("price"))}/{Show(r.GetProperty("day"))}")
            .ToArray();

        Assert.Equal(["r-1:5/1.50/2024-01-05", "r-2:-/-/-", "r-3:7/2.25/2024-02-01", "r-4:-/-/-"], rows);
    }

    [Fact]
    public async Task A_condition_and_an_order_skip_what_does_not_fit()
    {
        var data = await trino.ExecuteAsync(
            "{ dirtyRows(where: { qty: { gt: 4 } }, order: [{ qty: DESC }]) { id qty } }");

        Assert.Equal("r-3 r-1", string.Join(" ", data.GetProperty("dirtyRows").EnumerateArray().Select(r => r.GetProperty("id").GetString())));
    }

    [Fact]
    public async Task An_aggregate_sums_the_values_that_fit()
    {
        var data = await trino.ExecuteAsync("{ dirtyRowsAggregate { sum { qty } count } }");

        var row = data.GetProperty("dirtyRowsAggregate")[0];

        Assert.Equal(12, row.GetProperty("sum").GetProperty("qty").GetInt64());
        Assert.Equal(4, row.GetProperty("count").GetInt64());
    }

    private static string Show(JsonElement value) => value.ValueKind == JsonValueKind.Null ? "-" : value.ToString();
}

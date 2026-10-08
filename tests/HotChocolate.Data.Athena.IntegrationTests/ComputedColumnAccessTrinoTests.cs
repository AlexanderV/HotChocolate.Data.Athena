using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SEC-15
[Collection(TrinoCollection.Name)]
public class ComputedColumnAccessTrinoTests(TrinoFixture trino)
{
    // The masked values sort differently from the real ones: emca, emca, xebolg, s'ti against acme, acme, globex, it's.
    private static readonly Action<IServiceCollection> s_reversed = s => s
        .AddAthenaColumnMask<Order, string?>(o => o.Customer, AthenaColumnMask.Sql("reverse({0})"));

    [Fact]
    public async Task A_computed_column_is_computed_from_the_masked_value()
    {
        var data = await trino.ExecuteAsync("{ orders(order: [{ id: ASC }]) { id customerUpper } }", configureServices: s_reversed);

        Assert.Equal(
            ["EMCA", "EMCA", "XEBOLG", null, "S'TI"],
            data.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("customerUpper").GetString()));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("id customer")]
    [InlineData("id customerUpper")]
    [InlineData("id customer customerUpper")]
    public async Task Rows_are_sorted_by_the_masked_value_whatever_is_selected(string selection)
    {
        var data = await trino.ExecuteAsync(
            $"{{ orders(order: [{{ customerUpper: ASC }}, {{ id: ASC }}]) {{ {selection} }} }}",
            configureServices: s_reversed);

        Assert.Equal(["o-1", "o-2", "o-5", "o-3", "o-4"], Ids(data.GetProperty("orders")));
    }

    [Fact]
    public async Task Filters_and_groups_see_the_masked_value()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              masked: orders(where: { customerUpper: { eq: "EMCA" } }, order: [{ id: ASC }]) { id }
              real: orders(where: { customerUpper: { eq: "ACME" } }) { id }
              ordersAggregate(groupBy: [CUSTOMER_UPPER], order: [{ key: CUSTOMER_UPPER }]) { keys { customerUpper } count }
            }
            """,
            configureServices: s_reversed);

        Assert.Equal(["o-1", "o-2"], Ids(data.GetProperty("masked")));
        Assert.Equal(0, data.GetProperty("real").GetArrayLength());
        Assert.Equal(
            ["EMCA:2", "S'TI:1", "XEBOLG:1", ":1"],
            data.GetProperty("ordersAggregate").EnumerateArray()
                .Select(g => $"{g.GetProperty("keys").GetProperty("customerUpper").GetString()}:{g.GetProperty("count").GetInt64()}"));
    }

    // A computed column over the stored form of a partition date, sorted by while the date is selected.
    [Fact]
    public async Task Sorting_by_a_column_computed_from_a_stored_partition_reads_the_stored_form()
    {
        var data = await trino.ExecuteAsync("{ dailyFormatted(order: [{ year: DESC }, { id: ASC }]) { id date } }");

        Assert.Equal(["d-5", "d-2", "d-3", "d-4", "d-1"], Ids(data.GetProperty("dailyFormatted")));
    }

    private static IEnumerable<string?> Ids(JsonElement rows) => rows.EnumerateArray().Select(row => row.GetProperty("id").GetString());
}

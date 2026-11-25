using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-14: the amounts are o-1 10.50, o-2 20.00, o-3 7.25, o-4 99.99, o-5 1.00.
[Collection(TrinoCollection.Name)]
public class ExpressionArgumentTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_value_of_the_argument_is_computed_by_the_engine()
    {
        var data = await trino.ExecuteAsync("{ pricedOrders(order: [{ id: ASC }]) { id amountTimes(factor: 1.5) } }");

        Assert.Equal(
            "o-1:15.75 o-2:30.00 o-3:10.88 o-4:149.99 o-5:1.50",
            string.Join(" ", data.GetProperty("pricedOrders").EnumerateArray().Select(o =>
                $"{o.GetProperty("id").GetString()}:{o.GetProperty("amountTimes").GetDecimal().ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}")));
    }

    [Fact]
    public async Task A_text_that_looks_like_sql_is_only_a_text()
    {
        var data = await trino.ExecuteAsync(
            """{ pricedOrders(order: [{ id: ASC }], where: { id: { eq: "o-1" } }) { tag(suffix: "'); DROP TABLE orders; --") } }""");

        Assert.Equal("o-1'); DROP TABLE orders; --", data.GetProperty("pricedOrders")[0].GetProperty("tag").GetString());
    }

    [Fact]
    public async Task The_default_is_used_and_the_value_goes_as_an_execution_parameter_when_the_server_uses_them()
    {
        var data = await trino.ExecuteAsync(
            """{ pricedOrders(where: { id: { eq: "o-2" } }) { tag amountTimes(factor: 2) } }""",
            o => o.UseExecutionParameters = true);

        var order = data.GetProperty("pricedOrders")[0];

        Assert.Equal("o-2-x", order.GetProperty("tag").GetString());
        Assert.Equal(40.00m, order.GetProperty("amountTimes").GetDecimal());
    }

    [Fact]
    public async Task A_value_outside_of_the_limits_never_reaches_the_engine()
    {
        trino.Runner.Statements.Clear();

        var executor = await trino.ExecuteRawAsync("{ pricedOrders { amountTimes(factor: 11) } }");

        Assert.Contains("ATHENA_ARGUMENT_OUT_OF_RANGE", executor);
        Assert.Empty(trino.Runner.Statements);
    }
}

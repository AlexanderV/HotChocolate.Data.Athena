using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-11: acme has o-1 (10.50) and o-2 (20.00), globex has o-3 (7.25); o-4 and o-5 have no customer in the table.
[Collection(TrinoCollection.Name)]
public class SqlSourceTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_client_filters_sorts_and_pages_the_select_of_the_server()
    {
        var data = await trino.ExecuteAsync(
            "{ customerSpend(minAmount: 5, order: [{ total: DESC }]) { totalCount items { customer total orders } } }");

        var page = data.GetProperty("customerSpend");

        Assert.Equal(2, page.GetProperty("totalCount").GetInt32());
        Assert.Equal("Acme Corp/30.50/2 Globex/7.25/1", Rows(page.GetProperty("items")));
    }

    [Fact]
    public async Task A_condition_of_the_client_works_on_what_the_select_computed()
    {
        var data = await trino.ExecuteAsync(
            "{ customerSpend(minAmount: 5, where: { orders: { gte: 2 } }) { totalCount items { customer total orders } } }");

        Assert.Equal("Acme Corp/30.50/2", Rows(data.GetProperty("customerSpend").GetProperty("items")));
        Assert.Equal(1, data.GetProperty("customerSpend").GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task The_value_of_the_server_is_a_literal_of_the_select()
    {
        // Above 10 only the orders o-1 and o-2 of acme are summed.
        var data = await trino.ExecuteAsync("{ customerSpend(minAmount: 10, order: [{ total: DESC }]) { items { customer total orders } } }");

        Assert.Equal("Acme Corp/30.50/2", Rows(data.GetProperty("customerSpend").GetProperty("items")));
    }

    [Fact]
    public async Task The_value_goes_as_an_execution_parameter_when_the_server_uses_them()
    {
        var data = await trino.ExecuteAsync(
            "{ customerSpend(minAmount: 10, order: [{ total: DESC }]) { items { customer total orders } } }",
            o => o.UseExecutionParameters = true);

        Assert.Equal("Acme Corp/30.50/2", Rows(data.GetProperty("customerSpend").GetProperty("items")));
    }

    private static string Rows(JsonElement items)
        => string.Join(" ", items.EnumerateArray().Select(r =>
            $"{r.GetProperty("customer").GetString()}/{r.GetProperty("total").GetDecimal().ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}/{r.GetProperty("orders").GetInt64()}"));
}

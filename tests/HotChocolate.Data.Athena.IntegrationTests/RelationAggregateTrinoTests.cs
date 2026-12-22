using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// MIX-03: acme has o-1 (10.50, qty 1, Kyiv) and o-2 (20.00, qty 5, Lviv), globex has o-3 (7.25, qty 2, Kyiv), initech has none.
[Collection(TrinoCollection.Name)]
public class RelationAggregateTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Every_customer_has_the_count_and_the_totals_of_its_orders()
    {
        trino.Runner.Statements.Clear();

        var data = await trino.ExecuteAsync(
            "{ customers(order: [{ id: ASC }]) { id orderStats { count sum { amount qty } max { qty } avg { amount } } } }");

        // The customers, and the orders of all of them in one statement.
        Assert.Equal(2, trino.Runner.Statements.Count);

        Assert.Equal(
            "acme:2/30.50/6/5/15.25 globex:1/7.25/2/2/7.25 initech:0////",
            Render(data, "orderStats", s => $"{s.GetProperty("count").GetInt64()}/{Raw(s, "sum", "amount")}/{Raw(s, "sum", "qty")}/{Raw(s, "max", "qty")}/{Raw(s, "avg", "amount")}"));
    }

    [Fact]
    public async Task A_customer_with_no_orders_counts_none_in_every_count_function()
    {
        var data = await trino.ExecuteAsync(
            "{ customers(where: { id: { eq: \"initech\" } }) { orderStats { count countDistinct { day } approxDistinct { customer } sum { qty } arrayAgg { day } } } }");

        var stats = data.GetProperty("customers")[0].GetProperty("orderStats");

        Assert.Equal(0, stats.GetProperty("count").GetInt64());
        Assert.Equal(0, stats.GetProperty("countDistinct").GetProperty("day").GetInt64());
        Assert.Equal(0, stats.GetProperty("approxDistinct").GetProperty("customer").GetInt64());
        Assert.Equal(JsonValueKind.Null, stats.GetProperty("sum").GetProperty("qty").ValueKind);
        Assert.Equal(JsonValueKind.Null, stats.GetProperty("arrayAgg").GetProperty("day").ValueKind);
    }

    [Fact]
    public async Task The_where_of_the_field_chooses_the_rows_of_every_customer()
    {
        var data = await trino.ExecuteAsync(
            "{ customers(order: [{ id: ASC }]) { id orderStats(where: { qty: { gt: 1 } }) { count sum { qty } } } }");

        Assert.Equal(
            "acme:1/5 globex:1/2 initech:0/",
            Render(data, "orderStats", s => $"{s.GetProperty("count").GetInt64()}/{Raw(s, "sum", "qty")}"));
    }

    [Fact]
    public async Task The_where_of_a_function_counts_part_of_the_rows()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              customers(order: [{ id: ASC }]) {
                id
                orderStats { all: count big: count(where: { amount: { gt: 15 } }) }
              }
            }
            """);

        Assert.Equal(
            "acme:2/1 globex:1/0 initech:0/0",
            Render(data, "orderStats", s => $"{s.GetProperty("all").GetInt64()}/{s.GetProperty("big").GetInt64()}"));
    }

    [Fact]
    public async Task The_condition_of_the_relation_holds_for_the_aggregate()
    {
        var data = await trino.ExecuteAsync(
            "{ customers(order: [{ id: ASC }]) { id bigOrderStats { count sum { amount } } } }");

        Assert.Equal(
            "acme:1/20.00 globex:0/ initech:0/",
            Render(data, "bigOrderStats", s => $"{s.GetProperty("count").GetInt64()}/{Raw(s, "sum", "amount")}"));
    }

    [Fact]
    public async Task The_fields_of_a_row_of_the_orders_are_aggregated_too()
    {
        var data = await trino.ExecuteAsync(
            "{ customers(order: [{ id: ASC }]) { id orderStats { sum { addressZip } max { addressCity } } } }");

        Assert.Equal(
            "acme:80001/Lviv globex:1002/Kyiv initech:/",
            Render(data, "orderStats", s => $"{Raw(s, "sum", "addressZip")}/{Raw(s, "max", "addressCity")}"));
    }

    [Fact]
    public async Task The_row_filters_and_the_column_masks_hold_for_the_orders()
    {
        var data = await trino.ExecuteAsync(
            "{ customers(order: [{ id: ASC }]) { id orderStats { count } } }",
            configureServices: s => s.AddAthenaRowFilter<Order>((filter, _) => filter.Where(o => o.Qty, 5)));

        Assert.Equal(
            "acme:1 globex:0 initech:0",
            Render(data, "orderStats", s => s.GetProperty("count").GetInt64().ToString()));
    }

    [Fact]
    public async Task The_customers_of_a_page_share_one_statement_whatever_their_number()
    {
        trino.Runner.Statements.Clear();

        var data = await trino.ExecuteAsync("{ customers { id orderStats { count } bigOrderStats { count } } }");

        Assert.Equal(3, data.GetProperty("customers").GetArrayLength());

        // The customers and one statement for each of the two aggregates.
        Assert.Equal(3, trino.Runner.Statements.Count);
    }

    private static string Raw(JsonElement stats, string function, string field)
        => stats.GetProperty(function).GetProperty(field) is { ValueKind: not JsonValueKind.Null } value
            ? value.ToString()
            : string.Empty;

    private static string Render(JsonElement data, string field, Func<JsonElement, string> value)
        => string.Join(" ", data.GetProperty("customers").EnumerateArray().Select(customer =>
            $"{customer.GetProperty("id").GetString()}:{value(customer.GetProperty(field))}"));
}

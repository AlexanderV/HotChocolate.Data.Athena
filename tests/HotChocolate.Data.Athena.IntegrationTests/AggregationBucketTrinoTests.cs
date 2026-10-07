using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-03
[Collection(TrinoCollection.Name)]
public class AggregationBucketTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Orders_are_counted_per_day()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ordersAggregate(timeBuckets: [{ field: CREATED, unit: DAY }], order: [{ key: CREATED, direction: DESC }]) {
                keys { created }
                count
                sum { qty }
              }
            }
            """);

        Assert.Equal(
            "2024-01-17T00:00:00Z=1/3, 2024-01-16T00:00:00Z=2/11, 2024-01-15T00:00:00Z=2/6",
            Describe(data));
    }

    [Fact]
    public async Task The_day_starts_where_the_time_zone_says()
    {
        // 23:59:59 of the 16th is already the 17th in Kyiv.
        var data = await trino.ExecuteAsync(
            """
            {
              ordersAggregate(
                timeBuckets: [{ field: CREATED, unit: DAY, timeZone: "Europe/Kyiv" }]
                order: [{ key: CREATED }]
              ) { keys { created } count sum { qty } }
            }
            """);

        Assert.Equal(
            "2024-01-15T00:00:00+02:00=2/6, 2024-01-16T00:00:00+02:00=1/2, 2024-01-17T00:00:00+02:00=2/12",
            Describe(data));

        var offset = await trino.ExecuteAsync(
            """
            { ordersAggregate(timeBuckets: [{ field: CREATED, unit: MONTH, timeZone: "-05:00" }]) { keys { created } count } }
            """);

        Assert.Equal(
            "2024-01-01T00:00:00-05:00",
            offset.GetProperty("ordersAggregate")[0].GetProperty("keys").GetProperty("created").GetString());
    }

    [Fact]
    public async Task A_bucket_and_a_column_group_together_with_subtotals()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ordersAggregate(
                timeBuckets: [{ field: CREATED, unit: WEEK }]
                groupBy: [CUSTOMER]
                grouping: ROLLUP
                order: [{ key: CREATED, nulls: FIRST }, { key: CUSTOMER, nulls: FIRST }]
              ) { keys { created customer } count }
            }
            """);

        var groups = data.GetProperty("ordersAggregate");

        // The grand total, the total of the week, then the customers of the week; the order without a customer
        // shares the NULL key with the total of the week.
        Assert.Equal(6, groups.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, groups[0].GetProperty("keys").GetProperty("created").ValueKind);
        Assert.Equal(5, groups[0].GetProperty("count").GetInt64());
        Assert.Equal("2024-01-15T00:00:00Z", groups[1].GetProperty("keys").GetProperty("created").GetString());
        Assert.Equal(JsonValueKind.Null, groups[1].GetProperty("keys").GetProperty("customer").ValueKind);
        Assert.Equal("it's", groups[5].GetProperty("keys").GetProperty("customer").GetString());
    }

    [Fact]
    public async Task Subtotals_by_a_computed_column()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ordersAggregate(
                groupBy: [CUSTOMER_UPPER]
                grouping: CUBE
                order: [{ function: COUNT, direction: DESC }, { key: CUSTOMER_UPPER, nulls: LAST }]
              ) { keys { customerUpper } count }
            }
            """);

        Assert.Equal(
            "=5, ACME=2, GLOBEX=1, IT'S=1, =1",
            string.Join(", ", data.GetProperty("ordersAggregate").EnumerateArray().Select(g =>
                $"{g.GetProperty("keys").GetProperty("customerUpper").GetString()}={g.GetProperty("count").GetInt64()}")));
    }

    [Fact]
    public async Task Percentiles_of_whole_and_decimal_numbers()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ordersAggregate {
                median: approxPercentile { qty }
                lowest: approxPercentile(percentile: 0) { qty amount }
                highest: approxPercentile(percentile: 1) { qty amount }
              }
            }
            """);

        var totals = data.GetProperty("ordersAggregate")[0];

        Assert.Equal(3, totals.GetProperty("median").GetProperty("qty").GetInt64());
        Assert.Equal(1, totals.GetProperty("lowest").GetProperty("qty").GetInt64());
        Assert.Equal(1.00, totals.GetProperty("lowest").GetProperty("amount").GetDouble());
        Assert.Equal(9, totals.GetProperty("highest").GetProperty("qty").GetInt64());
        Assert.Equal(99.99, totals.GetProperty("highest").GetProperty("amount").GetDouble());
    }

    [Fact]
    public async Task Percentiles_filter_and_sort_the_groups()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ordersAggregate(
                groupBy: [DAY]
                having: [{ function: APPROX_PERCENTILE, field: QTY, percentile: 1, gte: 5 }]
                order: [{ function: APPROX_PERCENTILE, field: AMOUNT, percentile: 1, direction: DESC, nulls: LAST }]
              ) { keys { day } }
            }
            """);

        // The biggest qty: 5 on the 15th, 9 on the 16th, 3 on the 17th.
        Assert.Equal(
            ["2024-01-16", "2024-01-15"],
            data.GetProperty("ordersAggregate").EnumerateArray().Select(g => g.GetProperty("keys").GetProperty("day").GetString()));
    }

    [Fact]
    public async Task Nulls_go_first_or_last()
    {
        var first = await trino.ExecuteAsync(
            "{ ordersAggregate(groupBy: [CUSTOMER], order: [{ key: CUSTOMER, nulls: FIRST }]) { keys { customer } } }");
        var last = await trino.ExecuteAsync(
            "{ ordersAggregate(groupBy: [CUSTOMER], order: [{ key: CUSTOMER, direction: DESC, nulls: LAST }]) { keys { customer } } }");

        Assert.Equal(JsonValueKind.Null, first.GetProperty("ordersAggregate")[0].GetProperty("keys").GetProperty("customer").ValueKind);
        Assert.Equal(JsonValueKind.Null, last.GetProperty("ordersAggregate")[3].GetProperty("keys").GetProperty("customer").ValueKind);
        Assert.Equal("it's", last.GetProperty("ordersAggregate")[0].GetProperty("keys").GetProperty("customer").GetString());
    }

    [Fact]
    public async Task The_percentile_of_a_wide_decimal_keeps_its_digits()
    {
        var data = await trino.ExecuteAsync("{ accountsAggregate { approxPercentile(percentile: 1) { balance } } }");
        var highest = data.GetProperty("accountsAggregate")[0].GetProperty("approxPercentile").GetProperty("balance").GetDouble();

        // A real has seven digits, a double sixteen.
        var expected = await trino.Runner.ExecuteAsync("SELECT CAST(max(balance) AS double) FROM memory.default.accounts");

        Assert.Equal(double.Parse(expected.Rows[0][0]!, System.Globalization.CultureInfo.InvariantCulture), highest);
    }

    private static string Describe(JsonElement data)
        => string.Join(", ", data.GetProperty("ordersAggregate").EnumerateArray().Select(g =>
            $"{g.GetProperty("keys").GetProperty("created").GetString()}={g.GetProperty("count").GetInt64()}/{g.GetProperty("sum").GetProperty("qty").GetInt64()}"));
}

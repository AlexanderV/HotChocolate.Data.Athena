using System.Globalization;
using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-22
[Collection(TrinoCollection.Name)]
public class WindowFilterTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_best_groups_of_every_window_are_kept()
    {
        var data = await trino.ExecuteAsync(
            "{ ledgerTopDays(order: [{ account: ASC }, { position: ASC }]) { items { account day total position } } }");

        // Account `a` has the days 10, 15 and 30, `b` has 40 and 60: two best of each, and only totals from 15 up.
        Assert.Equal(
            ["a 2024-01-03 30.00 1", "a 2024-01-02 15.00 2", "b 2024-01-03 60.00 1", "b 2024-01-01 40.00 2"],
            data.GetProperty("ledgerTopDays").GetProperty("items").EnumerateArray().Select(g =>
                $"{g.GetProperty("account").GetString()} {g.GetProperty("day").GetString()}"
                + $" {g.GetProperty("total").GetDecimal().ToString("0.00", CultureInfo.InvariantCulture)} {g.GetProperty("position").GetInt64()}"));
    }

    [Fact]
    public async Task The_groups_are_counted_and_paged_after_the_condition()
    {
        var data = await trino.ExecuteAsync(
            "{ ledgerTopDays(order: [{ total: DESC }], skip: 1, take: 2) { items { total } totalCount } }");

        var page = data.GetProperty("ledgerTopDays");

        Assert.Equal(4, page.GetProperty("totalCount").GetInt64());
        Assert.Equal(
            [40m, 30m],
            page.GetProperty("items").EnumerateArray().Select(g => g.GetProperty("total").GetDecimal()));
    }
}

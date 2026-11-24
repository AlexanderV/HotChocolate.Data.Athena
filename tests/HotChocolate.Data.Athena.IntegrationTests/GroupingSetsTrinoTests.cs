using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-12
[Collection(TrinoCollection.Name)]
public class GroupingSetsTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_rows_are_grouped_by_the_sets_in_one_pass()
    {
        var data = await trino.ExecuteAsync("{ ledgerSets { account kind count } }");

        Assert.Equal(
            "/=6, a/=4, a/refund=1, a/sale=3, b/=2, b/sale=2",
            string.Join(", ", data.GetProperty("ledgerSets").EnumerateArray()
                .Select(g => $"{g.GetProperty("account").GetString()}/{g.GetProperty("kind").GetString()}={g.GetProperty("count").GetInt64()}")
                .Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task Sets_of_keys_that_are_expressions_come_from_a_derived_table()
    {
        var data = await trino.ExecuteAsync("{ ledgerUpperSets { accountUpper kind count } }");

        Assert.Equal(
            "/refund=1, /sale=5, A/=4, B/=2",
            string.Join(", ", data.GetProperty("ledgerUpperSets").EnumerateArray()
                .Select(g => $"{g.GetProperty("accountUpper").GetString()}/{g.GetProperty("kind").GetString()}={g.GetProperty("count").GetInt64()}")
                .Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task The_client_names_the_sets()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(
                groupingSets: [[ACCOUNT, KIND], [KIND]]
                order: [{ key: KIND, nulls: FIRST }, { key: ACCOUNT, nulls: FIRST }]
              ) { keys { account kind } count sum { qty } }
            }
            """);

        Assert.Equal(
            "/refund=1/1, a/refund=1/1, /sale=5/16, a/sale=3/6, b/sale=2/10",
            string.Join(", ", data.GetProperty("ledgerAggregate").EnumerateArray().Select(g =>
                $"{g.GetProperty("keys").GetProperty("account").GetString()}/{g.GetProperty("keys").GetProperty("kind").GetString()}"
                + $"={g.GetProperty("count").GetInt64()}/{g.GetProperty("sum").GetProperty("qty").GetInt64()}")));
    }

    [Fact]
    public async Task A_time_bucket_is_a_key_of_the_sets()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(
                timeBuckets: [{ field: DAY, unit: MONTH }]
                groupingSets: [[DAY, ACCOUNT], [DAY]]
                order: [{ key: ACCOUNT, nulls: LAST }]
              ) { keys { day account } count }
            }
            """);

        Assert.Equal(
            "2024-01-01/a=4, 2024-01-01/b=2, 2024-01-01/=6",
            string.Join(", ", data.GetProperty("ledgerAggregate").EnumerateArray().Select(g =>
                $"{g.GetProperty("keys").GetProperty("day").GetString()}/{g.GetProperty("keys").GetProperty("account").GetString()}={g.GetProperty("count").GetInt64()}")));
    }

    [Fact]
    public async Task The_groups_of_the_sets_are_filtered_by_having()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupingSets: [[ACCOUNT], []], having: [{ function: COUNT, gte: 4 }], order: [{ key: ACCOUNT, nulls: LAST }]) {
                keys { account }
                count
              }
            }
            """);

        Assert.Equal(
            "a=4, =6",
            string.Join(", ", data.GetProperty("ledgerAggregate").EnumerateArray().Select(g =>
                $"{g.GetProperty("keys").GetProperty("account").GetString()}={g.GetProperty("count").GetInt64()}")));
    }
}

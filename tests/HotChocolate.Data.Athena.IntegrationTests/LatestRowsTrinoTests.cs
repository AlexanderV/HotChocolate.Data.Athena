using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-10
[Collection(TrinoCollection.Name)]
public class LatestRowsTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task All_versions_count_as_rows_without_the_newest_row_pick()
    {
        var data = await trino.ExecuteAsync("{ allChangeStats { region count total } }");

        Assert.Equal("eu=3/42, us=4/105", Describe(data, "allChangeStats"));
    }

    [Fact]
    public async Task Only_the_newest_version_of_every_record_is_counted()
    {
        var data = await trino.ExecuteAsync("{ currentChangeStats { region count total } }");

        // c-1 is at version 2 (12), c-2 at 1 (20), c-3 at 3 (0, a deletion) and c-4 at 1 (40).
        Assert.Equal("eu=2/32, us=2/40", Describe(data, "currentChangeStats"));
    }

    [Fact]
    public async Task A_record_whose_newest_row_is_a_deletion_is_left_out()
    {
        var data = await trino.ExecuteAsync("{ liveChangeStats { region count total } }");

        Assert.Equal("eu=2/32, us=1/40", Describe(data, "liveChangeStats"));
    }

    [Fact]
    public async Task The_filter_of_the_client_chooses_the_rows_to_pick_from()
    {
        // Only the open versions take part: the newest of them for c-1 is version 1, the stale one.
        var data = await trino.ExecuteAsync(
            """{ currentChangeStats(where: { status: { eq: "open" } }) { region count total } }""");

        Assert.Equal("eu=2/30, us=1/0", Describe(data, "currentChangeStats"));
    }

    [Fact]
    public async Task An_aggregation_shaped_by_the_client_reads_the_newest_rows()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              changesAggregate(groupBy: [REGION], order: [{ key: REGION }]) {
                keys { region }
                count
                sum { amount }
              }
            }
            """);

        Assert.Equal(
            "eu=2/32, us=1/40",
            string.Join(", ", data.GetProperty("changesAggregate").EnumerateArray().Select(g =>
                $"{g.GetProperty("keys").GetProperty("region").GetString()}={g.GetProperty("count").GetInt64()}/{g.GetProperty("sum").GetProperty("amount").GetInt64()}")));
    }

    private static string Describe(JsonElement data, string field)
        => string.Join(", ", data.GetProperty(field).EnumerateArray()
            .Select(g => $"{g.GetProperty("region").GetString()}={g.GetProperty("count").GetInt64()}/{g.GetProperty("total").GetInt64()}")
            .Order(StringComparer.Ordinal));
}

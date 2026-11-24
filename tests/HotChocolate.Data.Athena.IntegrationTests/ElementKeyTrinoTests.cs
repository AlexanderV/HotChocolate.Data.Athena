using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-11
[Collection(TrinoCollection.Name)]
public class ElementKeyTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Orders_are_counted_per_tag()
    {
        var data = await trino.ExecuteAsync("{ tagCounts { tag count } }");

        // o-3 has an empty array and o-5 has none: they have no element to be counted by.
        Assert.Equal("50%_off=1, new=2, vip=1", Describe(data, "tagCounts"));
    }

    [Fact]
    public async Task Rows_without_elements_can_form_a_group_of_their_own()
    {
        var data = await trino.ExecuteAsync("{ allTagCounts { tag count } }");

        Assert.Equal("50%_off=1, =2, new=2, vip=1", Describe(data, "allTagCounts"));
    }

    [Fact]
    public async Task The_client_groups_by_the_elements_of_an_array()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregate(groupByElement: TAGS, order: [{ element: TAGS }]) { keys { tags } count sum { qty } } }");

        Assert.Equal(
            "50%_off=1/9, new=2/6, vip=1/1",
            string.Join(", ", data.GetProperty("ordersAggregate").EnumerateArray().Select(g =>
                $"{g.GetProperty("keys").GetProperty("tags").GetString()}={g.GetProperty("count").GetInt64()}/{g.GetProperty("sum").GetProperty("qty").GetInt64()}")));
    }

    [Fact]
    public async Task The_elements_are_grouped_together_with_a_column()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ordersAggregate(
                groupBy: [CUSTOMER]
                groupByElement: TAGS
                order: [{ key: CUSTOMER }, { element: TAGS }]
              ) { keys { customer tags } count }
            }
            """);

        Assert.Equal(
            "acme/new=2, acme/vip=1, /50%_off=1",
            string.Join(", ", data.GetProperty("ordersAggregate").EnumerateArray().Select(g =>
                $"{g.GetProperty("keys").GetProperty("customer").GetString()}/{g.GetProperty("keys").GetProperty("tags").GetString()}={g.GetProperty("count").GetInt64()}")));
    }

    [Fact]
    public async Task The_groups_of_elements_are_counted_and_filtered()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ordersAggregate(
                where: { day: { eq: "2024-01-15" } }
                groupByElement: TAGS
                having: [{ function: COUNT, gte: 2 }]
              ) { keys { tags } count }
            }
            """);

        var groups = data.GetProperty("ordersAggregate");

        Assert.Equal(1, groups.GetArrayLength());
        Assert.Equal("new", groups[0].GetProperty("keys").GetProperty("tags").GetString());
    }

    private static string Describe(JsonElement data, string field)
        => string.Join(", ", data.GetProperty(field).EnumerateArray()
            .Select(g => $"{g.GetProperty("tag").GetString()}={g.GetProperty("count").GetInt64()}")
            .Order(StringComparer.Ordinal));
}

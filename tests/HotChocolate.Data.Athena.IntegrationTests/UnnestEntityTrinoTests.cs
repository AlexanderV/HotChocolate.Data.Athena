using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-10: the tags of the orders are o-1 [new, vip], o-2 [new], o-3 [], o-4 ['50%_off'], o-5 NULL.
[Collection(TrinoCollection.Name)]
public class UnnestEntityTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task There_is_a_row_for_every_element_and_none_for_an_empty_or_missing_array()
    {
        var data = await trino.ExecuteAsync("{ orderTags(order: [{ id: ASC }, { tag: ASC }]) { items { id tag } totalCount } }");

        var page = data.GetProperty("orderTags");

        Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
        Assert.Equal("o-1:new o-1:vip o-2:new o-4:50%_off", Rows(page.GetProperty("items")));
    }

    [Fact]
    public async Task A_condition_on_the_element_picks_elements()
    {
        var data = await trino.ExecuteAsync(
            """{ orderTags(where: { tag: { eq: "new" } }, order: [{ id: ASC }]) { items { id tag } totalCount } }""");

        Assert.Equal("o-1:new o-2:new", Rows(data.GetProperty("orderTags").GetProperty("items")));
        Assert.Equal(2, data.GetProperty("orderTags").GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task Rows_without_elements_can_be_kept()
    {
        var data = await trino.ExecuteAsync("{ keptOrderTags(order: [{ id: ASC }, { tag: ASC }]) { id tag } }");

        Assert.Equal("o-1:new o-1:vip o-2:new o-3: o-4:50%_off o-5:", Rows(data.GetProperty("keptOrderTags")));
    }

    [Fact]
    public async Task Pages_without_an_order_do_not_repeat_or_lose_rows()
    {
        var all = new List<string>();

        for (var skip = 0; skip < 4; skip++)
        {
            var data = await trino.ExecuteAsync($"{{ orderTags(skip: {skip}, take: 1) {{ items {{ id tag }} }} }}");
            all.Add(Rows(data.GetProperty("orderTags").GetProperty("items")));
        }

        // The key and the element sort the rows: the pages follow one another.
        Assert.Equal(["o-1:new", "o-1:vip", "o-2:new", "o-4:50%_off"], all);
    }

    [Fact]
    public async Task An_aggregation_counts_rows_per_element()
    {
        var data = await trino.ExecuteAsync(
            "{ orderTagsAggregate(groupBy: [TAG], order: [{ key: TAG }]) { keys { tag } count } }");

        var rows = data.GetProperty("orderTagsAggregate").EnumerateArray()
            .Select(g => $"{g.GetProperty("keys").GetProperty("tag").GetString()}:{g.GetProperty("count").GetInt64()}")
            .ToArray();

        Assert.Equal(["50%_off:1", "new:2", "vip:1"], rows);
    }

    [Fact]
    public async Task The_element_may_be_a_row()
    {
        var data = await trino.ExecuteAsync(
            "{ basketRows(where: { line: { qty: { gte: 2 } } }, order: [{ id: ASC }]) { id line { sku qty } } }");

        var rows = data.GetProperty("basketRows").EnumerateArray()
            .Select(r => $"{r.GetProperty("id").GetString()}:{r.GetProperty("line").GetProperty("sku").GetString()}/{r.GetProperty("line").GetProperty("qty").GetInt64()}")
            .ToArray();

        Assert.Equal(["b-1:s-2/2", "b-1:s-3/3"], rows);
    }

    private static string Rows(JsonElement items)
        => string.Join(" ", items.EnumerateArray().Select(r =>
            $"{r.GetProperty("id").GetString()}:{(r.GetProperty("tag").ValueKind == JsonValueKind.Null ? "" : r.GetProperty("tag").GetString())}"));
}

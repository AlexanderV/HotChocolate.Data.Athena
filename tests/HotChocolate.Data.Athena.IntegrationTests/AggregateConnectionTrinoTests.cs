using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// MIX-04: the orders by customer are acme (o-1, o-2: 30.50, qty 1 and 5), globex (o-3: 7.25, qty 2), nobody (o-4: 99.99, qty 9)
// and "it's" (o-5: 1.00, qty 3); the cities of the addresses are Kyiv (o-1, o-3), Lviv, Odesa and none (o-4).
[Collection(TrinoCollection.Name)]
public class AggregateConnectionTrinoTests(TrinoFixture trino)
{
    private static readonly Action<AthenaOptions> s_signed = o => o.CursorSigningKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public async Task The_groups_are_read_page_by_page_in_the_order_of_what_they_compute()
    {
        var (keys, pages) = await WalkAsync("groupBy: [CUSTOMER], order: [{ function: SUM, field: AMOUNT, direction: DESC }]", 1);

        // The group of the rows without a customer is the biggest; the groups are the ones of the list, each once.
        Assert.Equal([null, "acme", "globex", "it's"], keys);
        Assert.Equal(4, pages);
    }

    [Fact]
    public async Task The_page_has_the_count_of_all_the_groups_whatever_its_place()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregateConnection(groupBy: [CUSTOMER], order: [{ key: CUSTOMER }], first: 2) { totalCount pageInfo { hasNextPage hasPreviousPage endCursor } edges { node { keys { customer } count } } } }");

        var page = data.GetProperty("ordersAggregateConnection");

        Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
        Assert.True(page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.False(page.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
        Assert.Equal(["acme", "globex"], page.GetProperty("edges").EnumerateArray().Select(e => e.GetProperty("node").GetProperty("keys").GetProperty("customer").GetString()));

        var after = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        data = await trino.ExecuteAsync(
            $$"""{ ordersAggregateConnection(groupBy: [CUSTOMER], order: [{ key: CUSTOMER }], first: 2, after: "{{after}}") { totalCount pageInfo { hasNextPage hasPreviousPage } edges { node { keys { customer } } } } }""");

        page = data.GetProperty("ordersAggregateConnection");

        // The groups are the ones that follow: the key that is none is the last of the order of the engine.
        Assert.Equal(["it's", null], page.GetProperty("edges").EnumerateArray().Select(e => e.GetProperty("node").GetProperty("keys").GetProperty("customer").GetString()));
        Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
        Assert.False(page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.True(page.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
    }

    [Theory]
    [InlineData("order: [{ key: CUSTOMER, direction: DESC, nulls: FIRST }]", new[] { null, "it's", "globex", "acme" })]
    [InlineData("order: [{ key: CUSTOMER, direction: ASC, nulls: FIRST }]", new[] { null, "acme", "globex", "it's" })]
    [InlineData("order: [{ key: CUSTOMER, direction: DESC }]", new[] { "it's", "globex", "acme", null })]
    [InlineData("order: [{ key: CUSTOMER }]", new[] { "acme", "globex", "it's", null })]
    public async Task The_place_of_the_group_without_a_key_is_the_one_the_client_chose(string order, string?[] expected)
    {
        var (keys, _) = await WalkAsync($"groupBy: [CUSTOMER], {order}", 1);

        Assert.Equal(expected, keys);
    }

    [Fact]
    public async Task Groups_that_are_equal_in_what_they_are_ordered_by_follow_in_the_order_of_their_keys()
    {
        // acme and it's have both the average quantity 3: the key tells which is first, and no group is skipped or read twice.
        var (keys, pages) = await WalkAsync("groupBy: [CUSTOMER], order: [{ function: AVG, field: QTY, direction: DESC }]", 1);

        Assert.Equal([null, "acme", "it's", "globex"], keys);
        Assert.Equal(4, pages);
    }

    [Fact]
    public async Task The_groups_of_two_keys_are_read_by_both()
    {
        var (keys, _) = await WalkAsync("groupBy: [CUSTOMER, DAY], order: [{ function: COUNT, direction: DESC }, { key: DAY, direction: DESC }]", 2, "customer day");

        // acme has two orders in one day: the biggest group; then the days from the latest, and the key that is none after the ones that are.
        Assert.Equal(["acme|2024-01-15", "it's|2024-01-17", "globex|2024-01-16", "|2024-01-16"], keys);
    }

    [Fact]
    public async Task The_buckets_of_time_are_keys_of_the_pages()
    {
        var (keys, pages) = await WalkAsync("timeBuckets: [{ field: CREATED, unit: DAY }], order: [{ key: CREATED, direction: DESC }]", 2, "created");

        Assert.Equal(["2024-01-17T00:00:00Z", "2024-01-16T00:00:00Z", "2024-01-15T00:00:00Z"], keys);
        Assert.Equal(2, pages);
    }

    [Fact]
    public async Task The_fields_of_a_row_are_keys_of_the_pages()
    {
        var (keys, _) = await WalkAsync("groupBy: [ADDRESS_CITY], order: [{ function: COUNT, direction: DESC }]", 1, "addressCity");

        // Kyiv has two orders, the rest one each: Lviv, Odesa and the orders without an address follow by their keys, none last.
        Assert.Equal(["Kyiv", "Lviv", "Odesa", null], keys);
    }

    [Fact]
    public async Task Having_leaves_the_groups_the_pages_follow_and_count()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregateConnection(groupBy: [CUSTOMER], having: [{ function: SUM, field: AMOUNT, gte: 7 }], order: [{ key: CUSTOMER }], first: 1) { totalCount edges { node { keys { customer } } } pageInfo { endCursor hasNextPage } } }");

        var page = data.GetProperty("ordersAggregateConnection");

        Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
        Assert.True(page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());

        var after = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        data = await trino.ExecuteAsync(
            $$"""{ ordersAggregateConnection(groupBy: [CUSTOMER], having: [{ function: SUM, field: AMOUNT, gte: 7 }], order: [{ key: CUSTOMER }], first: 5, after: "{{after}}") { edges { node { keys { customer } } } pageInfo { hasNextPage } } }""");

        Assert.Equal(
            ["globex", null],
            data.GetProperty("ordersAggregateConnection").GetProperty("edges").EnumerateArray().Select(e => e.GetProperty("node").GetProperty("keys").GetProperty("customer").GetString()));
    }

    [Fact]
    public async Task Signed_cursors_follow_the_pages_too()
    {
        var (keys, pages) = await WalkAsync("groupBy: [CUSTOMER], order: [{ function: SUM, field: AMOUNT, direction: DESC }]", 1, configure: s_signed);

        Assert.Equal([null, "acme", "globex", "it's"], keys);
        Assert.Equal(4, pages);
    }

    [Fact]
    public async Task A_page_beyond_the_last_group_is_empty()
    {
        var (_, _) = await WalkAsync("groupBy: [CUSTOMER], order: [{ key: CUSTOMER }]", 4);

        var data = await trino.ExecuteAsync("{ ordersAggregateConnection(groupBy: [CUSTOMER], order: [{ key: CUSTOMER }], first: 4) { pageInfo { endCursor } } }");
        var after = data.GetProperty("ordersAggregateConnection").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        data = await trino.ExecuteAsync(
            $$"""{ ordersAggregateConnection(groupBy: [CUSTOMER], order: [{ key: CUSTOMER }], first: 4, after: "{{after}}") { edges { cursor } pageInfo { hasNextPage endCursor } totalCount } }""");

        var page = data.GetProperty("ordersAggregateConnection");

        Assert.Equal(0, page.GetProperty("edges").GetArrayLength());
        Assert.False(page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task A_cursor_of_another_query_is_refused_when_the_cursors_are_signed()
    {
        var data = await trino.ExecuteAsync(
            "{ ordersAggregateConnection(groupBy: [CUSTOMER], first: 1) { pageInfo { endCursor } } }",
            s_signed);
        var after = data.GetProperty("ordersAggregateConnection").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        var json = await trino.ExecuteRawAsync(
            $$"""{ ordersAggregateConnection(groupBy: [DAY], first: 1, after: "{{after}}") { pageInfo { endCursor } } }""",
            s_signed);

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
    }

    // The pages of `size` groups one after the other, as long as one follows: the values of the keys of the fields in `fields`
    // (joined by | when there are more than one), and the number of the pages.
    private async Task<(List<string?> Keys, int Pages)> WalkAsync(string arguments, int size, string fields = "customer", Action<AthenaOptions>? configure = null)
    {
        var names = fields.Split(' ');
        var keys = new List<string?>();
        string? after = null;
        var pages = 0;

        while (pages < 20)
        {
            var data = await trino.ExecuteAsync(
                $$"""{ ordersAggregateConnection({{arguments}}, first: {{size}}{{(after is null ? "" : $", after: \"{after}\"")}}) { edges { node { keys { {{fields}} } } } pageInfo { hasNextPage endCursor } } }""",
                configure);
            var page = data.GetProperty("ordersAggregateConnection");

            pages++;
            keys.AddRange(page.GetProperty("edges").EnumerateArray().Select(edge =>
            {
                var group = edge.GetProperty("node").GetProperty("keys");

                return names.Length == 1 ? Text(group.GetProperty(names[0])) : string.Join("|", names.Select(name => Text(group.GetProperty(name))));
            }));

            if (!page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            after = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        return (keys, pages);
    }

    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.ToString();
}

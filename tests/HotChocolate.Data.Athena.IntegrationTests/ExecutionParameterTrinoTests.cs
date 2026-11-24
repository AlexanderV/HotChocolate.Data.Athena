namespace HotChocolate.Data.Athena.IntegrationTests;

/// <summary>
/// Runs the same requests with inlined values and with execution parameters: the engine has to accept
/// every placeholder position the gateway produces, and the answers have to be the same.
/// </summary>
[Collection(TrinoCollection.Name)]
public class ExecutionParameterTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("""{ orders(where: { customer: { eq: "it's" } }) { id } }""")]
    [InlineData("""{ orders(where: { customer: { in: ["globex", "none"] } }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { customer: { nin: ["globex", "acme"] } }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { customer: { startsWith: "glo" } }) { id } }""")]
    [InlineData("""{ orders(where: { customer: { ncontains: "c" } }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { or: [{ qty: { lt: 2 } }, { and: [{ day: { eq: "2024-01-16" } }, { qty: { gt: 5 } }] }] }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { amount: { ngt: 7.25 } }, order: [{ id: ASC }]) { id amount } }""")]
    [InlineData("""{ orders(where: { amount: { gt: -1.5 } }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { customerUpper: { eq: "ACME" } }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { address: { city: { eq: "Kyiv" } } }, order: [{ id: ASC }]) { id address { city zip } } }""")]
    [InlineData("""{ orders(where: { address: { zip: { gt: 60000 } } }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { tags: { some: { eq: "vip" } } }) { id tags } }""")]
    [InlineData("""{ orders(where: { tags: { all: { eq: "new" } } }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { tags: { none: { eq: "new" } } }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { tags: { any: true } }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { tags: { some: { startsWith: "50%_" } } }) { id } }""")]
    [InlineData("""{ orders(where: { lines: { some: { sku: { eq: "s-1" }, qty: { gt: 1 } } } }) { id lines { sku qty } } }""")]
    [InlineData("""{ orders(where: { customer: { matches: "^(acme|glob.x)$" } }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { customer: { ieq: "ACME" } }, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ orders(where: { customer: { icontains: "LOB" } }) { id } }""")]
    [InlineData("""{ orders(where: { customer: { iendsWith: "EX" } }) { id } }""")]
    [InlineData("""{ orders(where: { qty: { gte: 2 } }, order: [{ amount: DESC }], skip: 1, take: 2) { id } }""")]
    [InlineData("""{ orderPages(where: { qty: { gte: 2 } }, order: [{ id: ASC }], skip: 1, take: 2) { items { id } totalCount } }""")]
    [InlineData("""{ customerStats(where: { qty: { gte: 2 } }, order: [{ customer: ASC }]) { customer count total avgQty maxQty days } }""")]
    [InlineData("""{ totals { count minAmount } }""")]
    [InlineData("""{ ordersAggregate(where: { qty: { gte: 1 } }, groupBy: [DAY], having: [{ function: COUNT, gte: 2 }], order: [{ function: SUM, field: AMOUNT, direction: DESC }]) { keys { day } count sum { amount } avg { qty } countDistinct { customer } approxDistinct { customer } } }""")]
    [InlineData("""{ customers(order: [{ id: ASC }]) { name orders(where: { qty: { gte: 2 } }, order: [{ amount: DESC }]) { id customerInfo { tier } } } }""")]
    public async Task Parameterized_requests_answer_like_inlined_ones(string query)
    {
        var inlined = (await trino.ExecuteAsync(query)).GetRawText();

        var before = trino.Runner.Parameterized;
        var parameterized = (await trino.ExecuteAsync(query, o => o.UseExecutionParameters = true)).GetRawText();

        Assert.Equal(inlined, parameterized);
        Assert.True(trino.Runner.Parameterized > before, "No statement of the request carried parameters.");
    }

    // Typed literals (TIMESTAMP '...', DATE '...'), limits and sampling percentages stay in the statement text.
    [Theory]
    [InlineData("""{ orders(where: { created: { gte: "2024-01-16T23:59:59Z" } }, order: [{ id: ASC }]) { id created } }""")]
    [InlineData("""{ distinctOrders(take: 3) { totalCount } }""")]
    [InlineData("""{ sampledOrders { id } }""")]
    [InlineData("""{ ordersWithArguments(sample: 100, order: [{ id: ASC }]) { id } }""")]
    [InlineData("""{ ordersAggregate(groupBy: [DAY], grouping: ROLLUP, order: [{ key: DAY }]) { keys { day } count } }""")]
    public async Task Requests_without_parameters_are_not_affected(string query)
    {
        var inlined = (await trino.ExecuteAsync(query)).GetRawText();
        var before = trino.Runner.Parameterized;

        Assert.Equal(inlined, (await trino.ExecuteAsync(query, o => o.UseExecutionParameters = true)).GetRawText());
        Assert.Equal(before, trino.Runner.Parameterized);
    }

    // API-21: DATE and TIMESTAMP literals as CAST(? AS ...).
    [Theory]
    [InlineData("""{ datedOrders(where: { date: { eq: "2024-01-16" } }, order: [{ id: ASC }]) { id date } }""", "CAST(? AS DATE)")]
    [InlineData("""{ datedOrders(where: { date: { gte: "2024-01-16" } }, order: [{ id: ASC }]) { id date } }""", "CAST(? AS DATE)")]
    [InlineData("""{ orders(where: { created: { gte: "2024-01-16T23:59:59Z" } }, order: [{ id: ASC }]) { id created } }""", "CAST(? AS TIMESTAMP")]
    [InlineData("""{ orders(where: { created: { lt: "2024-01-16T12:00:00.5Z" } }, order: [{ id: ASC }]) { id created } }""", "CAST(? AS TIMESTAMP")]
    public async Task Typed_literals_as_parameters_answer_like_inlined_ones(string query, string expectedCast)
    {
        var inlined = (await trino.ExecuteAsync(query)).GetRawText();
        var before = trino.Runner.Parameterized;

        var parameterized = (await trino.ExecuteAsync(query, o =>
        {
            o.UseExecutionParameters = true;
            o.ParameterizeTypedLiterals = true;
        })).GetRawText();

        Assert.Equal(inlined, parameterized);
        Assert.True(trino.Runner.Parameterized > before, "No statement of the request carried parameters.");
        Assert.Contains(expectedCast, trino.Runner.Statements[^1]);
    }

    [Fact]
    public async Task Parameters_in_having_and_function_arguments()
    {
        const string query = "{ rollupStats(minCount: 2) { customer count days avgQty } }";

        var inlined = Rows(await trino.ExecuteAsync(query));
        var before = trino.Runner.Parameterized;
        var parameterized = Rows(await trino.ExecuteAsync(query, o => o.UseExecutionParameters = true));

        // The rows of a rollup come in no particular order.
        Assert.Equal(inlined, parameterized);
        Assert.Equal(2, parameterized.Length);
        Assert.True(trino.Runner.Parameterized > before);

        static string[] Rows(System.Text.Json.JsonElement data)
            => data.GetProperty("rollupStats").EnumerateArray().Select(r => r.GetRawText()).Order(StringComparer.Ordinal).ToArray();
    }

    [Theory]
    [InlineData("[{ customer: ASC }]")]
    [InlineData("[{ amount: DESC }]")]
    public async Task Parameterized_cursor_paging_visits_every_row_once(string order)
    {
        var ids = new List<string>();
        string? cursor = null;

        do
        {
            var after = cursor is null ? string.Empty : $", after: \"{cursor}\"";
            var data = await trino.ExecuteAsync(
                $"{{ orderConnectionBothWays(first: 2, order: {order}{after}) {{ nodes {{ id }} pageInfo {{ hasNextPage endCursor }} }} }}",
                o => o.UseExecutionParameters = true);

            var connection = data.GetProperty("orderConnectionBothWays");
            ids.AddRange(connection.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetString()!));

            cursor = connection.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean()
                ? connection.GetProperty("pageInfo").GetProperty("endCursor").GetString()
                : null;
        }
        while (cursor is not null);

        Assert.Equal(["o-1", "o-2", "o-3", "o-4", "o-5"], ids.Order(StringComparer.Ordinal));
        Assert.Equal(5, ids.Count);
    }
}

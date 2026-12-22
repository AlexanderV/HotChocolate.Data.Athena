using System.Text.Json;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// HC-06: the pens north (n-1..n-5), south (s-1, s-2 and s-3 without weight), east (e-1..e-3 on d2 and x-1 on d1) and west (none)
[Collection(TrinoCollection.Name)]
public class NestedConnectionTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Every_pen_gets_its_first_page_and_its_count_with_two_queries()
    {
        trino.Runner.Statements.Clear();

        var data = await QueryAsync(
            "{ pens(order: [{ id: ASC }]) { id logs(first: 2) { nodes { id } pageInfo { hasNextPage hasPreviousPage } totalCount } } }");

        Assert.Equal(
            "east:e-1,e-2/next/4 north:n-1,n-2/next/5 south:s-1,s-2/next/3 west:/-/0",
            Render(data, "logs"));

        // One statement for the pages of all four pens and one for their counts.
        Assert.Equal(2, trino.Runner.Statements.Count(sql => sql.Contains("pen_logs")));
    }

    // HC-18: the pages of the four pens are up to nine rows, and the limit is five: the batch is read one pen at a time.
    [Fact]
    public async Task A_batch_of_pens_that_does_not_fit_in_the_limit_is_read_in_parts()
    {
        trino.Runner.Statements.Clear();

        var data = await QueryAsync(
            "{ pens(order: [{ id: ASC }]) { id logs(first: 2) { nodes { id } pageInfo { hasNextPage hasPreviousPage } totalCount } } }",
            o => (o.DefaultLimit, o.MaxLimit) = (5, 5));

        Assert.Equal(
            "east:e-1,e-2/next/4 north:n-1,n-2/next/5 south:s-1,s-2/next/3 west:/-/0",
            Render(data, "logs"));

        // The whole batch, which overflows, and then each pen; the counts are read once.
        Assert.Equal(5, trino.Runner.Statements.Count(sql => sql.Contains("pen_logs") && sql.Contains("row_number")));
        Assert.Equal(1, trino.Runner.Statements.Count(sql => sql.Contains("pen_logs") && sql.Contains("count(*)")));
    }

    [Fact]
    public async Task The_cursors_of_a_pen_lead_through_all_its_rows()
    {
        var seen = new List<string>();
        string? after = null;

        while (true)
        {
            var pen = await PenAsync("north", $"logs(first: 2{(after is null ? "" : $", after: \"{after}\"")}) {{ nodes {{ id }} pageInfo {{ hasNextPage hasPreviousPage endCursor }} }}");
            var page = pen.GetProperty("logs");

            seen.AddRange(Ids(page));
            Assert.Equal(after is not null, page.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());

            if (!page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            after = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        Assert.Equal(["n-1", "n-2", "n-3", "n-4", "n-5"], seen);
    }

    [Fact]
    public async Task The_order_of_the_field_orders_the_pages_and_nulls_come_last()
    {
        var first = (await PenAsync("south", "logs(first: 2, order: [{ weight: ASC }]) { nodes { id } pageInfo { hasNextPage endCursor } }")).GetProperty("logs");

        Assert.Equal(["s-1", "s-2"], Ids(first));
        Assert.True(first.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());

        // The row without a weight follows the rows that have one.
        var cursor = first.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        var second = (await PenAsync("south", $"logs(first: 2, after: \"{cursor}\", order: [{{ weight: ASC }}]) {{ nodes {{ id }} pageInfo {{ hasNextPage }} }}")).GetProperty("logs");

        Assert.Equal(["s-3"], Ids(second));
        Assert.False(second.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());

        var descending = (await PenAsync("north", "logs(first: 3, order: [{ weight: DESC }]) { nodes { id } }")).GetProperty("logs");

        Assert.Equal(["n-5", "n-4", "n-2"], Ids(descending));
    }

    [Fact]
    public async Task A_backward_page_ends_at_the_end_and_goes_back_with_the_cursors()
    {
        var last = (await PenAsync("north", "logs(last: 2) { nodes { id } pageInfo { hasNextPage hasPreviousPage startCursor } }")).GetProperty("logs");

        Assert.Equal(["n-4", "n-5"], Ids(last));
        Assert.True(last.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
        Assert.False(last.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());

        var cursor = last.GetProperty("pageInfo").GetProperty("startCursor").GetString();
        var before = (await PenAsync("north", $"logs(last: 2, before: \"{cursor}\") {{ nodes {{ id }} pageInfo {{ hasNextPage hasPreviousPage startCursor }} }}")).GetProperty("logs");

        Assert.Equal(["n-2", "n-3"], Ids(before));
        Assert.True(before.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.True(before.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());

        cursor = before.GetProperty("pageInfo").GetProperty("startCursor").GetString();
        var start = (await PenAsync("north", $"logs(last: 2, before: \"{cursor}\") {{ nodes {{ id }} pageInfo {{ hasPreviousPage }} }}")).GetProperty("logs");

        Assert.Equal(["n-1"], Ids(start));
        Assert.False(start.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
    }

    [Fact]
    public async Task The_filter_of_the_field_narrows_the_pages_and_the_counts()
    {
        var data = await QueryAsync(
            "{ pens(order: [{ id: ASC }]) { id logs(first: 2, where: { weight: { gt: 15 } }) { nodes { id } pageInfo { hasNextPage } totalCount } } }");

        Assert.Equal(
            "east:/-/0 north:n-2,n-3/next/4 south:/-/0 west:/-/0",
            Render(data, "logs"));
    }

    [Fact]
    public async Task The_pages_of_a_relation_in_a_partition_hold_the_rows_of_the_partition_of_the_pen()
    {
        var data = await QueryAsync(
            "{ pens(order: [{ id: ASC }]) { id dayLogs(first: 10) { nodes { id } pageInfo { hasNextPage } totalCount } } }");

        // The log x-1 of east is of the day d1, the pen is of d2.
        Assert.Equal(
            "east:e-1,e-2,e-3/-/3 north:n-1,n-2,n-3,n-4,n-5/-/5 south:s-1,s-2,s-3/-/3 west:/-/0",
            Render(data, "dayLogs"));
    }

    [Fact]
    public async Task A_cursor_of_one_batch_is_good_for_another_one_when_the_cursors_are_signed()
    {
        var first = (await PenAsync("north", "logs(first: 2) { pageInfo { endCursor } }", configure: o => o.CursorSigningKey = Key)).GetProperty("logs");
        var cursor = first.GetProperty("pageInfo").GetProperty("endCursor").GetString();

        var all = await QueryAsync(
            $"{{ pens(order: [{{ id: ASC }}]) {{ id logs(first: 2, after: \"{cursor}\") {{ nodes {{ id }} }} }} }}",
            o => o.CursorSigningKey = Key);

        // After n-2 the pen north continues with n-3 and n-4; the cursor is not tied to the pen.
        Assert.Equal(["n-3", "n-4"], Ids(PenOf(all, "north").GetProperty("logs")));
    }

    private static readonly byte[] Key = "0123456789abcdef0123456789abcdef"u8.ToArray();

    // pens: east, north, south, west; each with the ids of its page, `next` or `-`, and the total count.
    private static string Render(JsonElement data, string field)
        => string.Join(" ", data.GetProperty("pens").EnumerateArray().Select(pen =>
        {
            var page = pen.GetProperty(field);

            return $"{pen.GetProperty("id").GetString()}:{string.Join(",", Ids(page))}"
                + $"/{(page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean() ? "next" : "-")}"
                + $"/{page.GetProperty("totalCount").GetInt32()}";
        }));

    private static JsonElement PenOf(JsonElement data, string id)
        => data.GetProperty("pens").EnumerateArray().Single(pen => pen.GetProperty("id").GetString() == id);

    private static string?[] Ids(JsonElement page)
        => page.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetString()).ToArray();

    private async Task<JsonElement> PenAsync(string id, string selection, Action<AthenaOptions>? configure = null)
        => PenOf(await QueryAsync($"{{ pens(where: {{ id: {{ eq: \"{id}\" }} }}) {{ id {selection} }} }}", configure), id);

    private async Task<JsonElement> QueryAsync(string query, Action<AthenaOptions>? configure = null)
        => await trino.ExecuteAsync(query, configure, configureSchema: ConfigureSchema);

    private static void ConfigureSchema(IRequestExecutorBuilder builder)
        => builder.AddTypeExtension<PenQuery>();

    [ExtendObjectType(OperationTypeNames.Query)]
    public class PenQuery
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Pen> GetPens(IResolverContext context) => context.AthenaQuery<Pen>("memory.default.pens");
    }

    public class Pen
    {
        public string Id { get; set; } = string.Empty;

        public string? Day { get; set; }

        [AthenaRelation("memory.default.pen_logs", nameof(Id), nameof(PenLog.Pen))]
        [UsePaging(IncludeTotalCount = true)]
        [UseFiltering]
        [UseSorting]
        public Connection<PenLog> Logs { get; set; } = null!;

        [AthenaRelation("memory.default.pen_logs", nameof(Id), nameof(PenLog.Pen), ParentPartition = nameof(Day), ChildPartition = nameof(PenLog.Day))]
        [UsePaging(IncludeTotalCount = true)]
        public Connection<PenLog> DayLogs { get; set; } = null!;
    }

    public class PenLog
    {
        public string Id { get; set; } = string.Empty;

        public string? Pen { get; set; }

        public string? Day { get; set; }

        public string? Species { get; set; }

        public int? Weight { get; set; }
    }
}

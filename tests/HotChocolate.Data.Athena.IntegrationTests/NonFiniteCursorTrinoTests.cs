using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// BUG-30
[Collection(TrinoCollection.Name)]
public class NonFiniteCursorTrinoTests(TrinoFixture trino)
{
    // The engine puts NaN after every number and NULL after everything, in both directions.
    [Theory]
    [InlineData("ASC", 1, "r-3,r-1,r-8,r-4,r-2,r-6,r-5,r-7")]
    [InlineData("ASC", 3, "r-3,r-1,r-8,r-4,r-2,r-6,r-5,r-7")]
    [InlineData("DESC", 1, "r-2,r-6,r-4,r-1,r-8,r-3,r-5,r-7")]
    [InlineData("DESC", 3, "r-2,r-6,r-4,r-1,r-8,r-3,r-5,r-7")]
    public async Task Pages_visit_every_row_once_when_the_values_are_kept(string direction, int size, string expected)
    {
        Assert.Equal(expected, await WalkAsync("readings", "id", direction, size, AthenaNonFiniteHandling.Keep));
        Assert.Equal(expected, await WalkBackAsync("readings", "id", direction, size, AthenaNonFiniteHandling.Keep));
    }

    // What is read as null is sorted as null: the cursor is built from the values the client gets.
    [Theory]
    [InlineData("ASC", 1)]
    [InlineData("ASC", 3)]
    [InlineData("DESC", 1)]
    [InlineData("DESC", 3)]
    public async Task Pages_visit_every_row_once_when_the_values_are_read_as_null(string direction, int size)
    {
        const string expected = "r-1,r-8,r-2,r-3,r-4,r-5,r-6,r-7";

        Assert.Equal(expected, await WalkAsync("readings", "id", direction, size, AthenaNonFiniteHandling.UseNull));
        Assert.Equal(expected, await WalkBackAsync("readings", "id", direction, size, AthenaNonFiniteHandling.UseNull));
    }

    [Theory]
    [InlineData(AthenaNonFiniteHandling.Keep, "ASC", "-Infinity,1.5,Infinity,NaN,null")]
    [InlineData(AthenaNonFiniteHandling.Keep, "DESC", "NaN,Infinity,1.5,-Infinity,null")]
    [InlineData(AthenaNonFiniteHandling.UseNull, "ASC", "1.5,null")]
    [InlineData(AthenaNonFiniteHandling.UseNull, "DESC", "1.5,null")]
    public async Task Pages_of_distinct_values_visit_every_value_once(AthenaNonFiniteHandling handling, string direction, string expected)
    {
        Assert.Equal(expected, await WalkAsync("distinctReadings", "label", direction, 1, handling));
        Assert.Equal(expected, await WalkBackAsync("distinctReadings", "label", direction, 1, handling));
    }

    // Before the fix the page after `r-1` skipped the row with NaN and returned the NULL row.
    [Fact]
    public async Task A_row_that_cannot_be_read_is_not_skipped()
    {
        const string where = """where: { id: { in: ["r-1", "r-8", "r-2", "r-5"] } }, order: [{ value: ASC }]""";

        var first = await trino.ExecuteAsync($"{{ readings(first: 1, {where}) {{ nodes {{ id }} pageInfo {{ endCursor }} }} }}");
        var cursor = first.GetProperty("readings").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => trino.ExecuteAsync(
            $$"""{ readings(first: 1, after: "{{cursor}}", {{where}}) { nodes { id } } }"""));

        Assert.Contains(AthenaErrorCodes.InvalidValue, exception.Message);
    }

    private async Task<string> WalkAsync(string field, string property, string direction, int size, AthenaNonFiniteHandling handling)
    {
        var seen = new List<string>();
        string? cursor = null;

        for (var i = 0; i < 20; i++)
        {
            var after = cursor is null ? "" : $", after: \"{cursor}\"";
            var data = await trino.ExecuteAsync(
                $"{{ {field}(first: {size}{after}, order: [{{ value: {direction} }}]) {{ nodes {{ {property} }} pageInfo {{ hasNextPage endCursor }} }} }}",
                o => o.NonFiniteNumberHandling = handling);
            var page = data.GetProperty(field);

            seen.AddRange(page.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty(property).GetString()!));

            if (!page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            cursor = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        return string.Join(",", seen);
    }

    private async Task<string> WalkBackAsync(string field, string property, string direction, int size, AthenaNonFiniteHandling handling)
    {
        var seen = new List<string>();
        string? cursor = null;

        for (var i = 0; i < 20; i++)
        {
            var before = cursor is null ? "" : $", before: \"{cursor}\"";
            var data = await trino.ExecuteAsync(
                $"{{ {field}(last: {size}{before}, order: [{{ value: {direction} }}]) {{ nodes {{ {property} }} pageInfo {{ hasPreviousPage startCursor }} }} }}",
                o => o.NonFiniteNumberHandling = handling);
            var page = data.GetProperty(field);

            seen.InsertRange(0, page.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty(property).GetString()!));

            if (!page.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean())
            {
                break;
            }

            cursor = page.GetProperty("pageInfo").GetProperty("startCursor").GetString();
        }

        return string.Join(",", seen);
    }
}

namespace HotChocolate.Data.Athena.IntegrationTests;

// FLT-09: c-1 Friday 2024-03-15 10:30, c-2 Saturday 2024-03-16 23:45, c-3 Monday 2024-04-01 00:00, c-4 Sunday 2023-12-31 12:00, c-5 without values.
[Collection(TrinoCollection.Name)]
public class DatePartFilterTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("""day: { year: [2024] }""", "c-1,c-2,c-3")]
    [InlineData("""day: { year: [2023, 2024] }""", "c-1,c-2,c-3,c-4")]
    [InlineData("""day: { quarter: [1] }""", "c-1,c-2")]
    [InlineData("""day: { quarter: [2, 4] }""", "c-3,c-4")]
    [InlineData("""day: { month: [3] }""", "c-1,c-2")]
    [InlineData("""day: { dayOfMonth: [1, 31] }""", "c-3,c-4")]
    [InlineData("""day: { dayOfWeek: [6, 7] }""", "c-2,c-4")]
    [InlineData("""day: { dayOfWeek: [1] }""", "c-3")]
    [InlineData("""seen: { hour: [10] }""", "c-1")]
    [InlineData("""seen: { hour: [23, 0] }""", "c-2,c-3")]
    [InlineData("""created: { hour: [12], year: [2023] }""", "c-4")]
    [InlineData("""seen: { dayOfWeek: [5] }""", "c-1")]
    [InlineData("""day: { sameMonthAs: "2024-03-01" }""", "c-1,c-2")]
    [InlineData("""day: { sameWeekAs: "2024-03-14" }""", "c-1,c-2")]
    [InlineData("""day: { sameYearAs: "2024-06-01" }""", "c-1,c-2,c-3")]
    [InlineData("""day: { sameQuarterAs: "2024-01-01" }""", "c-1,c-2")]
    [InlineData("""seen: { sameDayAs: "2024-03-15T00:00:00Z" }""", "c-1")]
    [InlineData("""created: { sameHourAs: "2024-03-15T10:59:00Z" }""", "c-1")]
    [InlineData("""days: { some: { dayOfWeek: [5] } }""", "c-1")]
    [InlineData("""or: [{ day: { month: [4] } }, { seen: { hour: [10] } }]""", "c-1,c-3")]
    // The rows without a value match nothing.
    [InlineData("""day: { month: [] }""", "")]
    public async Task A_part_of_a_date_selects_the_rows_of_that_part(string where, string expected)
    {
        var data = await trino.ExecuteAsync($$"""{ calendars(where: { {{where}} }, order: [{ id: ASC }]) { id } }""");

        Assert.Equal(expected, string.Join(",", data.GetProperty("calendars").EnumerateArray().Select(r => r.GetProperty("id").GetString())));
    }
}

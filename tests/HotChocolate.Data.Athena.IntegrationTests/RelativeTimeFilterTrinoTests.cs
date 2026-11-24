namespace HotChocolate.Data.Athena.IntegrationTests;

// FLT-08: r-1 a day and an hour ago, r-2 ten days and three days ago, r-3 in two days and two hours, r-4 in twenty days, r-5 without values.
[Collection(TrinoCollection.Name)]
public class RelativeTimeFilterTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("""day: { inLast: { days: 7 } }""", "r-1")]
    [InlineData("""day: { inLast: { days: 30 } }""", "r-1,r-2")]
    [InlineData("""day: { inLast: { months: 1 } }""", "r-1,r-2")]
    [InlineData("""day: { inLast: { months: 1, days: 7 } }""", "r-1,r-2")]
    [InlineData("""day: { inNext: { days: 5 } }""", "r-3")]
    [InlineData("""day: { inNext: { years: 1 } }""", "r-3,r-4")]
    [InlineData("""seen: { inLast: { hours: 2 } }""", "r-1")]
    [InlineData("""seen: { inLast: { days: 5 } }""", "r-1,r-2")]
    [InlineData("""seen: { inNext: { hours: 3 } }""", "r-3")]
    [InlineData("""seen: { inNext: { days: 1, hours: 12 } }""", "r-3")]
    [InlineData("""created: { inLast: { hours: 2 } }""", "r-1")]
    [InlineData("""created: { inNext: { days: 30 } }""", "r-3,r-4")]
    [InlineData("""days: { some: { inLast: { days: 3 } } }""", "r-1")]
    [InlineData("""or: [{ day: { inLast: { days: 3 } } }, { seen: { inNext: { hours: 3 } } }]""", "r-1,r-3")]
    public async Task A_bound_the_engine_computes_selects_the_rows_of_that_range(string where, string expected)
    {
        var data = await trino.ExecuteAsync($$"""{ moments(where: { {{where}} }, order: [{ id: ASC }]) { id } }""");

        Assert.Equal(expected, string.Join(",", data.GetProperty("moments").EnumerateArray().Select(r => r.GetProperty("id").GetString())));
    }
}

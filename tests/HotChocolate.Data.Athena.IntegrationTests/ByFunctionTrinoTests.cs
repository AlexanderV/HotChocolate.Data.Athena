namespace HotChocolate.Data.Athena.IntegrationTests;

// AGG-07
[Collection(TrinoCollection.Name)]
public class ByFunctionTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_value_of_the_row_with_the_biggest_or_smallest_key_is_read()
    {
        var data = await trino.ExecuteAsync(
            "{ ledgerExtremes { account newest oldest biggest smallest biggestDay } }");

        Assert.Equal(
            [
                "a newest=fourth oldest=first biggest=l-4 smallest=l-3 day=2024-01-03",
                "b newest=b2 oldest=b1 biggest=l-6 smallest=l-5 day=2024-01-03"
            ],
            data.GetProperty("ledgerExtremes").EnumerateArray()
                .Select(g => $"{g.GetProperty("account").GetString()} newest={g.GetProperty("newest").GetString()}"
                    + $" oldest={g.GetProperty("oldest").GetString()} biggest={g.GetProperty("biggest").GetString()}"
                    + $" smallest={g.GetProperty("smallest").GetString()} day={g.GetProperty("biggestDay").GetString()}")
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_client_picks_the_row_by_any_column()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              ledgerAggregate(groupBy: [ACCOUNT], order: [{ key: ACCOUNT }]) {
                keys { account }
                maxBy { latest: note(by: DAY) biggest: id(by: AMOUNT) day(by: AMOUNT) }
                minBy { first: note(by: DAY) }
              }
            }
            """);

        Assert.Equal(
            "a latest=fourth biggest=l-4 day=2024-01-03 first=first, b latest=b2 biggest=l-6 day=2024-01-03 first=b1",
            string.Join(", ", data.GetProperty("ledgerAggregate").EnumerateArray().Select(g =>
            {
                var max = g.GetProperty("maxBy");

                return $"{g.GetProperty("keys").GetProperty("account").GetString()} latest={max.GetProperty("latest").GetString()}"
                    + $" biggest={max.GetProperty("biggest").GetString()} day={max.GetProperty("day").GetString()}"
                    + $" first={g.GetProperty("minBy").GetProperty("first").GetString()}";
            })));
    }
}

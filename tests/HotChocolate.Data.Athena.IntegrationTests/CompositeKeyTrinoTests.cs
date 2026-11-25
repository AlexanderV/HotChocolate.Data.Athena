using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-12: the shipments are (eu, 1), (eu, 2), (us, 1); the parcels p-1 and p-3 are of (eu, 1), p-2 of (us, 1), p-4 of (eu, 9).
[Collection(TrinoCollection.Name)]
public class CompositeKeyTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task A_row_belongs_to_the_parent_with_all_the_parts_of_the_key()
    {
        var data = await trino.ExecuteAsync("{ shipments(order: [{ region: ASC }, { number: ASC }]) { name parcels { id } } }");

        Assert.Equal("First:p-1,p-3 Second: Third:p-2", Render(data));
    }

    [Fact]
    public async Task A_long_batch_of_tuples_is_read_in_parts()
    {
        var data = await trino.ExecuteAsync(
            "{ shipments(order: [{ region: ASC }, { number: ASC }]) { name parcels { id } } }",
            o => o.MaxQueryLength = 150);

        Assert.Equal("First:p-1,p-3 Second: Third:p-2", Render(data));
    }

    [Fact]
    public async Task The_parents_are_chosen_by_all_the_parts_of_the_key()
    {
        var data = await trino.ExecuteAsync(
            """{ shipments(where: { parcels: { some: { id: { eq: "p-2" } } } }) { name } }""");

        Assert.Equal("Third", string.Join(" ", data.GetProperty("shipments").EnumerateArray().Select(s => s.GetProperty("name").GetString())));

        // p-4 is of (eu, 9): the region alone would have matched it to (eu, 1) and (eu, 2).
        var none = await trino.ExecuteAsync(
            """{ shipments(where: { parcels: { some: { id: { eq: "p-4" } } } }) { name } }""");

        Assert.Equal(0, none.GetProperty("shipments").GetArrayLength());
    }

    [Fact]
    public async Task A_to_one_relation_is_joined_by_all_the_parts_of_the_key()
    {
        var data = await trino.ExecuteAsync("{ shipments(order: [{ region: ASC }, { number: ASC }]) { name depot { name } } }");

        // The table has the depot of (eu, 1) twice; one row is picked.
        var depots = data.GetProperty("shipments").EnumerateArray()
            .Select(s => $"{s.GetProperty("name").GetString()}:{(s.GetProperty("depot").ValueKind == JsonValueKind.Null ? "" : "depot")}")
            .ToArray();

        Assert.Equal(["First:depot", "Second:", "Third:"], depots);
    }

    private static string Render(JsonElement data)
        => string.Join(" ", data.GetProperty("shipments").EnumerateArray().Select(s =>
            $"{s.GetProperty("name").GetString()}:{string.Join(",", s.GetProperty("parcels").EnumerateArray().Select(p => p.GetProperty("id").GetString()))}"));
}

using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

/// <summary>
/// BUG-19 and BUG-20: zoned timestamps and the values the engine does not cast to JSON.
/// </summary>
[Collection(TrinoCollection.Name)]
public class NestedValueTrinoTests(TrinoFixture trino)
{
    private const string Fields =
        "id seen days stay { from until } times hashes badges { key value } "
        + "slot { opens token note } slots { opens token note }";

    [Fact]
    public async Task Zoned_timestamps_keep_their_instant()
    {
        var data = await trino.ExecuteAsync("{ visits(order: [{ id: ASC }]) { id seen } }");
        var visits = data.GetProperty("visits");

        Assert.Equal(
            new DateTimeOffset(2024, 1, 15, 8, 30, 0, TimeSpan.Zero),
            visits[0].GetProperty("seen").GetDateTimeOffset().ToUniversalTime());
        Assert.Equal(
            new DateTimeOffset(2024, 7, 15, 15, 30, 0, TimeSpan.Zero),
            visits[1].GetProperty("seen").GetDateTimeOffset().ToUniversalTime());
    }

    [Fact]
    public async Task Nested_dates_times_and_binaries_are_read()
    {
        var data = await trino.ExecuteAsync($"{{ visits(order: [{{ id: ASC }}]) {{ {Fields} }} }}");
        var visit = data.GetProperty("visits")[0];

        Assert.Equal("2024-01-15", visit.GetProperty("days")[0].GetString());
        Assert.Equal(JsonValueKind.Null, visit.GetProperty("days")[1].ValueKind);

        var stay = visit.GetProperty("stay");
        Assert.Equal(
            new DateTimeOffset(2024, 1, 15, 10, 30, 0, TimeSpan.Zero),
            stay.GetProperty("from").GetDateTimeOffset().ToUniversalTime());
        Assert.Equal(
            new DateTimeOffset(2024, 1, 16, 6, 0, 0, TimeSpan.Zero),
            stay.GetProperty("until").GetDateTimeOffset().ToUniversalTime());

        Assert.StartsWith("10:30:00", visit.GetProperty("times")[0].GetString());
        Assert.Equal([0x0A, 0x0B], Bytes(visit.GetProperty("hashes")[0]));
        Assert.Equal("gold", visit.GetProperty("badges")[0].GetProperty("key").GetString());
        Assert.Equal(
            Guid.Parse("12151fd2-7586-11e9-8f9e-2a86e4085a59"),
            Guid.Parse(visit.GetProperty("badges")[0].GetProperty("value").GetString()!));

        var slot = visit.GetProperty("slot");
        Assert.StartsWith("09:00:00", slot.GetProperty("opens").GetString());
        Assert.Equal([0xFF], Bytes(slot.GetProperty("token")));
        Assert.Equal("n", slot.GetProperty("note").GetString());

        var slots = visit.GetProperty("slots");
        Assert.Equal("n", slots[0].GetProperty("note").GetString());
        Assert.Equal([0xFF], Bytes(slots[0].GetProperty("token")));
        Assert.Equal(JsonValueKind.Null, slots[1].ValueKind);
    }

    [Fact]
    public async Task Missing_complex_values_stay_null()
    {
        var data = await trino.ExecuteAsync($"{{ visits(order: [{{ id: ASC }}]) {{ {Fields} }} }}");
        var visit = data.GetProperty("visits")[1];

        foreach (var field in (string[])["days", "stay", "times", "hashes", "badges", "slot", "slots"])
        {
            Assert.Equal(JsonValueKind.Null, visit.GetProperty(field).ValueKind);
        }
    }

    // The schema shows byte[] as a list of bytes or as a Base64 string, depending on where it is nested.
    private static byte[] Bytes(JsonElement value)
        => value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(b => b.GetByte()).ToArray()
            : value.GetBytesFromBase64();
}

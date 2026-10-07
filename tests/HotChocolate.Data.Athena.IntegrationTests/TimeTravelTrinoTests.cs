namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-06, BUG-22
[Collection(TrinoCollection.Name)]
public class TimeTravelTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_current_table_has_all_rows()
        => Assert.Equal("e-1,e-2,e-3,e-4", await IdsAsync(""));

    [Fact]
    public async Task A_snapshot_is_read_by_its_id()
        => Assert.Equal("e-1,e-2,e-3", await IdsAsync($"asOfVersion: {trino.FirstSnapshot}"));

    [Fact]
    public async Task A_snapshot_is_read_by_time()
        => Assert.Equal("e-1,e-2,e-3", await IdsAsync($"asOf: \"{trino.FirstSnapshotTime:O}\""));

    [Fact]
    public async Task A_snapshot_is_sampled()
    {
        Assert.Equal("e-1,e-2,e-3", await IdsAsync($"asOfVersion: {trino.FirstSnapshot}, sample: 100"));
        Assert.Equal("e-1,e-2,e-3", await IdsAsync($"sample: 100, asOf: \"{trino.FirstSnapshotTime:O}\""));
        Assert.Equal("e-1,e-2,e-3,e-4", await IdsAsync("sample: 100"));
    }

    private async Task<string> IdsAsync(string arguments)
    {
        var data = await trino.ExecuteAsync(
            $"{{ lakeEvents({arguments}{(arguments.Length > 0 ? ", " : "")}order: [{{ id: ASC }}]) {{ id }} }}");

        return string.Join(",", data.GetProperty("lakeEvents").EnumerateArray().Select(e => e.GetProperty("id").GetString()));
    }
}

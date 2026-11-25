using System.Text.Json;
using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-16: the table iceberg.lake.events has two snapshots: three rows, then a fourth.
[Collection(TrinoCollection.Name)]
public class IcebergMetadataTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_snapshots_are_read_and_a_client_can_choose_one_to_read_the_table_by()
    {
        var snapshots = (await QueryAsync(
            "{ eventsSnapshots(order: [{ committedAt: ASC }]) { snapshotId parentId operation summary { key value } } }"))
            .GetProperty("eventsSnapshots");

        Assert.True(snapshots.GetArrayLength() >= 2);

        // The snapshot that holds the first three rows is among them, and its summary says how many rows the table had.
        var first = snapshots.EnumerateArray().Single(s => s.GetProperty("snapshotId").GetInt64() == trino.FirstSnapshot);

        Assert.Equal("append", first.GetProperty("operation").GetString());
        Assert.Contains(first.GetProperty("summary").EnumerateArray(), pair => pair.GetProperty("key").GetString() == "total-records");

        // The snapshot the metadata names is a version the table reads.
        var rows = (await QueryAsync($"{{ events(asOfVersion: {first.GetProperty("snapshotId").GetInt64()}) {{ id }} }}")).GetProperty("events");

        Assert.Equal(3, rows.GetArrayLength());
    }

    [Fact]
    public async Task The_history_says_which_snapshot_was_current_when()
    {
        var history = (await QueryAsync("{ eventsHistory(order: [{ madeCurrentAt: ASC }]) { snapshotId isCurrentAncestor } }")).GetProperty("eventsHistory");

        Assert.True(history.GetArrayLength() >= 2);
        Assert.Contains(history.EnumerateArray(), h => h.GetProperty("snapshotId").GetInt64() == trino.FirstSnapshot);
        Assert.All(history.EnumerateArray(), h => Assert.True(h.GetProperty("isCurrentAncestor").GetBoolean()));
    }

    [Fact]
    public async Task The_files_and_the_manifests_of_the_current_snapshot_are_listed()
    {
        var data = await QueryAsync("{ eventsFiles { filePath fileFormat recordCount } eventsManifests { path addedDataFilesCount } }");

        var files = data.GetProperty("eventsFiles").EnumerateArray().ToArray();

        Assert.NotEmpty(files);
        Assert.Equal(4, files.Sum(f => f.GetProperty("recordCount").GetInt64()));
        Assert.All(files, f => Assert.EndsWith(".parquet", f.GetProperty("filePath").GetString(), StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(data.GetProperty("eventsManifests").EnumerateArray());
    }

    [Fact]
    public async Task The_branches_and_tags_are_listed_where_the_engine_has_them()
    {
        var refs = (await QueryAsync("{ eventsRefs { name type snapshotId } }")).GetProperty("eventsRefs");

        Assert.Contains(refs.EnumerateArray(), r => r.GetProperty("name").GetString() == "main" && r.GetProperty("type").GetString() == "BRANCH");
    }

    private async Task<JsonElement> QueryAsync(string query)
    {
        var executor = await new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(trino.Runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType(d => d.Name("Query").Field("noop").Resolve(_ => 1))
            .AddAthenaFiltering()
            .AddSorting()
            .AddAthenaEntity<LakeEvent>("events", "iceberg.lake.events", o =>
            {
                o.Arguments = AthenaArguments.Paging | AthenaArguments.AsOfVersion;
                o.IcebergMetadata = AthenaIcebergMetadata.All;
            })
            .BuildRequestExecutorAsync();

        var json = (await executor.ExecuteAsync(query)).ToJson();
        var document = JsonDocument.Parse(json);

        Assert.False(document.RootElement.TryGetProperty("errors", out _), json);
        return document.RootElement.GetProperty("data");
    }
}

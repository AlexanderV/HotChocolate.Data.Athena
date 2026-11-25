using Microsoft.Extensions.DependencyInjection;
namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-17: the Iceberg table iceberg.lake.events has e-1, e-2, e-3 in its first snapshot and e-4 in its second.
[Collection(TrinoCollection.Name)]
public class ConsistentReadTrinoTests(TrinoFixture trino)
{
    private static void Consistent(AthenaOptions o) => o.Entities["LakeEvent"] = new AthenaSettings { ConsistentRead = true };

    [Fact]
    public async Task The_table_is_read_at_the_moment_of_the_request()
    {
        trino.Runner.Statements.Clear();

        var data = await trino.ExecuteAsync("{ lakeEvents(order: [{ id: ASC }]) { id } }", Consistent);

        Assert.Equal("e-1,e-2,e-3,e-4", Ids(data));
        Assert.Contains("FOR TIMESTAMP AS OF TIMESTAMP", Assert.Single(trino.Runner.Statements));
    }

    [Fact]
    public async Task The_client_names_the_moment_of_the_operation()
    {
        var data = await trino.ExecuteAsync(
            $"query @athena(asOf: \"{trino.FirstSnapshotTime:O}\") {{ lakeEvents(order: [{{ id: ASC }}]) {{ id }} }}",
            Consistent,
            configureSchema: builder => builder.AddAthenaDirective());

        Assert.Equal("e-1,e-2,e-3", Ids(data));
    }

    [Fact]
    public async Task Without_the_setting_the_table_is_read_as_it_is()
    {
        trino.Runner.Statements.Clear();

        await trino.ExecuteAsync("{ lakeEvents { id } }");

        Assert.DoesNotContain("FOR TIMESTAMP", Assert.Single(trino.Runner.Statements));
    }

    private static string Ids(System.Text.Json.JsonElement data)
        => string.Join(",", data.GetProperty("lakeEvents").EnumerateArray().Select(e => e.GetProperty("id").GetString()));
}

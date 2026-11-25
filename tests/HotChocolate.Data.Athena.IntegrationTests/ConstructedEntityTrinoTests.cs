using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// TYPE-08
[Collection(TrinoCollection.Name)]
public class ConstructedEntityTrinoTests(TrinoFixture trino)
{
    private const string Id1 = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";

    private static string Ids(JsonElement list) => string.Join(",", list.EnumerateArray().Select(t => t.GetProperty("id").GetString()));

    [Fact]
    public async Task A_record_is_read_filtered_and_sorted()
    {
        var data = await trino.ExecuteAsync(
            $$"""{ tokenRecords(where: { uid: { eq: "{{Id1}}" } }, order: [{ id: DESC }]) { id uid text } }""");

        var records = data.GetProperty("tokenRecords");

        Assert.Equal("t-3,t-1", Ids(records));
        Assert.Equal(Id1, records[1].GetProperty("uid").GetString());
        Assert.Equal(Id1, records[1].GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, records[0].GetProperty("text").ValueKind);
    }

    [Fact]
    public async Task Pages_by_a_cursor_work_over_a_record()
    {
        var first = await trino.ExecuteAsync("{ tokenRecordPages(first: 2, order: [{ id: ASC }]) { nodes { id } pageInfo { endCursor hasNextPage } } }");

        var page = first.GetProperty("tokenRecordPages");
        var cursor = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();

        Assert.Equal("t-1,t-2", Ids(page.GetProperty("nodes")));

        var second = await trino.ExecuteAsync($$"""{ tokenRecordPages(first: 2, after: "{{cursor}}", order: [{ id: ASC }]) { nodes { id } } }""");

        Assert.Equal("t-3,t-4", Ids(second.GetProperty("tokenRecordPages").GetProperty("nodes")));
    }

    [Fact]
    public async Task An_aggregate_may_be_a_record()
    {
        var data = await trino.ExecuteAsync("{ tokenRecordStats { count } }");

        Assert.Equal(4, data.GetProperty("tokenRecordStats")[0].GetProperty("count").GetInt64());
    }
}

using System.Text.Json;
using HotChocolate.Data;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// HC-07: the engine refuses what the schema no longer offers, and the schema still runs what it keeps.
// gadgets: g-1 {color: red, size: L}, {hits: 50}; g-2 {color: blue}, {hits: 5, misses: 1}; g-3 {}, no counters; g-4 has no maps at all.
[Collection(TrinoCollection.Name)]
public class SchemaCleanupTrinoTests(TrinoFixture trino)
{
    // ---- the engine

    [Fact]
    public async Task The_engine_does_not_order_json_or_a_map()
    {
        var json = await Assert.ThrowsAnyAsync<Exception>(
            () => trino.Runner.ExecuteAsync("SELECT j FROM (VALUES (JSON '2'), (JSON '1')) t(j) ORDER BY j"));
        var map = await Assert.ThrowsAnyAsync<Exception>(
            () => trino.Runner.ExecuteAsync("SELECT m FROM (VALUES (MAP(ARRAY['a'], ARRAY[1]))) t(m) ORDER BY m"));

        Assert.Contains("not orderable", json.ToString());
        Assert.Contains("not orderable", map.ToString());
    }

    [Fact]
    public async Task The_engine_has_no_elements_in_binary_and_no_hours_in_a_date()
    {
        var binary = await Assert.ThrowsAnyAsync<Exception>(
            () => trino.Runner.ExecuteAsync("SELECT any_match(CAST('ab' AS varbinary), x -> x = 1)"));
        var date = await Assert.ThrowsAnyAsync<Exception>(
            () => trino.Runner.ExecuteAsync("SELECT current_date - INTERVAL '3' HOUR"));

        Assert.NotEmpty(binary.Message);
        Assert.NotEmpty(date.Message);
    }

    // ---- the schema

    [Fact]
    public async Task A_column_read_as_json_is_in_the_response_and_not_in_where_and_order()
    {
        var data = await ExecuteAsync("{ docs(order: [{ id: ASC }]) { id attributes } }");
        var docs = data.GetProperty("docs");

        Assert.Equal(4, docs.GetArrayLength());
        Assert.Equal("red", docs[0].GetProperty("attributes").GetProperty("color").GetString());

        foreach (var query in new[]
        {
            "{ docs(order: [{ attributes: ASC }]) { id } }",
            "{ docs(where: { attributes: { valueKind: { eq: OBJECT } } }) { id } }"
        })
        {
            Assert.Contains("\"errors\"", await ExecuteRawAsync(query));
        }
    }

    [Fact]
    public async Task What_the_schema_keeps_runs_on_the_engine()
    {
        var data = await ExecuteAsync(
            """{ docs(where: { id: { in: ["g-1", "g-2"] }, counters: { hasKey: "hits" } }, order: [{ id: DESC }]) { id } }""");

        Assert.Equal("g-2,g-1", string.Join(",", data.GetProperty("docs").EnumerateArray().Select(r => r.GetProperty("id").GetString())));
    }

    // ---- support

    private Task<JsonElement> ExecuteAsync(string query) => trino.ExecuteAsync(query, configureSchema: Extend);

    private Task<string> ExecuteRawAsync(string query) => trino.ExecuteRawAsync(query, configureSchema: Extend);

    private static void Extend(IRequestExecutorBuilder schema) => schema.AddTypeExtension<DocQuery>();

    [ExtendObjectType(OperationTypeNames.Query)]
    public class DocQuery
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<GadgetDoc> GetDocs(IResolverContext context) => context.AthenaQuery<GadgetDoc>("memory.default.gadgets");
    }

    // One map of the table read as JSON, which the filter and the sort do not have, and another as a map, which the filter has.
    public class GadgetDoc
    {
        public string Id { get; set; } = string.Empty;

        public JsonElement? Attributes { get; set; }

        public Dictionary<string, long>? Counters { get; set; }
    }
}

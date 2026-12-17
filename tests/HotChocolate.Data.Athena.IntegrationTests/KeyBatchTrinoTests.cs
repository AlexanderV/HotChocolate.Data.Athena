using System.Text.Json;
using HotChocolate.Data;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// HC-08: the fields that read a row by its key are one statement on the engine, and the rows go to the keys they belong to.
// gadgets: g-1..g-4. places: p-1 and p-3 have the code `ab`, p-2 `abcde`, p-4 none; the column is char(5).
[Collection(TrinoCollection.Name)]
public class KeyBatchTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task Fields_by_key_are_read_with_one_statement_and_every_key_gets_its_row()
    {
        trino.Runner.Statements.Clear();

        var data = await ExecuteAsync(
            """{ a: gadgetRow(id: "g-3") { id } b: gadgetRow(id: "g-1") { id } c: gadgetRow(id: "none") { id } d: gadgetRow(id: "g-4") { id } }""");

        var statement = Assert.Single(trino.Runner.Statements);
        Assert.Contains("\"id\" IN ('g-3', 'g-1', 'none', 'g-4')", statement);
        Assert.Equal("g-3", data.GetProperty("a").GetProperty("id").GetString());
        Assert.Equal("g-1", data.GetProperty("b").GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("c").ValueKind);
        Assert.Equal("g-4", data.GetProperty("d").GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_key_that_is_not_selected_still_finds_its_row()
    {
        var data = await ExecuteAsync(
            """{ a: gadgetRow(id: "g-2") { counters { key value } } b: gadgetRow(id: "g-1") { counters { key value } } c: gadgetRow(id: "g-3") { counters { key value } } }""");

        Assert.Equal("hits:5,misses:1", Counters(data.GetProperty("a")));
        Assert.Equal("hits:50", Counters(data.GetProperty("b")));
        Assert.Equal(string.Empty, Counters(data.GetProperty("c")));
    }

    [Fact]
    public async Task The_helper_of_a_field_written_by_hand_batches_in_the_same_way()
    {
        trino.Runner.Statements.Clear();

        var data = await ExecuteAsync("""{ a: gadgetOf(id: "g-2") { id } b: gadgetOf(id: "g-3") { id } c: gadgetOf(id: "g-1") { id } }""");

        Assert.Contains("\"id\" IN ('g-2', 'g-3', 'g-1')", Assert.Single(trino.Runner.Statements));
        Assert.Equal("g-2,g-3,g-1", string.Join(",", new[] { "a", "b", "c" }.Select(f => data.GetProperty(f).GetProperty("id").GetString())));
    }

    // char(5): the engine compares without the padding, the rows come back without it.
    [Fact]
    public async Task A_fixed_length_key_finds_its_row_whatever_the_padding_of_the_key()
    {
        trino.Runner.Statements.Clear();

        var data = await ExecuteAsync(
            """{ a: placeByCode(code: "abcde") { id } b: placeByCode(code: "abcde ") { id } c: placeByCode(code: "zz") { id } }""");

        Assert.Single(trino.Runner.Statements);
        Assert.Equal("p-2", data.GetProperty("a").GetProperty("id").GetString());
        Assert.Equal("p-2", data.GetProperty("b").GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("c").ValueKind);
    }

    // The key is not unique here: two rows have `ab`. A key gets one of its rows, as the field that reads it alone does.
    [Fact]
    public async Task A_key_that_has_two_rows_gets_one_of_them_and_does_not_take_the_place_of_another()
    {
        var data = await ExecuteAsync("""{ a: placeByCode(code: "ab") { id } b: placeByCode(code: "abcde") { id } }""");

        Assert.Contains(data.GetProperty("a").GetProperty("id").GetString(), new[] { "p-1", "p-3" });
        Assert.Equal("p-2", data.GetProperty("b").GetProperty("id").GetString());
    }

    [Fact]
    public async Task UseFirstOrDefault_and_UseSingleOrDefault_run_on_the_engine()
    {
        var first = await ExecuteAsync("""{ firstPlace(where: { code: { eq: "ab" } }) { id } missing: firstPlace(where: { code: { eq: "zz" } }) { id } }""");
        var single = await ExecuteAsync("""{ singlePlace(where: { code: { eq: "abcde" } }) { id } }""");
        var twoRows = await ExecuteRawAsync("""{ singlePlace(where: { code: { eq: "ab" } }) { id } }""");

        Assert.Contains(first.GetProperty("firstPlace").GetProperty("id").GetString(), new[] { "p-1", "p-3" });
        Assert.Equal(JsonValueKind.Null, first.GetProperty("missing").ValueKind);
        Assert.Equal("p-2", single.GetProperty("singlePlace").GetProperty("id").GetString());
        Assert.Contains("\"errors\"", twoRows);
    }

    // ---- support

    // g-3 has no counters at all.
    private static string Counters(JsonElement gadget)
        => gadget.GetProperty("counters").ValueKind == JsonValueKind.Null
            ? string.Empty
            : string.Join(",", gadget.GetProperty("counters").EnumerateArray().Select(c => $"{c.GetProperty("key").GetString()}:{c.GetProperty("value").GetInt64()}").Order());

    private Task<JsonElement> ExecuteAsync(string query) => trino.ExecuteAsync(query, configureSchema: Extend);

    private Task<string> ExecuteRawAsync(string query) => trino.ExecuteRawAsync(query, configureSchema: Extend);

    private static void Extend(IRequestExecutorBuilder schema)
    {
        schema
            .AddAthenaEntity<GadgetRow>("gadgetRows", "memory.default.gadgets", o =>
            {
                o.SingularName = "gadgetRow";
                o.Fields = AthenaEntityFields.ByKey;
            })
            .AddAthenaEntity<PlaceByCode>("placesByCode", "memory.default.places", o =>
            {
                o.SingularName = "placeByCode";
                o.Fields = AthenaEntityFields.ByKey;
            })
            .AddTypeExtension<KeyQuery>();
    }

    [ExtendObjectType(OperationTypeNames.Query)]
    public class KeyQuery
    {
        public ValueTask<GadgetRow?> GetGadgetOf(IResolverContext context, string id, CancellationToken cancellationToken)
            => context.AthenaByKeyAsync<GadgetRow>("memory.default.gadgets", id, cancellationToken: cancellationToken);

        [UseFirstOrDefault]
        [UseFiltering]
        public IExecutable<PlaceByCode> GetFirstPlace(IResolverContext context) => context.AthenaQuery<PlaceByCode>("memory.default.places");

        [UseSingleOrDefault]
        [UseFiltering]
        public IExecutable<PlaceByCode> GetSinglePlace(IResolverContext context) => context.AthenaQuery<PlaceByCode>("memory.default.places");
    }

    public class GadgetRow
    {
        public string Id { get; set; } = string.Empty;

        public Dictionary<string, long>? Counters { get; set; }
    }

    public class PlaceByCode
    {
        public string Id { get; set; } = string.Empty;

        [AthenaKey]
        [AthenaColumn(FixedLength = true)]
        public string? Code { get; set; }
    }
}

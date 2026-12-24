using HotChocolate.Data;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// FLT-13: like, nlike, ilike and nilike. The table of this class is created by the first test that needs it:
//   s-01 apple (tags v1, x)   s-02 Apple (V2)   s-03 apricot   s-04 "50% off"   s-05 "50 off"   s-06 a_c   s-07 abc
//   s-08 back\slash   s-09 NULL   s-10 it's   s-11 ""   s-12 École   s-13 "a", a line break, "b"
// In the GraphQL strings below "50\\%" is the text 50\% (the escape of GraphQL first, then the one of LIKE).
[Collection(TrinoCollection.Name)]
public class LikeOperatorTrinoTests(TrinoFixture trino)
{
    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private static bool s_created;

    // ---- % and _

    [Theory]
    // The case counts.
    [InlineData("""like: "ap%" """, "s-01,s-03")]
    [InlineData("""like: "A%" """, "s-02")]
    [InlineData("""like: "%e" """, "s-01,s-02,s-12")]
    [InlineData("""like: "a%c" """, "s-06,s-07")]
    // _ is exactly one character.
    [InlineData("""like: "a_c" """, "s-06,s-07")]
    [InlineData("""like: "___" """, "s-06,s-07,s-13")]
    [InlineData("""like: "_pple" """, "s-01,s-02")]
    // Both of them take a line break and a character that is not a letter.
    [InlineData("""like: "a_b" """, "s-13")]
    [InlineData("""like: "a%b" """, "s-13")]
    // The pattern is the whole text.
    [InlineData("""like: "app" """, "")]
    [InlineData("""like: "" """, "s-11")]
    [InlineData("""like: "%" """, "s-01,s-02,s-03,s-04,s-05,s-06,s-07,s-08,s-10,s-11,s-12,s-13")]
    // A quote is a quote.
    [InlineData("""like: "it's" """, "s-10")]
    [InlineData("""like: "x' OR 'a'='a" """, "")]
    public async Task A_wildcard_of_the_client_is_a_wildcard(string where, string expected)
        => Assert.Equal(expected, await IdsAsync(where));

    // ---- \% \_ \\

    [Theory]
    [InlineData("""like: "50\\%%" """, "s-04")]
    [InlineData("""like: "50%" """, "s-04,s-05")]
    [InlineData("""like: "%\\%%" """, "s-04")]
    [InlineData("""like: "a\\_c" """, "s-06")]
    [InlineData("""like: "%\\_%" """, "s-06")]
    [InlineData("""like: "back\\\\slash" """, "s-08")]
    [InlineData("""like: "%\\\\%" """, "s-08")]
    public async Task A_backslash_takes_the_next_character_literally(string where, string expected)
        => Assert.Equal(expected, await IdsAsync(where));

    // ---- the negations and the rows without a value

    [Theory]
    // s-09 has no word: neither the pattern nor its negation is true for it.
    [InlineData("""nlike: "ap%" """, "s-02,s-04,s-05,s-06,s-07,s-08,s-10,s-11,s-12,s-13")]
    [InlineData("""nlike: "%" """, "")]
    [InlineData("""nlike: "50\\%%" """, "s-01,s-02,s-03,s-05,s-06,s-07,s-08,s-10,s-11,s-12,s-13")]
    [InlineData("""like: "a%", nlike: "ap%" """, "s-06,s-07,s-13")]
    public async Task A_negation_does_not_return_the_rows_without_a_value(string where, string expected)
        => Assert.Equal(expected, await IdsAsync(where));

    [Fact]
    public async Task The_rows_without_a_value_are_picked_up_by_a_condition_of_their_own()
        => Assert.Equal(
            "s-02,s-04,s-05,s-06,s-07,s-08,s-09,s-10,s-11,s-12,s-13",
            await FilterIdsAsync("""or: [{ word: { nlike: "ap%" } }, { word: { eq: null } }]"""));

    // ---- the case

    [Theory]
    [InlineData("""ilike: "ap%" """, "s-01,s-02,s-03")]
    [InlineData("""ilike: "AP%" """, "s-01,s-02,s-03")]
    [InlineData("""ilike: "APPLE" """, "s-01,s-02")]
    [InlineData("""ilike: "_PPLE" """, "s-01,s-02")]
    [InlineData("""ilike: "école" """, "s-12")]
    [InlineData("""ilike: "ÉCOLE" """, "s-12")]
    [InlineData("""like: "école" """, "")]
    [InlineData("""like: "École" """, "s-12")]
    // The escaped wildcards are the same in both.
    [InlineData("""ilike: "50\\%%" """, "s-04")]
    [InlineData("""ilike: "A\\_C" """, "s-06")]
    [InlineData("""nilike: "ap%" """, "s-04,s-05,s-06,s-07,s-08,s-10,s-11,s-12,s-13")]
    [InlineData("""nilike: "%" """, "")]
    public async Task The_case_counts_in_like_and_does_not_in_ilike(string where, string expected)
        => Assert.Equal(expected, await IdsAsync(where));

    // ---- elsewhere

    [Theory]
    [InlineData("""tags: { some: { like: "v%" } }""", "s-01")]
    [InlineData("""tags: { some: { ilike: "v%" } }""", "s-01,s-02")]
    [InlineData("""tags: { some: { like: "_" } }""", "s-01")]
    [InlineData("""tags: { none: { like: "v%" } }""", "s-02,s-03,s-04,s-05,s-06,s-07,s-08,s-09,s-10,s-11,s-12,s-13")]
    public async Task The_operators_work_on_the_elements_of_an_array(string where, string expected)
        => Assert.Equal(expected, await FilterIdsAsync(where));

    [Theory]
    [InlineData("""code: { like: "ab" }""", "p-1,p-3")]
    [InlineData("""code: { like: "%b" }""", "p-1,p-3")]
    [InlineData("""code: { like: "abc%" }""", "p-2")]
    [InlineData("""code: { nlike: "abc%" }""", "p-1,p-3")]
    [InlineData("""code: { ilike: "AB" }""", "p-1,p-3")]
    [InlineData("""code: { ilike: "ABCD_" }""", "p-2")]
    // The padding is gone before the comparison: a space at the end of the pattern has nothing to meet.
    [InlineData("""code: { like: "ab " }""", "")]
    public async Task A_char_column_is_compared_without_its_padding(string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ places(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, string.Join(",", data.GetProperty("places").EnumerateArray().Select(p => p.GetProperty("id").GetString())));
    }

    // ---- execution parameters

    [Theory]
    [InlineData("""like: "50\\%%" """, "s-04")]
    [InlineData("""like: "it's" """, "s-10")]
    [InlineData("""nlike: "a_c" """, "s-01,s-02,s-03,s-04,s-05,s-08,s-10,s-11,s-12,s-13")]
    [InlineData("""ilike: "ÉCOLE" """, "s-12")]
    public async Task The_pattern_gives_the_same_rows_as_an_execution_parameter(string where, string expected)
    {
        var before = trino.Runner.Parameterized;

        Assert.Equal(expected, await IdsAsync(where, parameters: true));
        Assert.True(trino.Runner.Parameterized > before, "the statement was sent with parameters");
    }

    // ---- why the gateway refuses an escape character that escapes nothing

    [Theory]
    [InlineData("""abc\""")]
    [InlineData("""a\bc""")]
    public async Task The_engine_fails_a_query_whose_pattern_has_a_stray_escape_character(string pattern)
    {
        await EnsureTableAsync();

        var ex = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => trino.Runner.ExecuteAsync($$"""SELECT id FROM memory.default.like_samples WHERE word LIKE '{{pattern}}' ESCAPE '\'"""));

        Assert.Contains("Escape character must be followed by '%', '_' or the escape character itself", ex.Message);
    }

    [Fact]
    public async Task The_gateway_refuses_it_before_the_engine_does()
    {
        await EnsureTableAsync();

        var before = trino.Runner.Statements.Count;
        var json = await trino.ExecuteRawAsync("""{ likeSamples(where: { word: { like: "abc\\" } }) { id } }""", configureSchema: Extend);

        Assert.Contains("escape character", json);
        Assert.DoesNotContain("Trino:", json);
        Assert.Equal(before, trino.Runner.Statements.Count);
    }

    // ---- support

    // The conditions on the column `word`: `like: "a%"`.
    private Task<string> IdsAsync(string condition, bool parameters = false)
        => FilterIdsAsync($"word: {{ {condition} }}", parameters);

    // A whole filter.
    private async Task<string> FilterIdsAsync(string filter, bool parameters = false)
    {
        await EnsureTableAsync();

        var data = await trino.ExecuteAsync(
            $"{{ likeSamples(where: {{ {filter} }}, order: [{{ id: ASC }}]) {{ id }} }}",
            o => o.UseExecutionParameters = parameters,
            configureSchema: Extend);

        return string.Join(",", data.GetProperty("likeSamples").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
    }

    private static void Extend(IRequestExecutorBuilder schema) => schema.AddTypeExtension<LikeQuery>();

    private async Task EnsureTableAsync()
    {
        await s_gate.WaitAsync();

        try
        {
            if (s_created)
            {
                return;
            }

            await trino.Runner.ExecuteAsync("CREATE TABLE memory.default.like_samples (id varchar, word varchar, tags array(varchar))");
            await trino.Runner.ExecuteAsync(
                """
                INSERT INTO memory.default.like_samples VALUES
                ('s-01', 'apple', ARRAY['v1', 'x']),
                ('s-02', 'Apple', ARRAY['V2']),
                ('s-03', 'apricot', ARRAY[]),
                ('s-04', '50% off', ARRAY[]),
                ('s-05', '50 off', ARRAY[]),
                ('s-06', 'a_c', ARRAY[]),
                ('s-07', 'abc', ARRAY[]),
                ('s-08', 'back\slash', ARRAY[]),
                ('s-09', NULL, ARRAY[]),
                ('s-10', 'it''s', ARRAY[]),
                ('s-11', '', ARRAY[]),
                ('s-12', 'École', ARRAY[]),
                ('s-13', 'a' || chr(10) || 'b', ARRAY[])
                """);

            s_created = true;
        }
        finally
        {
            s_gate.Release();
        }
    }

    [ExtendObjectType(OperationTypeNames.Query)]
    public class LikeQuery
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<LikeSample> GetLikeSamples(IResolverContext context) => context.AthenaQuery<LikeSample>("memory.default.like_samples");
    }

    public class LikeSample
    {
        public string Id { get; set; } = string.Empty;

        public string? Word { get; set; }

        public List<string>? Tags { get; set; }
    }
}

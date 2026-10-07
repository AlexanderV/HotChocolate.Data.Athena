using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// BUG-13
public class FixedLengthTests
{
    private readonly FakeRunner _runner = new();

    [Fact]
    public async Task Values_are_selected_without_their_padding()
    {
        await ExecuteAsync("{ places { id code codes origin { country city } name } }");

        Assert.Equal(
            """
            SELECT "id", rtrim("code") AS "code", CAST(transform("codes", x0 -> rtrim(x0)) AS JSON) AS "codes", CAST(IF("origin" IS NULL, NULL, map_from_entries(ARRAY[ROW('country', CAST(rtrim("origin"."country") AS JSON)), ROW('city', CAST("origin"."city" AS JSON))])) AS JSON) AS "origin", "name" FROM "places" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Theory]
    [InlineData("""code: { eq: "ab" }""", "\"code\" = 'ab'")]
    [InlineData("""code: { in: ["ab", "cd"] }""", "\"code\" IN ('ab', 'cd')")]
    [InlineData("""code: { nin: ["ab"] }""", "\"code\" NOT IN ('ab')")]
    [InlineData("""code: { contains: "b" }""", """rtrim("code") LIKE '%b%' ESCAPE '\'""")]
    [InlineData("""code: { nendsWith: "b" }""", """rtrim("code") NOT LIKE '%b' ESCAPE '\'""")]
    [InlineData("""code: { startsWith: "a" }""", """rtrim("code") LIKE 'a%' ESCAPE '\'""")]
    [InlineData("""code: { matches: "b$" }""", "regexp_like(rtrim(\"code\"), 'b$')")]
    [InlineData("""code: { ieq: "AB" }""", "lower(rtrim(\"code\")) = lower('AB')")]
    [InlineData("""code: { iendsWith: "B" }""", """lower(rtrim("code")) LIKE lower('%B') ESCAPE '\'""")]
    [InlineData("""codes: { some: { endsWith: "b" } }""", """any_match("codes", x -> rtrim(x) LIKE '%b' ESCAPE '\')""")]
    [InlineData("""codes: { some: { eq: "ab" } }""", "any_match(\"codes\", x -> x = 'ab')")]
    [InlineData("""origin: { country: { endsWith: "A" } }""", """rtrim("origin"."country") LIKE '%A' ESCAPE '\'""")]
    [InlineData("""name: { endsWith: "b" }""", "\"name\" LIKE '%b' ESCAPE '\\'")]
    public async Task Patterns_are_matched_without_the_padding(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ places(where: {{ {where} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "places" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Sorting_and_the_partition_check_use_the_column_itself()
    {
        var json = await ExecuteAsync("""{ places(where: { code: { startsWith: "a" } }, order: [{ code: DESC }]) { code } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT rtrim("code") AS "code" FROM "places" WHERE rtrim("code") LIKE 'a%' ESCAPE '\' ORDER BY "code" DESC LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Group_keys_and_extremes_lose_the_padding()
    {
        var json = await ExecuteAsync(
            "{ placesAggregate(groupBy: [CODE], order: [{ key: CODE }]) { keys { code } count max { code } countDistinct { code } } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """
            SELECT rtrim("code") AS "k_code", count(*) AS "count", max(rtrim("code")) AS "max_code", count(DISTINCT "code") AS "countdistinct_code" FROM "places" GROUP BY rtrim("code") ORDER BY rtrim("code") ASC LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var executor = await TestGateway.BuildAsync(
            new ServiceCollection()
                .AddSingleton<IAthenaQueryRunner>(_runner)
                .AddAthenaGateway()
                .AddGraphQLServer()
                .AddQueryType<Query>()
                .AddAthenaFiltering()
                .AddSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Place> GetPlaces(IResolverContext context) => context.AthenaQuery<Place>("places");

        [UseAthenaAggregation<Place>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPlacesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Place>("places").ExecuteAsync(ct);
    }

    public class Place
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn(FixedLength = true)]
        public string? Code { get; set; }

        [AthenaColumn(FixedLength = true)]
        public List<string>? Codes { get; set; }

        public Origin? Origin { get; set; }

        public string? Name { get; set; }
    }

    public class Origin
    {
        [AthenaColumn(FixedLength = true)]
        public string? Country { get; set; }

        public string? City { get; set; }
    }
}

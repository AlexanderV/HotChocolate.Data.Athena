using System.Reflection;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// AGG-11
public class ElementKeyTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*) FROM (")
            ? new AthenaResultSet(["_col0"], [["2"]])
            : sql.Contains("k_tags")
                ? new AthenaResultSet(["k_tags", "count"], [["new", "3"], ["vip", "1"], [null, "2"]])
                : new AthenaResultSet(["tag", "count"], [["new", "3"], ["vip", "1"]])
    };

    [Fact]
    public async Task Rows_are_counted_once_for_each_element_of_an_array()
    {
        var json = await ExecuteAsync("{ tagCounts { tag count } }");

        Assert.Equal(
            """
            SELECT "athena_e" AS "tag", count(*) AS "count" FROM "visits" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") WHERE "owner" = 'ann' GROUP BY "athena_e" LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"tag\": \"new\"", json);
        Assert.Contains("\"count\": 3", json);
    }

    [Fact]
    public async Task A_row_with_an_empty_array_can_be_kept_as_a_group_without_a_key()
    {
        await ExecuteAsync("{ allTagCounts { tag count } }");

        Assert.Equal(
            """
            SELECT "athena_e" AS "tag", count(*) AS "count" FROM "visits" LEFT JOIN UNNEST ("tags") AS "athena_u" ("athena_e") ON TRUE GROUP BY "athena_e" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task The_element_joins_the_rows_the_newest_row_pick_chose()
    {
        await ExecuteAsync("{ currentTagCounts { tag count } }");

        Assert.Equal(
            """
            SELECT "athena_e" AS "tag", count(*) AS "count" FROM (SELECT * FROM (SELECT *, row_number() OVER (PARTITION BY "id" ORDER BY "seen" DESC) AS "athena_latest" FROM "visits") WHERE "athena_latest" = 1) CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") GROUP BY "athena_e" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task The_groups_are_counted_over_the_same_rows()
    {
        await ExecuteAsync("{ pagedTagCounts { items { tag } totalCount } }");

        Assert.Contains(
            """SELECT count(*) FROM (SELECT 1 FROM "visits" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") GROUP BY "athena_e")""",
            _runner.Statements);
    }

    [Fact]
    public void Only_an_array_of_plain_values_can_be_unnested_once()
    {
        Assert.Contains("not an array", Assert.Throws<ArgumentException>(
            () => new AthenaAggregateBuilder<Visit, TagCount>().KeyOfElements(r => r.Line, v => v.Lines)).Message);

        var builder = new AthenaAggregateBuilder<Visit, TagCount>().KeyOfElements(r => r.Tag, v => v.Tags);

        Assert.Contains("only one array", Assert.Throws<InvalidOperationException>(
            () => builder.KeyOfElements(r => r.Tag, v => v.Tags)).Message);
    }

    // ---- the client shapes them

    [Fact]
    public async Task An_array_column_can_be_grouped_by_its_elements_in_the_schema()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        Assert.Equal("TAGS, SCORES", string.Join(", ", Block(schema, "enum VisitElementField ").Split('\n', StringSplitOptions.TrimEntries)));
        Assert.Contains("groupByElement: VisitElementField", Flatten(Block(schema, "visitsAggregate(", ')')));

        var keys = Flatten(Block(schema, "type VisitAggregateKeys"));

        Assert.Contains("tags: String", keys);
        Assert.Contains("scores: Int", keys);
        Assert.Contains("element: VisitElementField", Flatten(Block(schema, "input VisitAggregateOrderInput")));

        // `Lines` is an array of objects and has no plain element.
        Assert.DoesNotContain("LINES", Block(schema, "enum VisitElementField "));
    }

    [Fact]
    public async Task The_client_groups_by_the_elements_and_sorts_by_them()
    {
        var json = await ExecuteAsync(
            """
            {
              visitsAggregate(groupByElement: TAGS, order: [{ element: TAGS, direction: DESC }]) {
                keys { tags }
                count
              }
            }
            """);

        Assert.Equal(
            """
            SELECT "athena_e" AS "k_tags", count(*) AS "count" FROM "visits" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") GROUP BY "athena_e" ORDER BY "athena_e" DESC LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"tags\": \"new\"", json);
        Assert.Contains("\"tags\": null", json);
    }

    [Fact]
    public async Task The_elements_come_with_other_keys_and_where()
    {
        await ExecuteAsync(
            """{ visitsAggregate(where: { owner: { eq: "ann" } }, groupBy: [OWNER], groupByElement: TAGS) { keys { owner tags } count } }""");

        Assert.Equal(
            """
            SELECT "owner" AS "k_owner", "athena_e" AS "k_tags", count(*) AS "count" FROM "visits" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") WHERE "owner" = 'ann' GROUP BY "owner", "athena_e" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Numbers_in_an_array_are_the_keys_of_their_own_type()
    {
        await ExecuteAsync("{ visitsAggregate(groupByElement: SCORES) { keys { scores } count } }");

        Assert.Contains("CROSS JOIN UNNEST (\"scores\")", _runner.Sql);
    }

    [Fact]
    public async Task The_element_counts_among_the_keys()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            "{ limitedAggregate(groupBy: [OWNER], groupByElement: TAGS) { count } }", _runner);

        Assert.Contains("allows 1", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_server_names_the_arrays_among_the_columns_to_group_by()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        // An entity without arrays and a field that may not group at all have no `groupByElement`.
        Assert.DoesNotContain("groupByElement", Flatten(Block(schema, "plainAggregate(", ')')));
        Assert.DoesNotContain("groupByElement", Flatten(Block(schema, "totalsAggregate(", ')')));
        Assert.DoesNotContain("keys", Flatten(Block(schema, "type TotalsAggregate ")));

        // An array that is named is the only one; a scalar column that is not named is not a key.
        Assert.Equal("TAGS", string.Join(", ", Block(schema, "enum TagsOnlyElementField ").Split('\n', StringSplitOptions.TrimEntries)));
        Assert.Contains("tags: String", Flatten(Block(schema, "type TagsOnlyAggregateKeys")));
        Assert.DoesNotContain("groupBy:", Flatten(Block(schema, "tagsOnlyAggregate(", ')')));
    }

    [Fact]
    public async Task An_element_in_order_has_to_be_grouped_by()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            "{ visitsAggregate(order: [{ element: TAGS }]) { count } }", _runner);

        Assert.Contains("not the `groupByElement`", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_array_needs_the_right_to_group_by_it()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddScoped<IAthenaColumnAuthorizer, DenyTags>());

        var json = (await executor.ExecuteAsync("{ visitsAggregate(groupByElement: TAGS) { count } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task An_array_that_is_not_an_array_of_plain_values_is_refused_by_the_settings()
    {
        var ex = Assert.ThrowsAny<Exception>(() => TestGateway.CreateExecutorAsync<BadQuery>(_runner).GetAwaiter().GetResult());

        Assert.Contains("GroupByFields", ex.ToString());
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    private static string Flatten(string text) => string.Join(" ", text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    private static string Block(string schema, string start, char end = '}')
    {
        var index = schema.IndexOf(start, StringComparison.Ordinal);
        Assert.True(index >= 0, $"`{start}` is not in the schema.");

        var block = schema[(index + start.Length)..];
        return block[..block.IndexOf(end)].TrimStart(' ', '{').Trim();
    }

    private sealed class DenyTags : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(Visit.Tags) || usage != AthenaColumnUsage.Group;
    }

    public class Query
    {
        [UseFiltering(typeof(Visit))]
        public IExecutable<TagCount> GetTagCounts(IResolverContext context)
            => context.AthenaAggregate<Visit, TagCount>("visits", g => g
                .Where(v => v.Owner, "ann")
                .KeyOfElements(r => r.Tag, v => v.Tags)
                .Count(r => r.Count));

        public IExecutable<TagCount> GetAllTagCounts(IResolverContext context)
            => context.AthenaAggregate<Visit, TagCount>("visits", g => g
                .KeyOfElements(r => r.Tag, v => v.Tags, keepEmpty: true)
                .Count(r => r.Count));

        public IExecutable<TagCount> GetCurrentTagCounts(IResolverContext context)
            => context.AthenaAggregate<Visit, TagCount>("visits", g => g
                .LatestBy(v => v.Id, v => v.Seen)
                .KeyOfElements(r => r.Tag, v => v.Tags)
                .Count(r => r.Count));

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<TagCount>> GetPagedTagCounts(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregate<Visit, TagCount>("visits", g => g
                .KeyOfElements(r => r.Tag, v => v.Tags)
                .Count(r => r.Count)).ToCollectionSegmentAsync(context, ct);

        [UseAthenaAggregation<Visit>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetVisitsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Visit>("visits").ExecuteAsync(ct);

        [UseAthenaAggregation<Visit>(Name = "Limited", MaxGroupKeys = 1)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetLimitedAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Visit>("visits").ExecuteAsync(ct);

        [UseAthenaAggregation<Visit>(Name = "TagsOnly", GroupByFields = [nameof(Visit.Tags)])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetTagsOnlyAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Visit>("visits").ExecuteAsync(ct);

        [UseAthenaAggregation<Visit>(Name = "Totals", GroupByFields = [])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetTotalsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Visit>("visits").ExecuteAsync(ct);

        [UseAthenaAggregation<Plain>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPlainAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Plain>("plain").ExecuteAsync(ct);
    }

    public class BadQuery
    {
        [UseAthenaAggregation<Visit>(GroupByFields = [nameof(Visit.Lines)])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetVisitsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Visit>("visits").ExecuteAsync(ct);
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        public string? Owner { get; set; }

        public DateTimeOffset Seen { get; set; }

        public List<string>? Tags { get; set; }

        public int[]? Scores { get; set; }

        public List<Line>? Lines { get; set; }
    }

    public class Line
    {
        public string? Sku { get; set; }
    }

    public class Plain
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }
    }

    public class TagCount
    {
        public string? Tag { get; set; }

        public Line? Line { get; set; }

        public long Count { get; set; }
    }
}

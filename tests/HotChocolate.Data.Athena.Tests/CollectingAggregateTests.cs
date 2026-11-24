using System.Reflection;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// AGG-08
public class CollectingAggregateTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("k_owner")
            ? new AthenaResultSet(
                ["k_owner", "arrayagg_tag_seen_desc_2", "listagg_tag_none_3B20", "arrayagg_score_none_100", "arrayagg_seen_none_100", "listagg_score_none_2C20"],
                [["ann", """["b","a"]""", "a; b", "[1,2]", """["2024-01-15 10:30:00.000"]""", "1, 2"], ["bob", null, null, null, null, null]])
            : new AthenaResultSet(
                ["owner", "tags", "joined", "scores"],
                [["ann", """["a","b"]""", "a, b", """{"a":1,"b":2}"""]])
    };

    [Fact]
    public async Task The_values_of_a_group_are_gathered_in_the_description()
    {
        var json = await ExecuteAsync("{ ownerValues { owner tags joined scores { key value } } }");

        Assert.Equal(
            """
            SELECT "owner" AS "owner", CAST(slice(array_agg("tag" ORDER BY "seen" DESC) FILTER (WHERE "tag" IS NOT NULL), 1, 3) AS JSON) AS "tags", listagg ("tag", ', ') WITHIN GROUP (ORDER BY "tag" ASC) AS "joined", CAST(map_agg("tag", "score") AS JSON) AS "scores" FROM "visits" GROUP BY "owner" LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"a\"", json);
        Assert.Contains("\"joined\": \"a, b\"", json);
        Assert.Contains("\"key\": \"b\"", json);
    }

    [Fact]
    public void The_description_has_the_forms_of_all_three()
    {
        var builder = new AthenaAggregateBuilder<Visit, OwnerValues>()
            .ArrayAgg(r => r.Tags, v => v.Tag)
            .ArrayAgg(r => r.TopTags, v => v.Tag, v => v.Seen, descending: true, limit: 5, skipNulls: true)
            .ListAgg(r => r.Joined, v => v.Score, "|", truncation: "…")
            .ListAgg(r => r.Joined, v => v.Tag, v => v.Seen, " / ", descending: true)
            .MapAgg(r => r.Scores, v => v.Tag, v => v.Score);

        Assert.Equal(
            [
                """array_agg("tag")""",
                """slice(array_agg("tag" ORDER BY "seen" DESC) FILTER (WHERE "tag" IS NOT NULL), 1, 5)""",
                """listagg(CAST("score" AS varchar), '|' ON OVERFLOW TRUNCATE '…' WITH COUNT) WITHIN GROUP (ORDER BY CAST("score" AS varchar) ASC)""",
                """listagg("tag", ' / ') WITHIN GROUP (ORDER BY "seen" DESC)""",
                """map_agg("tag", "score")"""
            ],
            builder.Items.Select(i => i.Sql));
    }

    [Fact]
    public void A_filter_goes_inside_of_a_limited_list()
    {
        var builder = new AthenaAggregateBuilder<Visit, OwnerValues>()
            .ArrayAgg(r => r.Tags, v => v.Tag, v => v.Seen, limit: 3)
            .Filter(v => v.Score > 1);

        Assert.Equal(
            """slice(array_agg("tag" ORDER BY "seen" ASC) FILTER (WHERE "score" > 1), 1, 3)""",
            builder.Items[0].Sql);
        Assert.Contains("filter already", Assert.Throws<InvalidOperationException>(() => builder.Filter(v => v.Score > 2)).Message);
    }

    [Fact]
    public void The_limit_has_to_be_positive()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new AthenaAggregateBuilder<Visit, OwnerValues>().ArrayAgg(r => r.Tags, v => v.Tag, limit: 0));

    // ---- the client shapes them

    [Fact]
    public async Task Collecting_functions_have_fields_with_an_order_and_a_size()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        Assert.Contains("arrayAgg: VisitArrayAggFields!", schema);
        Assert.Contains("listAgg: VisitListAggFields!", schema);

        var array = Flatten(Block(schema, "type VisitArrayAggFields"));
        var list = Flatten(Block(schema, "type VisitListAggFields"));

        Assert.Contains("tag( orderBy: VisitField direction: AthenaSortDirection! = ASC limit: Int! = 100", array);
        Assert.Contains("score( orderBy: VisitField direction: AthenaSortDirection! = ASC limit: Int! = 100", array);
        Assert.Contains("tag( orderBy: VisitField direction: AthenaSortDirection! = ASC separator: String! = \", \"", list);
        Assert.Matches(@"limit: Int! = 100 .*where: VisitFilterInput \): \[String\]", array);

        // A function that returns many values cannot be compared or sorted by.
        var functions = Flatten(Block(schema, "enum AthenaAggregateFunction "));
        Assert.DoesNotContain("ARRAY_AGG", functions);
        Assert.DoesNotContain("LIST_AGG", functions);
    }

    [Fact]
    public async Task The_client_chooses_the_order_the_size_and_the_separator()
    {
        var json = await ExecuteAsync(
            """
            {
              visitsAggregate(groupBy: [OWNER]) {
                keys { owner }
                arrayAgg { tag(orderBy: SEEN, direction: DESC, limit: 2) }
                listAgg { tag(separator: "; ") }
              }
            }
            """);

        Assert.Equal(
            """
            SELECT "owner" AS "k_owner", CAST(slice(array_agg("tag" ORDER BY "seen" DESC) FILTER (WHERE "tag" IS NOT NULL), 1, 2) AS JSON) AS "arrayagg_tag_seen_desc_2", listagg ("tag", '; ' ON OVERFLOW TRUNCATE '...' WITH COUNT) WITHIN GROUP (ORDER BY "tag" ASC) AS "listagg_tag_none_3B20" FROM "visits" GROUP BY "owner" LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"tag\": [", json);
        Assert.Contains("\"b\"", json);
        Assert.Contains("\"tag\": \"a; b\"", json);
        Assert.Contains("\"tag\": null", json);
    }

    [Fact]
    public async Task Other_types_come_back_as_lists_of_their_own_type()
    {
        var json = await ExecuteAsync(
            """
            {
              visitsAggregate(groupBy: [OWNER]) {
                arrayAgg { score seen }
                listAgg { score(separator: ", ") }
              }
            }
            """);

        Assert.Contains("CAST(slice(array_agg(\"score\") FILTER (WHERE \"score\" IS NOT NULL), 1, 100) AS JSON) AS \"arrayagg_score_none_100\"", _runner.Sql);
        Assert.Contains("listagg (CAST(\"score\" AS varchar), ', ' ON OVERFLOW TRUNCATE '...' WITH COUNT) WITHIN GROUP (ORDER BY CAST(\"score\" AS varchar) ASC)", _runner.Sql);
        Assert.Contains("\"score\": [", json);
        Assert.Contains("\"score\": \"1, 2\"", json);
        Assert.Contains("2024-01-15T10:30:00", json);
    }

    [Fact]
    public async Task The_size_is_bounded_by_the_server()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            "{ visitsAggregate { arrayAgg { tag(limit: 101) } } }", _runner);

        Assert.Contains("has to be within [1, 100]", json);
        Assert.Empty(_runner.Statements);

        json = await TestGateway.ExecuteAsync<Query>("{ visitsAggregate { arrayAgg { tag(limit: 0) } } }", _runner);

        Assert.Contains("has to be within [1, 100]", json);

        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        Assert.Contains("limit: Int! = 5", Flatten(Block(schema, "type SmallArrayAggFields")));
    }

    [Fact]
    public async Task The_server_sets_the_default_size_of_a_list()
    {
        await TestGateway.ExecuteAsync<Query>("{ smallAggregate { arrayAgg { tag } } }", _runner);

        Assert.Contains("1, 5) AS JSON) AS \"arrayagg_tag_none_5\"", _runner.Sql);

        var json = await TestGateway.ExecuteAsync<Query>("{ smallAggregate { arrayAgg { tag(limit: 6) } } }", _runner);

        Assert.Contains("has to be within [1, 5]", json);
    }

    [Fact]
    public async Task The_separator_is_short()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            """{ visitsAggregate { listAgg { tag(separator: "12345678901234567") } } }""", _runner);

        Assert.Contains("longer than 16", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_separator_is_quoted()
    {
        await ExecuteAsync("""{ visitsAggregate { listAgg { tag(separator: "it's") } } }""");

        Assert.Contains("listagg (\"tag\", 'it''s' ON OVERFLOW", _runner.Sql);
    }

    [Fact]
    public async Task The_order_may_come_from_variables()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);
        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument(
                    "query($by: VisitField, $d: AthenaSortDirection!, $n: Int!) { visitsAggregate { arrayAgg { tag(orderBy: $by, direction: $d, limit: $n) } } }")
                .SetVariableValues(new Dictionary<string, object?> { ["by"] = "SEEN", ["d"] = "DESC", ["n"] = 4 })
                .Build());

        Assert.DoesNotContain("\"errors\"", result.ToJson());
        Assert.Contains("array_agg(\"tag\" ORDER BY \"seen\" DESC)", _runner.Sql);
        Assert.Contains(", 1, 4) AS JSON)", _runner.Sql);
    }

    [Fact]
    public async Task The_server_allows_the_collecting_functions_one_by_one()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");
        var group = Block(schema, "type OnlyListsAggregate ");

        Assert.Contains("arrayAgg", group);
        Assert.DoesNotContain("listAgg", group);
        Assert.DoesNotContain("count", group);
        Assert.DoesNotContain("having", Block(schema, "onlyListsAggregate(", ')'));
    }

    [Fact]
    public async Task The_column_that_orders_needs_the_right_to_read_it()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddScoped<IAthenaColumnAuthorizer, DenySeen>());

        var json = (await executor.ExecuteAsync("{ visitsAggregate { arrayAgg { tag(orderBy: SEEN) } } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public void The_maximum_size_has_to_be_positive()
    {
        var ex = Assert.ThrowsAny<Exception>(() => TestGateway.CreateExecutorAsync<BadQuery>(_runner).GetAwaiter().GetResult());

        Assert.Contains("MaxCollected", ex.ToString());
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

    private sealed class DenySeen : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(Visit.Seen);
    }

    public class Query
    {
        public IExecutable<OwnerValues> GetOwnerValues(IResolverContext context)
            => context.AthenaAggregate<Visit, OwnerValues>("visits", g => g
                .Key(r => r.Owner, v => v.Owner)
                .ArrayAgg(r => r.Tags, v => v.Tag, v => v.Seen, descending: true, limit: 3, skipNulls: true)
                .ListAgg(r => r.Joined, v => v.Tag)
                .MapAgg(r => r.Scores, v => v.Tag, v => v.Score));

        [UseAthenaAggregation<Visit>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetVisitsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Visit>("visits").ExecuteAsync(ct);

        [UseAthenaAggregation<Visit>(Name = "Small", MaxCollected = 5)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetSmallAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Visit>("visits").ExecuteAsync(ct);

        [UseAthenaAggregation<Visit>(Name = "OnlyLists", Functions = AthenaAggregateFunctions.ArrayAgg)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetOnlyListsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Visit>("visits").ExecuteAsync(ct);
    }

    public class BadQuery
    {
        [UseAthenaAggregation<Visit>(MaxCollected = 0)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetVisitsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Visit>("visits").ExecuteAsync(ct);
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        public string? Owner { get; set; }

        public string? Tag { get; set; }

        public int? Score { get; set; }

        public DateTimeOffset? Seen { get; set; }
    }

    public class OwnerValues
    {
        public string? Owner { get; set; }

        public List<string>? Tags { get; set; }

        public List<string>? TopTags { get; set; }

        public string? Joined { get; set; }

        public Dictionary<string, int>? Scores { get; set; }
    }
}

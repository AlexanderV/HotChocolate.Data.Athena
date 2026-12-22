using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// MIX-04: the groups of an aggregation in pages with cursors.
public class AggregateConnectionTests
{
    private readonly FakeRunner _runner;

    // What the engine answers for the statement of the groups, when a test cares about the rows.
    private Func<string, AthenaResultSet>? _groups;

    public AggregateConnectionTests()
        => _runner = new FakeRunner
        {
            Handler = sql => _groups?.Invoke(sql)
                ?? (sql.StartsWith("SELECT count(*) FROM", StringComparison.Ordinal)
                    ? new AthenaResultSet(["_col0"], [["7"]])
                    : new AthenaResultSet([], []))
        };

    // ---- the statement

    [Fact]
    public async Task The_groups_are_ordered_by_the_order_of_the_client_and_then_by_every_key()
    {
        _groups = Groups;

        var json = await ExecuteAsync(
            """
            {
              groups(groupBy: [ZONE, SPECIES], order: [{ function: SUM, field: WEIGHT, direction: DESC }], first: 2) {
                edges { cursor node { keys { zone species } count sum { weight } } }
                pageInfo { hasNextPage hasPreviousPage startCursor endCursor }
                totalCount
              }
            }
            """);

        Assert.Equal(
            [
                """SELECT "zone" AS "k_zone", "species" AS "k_species", count(*) AS "count", sum("weight") AS "sum_weight", sum("weight") AS "athena_o0", "zone" AS "athena_o1", "species" AS "athena_o2" FROM "visits" GROUP BY "zone", "species" ORDER BY "athena_o0" DESC, "athena_o1" ASC, "athena_o2" ASC LIMIT 3""",
                """SELECT count(*) FROM (SELECT 1 FROM "visits" GROUP BY "zone", "species")"""
            ],
            _runner.Statements.OrderBy(s => s.StartsWith("SELECT count", StringComparison.Ordinal)));

        using var document = JsonDocument.Parse(json);
        var groups = document.RootElement.GetProperty("data").GetProperty("groups");
        var edges = groups.GetProperty("edges").EnumerateArray().ToArray();

        // One group more than the page holds only tells that another page follows.
        Assert.Equal(2, edges.Length);
        Assert.Equal("A", edges[0].GetProperty("node").GetProperty("keys").GetProperty("zone").GetString());
        Assert.Equal(3, edges[0].GetProperty("node").GetProperty("count").GetInt64());
        Assert.True(groups.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.False(groups.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
        Assert.Equal(7, groups.GetProperty("totalCount").GetInt32());
        Assert.Equal(edges[0].GetProperty("cursor").GetString(), groups.GetProperty("pageInfo").GetProperty("startCursor").GetString());
        Assert.Equal(edges[1].GetProperty("cursor").GetString(), groups.GetProperty("pageInfo").GetProperty("endCursor").GetString());

        // The cursor holds the values the groups are ordered by, in the order of the items.
        Assert.Equal("""[30.5,"A","lion"]""", Decode(edges[0].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task The_page_after_a_cursor_holds_the_groups_the_order_puts_behind_it()
    {
        _groups = Groups;

        var json = await ExecuteAsync(
            $$"""
            {
              groups(groupBy: [ZONE, SPECIES], order: [{ function: SUM, field: WEIGHT, direction: DESC }], first: 2, after: "{{Encode("""[20,"B","zebra"]""")}}") {
                edges { node { keys { zone } } }
                pageInfo { hasNextPage hasPreviousPage }
              }
            }
            """);

        // The groups are computed, then the ones behind the cursor are kept: the cursor reads the items, not the expressions.
        HasStatement(
            """SELECT * FROM (SELECT "zone" AS "k_zone", "species" AS "k_species", sum("weight") AS "athena_o0", "zone" AS "athena_o1", "species" AS "athena_o2" FROM "visits" GROUP BY "zone", "species") WHERE (("athena_o0" < 20 OR "athena_o0" IS NULL) OR ("athena_o0" = 20 AND "athena_o1" > 'B') OR ("athena_o0" = 20 AND "athena_o1" = 'B' AND ("athena_o2" > 'zebra' OR "athena_o2" IS NULL))) ORDER BY "athena_o0" DESC, "athena_o1" ASC, "athena_o2" ASC LIMIT 3""");
        Assert.Contains("\"hasPreviousPage\": true", json);
        Assert.Contains("\"hasNextPage\": true", json);
    }

    [Fact]
    public async Task Pages_follow_one_another_to_the_last_group()
    {
        // The engine of the test keeps the groups and answers every page by the cursor it gets.
        string[][] all = [["A", "5"], ["B", "4"], ["C", "3"], ["D", "2"], ["E", "1"]];
        var seen = new List<string>();

        _groups = sql =>
        {
            // The groups behind the cursor: the statement says which value the count has to be below.
            var below = System.Text.RegularExpressions.Regex.Match(sql, @"""athena_o0"" < (\d+)");
            var rest = below.Success ? all.Where(g => int.Parse(g[1]) < int.Parse(below.Groups[1].Value)) : all;

            return new AthenaResultSet(
                ["k_zone", "athena_o0", "athena_o1"],
                rest.Take(3).Select(g => (IReadOnlyList<string?>)[g[0], g[1], g[0]]).ToList());
        };

        string? after = null;

        for (var page = 0; page < 10; page++)
        {
            var json = await ExecuteAsync(
                $$"""{ groups(groupBy: [ZONE], order: [{ function: COUNT, direction: DESC }], first: 2{{(after is null ? "" : $", after: \"{after}\"")}}) { edges { cursor node { keys { zone } } } pageInfo { hasNextPage endCursor } } }""");

            using var document = JsonDocument.Parse(json);
            var groups = document.RootElement.GetProperty("data").GetProperty("groups");

            seen.AddRange(groups.GetProperty("edges").EnumerateArray().Select(e => e.GetProperty("node").GetProperty("keys").GetProperty("zone").GetString()!));
            var more = groups.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean();
            after = groups.GetProperty("pageInfo").GetProperty("endCursor").GetString();

            if (!more)
            {
                break;
            }
        }

        Assert.Equal(["A", "B", "C", "D", "E"], seen);
    }

    [Fact]
    public async Task A_group_without_a_value_is_followed_by_the_place_of_null()
    {
        // NULL first: what follows a null group is every group that has a value.
        await ExecuteAsync(
            $$"""{ groups(groupBy: [SPECIES], order: [{ key: SPECIES, nulls: FIRST }], after: "{{Encode("[null]")}}") { edges { cursor } } }""");

        HasStatement(
            """SELECT * FROM (SELECT "species" AS "k_species", "species" AS "athena_o0" FROM "visits" GROUP BY "species") WHERE ("athena_o0" IS NOT NULL) ORDER BY "athena_o0" ASC NULLS FIRST LIMIT 101""");

        // NULL last, the engine's own: what follows a null group is nothing but the groups of the keys behind it.
        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ groups(groupBy: [SPECIES], after: "{{Encode("[null]")}}") { edges { cursor } } }""");

        Assert.DoesNotContain(_runner.Statements, s => s.Contains("IS NOT NULL", StringComparison.Ordinal));
        Assert.Contains(_runner.Statements, s => s.Contains("WHERE false", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_key_that_is_in_the_order_is_ordered_once_where_the_client_put_it()
    {
        await ExecuteAsync("{ groups(groupBy: [ZONE, SPECIES], order: [{ key: ZONE, direction: DESC }]) { edges { cursor } } }");

        Assert.Contains(
            """ORDER BY "athena_o0" DESC, "athena_o1" ASC LIMIT 101""",
            _runner.Statements.Single(s => s.Contains("\"visits\"", StringComparison.Ordinal) && !s.StartsWith("SELECT count", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_condition_of_the_groups_stays_inside_and_the_count_has_it_too()
    {
        await ExecuteAsync(
            $$"""{ groups(groupBy: [ZONE], having: [{ function: COUNT, gte: 2 }], after: "{{Encode("""["A"]""")}}", first: 5) { edges { cursor } totalCount } }""");

        HasStatement(
            """SELECT * FROM (SELECT "zone" AS "k_zone", "zone" AS "athena_o0" FROM "visits" GROUP BY "zone" HAVING count(*) >= 2) WHERE ("athena_o0" > 'A') ORDER BY "athena_o0" ASC LIMIT 6""");

        // The groups the cursor leaves out are counted too: the count is that of the whole result.
        HasStatement("""SELECT count(*) FROM (SELECT 1 FROM "visits" GROUP BY "zone" HAVING count(*) >= 2)""");
    }

    [Fact]
    public async Task Without_keys_there_is_one_group_and_nothing_after_it()
    {
        _groups = _ => new AthenaResultSet(["count"], [["9"]]);

        var json = await ExecuteAsync("{ groups(groupBy: []) { edges { cursor node { count } } pageInfo { hasNextPage } } }");

        Assert.Contains("\"count\": 9", json);
        Assert.Contains("\"hasNextPage\": false", json);

        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ groups(groupBy: [], after: "{{Encode("[]")}}") { edges { cursor } } }""");

        Assert.Contains(_runner.Statements, s => s.Contains("WHERE false", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_page_that_asks_for_nothing_but_the_count_reads_no_group()
    {
        await ExecuteAsync("{ groups(groupBy: [ZONE]) { totalCount } }");

        Assert.Equal(["""SELECT count(*) FROM (SELECT 1 FROM "visits" GROUP BY "zone")"""], _runner.Statements);
    }

    [Fact]
    public async Task The_count_is_not_read_when_it_is_not_selected()
    {
        await ExecuteAsync("{ groups(groupBy: [ZONE]) { edges { cursor } pageInfo { hasNextPage } } }");

        Assert.DoesNotContain(_runner.Statements, s => s.StartsWith("SELECT count", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_count_is_capped_by_the_server()
    {
        var json = await ExecuteAsync("{ groups(groupBy: [ZONE]) { totalCount totalCountCapped } }", options: o => o.MaxTotalCount = 5);

        Assert.Contains("""SELECT count(*) FROM (SELECT 1 FROM "visits" GROUP BY "zone" LIMIT 6)""", _runner.Statements);
        Assert.Contains("\"totalCount\": 5", json);
        Assert.Contains("\"totalCountCapped\": true", json);
    }

    [Fact]
    public async Task The_nodes_and_the_edges_of_a_page_are_computed_together()
    {
        await ExecuteAsync("{ groups(groupBy: [ZONE]) { nodes { count } edges { node { sum { weight } } } } }");

        var sql = _runner.Statements.Single(s => s.Contains("\"visits\"", StringComparison.Ordinal));

        Assert.Contains("count(*) AS \"count\"", sql);
        Assert.Contains("sum(\"weight\") AS \"sum_weight\"", sql);
    }

    [Fact]
    public async Task The_nodes_of_a_page_are_the_nodes_of_its_edges()
    {
        _groups = Groups;

        var json = await ExecuteAsync("{ groups(groupBy: [ZONE, SPECIES], first: 2) { nodes { keys { zone } count } edges { node { keys { zone } count } } } }");

        using var document = JsonDocument.Parse(json);
        var groups = document.RootElement.GetProperty("data").GetProperty("groups");
        // The same groups, in the same order, whichever of the two fields reads them.
        static string[] Read(IEnumerable<JsonElement> nodes)
            => nodes.Select(n => n.GetProperty("keys").GetProperty("zone").GetString() + ":" + n.GetProperty("count").GetInt64()).ToArray();

        Assert.Equal(["A:3", "B:2"], Read(groups.GetProperty("nodes").EnumerateArray()));
        Assert.Equal(["A:3", "B:2"], Read(groups.GetProperty("edges").EnumerateArray().Select(e => e.GetProperty("node"))));
    }

    [Fact]
    public async Task The_elements_of_an_array_are_keys_of_the_pages_and_may_be_missing()
    {
        _groups = sql => sql.StartsWith("SELECT count(*) FROM", StringComparison.Ordinal)
            ? new AthenaResultSet(["_col0"], [["3"]])
            : new AthenaResultSet(["k_tags", "athena_o0"], [["vip", "vip"], ["new", "new"], [null, null]]);

        var json = await ExecuteAsync("{ tagGroups(groupByElement: TAGS, order: [{ element: TAGS, direction: DESC }], first: 2) { edges { cursor node { keys { tags } } } } }");

        HasStatement(
            """SELECT "athena_e" AS "k_tags", "athena_e" AS "athena_o0" FROM "tagged" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") GROUP BY "athena_e" ORDER BY "athena_o0" DESC LIMIT 3""");

        using var document = JsonDocument.Parse(json);
        var edges = document.RootElement.GetProperty("data").GetProperty("tagGroups").GetProperty("edges").EnumerateArray().ToArray();

        Assert.Equal("""["new"]""", Decode(edges[1].GetProperty("cursor").GetString()!));

        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ tagGroups(groupByElement: TAGS, order: [{ element: TAGS, direction: DESC }], first: 2, after: "{{edges[1].GetProperty("cursor").GetString()}}") { edges { cursor } } }""");

        // An element may be missing (a row without elements is kept as a group without a key), so the groups without a value follow it.
        HasStatement(
            """SELECT * FROM (SELECT "athena_e" AS "k_tags", "athena_e" AS "athena_o0" FROM "tagged" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") GROUP BY "athena_e") WHERE ("athena_o0" < 'new' OR "athena_o0" IS NULL) ORDER BY "athena_o0" DESC LIMIT 3""");
    }

    [Fact]
    public async Task The_rights_the_masks_and_the_filters_of_the_server_hold_for_the_pages()
    {
        var json = await ExecuteAsync(
            "{ groups(groupBy: [ZONE]) { edges { cursor } } }",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new DenyGroup(nameof(Visit.Zone))));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);

        // The mask is what the groups are made of, the filter of the server limits the rows of the groups and of the count.
        await ExecuteAsync(
            "{ groups(groupBy: [SPECIES], first: 1) { edges { cursor } totalCount } }",
            services => services
                .AddScoped<IAthenaColumnMasker>(_ => new MaskSpecies())
                .AddAthenaDefaultFilter<Visit>(_ => v => v.Alive));

        Assert.Equal(
            [
                """SELECT (IF(false, "species")) AS "k_species", (IF(false, "species")) AS "athena_o0" FROM "visits" WHERE "alive" GROUP BY (IF(false, "species")) ORDER BY "athena_o0" ASC LIMIT 2""",
                """SELECT count(*) FROM (SELECT 1 FROM "visits" WHERE "alive" GROUP BY (IF(false, "species")))"""
            ],
            _runner.Statements.OrderBy(s => s.StartsWith("SELECT count", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_time_bucket_is_a_key_whose_value_the_cursor_holds()
    {
        _groups = _ => new AthenaResultSet(["k_seen", "athena_o0"], [["2024-01-15 00:00:00.000", "2024-01-15 00:00:00.000"]]);

        var json = await ExecuteAsync("""{ groups(timeBuckets: [{ field: SEEN, unit: DAY }], first: 5) { edges { cursor } } }""");

        using var document = JsonDocument.Parse(json);
        var cursor = document.RootElement.GetProperty("data").GetProperty("groups").GetProperty("edges")[0].GetProperty("cursor").GetString()!;

        Assert.Equal("""["2024-01-15T00:00:00Z"]""", Decode(cursor));

        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ groups(timeBuckets: [{ field: SEEN, unit: DAY }], first: 5, after: "{{cursor}}") { edges { cursor } } }""");

        HasStatement(
            """SELECT * FROM (SELECT date_trunc('day', "seen") AS "k_seen", date_trunc('day', "seen") AS "athena_o0" FROM "visits" GROUP BY date_trunc('day', "seen")) WHERE ("athena_o0" > TIMESTAMP '2024-01-15 00:00:00') ORDER BY "athena_o0" ASC LIMIT 6""");
    }

    // ---- the size of a page

    [Theory]
    [InlineData("", 101)]
    [InlineData("first: 7", 8)]
    [InlineData("first: 5000", 1001)]
    public async Task The_page_has_the_size_the_client_asked_for_within_the_limit_of_the_server(string arguments, int limit)
    {
        await ExecuteAsync($"{{ groups(groupBy: [ZONE]{(arguments.Length > 0 ? ", " + arguments : string.Empty)}) {{ edges {{ cursor }} }} }}");

        Assert.EndsWith($" LIMIT {limit}", _runner.Statements.Single(s => s.Contains("\"visits\"", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_without_more_groups_than_it_holds_has_no_next_page()
    {
        _groups = _ => new AthenaResultSet(["k_zone", "athena_o0"], [["A", "A"], ["B", "B"]]);

        var json = await ExecuteAsync("{ groups(groupBy: [ZONE], first: 2) { edges { cursor } pageInfo { hasNextPage } } }");

        Assert.Contains("\"hasNextPage\": false", json);
    }

    [Fact]
    public async Task The_pages_of_a_partitioned_table_need_a_filter_on_a_partition_like_the_list()
    {
        var json = await ExecuteAsync("{ datedGroups(groupBy: [ID]) { edges { cursor } } }", options: o => o.RequirePartitionFilter = true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);

        json = await ExecuteAsync("""{ datedGroups(groupBy: [ID], where: { day: { eq: "2024-01-15" } }) { edges { cursor } } }""", options: o => o.RequirePartitionFilter = true);

        Assert.DoesNotContain("errors", json);
    }

    // ---- cursors

    [Theory]
    [InlineData("not a cursor")]
    [InlineData("WzFd")]
    [InlineData("e30=")]
    public async Task A_cursor_that_is_not_one_of_the_query_is_refused(string cursor)
    {
        var json = await ExecuteAsync($$"""{ groups(groupBy: [ZONE], after: "{{cursor}}") { edges { cursor } } }""");

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.DoesNotContain(_runner.Statements, s => s.Contains("\"visits\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_signed_cursor_is_valid_for_the_query_it_was_made_for()
    {
        _groups = _ => new AthenaResultSet(["k_zone", "athena_o0"], [["A", "A"], ["B", "B"], ["C", "C"]]);

        void Sign(AthenaOptions options) => options.CursorSigningKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

        var json = await ExecuteAsync("{ groups(groupBy: [ZONE], first: 1) { edges { cursor } } }", options: Sign);

        using var document = JsonDocument.Parse(json);
        var cursor = document.RootElement.GetProperty("data").GetProperty("groups").GetProperty("edges")[0].GetProperty("cursor").GetString()!;

        // The values are not the ones of an unsigned cursor.
        Assert.NotEqual(Encode("""["A"]"""), cursor);

        json = await ExecuteAsync($$"""{ groups(groupBy: [ZONE], first: 1, after: "{{cursor}}") { edges { cursor } } }""", options: Sign);

        Assert.DoesNotContain("errors", json);

        // Another filter, another order and another grouping are other queries.
        foreach (var other in new[]
        {
            $$"""{ groups(groupBy: [ZONE], where: { alive: { eq: true } }, first: 1, after: "{{cursor}}") { edges { cursor } } }""",
            $$"""{ groups(groupBy: [ZONE], order: [{ key: ZONE, direction: DESC }], first: 1, after: "{{cursor}}") { edges { cursor } } }""",
            $$"""{ groups(groupBy: [SPECIES], first: 1, after: "{{cursor}}") { edges { cursor } } }""",
            $$"""{ groups(groupBy: [ZONE], having: [{ function: COUNT, gte: 2 }], first: 1, after: "{{cursor}}") { edges { cursor } } }""",
            $$"""{ groups(groupBy: [ZONE], first: 1, after: "{{cursor[..^2]}}AA") { edges { cursor } } }"""
        })
        {
            Assert.Contains(AthenaErrorCodes.InvalidCursor, await ExecuteAsync(other, options: Sign));
        }
    }

    // ---- the values of the order

    [Fact]
    public async Task A_number_that_the_engine_cannot_compare_is_read_as_null_and_so_ordered()
    {
        await ExecuteAsync("{ groups(groupBy: [ZONE], order: [{ function: AVG, field: WEIGHT }]) { edges { cursor } } }");

        var sql = _runner.Statements.Single(s => s.Contains("\"visits\"", StringComparison.Ordinal));

        Assert.Contains("IF(is_finite(avg(\"weight\")), avg(\"weight\")) AS \"athena_o0\"", sql);

        // Kept as the engine has it: NaN is the greatest number.
        _runner.Statements.Clear();
        await ExecuteAsync(
            $$"""{ groups(groupBy: [ZONE], order: [{ function: AVG, field: WEIGHT, nulls: FIRST }], after: "{{Encode("""["NaN","A"]""")}}") { edges { cursor } } }""",
            options: o => o.NonFiniteNumberHandling = AthenaNonFiniteHandling.Keep);

        sql = _runner.Statements.Single(s => s.Contains("\"visits\"", StringComparison.Ordinal));

        Assert.DoesNotContain("is_finite", sql, StringComparison.Ordinal);
        Assert.Contains("\"athena_o0\" IS NULL DESC, \"athena_o0\" ASC", sql, StringComparison.Ordinal);
        Assert.Contains("is_nan(\"athena_o0\")", sql, StringComparison.Ordinal);
    }

    // ---- the schema

    [Fact]
    public async Task The_connection_has_the_pages_of_the_groups_and_none_of_the_subtotals()
    {
        var schema = (await TestGateway.BuildAsync(new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway().AddGraphQLServer().AddQueryType<Query>().AddAthenaFiltering().AddAthenaSorting())).Schema.ToString().ReplaceLineEndings("\n");

        var field = Block(schema, "type Query");

        // The list has the offset and the subtotals, the connection the cursor.
        Assert.Contains("): VisitAggregateConnection!", field);
        Assert.Contains("): [VisitAggregate!]!", field);

        var connection = Block(field, "groups(", ')');

        Assert.Contains("first: Int", connection);
        Assert.Contains("after: String", connection);
        Assert.DoesNotContain("skip:", connection);
        Assert.DoesNotContain("take:", connection);
        Assert.DoesNotContain("grouping", connection);

        var list = Block(field, "groupList(", ')');

        Assert.Contains("skip: Int", list);
        Assert.Contains("grouping:", list);
        Assert.DoesNotContain("first:", list);

        var type = Block(schema, "type VisitAggregateConnection");

        Assert.Contains("edges: [VisitAggregateEdge!]", type);
        Assert.Contains("nodes: [VisitAggregate!]", type);
        Assert.Contains("pageInfo: PageInfo!", type);
        Assert.Contains("totalCount: Int!", type);
        Assert.Contains("totalCountCapped: Boolean!", type);

        var edge = Block(schema, "type VisitAggregateEdge");

        Assert.Contains("cursor: String!", edge);
        Assert.Contains("node: VisitAggregate!", edge);
    }

    [Fact]
    public async Task A_field_that_is_not_a_connection_cannot_read_pages()
    {
        var json = await ExecuteAsync("{ notPages(groupBy: [ZONE]) { zone: count } }");

        Assert.Contains("not a connection of groups", json);
    }

    [Fact]
    public async Task The_entity_has_the_connection_when_it_is_asked_for_by_name()
    {
        var plain = await EntitySchemaAsync(null);
        var asked = await EntitySchemaAsync(AthenaEntityFields.All | AthenaEntityFields.AggregateConnection);

        Assert.DoesNotContain("visitsAggregateConnection", plain);
        Assert.Contains("visitsAggregate(", plain);
        Assert.Contains("visitsAggregateConnection(", asked);
        Assert.Contains("visitsAggregate(", asked);
        Assert.Contains("type VisitAggregateConnection", asked);

        // The connection answers: its statement is the one of the aggregation, paged.
        var executor = await TestGateway.BuildAsync(new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .AddQueryType(d => d.Name(OperationTypeNames.Query))
            .AddAthenaEntity<Visit>("visits", "visits", o => o.Fields = AthenaEntityFields.AggregateConnection)
            .AddAthenaFiltering()
            .AddAthenaSorting());

        var json = (await executor.ExecuteAsync("{ visitsAggregateConnection(groupBy: [ZONE], first: 3) { edges { cursor } } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        HasStatement("""SELECT "zone" AS "k_zone", "zone" AS "athena_o0" FROM "visits" GROUP BY "zone" ORDER BY "athena_o0" ASC LIMIT 4""");
    }

    // ---- support

    private static AthenaResultSet Groups(string sql)
        => sql.StartsWith("SELECT count(*) FROM", StringComparison.Ordinal)
            ? new AthenaResultSet(["_col0"], [["7"]])
            : new AthenaResultSet(
                ["k_zone", "k_species", "count", "sum_weight", "athena_o0", "athena_o1", "athena_o2"],
                [
                    ["A", "lion", "3", "30.5", "30.5", "A", "lion"],
                    ["B", "zebra", "2", "20", "20", "B", "zebra"],
                    ["C", null, "1", "5", "5", "C", null]
                ]);


    private void HasStatement(string expected)
        => Assert.True(_runner.Statements.Contains(expected), "Expected:\n" + expected + "\nStatements:\n" + string.Join("\n", _runner.Statements));

    private static string Encode(string json) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json));

    private static string Decode(string cursor) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cursor));

    private static string Block(string schema, string start, char end = '}')
    {
        var index = schema.IndexOf(start, StringComparison.Ordinal);
        Assert.True(index >= 0, $"`{start}` is not in the schema.");

        var block = schema[(index + start.Length)..];
        var open = end == ')' ? 0 : block.IndexOf('{') + 1;

        return block[open..block.IndexOf(end, open)];
    }

    private async Task<string> EntitySchemaAsync(AthenaEntityFields? fields)
        => (await TestGateway.BuildAsync(new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType(d => d.Name(OperationTypeNames.Query))
            .AddAthenaEntity<Visit>("visits", "visits", o =>
            {
                o.SingularName = "visit";

                if (fields is { } chosen)
                {
                    o.Fields = chosen;
                }
            })
            .AddAthenaFiltering()
            .AddAthenaSorting())).Schema.ToString().ReplaceLineEndings("\n");

    private async Task<string> ExecuteAsync(string query, Action<IServiceCollection>? services = null, Action<AthenaOptions>? options = null)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);

        services?.Invoke(collection);

        var executor = await TestGateway.BuildAsync(collection
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                options?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering()
            .AddAthenaSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseAthenaAggregation<Visit>(Connection = true)]
        public Task<Connection<AthenaAggregateRow>> GetGroups(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Visit>("visits").ToConnectionAsync(context, ct);

        [UseAthenaAggregation<Visit>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetGroupList(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Visit>("visits").ExecuteAsync(ct);

        [UseAthenaAggregation<Tagged>(Connection = true)]
        public Task<Connection<AthenaAggregateRow>> GetTagGroups(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Tagged>("tagged").ToConnectionAsync(context, ct);

        [UseAthenaAggregation<Dated>(Connection = true)]
        public Task<Connection<AthenaAggregateRow>> GetDatedGroups(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Dated>("dated").ToConnectionAsync(context, ct);

        // A list is no connection: it cannot read the pages.
        [UseAthenaAggregation<Visit>(Name = "Plain")]
        public async Task<Connection<AthenaAggregateRow>> GetNotPages(IResolverContext context, CancellationToken ct)
        {
            try
            {
                return await context.AthenaAggregation<Visit>("visits").ToConnectionAsync(context, ct);
            }
            catch (InvalidOperationException ex)
            {
                // The message of an exception does not reach the client.
                throw new GraphQLException(ex.Message);
            }
        }
    }

    private sealed class DenyGroup(string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo info, AthenaColumnUsage usage)
            => !(usage == AthenaColumnUsage.Group && info.Name == property);
    }

    private sealed class MaskSpecies : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, System.Reflection.PropertyInfo property)
            => property.Name == nameof(Visit.Species) ? AthenaColumnMask.Null : null;
    }

    public class Tagged
    {
        public string Id { get; set; } = string.Empty;

        public string[] Tags { get; set; } = [];
    }

    public class Dated
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string Day { get; set; } = string.Empty;
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;

        public string? Species { get; set; }

        public decimal? Weight { get; set; }

        public DateTime Seen { get; set; }

        public bool Alive { get; set; }
    }
}

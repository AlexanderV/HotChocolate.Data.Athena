using System.Reflection;
using System.Text;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// HC-06: a connection of related rows with a page for every parent
public class NestedConnectionTests
{
    private const string Page = """SELECT * FROM (SELECT "id", "species", "zone", row_number() OVER (PARTITION BY "zone" ORDER BY "id" ASC) AS "athena_rn" FROM "logs" WHERE "zone" IN ('A', 'B')) WHERE "athena_rn" <= 3 ORDER BY "athena_rn" LIMIT 1001""";

    private static readonly byte[] s_key = "0123456789abcdef0123456789abcdef"u8.ToArray();

    // The rows of the logs as the engine returns them: the first rows of each zone in the order of the page, numbered.
    private string[][] _logs =
    [
        ["l-1", "lion", "A", "1"],
        ["l-7", "owl", "B", "1"],
        ["l-2", "puma", "A", "2"],
        ["l-3", "tiger", "A", "3"]
    ];

    private readonly FakeRunner _runner;

    public NestedConnectionTests()
    {
        _runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"")
                ? sql.Contains("= 'A'")
                    ? new AthenaResultSet(["id"], [["A"]])
                    : new AthenaResultSet(["id"], [["A"], ["B"]])
                : sql.Contains("athena_total")
                    ? new AthenaResultSet(["zone", "athena_total"], [["A", "5"], ["B", "1"]])
                    : new AthenaResultSet(["id", "species", "zone", "athena_rn"], _logs.Select(row => (IReadOnlyList<string?>)row).ToList())
        };
    }

    [Fact]
    public async Task Every_parent_gets_its_page_from_one_query_and_its_count_from_another()
    {
        var json = await ExecuteAsync(
            "{ zones { id logs(first: 2) { edges { cursor node { id species } } pageInfo { hasNextPage hasPreviousPage startCursor endCursor } totalCount } } }");

        Assert.Equal(Page, PageSql());
        Assert.Equal("""SELECT "zone", count(*) AS "athena_total" FROM "logs" WHERE "zone" IN ('A', 'B') GROUP BY "zone" """.TrimEnd(), CountSql());

        // The third row of A proves that there is a next page; it is not part of this one.
        var a = Logs(json, "A");
        Assert.Equal(["l-1", "l-2"], Ids(a));
        Assert.True(a.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.False(a.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
        Assert.Equal(5, a.GetProperty("totalCount").GetInt32());
        Assert.Equal(Cursor("""["l-1"]"""), a.GetProperty("pageInfo").GetProperty("startCursor").GetString());
        Assert.Equal(Cursor("""["l-2"]"""), a.GetProperty("pageInfo").GetProperty("endCursor").GetString());

        var b = Logs(json, "B");
        Assert.Equal(["l-7"], Ids(b));
        Assert.False(b.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.Equal(1, b.GetProperty("totalCount").GetInt32());
        Assert.Equal(Cursor("""["l-7"]"""), b.GetProperty("edges")[0].GetProperty("cursor").GetString());
    }

    [Fact]
    public async Task A_parent_without_rows_gets_an_empty_connection()
    {
        _logs = [["l-7", "owl", "B", "1"]];

        var json = await ExecuteAsync("{ zones { id logs(first: 2) { nodes { id } pageInfo { hasNextPage hasPreviousPage startCursor endCursor } } } }");

        var a = Logs(json, "A");
        Assert.Empty(a.GetProperty("nodes").EnumerateArray());
        Assert.False(a.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.False(a.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
        Assert.Equal(JsonValueKind.Null, a.GetProperty("pageInfo").GetProperty("endCursor").ValueKind);
        Assert.Equal(["l-7"], Ids(Logs(json, "B"), "nodes"));
    }

    [Fact]
    public async Task The_page_after_a_cursor_continues_every_parent_after_it()
    {
        _logs = [["l-3", "tiger", "A", "1"], ["l-8", "owl", "B", "1"]];

        var json = await ExecuteAsync($$"""{ zones { id logs(first: 2, after: "{{Cursor("""["l-2"]""")}}") { nodes { id } pageInfo { hasNextPage hasPreviousPage } } } }""");

        Assert.Equal(
            """SELECT * FROM (SELECT "id", "zone", row_number() OVER (PARTITION BY "zone" ORDER BY "id" ASC) AS "athena_rn" FROM "logs" WHERE "zone" IN ('A', 'B') AND ("id" > 'l-2')) WHERE "athena_rn" <= 3 ORDER BY "athena_rn" LIMIT 1001""",
            PageSql());

        var a = Logs(json, "A");
        Assert.Equal(["l-3"], Ids(a, "nodes"));
        Assert.False(a.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.True(a.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
    }

    [Fact]
    public async Task The_order_of_the_field_orders_the_rows_of_every_parent_and_the_cursors()
    {
        _logs = [["l-3", "tiger", "A", "1"], ["l-2", "puma", "A", "2"], ["l-9", "ibis", "B", "1"]];

        var json = await ExecuteAsync(
            $$"""{ zones { id logs(first: 1, order: [{ species: DESC }], after: "{{Cursor("""["wolf","l-5"]""")}}") { edges { cursor node { id } } } } }""");

        Assert.Equal(
            """SELECT * FROM (SELECT "id", "zone", "species", row_number() OVER (PARTITION BY "zone" ORDER BY "species" DESC, "id" ASC) AS "athena_rn" FROM "logs" WHERE "zone" IN ('A', 'B') AND (("species" < 'wolf' OR "species" IS NULL) OR ("species" = 'wolf' AND "id" > 'l-5'))) WHERE "athena_rn" <= 2 ORDER BY "athena_rn" LIMIT 1001""",
            PageSql());

        // The cursor holds the sorted value and the key.
        Assert.Equal(Cursor("""["tiger","l-3"]"""), Logs(json, "A").GetProperty("edges")[0].GetProperty("cursor").GetString());
    }

    [Fact]
    public async Task A_backward_page_is_read_from_its_end_and_turned_around()
    {
        // The engine numbers the rows from the end: l-3 first.
        _logs = [["l-3", "tiger", "A", "1"], ["l-9", "ibis", "B", "1"], ["l-2", "puma", "A", "2"], ["l-1", "lion", "A", "3"]];

        var json = await ExecuteAsync($$"""{ zones { id logs(last: 2, before: "{{Cursor("""["l-4"]""")}}") { nodes { id } pageInfo { hasNextPage hasPreviousPage } } } }""");

        Assert.Equal(
            """SELECT * FROM (SELECT "id", "zone", row_number() OVER (PARTITION BY "zone" ORDER BY "id" DESC) AS "athena_rn" FROM "logs" WHERE "zone" IN ('A', 'B') AND ("id" < 'l-4')) WHERE "athena_rn" <= 3 ORDER BY "athena_rn" LIMIT 1001""",
            PageSql());

        var a = Logs(json, "A");
        Assert.Equal(["l-2", "l-3"], Ids(a, "nodes"));
        Assert.True(a.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
        Assert.True(a.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());

        var b = Logs(json, "B");
        Assert.Equal(["l-9"], Ids(b, "nodes"));
        Assert.False(b.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());

        // B has no row before its page, but the cursor says that rows follow it.
        Assert.True(b.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
    }

    [Fact]
    public async Task Where_narrows_both_the_pages_and_the_counts()
    {
        await ExecuteAsync("""{ zones { id logs(first: 2, where: { species: { neq: "x" } }) { nodes { id } totalCount } } }""");

        Assert.Contains("""FROM "logs" WHERE "species" <> 'x' AND "zone" IN ('A', 'B')) WHERE "athena_rn" <= 3""", PageSql());
        Assert.Equal("""SELECT "zone", count(*) AS "athena_total" FROM "logs" WHERE "species" <> 'x' AND "zone" IN ('A', 'B') GROUP BY "zone" """.TrimEnd(), CountSql());
    }

    [Fact]
    public async Task Without_first_the_page_has_the_size_of_the_field()
    {
        await ExecuteAsync("{ zones { id logs { nodes { id } } } }");

        Assert.Contains("""WHERE "athena_rn" <= 11 ORDER BY""", PageSql());

        _runner.Statements.Clear();
        await ExecuteAsync("{ zones { id small { nodes { id } } } }");

        Assert.Contains("""WHERE "athena_rn" <= 4 ORDER BY""", PageSql());
    }

    [Theory]
    [InlineData("first: 10", 3)]
    [InlineData("first: 1", 2)]
    [InlineData("", 3)]
    public async Task A_page_has_no_more_rows_than_the_relation_allows(string arguments, int rank)
    {
        await ExecuteAsync($"{{ zones {{ id topLogs{(arguments.Length > 0 ? $"({arguments})" : "")} {{ nodes {{ id }} }} }} }}");

        Assert.Contains($"""WHERE "athena_rn" <= {rank} ORDER BY""", PageSql());
    }

    [Fact]
    public async Task What_the_client_does_not_select_is_not_read()
    {
        await ExecuteAsync("{ zones { id logs(first: 2) { totalCount } } }");

        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("athena_rn"));
        Assert.Single(_runner.Statements, sql => sql.Contains("athena_total"));

        _runner.Statements.Clear();
        await ExecuteAsync("{ zones { id logs(first: 2) { nodes { id } } } }");

        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("athena_total"));
        Assert.Single(_runner.Statements, sql => sql.Contains("athena_rn"));
    }

    [Fact]
    public async Task A_total_count_stops_at_the_limit_and_says_so()
    {
        var json = await ExecuteAsync("{ zones { id logs(first: 2) { totalCount totalCountCapped } } }", o => o.MaxTotalCount = 3);

        Assert.Equal(3, Logs(json, "A").GetProperty("totalCount").GetInt32());
        Assert.True(Logs(json, "A").GetProperty("totalCountCapped").GetBoolean());
        Assert.Equal(1, Logs(json, "B").GetProperty("totalCount").GetInt32());
        Assert.False(Logs(json, "B").GetProperty("totalCountCapped").GetBoolean());
    }

    [Fact]
    public async Task A_cursor_is_good_for_any_batch_of_parents()
    {
        var first = await ExecuteAsync("{ zones { id logs(first: 2) { pageInfo { endCursor } } } }", o => o.CursorSigningKey = s_key);
        var cursor = Logs(first, "A").GetProperty("pageInfo").GetProperty("endCursor").GetString()!;

        Assert.NotEqual(Cursor("""["l-2"]"""), cursor);
        _runner.Statements.Clear();

        // The next page is asked for with the one zone of this batch: the cursor does not depend on the others.
        var next = await ExecuteAsync($$"""{ zoneA { id logs(first: 2, after: "{{cursor}}") { nodes { id } } } }""", o => o.CursorSigningKey = s_key);

        Assert.DoesNotContain("errors", next);
        Assert.Contains("""WHERE "zone" IN ('A') AND ("id" > 'l-2')""", PageSql());
    }

    [Fact]
    public async Task A_cursor_that_was_changed_is_refused()
    {
        var first = await ExecuteAsync("{ zones { id logs(first: 2) { pageInfo { endCursor } } } }", o => o.CursorSigningKey = s_key);
        var cursor = Logs(first, "A").GetProperty("pageInfo").GetProperty("endCursor").GetString()!;
        var changed = cursor[..^3] + (cursor[^3] == 'A' ? 'B' : 'A') + cursor[^2..];

        _runner.Statements.Clear();

        var json = await TestGateway.ExecuteAsync<Query>(
            $$"""{ zones { id logs(first: 2, after: "{{changed}}") { nodes { id } } } }""", _runner, o => o.CursorSigningKey = s_key);

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("athena_rn"));
    }

    [Fact]
    public async Task First_and_after_cannot_be_mixed_with_last_and_before()
    {
        var json = await TestGateway.ExecuteAsync<Query>("{ zones { id logs(first: 1, last: 1) { nodes { id } } } }", _runner);

        Assert.Contains("Use either `first` / `after` or `last` / `before`.", json);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("athena_rn"));
    }

    // The engine's answer to a batch: the rows of the zones the statement names.
    private FakeRunner SplittingRunner() => new()
    {
        Handler = sql => sql.Contains("\"zones\"", StringComparison.Ordinal)
            ? sql.Contains("= 'A'", StringComparison.Ordinal)
                ? new AthenaResultSet(["id"], [["A"]])
                : new AthenaResultSet(["id"], [["A"], ["B"]])
            : sql.Contains("athena_total", StringComparison.Ordinal)
                ? new AthenaResultSet(["zone", "athena_total"], [["A", "5"], ["B", "1"]])
                : new AthenaResultSet(
                    ["id", "species", "zone", "athena_rn"],
                    _logs.Where(row => sql.Contains($"'{row[2]}'", StringComparison.Ordinal)).Select(row => (IReadOnlyList<string?>)row).ToList())
    };

    // HC-18: three rows of A and one of B, with room for three: a parent has at most three rows (first: 2 and the one that proves the next page).
    [Fact]
    public async Task A_batch_that_does_not_fit_in_the_limit_is_read_in_parts_not_refused()
    {
        var runner = SplittingRunner();

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ zones { id logs(first: 2) { nodes { id } pageInfo { hasNextPage } totalCount } } }", runner, o => (o.DefaultLimit, o.MaxLimit) = (3, 3));

        Assert.DoesNotContain("errors", json, StringComparison.Ordinal);

        // The whole batch first; it overflows, so one parent at a time, which cannot.
        var pages = runner.Statements.Where(sql => sql.Contains("athena_rn", StringComparison.Ordinal)).ToArray();

        Assert.Equal(3, pages.Length);
        Assert.Contains("\"zone\" IN ('A', 'B')", pages[0], StringComparison.Ordinal);
        Assert.Contains("\"zone\" IN ('A')", pages[1], StringComparison.Ordinal);
        Assert.Contains("\"zone\" IN ('B')", pages[2], StringComparison.Ordinal);

        var a = Logs(json, "A");
        Assert.Equal(["l-1", "l-2"], Ids(a, "nodes"));
        Assert.True(a.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.Equal(5, a.GetProperty("totalCount").GetInt32());
        Assert.Equal(["l-7"], Ids(Logs(json, "B"), "nodes"));

        // The counts of all the parents are one statement, whatever the rows were read in.
        Assert.Single(runner.Statements, sql => sql.Contains("athena_total", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_batch_that_fits_is_read_in_one_statement()
    {
        _logs = [["l-1", "lion", "A", "1"], ["l-7", "owl", "B", "1"]];
        var runner = SplittingRunner();

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ zones { id logs(first: 2) { nodes { id } } } }", runner, o => (o.DefaultLimit, o.MaxLimit) = (3, 3));

        Assert.DoesNotContain("errors", json, StringComparison.Ordinal);
        Assert.Single(runner.Statements, sql => sql.Contains("athena_rn", StringComparison.Ordinal));
    }

    // A page of `first` rows and the row that proves a next page are more than the limit when `first` is the limit: that is no
    // result that was cut off.
    [Fact]
    public async Task A_page_as_large_as_the_limit_is_no_cut_off_result()
    {
        var runner = SplittingRunner();

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ zones { id logs(first: 2) { nodes { id } pageInfo { hasNextPage } } } }", runner, o => (o.DefaultLimit, o.MaxLimit) = (2, 2));

        Assert.DoesNotContain("errors", json, StringComparison.Ordinal);
        Assert.Equal(["l-1", "l-2"], Ids(Logs(json, "A"), "nodes"));
        Assert.True(Logs(json, "A").GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.Equal(["l-7"], Ids(Logs(json, "B"), "nodes"));
    }

    // One parent, the page and the row that proves the next one are three rows, the limit is two.
    [Fact]
    public async Task A_single_parent_with_a_page_as_large_as_the_limit_is_read_whole()
    {
        var runner = SplittingRunner();

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ zoneA { id logs(first: 2) { nodes { id } pageInfo { hasNextPage } } } }", runner, o => (o.DefaultLimit, o.MaxLimit) = (2, 2));

        Assert.DoesNotContain("errors", json, StringComparison.Ordinal);
        Assert.Equal(["l-1", "l-2"], Ids(Logs(json, "A", root: "zoneA"), "nodes"));
        Assert.Single(runner.Statements, sql => sql.Contains("athena_rn", StringComparison.Ordinal));
    }

    // Only a result that was cut off is read again in parts: any other refusal is the answer.
    [Fact]
    public async Task A_refusal_that_is_no_cut_off_result_is_not_retried_in_parts()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"", StringComparison.Ordinal)
                ? new AthenaResultSet(["id"], [["A"], ["B"]])
                : throw new GraphQLException(ErrorBuilder.New().SetMessage("No.").SetCode("SOMETHING_ELSE").Build())
        };

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ zones { id logs(first: 2) { nodes { id } } } }", runner, o => (o.DefaultLimit, o.MaxLimit) = (3, 3));

        Assert.Contains("SOMETHING_ELSE", json, StringComparison.Ordinal);
        Assert.Single(runner.Statements, sql => sql.Contains("athena_rn", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_page_larger_than_the_limit_is_lowered_or_refused_like_any_other()
    {
        await ExecuteAsync("{ zones { id big(first: 5000) { nodes { id } } } }");

        Assert.Contains("""WHERE "athena_rn" <= 1001 ORDER BY""", PageSql());

        _runner.Statements.Clear();
        var json = await ExecuteAsync(
            "{ zones { id big(first: 5000) { nodes { id } } } }", o => o.TakeOverLimit = AthenaLimitHandling.Refuse, allowErrors: true);

        Assert.Contains(AthenaErrorCodes.LimitTooLarge, json);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("athena_rn"));
    }

    [Fact]
    public async Task The_settings_of_the_property_limit_its_pages_and_its_batch()
    {
        await ExecuteAsync("{ zones { id few(first: 100) { nodes { id } } } }");

        // MaxLimit = 5 of the property: five rows and one more that tells there is a next page.
        Assert.Contains("""WHERE "athena_rn" <= 6 ORDER BY "athena_rn" LIMIT 6""", PageSql());
    }

    [Fact]
    public async Task A_masked_key_cannot_load_the_pages()
    {
        var json = await ExecuteAsync(
            "{ zones { id logs(first: 2) { nodes { id } } } }",
            configureServices: services => services.AddScoped<IAthenaColumnMasker>(_ => new KeyMasker()),
            allowErrors: true);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Contains("`Zone`, which it is loaded by, is masked", json);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("\"logs\""));
    }

    [Fact]
    public async Task The_parents_can_be_filtered_by_the_related_rows_of_a_connection()
    {
        await ExecuteAsync("""{ filtered(where: { logs: { some: { species: { eq: "lion" } } } }) { id } }""");

        var zones = Assert.Single(_runner.Statements, sql => sql.Contains("\"zones\""));

        Assert.Contains("""EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND ("species" = 'lion'))""", zones);
    }

    [Fact]
    public async Task The_related_rows_of_a_row_of_a_connection_are_read_by_a_key_the_client_did_not_select()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"")
                ? new AthenaResultSet(["id"], [["A"]])
                : sql.Contains("\"tags\"")
                    ? new AthenaResultSet(["name", "species"], [["big", "lion"]])
                    : new AthenaResultSet(["id", "species", "zone", "athena_rn"], [["l-1", "lion", "A", "1"]])
        };

        var json = await TestGateway.ExecuteAsync<TaggedQuery>("{ zones { id logs(first: 2) { nodes { id tags { name } } } } }", runner);

        Assert.DoesNotContain("errors", json);
        Assert.Contains("""WHERE "species" IN ('lion')""", Assert.Single(runner.Statements, sql => sql.Contains("\"tags\"")));
        Assert.Contains("\"name\": \"big\"", json);
    }

    [Fact]
    public async Task The_pages_of_a_relation_in_a_partition_are_read_from_the_partitions_of_the_parents()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"")
                ? new AthenaResultSet(["id", "day"], [["A", "2024-01-15"], ["B", "2024-01-16"]])
                : sql.Contains("athena_total")
                    ? new AthenaResultSet(["zone", "day", "athena_total"], [["A", "2024-01-15", "4"], ["B", "2024-01-16", "2"]])
                    : new AthenaResultSet(
                        ["id", "zone", "day", "athena_rn"],
                        [["l-1", "A", "2024-01-15", "1"], ["l-2", "B", "2024-01-16", "1"], ["l-3", "A", "2024-01-16", "1"]])
        };

        var json = await TestGateway.ExecuteAsync<DailyQuery>("{ zones { id dailyLogs(first: 5) { nodes { id } totalCount } } }", runner);

        Assert.Equal(
            """SELECT * FROM (SELECT "id", "zone", "day", row_number() OVER (PARTITION BY "zone", "day" ORDER BY "id" ASC) AS "athena_rn" FROM "logs" WHERE "day" IN ('2024-01-15', '2024-01-16') AND "zone" IN ('A', 'B')) WHERE "athena_rn" <= 6 ORDER BY "athena_rn" LIMIT 1001""",
            Assert.Single(runner.Statements, sql => sql.Contains("athena_rn")));
        Assert.Equal(
            """SELECT "zone", "day", count(*) AS "athena_total" FROM "logs" WHERE "day" IN ('2024-01-15', '2024-01-16') AND "zone" IN ('A', 'B') GROUP BY "zone", "day" """.TrimEnd(),
            Assert.Single(runner.Statements, sql => sql.Contains("athena_total")));

        // A row belongs to the parent with both its key and its partition: the row l-3 of A on the 16th is nobody's.
        var a = Logs(json, "A", "dailyLogs");
        Assert.Equal(["l-1"], Ids(a, "nodes"));
        Assert.Equal(4, a.GetProperty("totalCount").GetInt32());
        Assert.Equal(["l-2"], Ids(Logs(json, "B", "dailyLogs"), "nodes"));
    }

    [Fact]
    public async Task The_pages_of_a_relation_by_a_key_of_several_columns_are_numbered_by_all_of_them()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"cages\"")
                ? new AthenaResultSet(["region", "number"], [["eu", "1"], ["us", "2"]])
                : sql.Contains("athena_total")
                    ? new AthenaResultSet(["region", "number", "athena_total"], [["eu", "1", "7"], ["us", "2", "1"]])
                    : new AthenaResultSet(["id", "region", "number", "athena_rn"], [["k-1", "eu", "1", "1"], ["k-2", "us", "2", "1"], ["k-3", "eu", "1", "2"]])
        };

        var json = await TestGateway.ExecuteAsync<CageQuery>("{ cages { region number logs(first: 5) { nodes { id } totalCount } } }", runner);

        Assert.Equal(
            """SELECT * FROM (SELECT "id", "region", "number", row_number() OVER (PARTITION BY "region", "number" ORDER BY "id" ASC) AS "athena_rn" FROM "cage_logs" WHERE ("region", "number") IN (('eu', 1), ('us', 2))) WHERE "athena_rn" <= 6 ORDER BY "athena_rn" LIMIT 1001""",
            Assert.Single(runner.Statements, sql => sql.Contains("athena_rn")));
        Assert.Equal(
            """SELECT "region", "number", count(*) AS "athena_total" FROM "cage_logs" WHERE ("region", "number") IN (('eu', 1), ('us', 2)) GROUP BY "region", "number" """.TrimEnd(),
            Assert.Single(runner.Statements, sql => sql.Contains("athena_total")));

        using var document = JsonDocument.Parse(json);
        var cages = document.RootElement.GetProperty("data").GetProperty("cages");

        Assert.Equal(["k-1", "k-3"], Ids(cages[0].GetProperty("logs"), "nodes"));
        Assert.Equal(7, cages[0].GetProperty("logs").GetProperty("totalCount").GetInt32());
        Assert.Equal(["k-2"], Ids(cages[1].GetProperty("logs"), "nodes"));
    }

    [Fact]
    public async Task A_batch_whose_statements_are_too_long_is_split_by_parents_and_the_parts_are_put_together()
    {
        var ids = Enumerable.Range(1, 40).Select(i => $"z{i:00}").ToArray();
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"")
                ? new AthenaResultSet(["id"], ids.Select(id => (IReadOnlyList<string?>)[id]).ToList())
                : sql.Contains("athena_total")
                    ? new AthenaResultSet(["zone", "athena_total"], Zones(sql).Select(id => (IReadOnlyList<string?>)[id, "3"]).ToList())
                    : new AthenaResultSet(["id", "species", "zone", "athena_rn"], Zones(sql).Select(id => (IReadOnlyList<string?>)[$"l-{id}", "owl", id, "1"]).ToList())
        };

        var json = await TestGateway.ExecuteAsync<Query>("{ zones { id logs(first: 2) { nodes { id } totalCount } } }", runner, o => o.MaxQueryLength = 330);

        Assert.DoesNotContain("errors", json);

        var pages = runner.Statements.Where(sql => sql.Contains("athena_rn")).ToArray();
        var counts = runner.Statements.Where(sql => sql.Contains("athena_total")).ToArray();

        Assert.True(pages.Length > 1);
        Assert.True(counts.Length > 1);
        Assert.All(pages.Concat(counts), sql => Assert.True(Encoding.UTF8.GetByteCount(sql) <= 330, sql));

        // Every parent is in one part of each, and has its page and its count.
        Assert.Equal(ids, counts.SelectMany(Zones).Order());
        Assert.Equal(ids, pages.SelectMany(Zones).Order());

        using var document = JsonDocument.Parse(json);
        var zones = document.RootElement.GetProperty("data").GetProperty("zones").EnumerateArray().ToArray();

        Assert.Equal(40, zones.Length);
        Assert.All(zones, zone =>
        {
            var logs = zone.GetProperty("logs");
            Assert.Equal($"l-{zone.GetProperty("id").GetString()}", Ids(logs, "nodes").Single());
            Assert.Equal(3, logs.GetProperty("totalCount").GetInt32());
        });
    }

    private static List<string> Zones(string sql)
        => [.. System.Text.RegularExpressions.Regex.Matches(sql[sql.IndexOf("\"zone\" IN (", StringComparison.Ordinal)..], @"'(z\d\d)'").Select(m => m.Groups[1].Value)];

    [Theory]
    [InlineData(typeof(UnpagedQuery), "is a connection: it needs [UsePaging]")]
    [InlineData(typeof(OffsetQuery), "it cannot have the argument `skip`")]
    [InlineData(typeof(DistinctQuery), "it cannot have the argument `distinct`")]
    [InlineData(typeof(JoinedQuery), "reads many rows: Join and UniqueKey are for a to-one relation")]
    public async Task A_connection_that_cannot_be_read_fails_the_schema(Type query, string message)
    {
        var create = typeof(TestGateway).GetMethod(nameof(TestGateway.CreateExecutorAsync))!.MakeGenericMethod(query);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => (Task)create.Invoke(null, [new FakeRunner(), null, null])!);

        Assert.Contains(message, exception.Message);
    }

    private string PageSql() => Assert.Single(_runner.Statements, sql => sql.Contains("athena_rn"));

    private string CountSql() => Assert.Single(_runner.Statements, sql => sql.Contains("athena_total"));

    private static string Cursor(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    private static JsonElement Logs(string json, string zone, string field = "logs", string root = "zones")
    {
        using var document = JsonDocument.Parse(json);
        var zones = document.RootElement.GetProperty("data").GetProperty(root);

        return zones.EnumerateArray().Single(z => z.GetProperty("id").GetString() == zone).GetProperty(field).Clone();
    }

    private static string[] Ids(JsonElement connection, string list = "edges")
        => [.. connection.GetProperty(list).EnumerateArray()
            .Select(item => (list == "edges" ? item.GetProperty("node") : item).GetProperty("id").GetString()!)];

    private async Task<string> ExecuteAsync(
        string query,
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null,
        bool allowErrors = false)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            // The cost of a page of 5000 rows is not what the tests look at.
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .AddAthenaTypes());

        var json = (await executor.ExecuteAsync(query)).ToJson();

        // A refusal is what some tests look for.
        if (!allowErrors)
        {
            Assert.DoesNotContain("errors", json);
        }

        return json;
    }

    public class Query
    {
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");

        public IExecutable<Zone> GetZoneA(IResolverContext context) => context.AthenaQuery<Zone>("zones").Where(z => z.Id == "A");

        [UseFiltering]
        public IExecutable<Zone> GetFiltered(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), AllowFullScan = true)]
        [UsePaging(IncludeTotalCount = true)]
        [UseFiltering]
        [UseSorting]
        public Connection<Log> Logs { get; set; } = null!;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), AllowFullScan = true)]
        [UsePaging(DefaultPageSize = 3)]
        public Connection<Log> Small { get; set; } = null!;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), AllowFullScan = true, MaxPerParent = 2)]
        [UsePaging]
        public Connection<Log> TopLogs { get; set; } = null!;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), AllowFullScan = true)]
        [UsePaging(MaxPageSize = 10000)]
        public Connection<Log> Big { get; set; } = null!;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), AllowFullScan = true)]
        [AthenaSettings(MaxLimit = 5, DefaultLimit = 5)]
        [UsePaging(MaxPageSize = 10000)]
        public Connection<Log> Few { get; set; } = null!;
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string? Species { get; set; }

        public string? Zone { get; set; }
    }

    private sealed class KeyMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => entityType == typeof(Log) && property.Name == nameof(Log.Zone) ? AthenaColumnMask.Null : null;
    }

    // ---- a relation in a partition

    public class DailyQuery
    {
        public IExecutable<DailyZone> GetZones(IResolverContext context) => context.AthenaQuery<DailyZone>("zones");
    }

    [GraphQLName("Zone")]
    public class DailyZone
    {
        public string Id { get; set; } = string.Empty;

        public string? Day { get; set; }

        [AthenaRelation("logs", nameof(Id), nameof(DailyLog.Zone), ParentPartition = nameof(Day), ChildPartition = nameof(DailyLog.Day))]
        [UsePaging(IncludeTotalCount = true)]
        public Connection<DailyLog> DailyLogs { get; set; } = null!;
    }

    [GraphQLName("Log")]
    public class DailyLog
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }

        public string? Day { get; set; }
    }

    // ---- a key of several columns

    public class CageQuery
    {
        public IExecutable<Cage> GetCages(IResolverContext context) => context.AthenaQuery<Cage>("cages");
    }

    public class Cage
    {
        public string Region { get; set; } = string.Empty;

        public int Number { get; set; }

        [AthenaRelation("cage_logs", "Region,Number", "Region,Number")]
        [UsePaging(IncludeTotalCount = true)]
        public Connection<CageLog> Logs { get; set; } = null!;
    }

    public class CageLog
    {
        public string Id { get; set; } = string.Empty;

        public string Region { get; set; } = string.Empty;

        public int Number { get; set; }
    }

    // ---- the related rows of the rows of a connection

    public class TaggedQuery
    {
        public IExecutable<TaggedZone> GetZones(IResolverContext context) => context.AthenaQuery<TaggedZone>("zones");
    }

    [GraphQLName("Zone")]
    public class TaggedZone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(TaggedLog.Zone), AllowFullScan = true)]
        [UsePaging]
        public Connection<TaggedLog> Logs { get; set; } = null!;
    }

    [GraphQLName("Log")]
    public class TaggedLog
    {
        public string Id { get; set; } = string.Empty;

        public string? Species { get; set; }

        public string? Zone { get; set; }

        [AthenaRelation("tags", nameof(Species), nameof(Tag.Species), AllowFullScan = true)]
        public List<Tag> Tags { get; set; } = [];
    }

    public class Tag
    {
        public string? Name { get; set; }

        public string? Species { get; set; }
    }

    // ---- connections that fail the schema

    public class UnpagedQuery
    {
        public IExecutable<UnpagedZone> GetZones(IResolverContext context) => context.AthenaQuery<UnpagedZone>("zones");
    }

    [GraphQLName("Zone")]
    public class UnpagedZone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        public Connection<Log> Logs { get; set; } = null!;
    }

    public class OffsetQuery
    {
        public IExecutable<OffsetZone> GetZones(IResolverContext context) => context.AthenaQuery<OffsetZone>("zones");
    }

    [GraphQLName("Zone")]
    public class OffsetZone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        [UsePaging]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public Connection<Log> Logs { get; set; } = null!;
    }

    public class JoinedQuery
    {
        public IExecutable<JoinedZone> GetZones(IResolverContext context) => context.AthenaQuery<JoinedZone>("zones");
    }

    [GraphQLName("Zone")]
    public class JoinedZone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone), Join = true)]
        [UsePaging]
        public Connection<Log> Logs { get; set; } = null!;
    }

    public class DistinctQuery
    {
        public IExecutable<DistinctZone> GetZones(IResolverContext context) => context.AthenaQuery<DistinctZone>("zones");
    }

    [GraphQLName("Zone")]
    public class DistinctZone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        [UsePaging]
        [UseAthenaArguments(AthenaArguments.Distinct)]
        public Connection<Log> Logs { get; set; } = null!;
    }
}

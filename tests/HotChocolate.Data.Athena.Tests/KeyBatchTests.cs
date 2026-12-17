using System.Reflection;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// HC-08: the fields that read one row by its key are batched; [UseFirstOrDefault] / [UseSingleOrDefault] still work
public class KeyBatchTests
{
    private static readonly string[][] s_orders =
    [
        ["o-1", "eu", "10"],
        ["o-2", "us", "20"],
        ["o-3", "eu", "30"],
        ["o-4", "us", "40"],
        ["o-5", "eu", "50"]
    ];

    private static readonly string[][] s_posts =
    [
        ["p-1", "a-1", "x@x"],
        ["p-2", "a-2", "y@x"],
        ["p-3", "a-1", "x@x"],
        ["p-4", null!, null!]
    ];

    private static readonly string[][] s_authors =
    [
        ["a-1", "Ann", "x@x", "true"],
        ["a-2", "Bob", "y@x", "false"]
    ];

    private readonly FakeRunner _runner;
    private string[][] _posts = s_posts;
    private string[][]? _orders;

    public KeyBatchTests()
    {
        _runner = new FakeRunner { Handler = Rows };
    }

    // The rows of the statement: those of the tables whose keys it names.
    private AthenaResultSet Rows(string sql)
        => sql.Contains("\"posts\"")
            ? new AthenaResultSet(["id", "authorId", "authorEmail"], _posts.Select(r => (IReadOnlyList<string?>)r).ToList())
            : sql.Contains("\"ledgers\"")
                ? new AthenaResultSet(["id", "name"], [["1", "one"], ["2", "two"], ["3", "three"]])
            : sql.Contains("\"authors\"")
                ? new AthenaResultSet(
                    ["id", "name", "email", "active"],
                    s_authors.Where(r => r.Any(v => sql.Contains($"'{v}'"))).Select(r => (IReadOnlyList<string?>)r).ToList())
                : new AthenaResultSet(
                    ["id", "region", "amount"],
                    (_orders ?? s_orders).Where(r => _orders is not null || sql.Contains($"'{r[0]}'")).Select(r => (IReadOnlyList<string?>)r).ToList());

    // ---- the field by key of an entity

    [Fact]
    public async Task Fields_by_key_of_one_request_are_read_with_one_query()
    {
        var json = await ExecuteAsync("""{ a: order(id: "o-1") { id region } b: order(id: "o-2") { id region } c: order(id: "o-3") { id region } }""");

        Assert.Equal(["""SELECT "id", "region" FROM "sales"."orders" WHERE "id" IN ('o-1', 'o-2', 'o-3') LIMIT 1001"""], _runner.Statements);
        Assert.Equal("o-1 eu", Shown(json, "a"));
        Assert.Equal("o-2 us", Shown(json, "b"));
        Assert.Equal("o-3 eu", Shown(json, "c"));
    }

    [Fact]
    public async Task A_key_without_a_row_gives_null_and_the_others_keep_their_rows()
    {
        var json = await ExecuteAsync("""{ a: order(id: "o-1") { id } b: order(id: "missing") { id } c: order(id: "o-3") { id } }""");

        Assert.Single(_runner.Statements);
        Assert.Equal("o-1", Shown(json, "a", "id"));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("b").ValueKind);
        Assert.Equal("o-3", Shown(json, "c", "id"));
    }

    [Fact]
    public async Task The_same_key_asked_twice_is_read_once()
    {
        var json = await ExecuteAsync("""{ a: order(id: "o-2") { id } b: order(id: "o-2") { id } }""");

        Assert.Equal(["""SELECT "id" FROM "sales"."orders" WHERE "id" = 'o-2' LIMIT 1"""], _runner.Statements);
        Assert.Equal("o-2", Shown(json, "a", "id"));
        Assert.Equal("o-2", Shown(json, "b", "id"));
    }

    [Fact]
    public async Task Fields_that_read_other_columns_have_queries_of_their_own()
    {
        var json = await ExecuteAsync("""{ a: order(id: "o-1") { id } b: order(id: "o-2") { region } c: order(id: "o-3") { region } }""");

        Assert.Equal(
            [
                """SELECT "id" FROM "sales"."orders" WHERE "id" = 'o-1' LIMIT 1""",
                """SELECT "region", "id" FROM "sales"."orders" WHERE "id" IN ('o-2', 'o-3') LIMIT 1001"""
            ],
            _runner.Statements.Order());
        Assert.Equal("us", Shown(json, "b", "region"));
        Assert.Equal("eu", Shown(json, "c", "region"));
    }

    [Fact]
    public async Task The_key_is_read_even_when_the_client_does_not_select_it()
    {
        var json = await ExecuteAsync("""{ a: order(id: "o-4") { region } b: order(id: "o-2") { region } }""");

        Assert.Equal(["""SELECT "region", "id" FROM "sales"."orders" WHERE "id" IN ('o-4', 'o-2') LIMIT 1001"""], _runner.Statements);
        Assert.Equal("us", Shown(json, "a", "region"));
        Assert.Equal("us", Shown(json, "b", "region"));
    }

    [Fact]
    public async Task One_field_is_read_as_it_always_was()
    {
        await ExecuteAsync("""{ order(id: "o-1") { id region } }""");

        Assert.Equal(["""SELECT "id", "region" FROM "sales"."orders" WHERE "id" = 'o-1' LIMIT 1"""], _runner.Statements);
    }

    [Fact]
    public async Task The_fields_of_several_requests_are_not_batched_together()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order"));

        await executor.ExecuteAsync("""{ order(id: "o-1") { id } }""");
        await executor.ExecuteAsync("""{ order(id: "o-2") { id } }""");

        Assert.Equal(2, _runner.Statements.Count);
    }

    [Fact]
    public async Task An_integer_key_is_matched_to_its_row()
    {
        var rows = new FakeRunner { Handler = _ => new AthenaResultSet(["id"], [["7"], ["9"]]) };
        var executor = await CreateAsync(b => b.AddAthenaEntity<Counter>("counters", "sales.counters", o =>
        {
            o.SingularName = "counter";
            o.Fields = AthenaEntityFields.ByKey;
        }), runner: rows);

        var json = (await executor.ExecuteAsync("{ a: counter(id: 7) { id } b: counter(id: 8) { id } c: counter(id: 9) { id } }")).ToJson();

        Assert.Equal(["""SELECT "id" FROM "sales"."counters" WHERE "id" IN (7, 8, 9) LIMIT 1001"""], rows.Statements);
        var data = JsonDocument.Parse(json).RootElement.GetProperty("data");
        Assert.Equal(7, data.GetProperty("a").GetProperty("id").GetInt32());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("b").ValueKind);
        Assert.Equal(9, data.GetProperty("c").GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task More_keys_than_the_limit_of_a_query_are_read_by_several_queries()
    {
        var json = await ExecuteAsync(
            """{ a: order(id: "o-1") { id } b: order(id: "o-2") { id } c: order(id: "o-3") { id } d: order(id: "o-4") { id } e: order(id: "o-5") { id } }""",
            options: o => { o.DefaultLimit = 2; o.MaxLimit = 2; });

        Assert.Equal(
            [
                """SELECT "id" FROM "sales"."orders" WHERE "id" = 'o-5' LIMIT 1""",
                """SELECT "id" FROM "sales"."orders" WHERE "id" IN ('o-1', 'o-2') LIMIT 3""",
                """SELECT "id" FROM "sales"."orders" WHERE "id" IN ('o-3', 'o-4') LIMIT 3"""
            ],
            _runner.Statements.Order());
        Assert.Equal(["o-1", "o-2", "o-3", "o-4", "o-5"], new[] { "a", "b", "c", "d", "e" }.Select(f => Shown(json, f, "id")));
    }

    [Fact]
    public async Task The_row_filter_of_the_server_applies_to_the_batch()
    {
        var executor = await CreateAsync(b => b
            .AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order")
            .Services.AddAthenaRowFilter<Order>((filter, _) => filter.Where(e => e.Region, "eu")));

        await executor.ExecuteAsync("""{ a: order(id: "o-1") { id } b: order(id: "o-2") { id } }""");

        Assert.Equal(["""SELECT "id" FROM "sales"."orders" WHERE "region" = 'eu' AND "id" IN ('o-1', 'o-2') LIMIT 1001"""], _runner.Statements);
    }

    [Fact]
    public async Task A_user_who_may_not_filter_by_the_key_gets_an_error_for_every_field()
    {
        var executor = await CreateAsync(b =>
        {
            b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order");
            b.Services.AddScoped<IAthenaColumnAuthorizer, NoIdFilter>();
        });

        var json = (await executor.ExecuteAsync("""{ a: order(id: "o-1") { region } b: order(id: "o-2") { region } }""")).ToJson();

        Assert.Equal(2, CountOf(json, AthenaErrorCodes.ColumnForbidden));
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_field_that_reads_a_column_the_user_may_not_read_does_not_spoil_the_others()
    {
        var executor = await CreateAsync(b =>
        {
            b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order");
            b.Services.AddScoped<IAthenaColumnAuthorizer, NoAmount>();
        });

        var json = (await executor.ExecuteAsync("""{ a: order(id: "o-1") { id amount } b: order(id: "o-2") { id } c: order(id: "o-3") { id } }""")).ToJson();

        Assert.Equal(1, CountOf(json, AthenaErrorCodes.ColumnForbidden));
        Assert.Equal(["""SELECT "id" FROM "sales"."orders" WHERE "id" IN ('o-2', 'o-3') LIMIT 1001"""], _runner.Statements);
    }

    [Fact]
    public async Task The_partition_check_applies_to_the_batch()
    {
        var executor = await CreateAsync(
            b => b.AddAthenaEntity<Logged>("logs", "sales.logs", o => o.SingularName = "log"),
            options: o => o.RequirePartitionFilter = true);

        var json = (await executor.ExecuteAsync("""{ a: log(id: "l-1") { id } b: log(id: "l-2") { id } }""")).ToJson();

        Assert.Equal(2, CountOf(json, AthenaErrorCodes.PartitionFilterRequired));
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_failed_query_fails_every_field_of_its_batch()
    {
        var failing = new FakeRunner { Handler = _ => throw new InvalidOperationException("the engine is gone") };
        var executor = await CreateAsync(
            b => b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order"),
            runner: failing);

        var json = (await executor.ExecuteAsync("""{ a: order(id: "o-1") { id } b: order(id: "o-2") { id } }""")).ToJson();

        Assert.Single(failing.Statements);
        var data = JsonDocument.Parse(json).RootElement;
        Assert.Equal(JsonValueKind.Null, data.GetProperty("data").GetProperty("a").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("data").GetProperty("b").ValueKind);
        Assert.Equal(2, data.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task A_masked_key_is_compared_and_matched_as_the_user_sees_it()
    {
        var runner = new FakeRunner
        {
            Handler = sql => new AthenaResultSet(["id", "name"], [["***23", "Ann"], ["***45", "Bob"]])
        };
        var executor = await CreateAsync(
            b =>
            {
                b.AddAthenaEntity<Badge>("badges", "hr.badges", o => o.SingularName = "badge");
                b.Services.AddScoped<IAthenaColumnMasker>(_ => new KeyMasker());
            },
            runner: runner);

        var json = (await executor.ExecuteAsync("""{ a: badge(id: "***23") { name } b: badge(id: "***45") { name } c: badge(id: "***99") { name } }""")).ToJson();

        var statement = Assert.Single(runner.Statements);
        Assert.Contains("IN ('***23', '***45', '***99')", statement);
        Assert.DoesNotContain("\"id\" IN", statement);
        var data = JsonDocument.Parse(json).RootElement.GetProperty("data");
        Assert.Equal("Ann", data.GetProperty("a").GetProperty("name").GetString());
        Assert.Equal("Bob", data.GetProperty("b").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("c").ValueKind);
    }

    [Fact]
    public async Task A_key_of_a_fixed_length_column_is_matched_without_the_padding()
    {
        var runner = new FakeRunner { Handler = _ => new AthenaResultSet(["code", "name"], [["ab", "Ann"], ["cd", "Bob"]]) };
        var executor = await CreateAsync(
            b => b.AddAthenaEntity<Coded>("coded", "hr.coded", o => o.SingularName = "coded"),
            runner: runner);

        var json = (await executor.ExecuteAsync("""{ a: coded(code: "ab  ") { name } b: coded(code: "cd") { name } }""")).ToJson();

        var data = JsonDocument.Parse(json).RootElement.GetProperty("data");
        Assert.Equal("Ann", data.GetProperty("a").GetProperty("name").GetString());
        Assert.Equal("Bob", data.GetProperty("b").GetProperty("name").GetString());
        Assert.Single(runner.Statements);
    }

    [Fact]
    public async Task The_first_row_of_a_key_that_has_several_is_the_one_the_field_gets()
    {
        _orders = [["o-1", "eu", "10"], ["o-1", "us", "11"], ["o-2", "us", "20"]];

        var json = await ExecuteAsync("""{ a: order(id: "o-1") { id region } b: order(id: "o-2") { id region } }""");

        Assert.Equal("o-1 eu", Shown(json, "a"));
        Assert.Equal("o-2 us", Shown(json, "b"));
    }

    [Fact]
    public async Task A_batch_that_has_more_rows_than_the_limit_is_refused_instead_of_losing_keys()
    {
        _orders = [["o-1", "eu", "10"], ["o-1", "us", "11"], ["o-2", "us", "20"]];
        var executor = await CreateAsync(
            b => b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order"),
            o =>
            {
                o.DefaultLimit = 2;
                o.MaxLimit = 2;
            });

        var json = (await executor.ExecuteAsync("""{ a: order(id: "o-1") { id } b: order(id: "o-2") { id } }""")).ToJson();

        Assert.Equal(2, CountOf(json, AthenaErrorCodes.ResultTruncated));
    }

    [Fact]
    public async Task A_long_list_of_keys_is_split_by_the_length_of_the_statement_and_every_key_still_gets_its_row()
    {
        var executor = await CreateAsync(
            b => b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order"),
            o =>
            {
                o.MaxQueryLength = 90;
                o.DefaultOrder = "Id";
            });

        var json = Data(await executor.ExecuteAsync(
            """{ a: order(id: "o-1") { id } b: order(id: "o-2") { id } c: order(id: "o-3") { id } d: order(id: "o-4") { id } }"""));

        Assert.True(_runner.Statements.Count > 1);
        Assert.All(_runner.Statements, s => Assert.True(s.Length <= 90, s));
        Assert.Equal(["o-1", "o-2", "o-3", "o-4"], new[] { "a", "b", "c", "d" }.Select(f => Shown(json, f, "id")));
    }

    // ---- the switch

    [Fact]
    public async Task Every_field_has_a_query_of_its_own_when_batching_is_off()
    {
        await ExecuteAsync("""{ a: order(id: "o-1") { id } b: order(id: "o-2") { id } }""", options: o => o.BatchByKey = false);

        Assert.Equal(
            [
                """SELECT "id" FROM "sales"."orders" WHERE "id" = 'o-1' LIMIT 1""",
                """SELECT "id" FROM "sales"."orders" WHERE "id" = 'o-2' LIMIT 1"""
            ],
            _runner.Statements.Order());
    }

    [Fact]
    public async Task Batching_can_be_switched_off_for_an_entity_or_a_field()
    {
        var entity = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o =>
        {
            o.SingularName = "order";
            o.Settings = s => s.BatchByKey = false;
        }));

        await entity.ExecuteAsync("""{ a: order(id: "o-1") { id } b: order(id: "o-2") { id } }""");
        Assert.Equal(2, _runner.Statements.Count);

        _runner.Statements.Clear();

        var field = await CreateAsync(b =>
        {
            b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order");
            b.Services.ConfigureAthenaField("Query.order", s => s.BatchByKey = false);
        });

        await field.ExecuteAsync("""{ a: order(id: "o-1") { id } b: order(id: "o-2") { id } }""");
        Assert.Equal(2, _runner.Statements.Count);
    }

    [Fact]
    public void The_switch_has_a_layer_of_settings_and_an_attribute_and_is_on_by_default()
    {
        var options = new AthenaOptions();
        Assert.True(options.BatchByKey);

        new AthenaSettings().ApplyTo(options);
        Assert.True(options.BatchByKey);

        new AthenaSettings { BatchByKey = false }.ApplyTo(options);
        Assert.False(options.BatchByKey);

        var attribute = new AthenaSettingsAttribute { BatchByKey = false };
        Assert.False(attribute.BatchByKey);
        Assert.False(attribute.Settings.BatchByKey);
    }

    // ---- the helper of the fields that are written by hand

    [Fact]
    public async Task The_authors_of_a_list_of_posts_are_read_with_one_query()
    {
        var json = await ExecuteAuthorsAsync("{ posts { id author { id name } } }");

        Assert.Equal(
            ["""SELECT "id", "name" FROM "db"."authors" WHERE "id" IN ('a-1', 'a-2') LIMIT 1001"""],
            _runner.Statements.Where(s => s.Contains("\"authors\"")));

        var posts = json.GetProperty("posts").EnumerateArray().ToArray();
        Assert.Equal("Ann", posts[0].GetProperty("author").GetProperty("name").GetString());
        Assert.Equal("Bob", posts[1].GetProperty("author").GetProperty("name").GetString());
        Assert.Equal("Ann", posts[2].GetProperty("author").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, posts[3].GetProperty("author").ValueKind);
    }

    [Fact]
    public async Task Fields_that_read_the_same_columns_by_different_keys_do_not_share_a_query()
    {
        var json = await ExecuteAuthorsAsync("{ posts { id author { id name } authorByEmail { id name } } }");

        var authors = _runner.Statements.Where(s => s.Contains("\"authors\"")).Order().ToArray();

        Assert.Equal(
            [
                """SELECT "id", "name" FROM "db"."authors" WHERE "id" IN ('a-1', 'a-2') LIMIT 1001""",
                """SELECT "id", "name", "email" FROM "db"."authors" WHERE "email" IN ('x@x', 'y@x') LIMIT 1001"""
            ],
            authors.OrderBy(s => s.Length));
        Assert.Equal("Bob", json.GetProperty("posts")[1].GetProperty("author").GetProperty("name").GetString());
        Assert.Equal("Bob", json.GetProperty("posts")[1].GetProperty("authorByEmail").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_key_of_another_numeric_type_than_the_column_is_matched_to_its_row()
    {
        var json = await ExecuteAuthorsAsync("{ posts { id ledger { id name } } }");

        Assert.Contains("""SELECT "id", "name" FROM "db"."ledgers" WHERE "id" IN (1, 2, 3, 4) LIMIT 1001""", _runner.Statements);

        var posts = json.GetProperty("posts").EnumerateArray().ToArray();
        Assert.Equal("one", posts[0].GetProperty("ledger").GetProperty("name").GetString());
        Assert.Equal("three", posts[2].GetProperty("ledger").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, posts[3].GetProperty("ledger").ValueKind);
    }

    [Fact]
    public async Task A_key_that_does_not_fit_the_type_of_the_column_is_read_alone()
    {
        await ExecuteAuthorsAsync("{ posts { id oddLedger { id } } }");

        Assert.DoesNotContain(_runner.Statements, s => s.Contains("\"ledgers\"") && s.Contains(" IN ("));
        Assert.Contains(_runner.Statements, s => s.Contains("\"ledgers\"") && s.EndsWith("LIMIT 1"));
    }

    [Fact]
    public async Task The_settings_of_the_field_switch_batching_off_for_a_field_written_by_hand()
    {
        await ExecuteAuthorsAsync("{ posts { id plainAuthor { id } } }");

        Assert.DoesNotContain(_runner.Statements, s => s.Contains("\"authors\"") && s.Contains(" IN ("));
        Assert.Equal(3, _runner.Statements.Count(s => s.Contains("\"authors\"") && s.EndsWith("LIMIT 1")));
    }

    [Fact]
    public async Task A_post_without_an_author_key_costs_no_query()
    {
        _posts = [["p-4", null!, null!]];

        await ExecuteAuthorsAsync("{ posts { id author { id } } }");

        Assert.DoesNotContain(_runner.Statements, s => s.Contains("\"authors\""));
    }

    [Fact]
    public async Task The_row_can_be_looked_up_by_another_column()
    {
        var json = await ExecuteAuthorsAsync("{ posts { id authorByEmail { id name } } }");

        Assert.Equal(
            ["""SELECT "id", "name", "email" FROM "db"."authors" WHERE "email" IN ('x@x', 'y@x') LIMIT 1001"""],
            _runner.Statements.Where(s => s.Contains("\"authors\"")));
        Assert.Equal("Bob", json.GetProperty("posts")[1].GetProperty("authorByEmail").GetProperty("name").GetString());
    }

    [Fact]
    public async Task The_condition_of_the_server_is_part_of_the_batch_and_of_its_identity()
    {
        var json = await ExecuteAuthorsAsync("{ posts { id author { id } activeAuthor { id } } }");

        var authors = _runner.Statements.Where(s => s.Contains("\"authors\"")).Order().ToArray();

        // One batch with the condition, one without: they do not read the same rows.
        Assert.Equal(
            [
                """SELECT "id" FROM "db"."authors" WHERE "active" = true AND "id" IN ('a-1', 'a-2') LIMIT 1001""",
                """SELECT "id" FROM "db"."authors" WHERE "id" IN ('a-1', 'a-2') LIMIT 1001"""
            ],
            authors);
        Assert.Equal(JsonValueKind.Object, json.GetProperty("posts")[0].GetProperty("activeAuthor").ValueKind);
    }

    [Fact]
    public async Task Batching_off_gives_every_post_its_own_query()
    {
        await ExecuteAuthorsAsync("{ posts { id author { id } } }", options: o => o.BatchByKey = false);

        Assert.Equal(3, _runner.Statements.Count(s => s.Contains("\"authors\"") && s.EndsWith("LIMIT 1")));
    }

    [Fact]
    public async Task A_masked_column_is_refused_as_the_key_of_a_helper()
    {
        var executor = await CreateAuthorsAsync(
            b => b.Services.AddScoped<IAthenaColumnMasker>(_ => new AuthorIdMasker()));

        var json = (await executor.ExecuteAsync("{ posts { id author { id } } }")).ToJson();

        Assert.Contains("`Id`, which it is loaded by, is masked", json);
        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
    }

    [Fact]
    public async Task An_entity_without_a_key_is_refused_by_the_helper_without_a_column()
    {
        var executor = await CreateAuthorsAsync(_ => { });

        var json = (await executor.ExecuteAsync("{ posts { id keyless { name } } }")).ToJson();

        Assert.True(json.Contains("`Keyless` has no key", StringComparison.Ordinal), json);
    }

    // ---- [UseFirstOrDefault] and [UseSingleOrDefault]

    [Fact]
    public async Task A_field_with_UseFirstOrDefault_reads_one_row_with_a_limit_of_one()
    {
        var json = await ExecuteFirstAsync("""{ firstOrder(where: { id: { eq: "o-2" } }) { id region } }""");

        Assert.Equal(["""SELECT "id", "region" FROM "sales"."orders" WHERE "id" = 'o-2' LIMIT 1"""], _runner.Statements);
        Assert.Equal("o-2 us", Shown(json, "firstOrder"));
    }

    [Fact]
    public async Task A_field_with_UseFirstOrDefault_gives_null_when_there_is_no_row()
    {
        var json = await ExecuteFirstAsync("""{ firstOrder(where: { id: { eq: "none" } }) { id } }""");

        Assert.Equal(JsonValueKind.Null, json.GetProperty("firstOrder").ValueKind);
    }

    [Fact]
    public async Task A_field_with_UseSingleOrDefault_reads_two_rows_to_tell_that_there_is_one()
    {
        var json = await ExecuteFirstAsync("""{ singleOrder(where: { id: { eq: "o-2" } }) { id } }""");

        Assert.Equal(["""SELECT "id" FROM "sales"."orders" WHERE "id" = 'o-2' LIMIT 2"""], _runner.Statements);
        Assert.Equal("o-2", Shown(json, "singleOrder", "id"));
    }

    [Fact]
    public async Task A_field_with_UseSingleOrDefault_fails_when_there_are_two_rows()
    {
        var runner = new FakeRunner { Handler = _ => new AthenaResultSet(["id"], [["o-1"], ["o-3"]]) };
        var executor = await CreateAsync(_ => { }, query: typeof(FirstQuery), runner: runner);

        var json = (await executor.ExecuteAsync("""{ singleOrder(where: { region: { eq: "eu" } }) { id } }""")).ToJson();

        Assert.Equal(["""SELECT "id" FROM "sales"."orders" WHERE "region" = 'eu' LIMIT 2"""], runner.Statements);
        Assert.Contains("\"errors\"", json);
        Assert.Contains("\"singleOrder\": null", json);
    }

    [Fact]
    public async Task Fields_with_UseFirstOrDefault_have_queries_of_their_own()
    {
        var executor = await CreateFirstAsync();

        await executor.ExecuteAsync("""{ a: firstOrder(where: { id: { eq: "o-1" } }) { id } b: firstOrder(where: { id: { eq: "o-2" } }) { id } }""");

        Assert.Equal(2, _runner.Statements.Count);
    }

    // ---- support

    private async Task<JsonElement> ExecuteAsync(string query, Action<AthenaOptions>? options = null)
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order"), options: options);

        return Data(await executor.ExecuteAsync(query));
    }

    private static JsonElement Data(IExecutionResult result)
    {
        var json = result.ToJson();
        Assert.False(json.Contains("\"errors\"", StringComparison.Ordinal), json);

        return JsonDocument.Parse(json).RootElement.GetProperty("data").Clone();
    }

    private async Task<JsonElement> ExecuteAuthorsAsync(string query, Action<AthenaOptions>? options = null)
    {
        var executor = await CreateAuthorsAsync(_ => { }, options);

        return Data(await executor.ExecuteAsync(query));
    }

    private Task<IRequestExecutor> CreateAuthorsAsync(Action<IRequestExecutorBuilder> configure, Action<AthenaOptions>? options = null)
        => CreateAsync(
            b =>
            {
                b.AddTypeExtension<PostFields>();
                configure(b);
            },
            options,
            query: typeof(AuthorQuery));

    private async Task<JsonElement> ExecuteFirstAsync(string query)
        => Data(await (await CreateFirstAsync()).ExecuteAsync(query));

    private Task<IRequestExecutor> CreateFirstAsync()
        => CreateAsync(
            _ => { },
            query: typeof(FirstQuery));

    // The field of the response as `id region`, or one of its properties.
    private static string Shown(JsonElement data, string field, string? property = null)
    {
        var order = data.GetProperty(field);

        return property is null
            ? $"{order.GetProperty("id").GetString()} {order.GetProperty("region").GetString()}"
            : order.GetProperty(property).GetString()!;
    }

    private static int CountOf(string json, string code) => json.Split($"\"code\": \"{code}\"").Length - 1;

    private async Task<IRequestExecutor> CreateAsync(
        Action<IRequestExecutorBuilder> configure,
        Action<AthenaOptions>? options = null,
        FakeRunner? runner = null,
        Type? query = null)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner ?? _runner)
            .AddAthenaGateway(options)
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .ModifyRequestOptions(o => o.IncludeExceptionDetails = true)
            .AddFiltering()
            .AddSorting();

        if (query is null)
        {
            builder.AddQueryType(d => d.Name(OperationTypeNames.Query));
        }
        else
        {
            builder.AddQueryType(query);
        }

        configure(builder);

        return await TestGateway.BuildAsync(builder);
    }

    private sealed class NoAmount : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(Order.Amount);
    }

    private sealed class NoIdFilter : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => !(property.Name == nameof(Order.Id) && usage == AthenaColumnUsage.Filter);
    }

    private sealed class KeyMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => entityType == typeof(Badge) && property.Name == nameof(Badge.Id) ? AthenaColumnMask.KeepLast(2) : null;
    }

    private sealed class AuthorIdMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => entityType == typeof(Author) && property.Name == nameof(Author.Id) ? AthenaColumnMask.KeepLast(2) : null;
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public string? Region { get; set; }

        public int Amount { get; set; }
    }

    public class Counter
    {
        public int Id { get; set; }
    }

    public class Logged
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string Day { get; set; } = string.Empty;
    }

    public class Badge
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }
    }

    public class Coded
    {
        [AthenaKey]
        [AthenaColumn(FixedLength = true)]
        public string Code { get; set; } = string.Empty;

        public string? Name { get; set; }
    }

    public class Post
    {
        public string Id { get; set; } = string.Empty;

        public string? AuthorId { get; set; }

        public string? AuthorEmail { get; set; }
    }

    public class Author
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public string? Email { get; set; }

        public bool Active { get; set; }
    }

    public class Ledger
    {
        public long Id { get; set; }

        public string? Name { get; set; }
    }

    public class Keyless
    {
        public string? Name { get; set; }
    }

    public class AuthorQuery
    {
        public IExecutable<Post> GetPosts(IResolverContext context) => context.AthenaQuery<Post>("db.posts");
    }

    [ExtendObjectType(typeof(Post))]
    public class PostFields
    {
        [AthenaRequires(nameof(Post.AuthorId))]
        public ValueTask<Author?> GetAuthor([Parent] Post post, IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaByKeyAsync<Author>("db.authors", post.AuthorId, cancellationToken: cancellationToken);

        [AthenaRequires(nameof(Post.AuthorId))]
        public ValueTask<Author?> GetActiveAuthor([Parent] Post post, IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaByKeyAsync<Author>("db.authors", post.AuthorId, q => q.Where(a => a.Active, true), cancellationToken);

        [AthenaRequires(nameof(Post.AuthorEmail))]
        public ValueTask<Author?> GetAuthorByEmail([Parent] Post post, IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaByKeyAsync<Author, string?>("db.authors", a => a.Email, post.AuthorEmail, cancellationToken: cancellationToken);

        [AthenaRequires(nameof(Post.Id))]
        public ValueTask<Ledger?> GetLedger([Parent] Post post, IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaByKeyAsync<Ledger>("db.ledgers", int.Parse(post.Id[2..]), cancellationToken: cancellationToken);

        [AthenaRequires(nameof(Post.Id))]
        public ValueTask<Ledger?> GetOddLedger([Parent] Post post, IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaByKeyAsync<Ledger>("db.ledgers", post.Id, cancellationToken: cancellationToken);

        [AthenaSettings(BatchByKey = false)]
        [AthenaRequires(nameof(Post.AuthorId))]
        public ValueTask<Author?> GetPlainAuthor([Parent] Post post, IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaByKeyAsync<Author>("db.authors", post.AuthorId, cancellationToken: cancellationToken);

        [AthenaRequires(nameof(Post.AuthorId))]
        public ValueTask<Keyless?> GetKeyless([Parent] Post post, IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaByKeyAsync<Keyless>("db.keyless", post.AuthorId, cancellationToken: cancellationToken);
    }

    public class FirstQuery
    {
        [UseFirstOrDefault]
        [UseFiltering]
        public IExecutable<Order> GetFirstOrder(IResolverContext context) => context.AthenaQuery<Order>("sales.orders");

        [UseSingleOrDefault]
        [UseFiltering]
        public IExecutable<Order> GetSingleOrder(IResolverContext context) => context.AthenaQuery<Order>("sales.orders");
    }
}

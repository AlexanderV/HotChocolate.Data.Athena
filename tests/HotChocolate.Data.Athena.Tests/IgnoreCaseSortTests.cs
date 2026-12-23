using System.Text;
using System.Text.Json;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// FLT-20: the client sorts text without regard to case, ORDER BY lower(column), by a value of the sort enum.
public class IgnoreCaseSortTests
{
    private static readonly byte[] s_signingKey = "0123456789abcdef0123456789abcdef"u8.ToArray();

    private FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
            ? new AthenaResultSet(["_col0"], [["3"]])
            : sql.Contains("\"employers\"") && !sql.Contains("\"people\"")
                ? new AthenaResultSet(["id", "title"], [["1", "Acme"]])
                : new AthenaResultSet(["id", "name", "code"], [["1", "Bob", "a"], ["2", "bob", "A"], ["3", "Carl", "b"]])
    };

    // ---- the sort enum

    [Fact]
    public async Task The_sort_enum_has_the_values_that_ignore_case()
    {
        var sdl = (await CreateAsync()).Schema.ToString();
        var sort = Block(sdl, "enum SortEnumType");

        foreach (var value in new[]
        {
            "ASC_IGNORE_CASE", "DESC_IGNORE_CASE", "ASC_NULLS_FIRST_IGNORE_CASE", "ASC_NULLS_LAST_IGNORE_CASE",
            "DESC_NULLS_FIRST_IGNORE_CASE", "DESC_NULLS_LAST_IGNORE_CASE", "ASC_NULLS_FIRST", "ASC", "DESC"
        })
        {
            Assert.Contains(value, sort);
        }
    }

    [Fact]
    public async Task A_server_that_does_not_want_them_leaves_them_out_of_the_schema()
    {
        var sdl = (await CreateAsync(ignoreCase: false)).Schema.ToString();
        var sort = Block(sdl, "enum SortEnumType");

        Assert.DoesNotContain("IGNORE_CASE", sort);
        Assert.Contains("ASC_NULLS_FIRST", sort);
    }

    [Fact]
    public async Task A_client_cannot_use_a_value_the_schema_does_not_have()
    {
        var executor = await CreateAsync(ignoreCase: false);
        var json = (await executor.ExecuteAsync("{ people(order: [{ name: ASC_IGNORE_CASE }]) { id } }")).ToJson();

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the statement

    [Theory]
    [InlineData("ASC_IGNORE_CASE", "lower(\"name\") ASC")]
    [InlineData("DESC_IGNORE_CASE", "lower(\"name\") DESC")]
    [InlineData("ASC_NULLS_FIRST_IGNORE_CASE", "lower(\"name\") ASC NULLS FIRST")]
    [InlineData("ASC_NULLS_LAST_IGNORE_CASE", "lower(\"name\") ASC")]
    [InlineData("DESC_NULLS_FIRST_IGNORE_CASE", "lower(\"name\") DESC NULLS FIRST")]
    [InlineData("DESC_NULLS_LAST_IGNORE_CASE", "lower(\"name\") DESC")]
    public async Task The_client_sorts_a_text_column_by_its_lower_case(string value, string expected)
    {
        var json = await ExecuteAsync($"{{ people(order: [{{ name: {value} }}]) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"SELECT \"id\" FROM \"people\" ORDER BY {expected} LIMIT 100", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_other_values_of_the_enum_sort_as_they_did()
    {
        await ExecuteAsync("{ people(order: [{ name: ASC }, { id: DESC_NULLS_FIRST }]) { id } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY "name" ASC, "id" DESC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task Sorting_ignoring_case_and_exactly_mix_in_one_order()
    {
        await ExecuteAsync("{ people(order: [{ name: ASC_IGNORE_CASE }, { name: DESC }, { id: ASC }]) { id } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") ASC, "name" DESC, "id" ASC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_value_read_for_the_client_stays_as_it_is_stored()
    {
        var json = await ExecuteAsync("{ people(order: [{ name: ASC_IGNORE_CASE }]) { name } }");

        Assert.Equal("""SELECT "name" FROM "people" ORDER BY lower("name") ASC LIMIT 100""", Assert.Single(_runner.Statements));
        Assert.Contains("\"Bob\"", json);
        Assert.Contains("\"bob\"", json);
    }

    [Fact]
    public async Task Only_a_text_column_can_be_sorted_ignoring_case()
    {
        var json = await ExecuteAsync("{ people(order: [{ age: ASC_IGNORE_CASE }]) { id } }", allowErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidSort, json);
        Assert.Contains("`age` is not text", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_computed_text_column_is_sorted_by_its_lower_case()
    {
        await ExecuteAsync("{ people(order: [{ shout: DESC_IGNORE_CASE }]) { id } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower((upper("name"))) DESC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    // ---- rights and masks of the column

    [Fact]
    public async Task The_user_needs_the_right_to_sort_by_the_column()
    {
        var json = await ExecuteAsync(
            "{ people(order: [{ name: ASC_IGNORE_CASE }]) { id } }",
            services: s => s.AddSingleton<IAthenaColumnAuthorizer>(new DenySortOfName()),
            allowErrors: true);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_masked_column_is_sorted_by_the_lower_case_of_its_mask()
    {
        await ExecuteAsync(
            "{ people(order: [{ name: ASC_IGNORE_CASE }]) { id } }",
            services: s => s.AddAthenaColumnMask<Person, string?>(p => p.Name, AthenaColumnMask.Null));

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower((IF(false, "name"))) ASC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_masked_column_that_is_selected_is_sorted_by_its_select_item()
    {
        await ExecuteAsync(
            "{ people(order: [{ name: ASC_IGNORE_CASE }]) { name } }",
            services: s => s.AddAthenaColumnMask<Person, string?>(p => p.Name, AthenaColumnMask.Null));

        Assert.Equal("""SELECT IF(false, "name") AS "name" FROM "people" ORDER BY lower("name") ASC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    // ---- the policy of the server

    [Fact]
    public async Task The_server_may_refuse_it_for_all_fields()
    {
        var json = await ExecuteAsync("{ people(order: [{ name: ASC_IGNORE_CASE }]) { id } }", o => o.SortIgnoreCase = false, allowErrors: true);

        Assert.Contains(AthenaErrorCodes.SortIgnoreCaseDisabled, json);
        Assert.Contains("Sorting `name` ignoring case is not available here.", json);
        Assert.Empty(_runner.Statements);

        // The sort that does not ignore case is not affected.
        await ExecuteAsync("{ people(order: [{ name: ASC_NULLS_FIRST }]) { id } }", o => o.SortIgnoreCase = false);
        Assert.Equal("""SELECT "id" FROM "people" ORDER BY "name" ASC NULLS FIRST LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_narrower_layer_switches_it_on_again()
    {
        await ExecuteAsync(
            "{ people(order: [{ name: ASC_IGNORE_CASE }]) { id } }",
            o =>
            {
                o.SortIgnoreCase = false;
                o.Fields["Query.people"] = new AthenaSettings { SortIgnoreCase = true };
            });

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") ASC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_settings_of_an_entity_refuse_it_for_all_its_fields()
    {
        var json = await ExecuteAsync(
            "{ people(order: [{ name: ASC_IGNORE_CASE }]) { id } }",
            o => o.Entities["Person"] = new AthenaSettings { SortIgnoreCase = false },
            allowErrors: true);

        Assert.Contains(AthenaErrorCodes.SortIgnoreCaseDisabled, json);
    }

    [Fact]
    public async Task The_attribute_of_a_field_refuses_it_there_only()
    {
        var json = await ExecuteAsync("{ strict(order: [{ name: ASC_IGNORE_CASE }]) { id } }", allowErrors: true);

        Assert.Contains(AthenaErrorCodes.SortIgnoreCaseDisabled, json);
        Assert.Empty(_runner.Statements);

        await ExecuteAsync("{ people(order: [{ name: ASC_IGNORE_CASE }]) { id } }");
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task The_settings_of_an_operation_refuse_it_for_that_operation_only()
    {
        const string Refused = "{ people(order: [{ name: ASC_IGNORE_CASE }]) { id } }";
        const string Other = "{ people(order: [{ name: DESC_IGNORE_CASE }]) { id } }";
        var hash = await HashOfAsync(Refused);
        _runner.Statements.Clear();

        void Configure(AthenaOptions o) => o.Operations[hash] = new AthenaOperationSettings { Query = { SortIgnoreCase = false } };

        var json = await ExecuteAsync(Refused, Configure, allowErrors: true);

        Assert.Contains(AthenaErrorCodes.SortIgnoreCaseDisabled, json);
        Assert.Empty(_runner.Statements);

        await ExecuteAsync(Other, Configure);
        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") DESC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_user_layer_refuses_it_for_some_users()
    {
        var executor = await CreateAsync(configureServices: services => services
            .AddAthenaPrincipal(_ => "free")
            .AddAthenaUserSettings(c => c.Principal == "free" ? new AthenaUserSettings { Query = { SortIgnoreCase = false } } : null));

        var json = (await executor.ExecuteAsync("{ people(order: [{ name: ASC_IGNORE_CASE }]) { id } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.SortIgnoreCaseDisabled, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the order of the server

    [Fact]
    public async Task The_default_order_of_the_server_may_ignore_case()
    {
        await ExecuteAsync("{ defaulted { id } }");
        await ExecuteAsync("{ defaulted(order: [{ id: DESC }]) { id } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") DESC NULLS FIRST, "id" ASC LIMIT 100""", _runner.Statements[0]);
        Assert.Equal("""SELECT "id" FROM "people" ORDER BY "id" DESC LIMIT 100""", _runner.Statements[1]);
    }

    [Fact]
    public async Task The_forced_order_of_the_server_may_ignore_case_and_the_client_sorts_the_ties()
    {
        await ExecuteAsync("{ forced(order: [{ id: DESC }]) { id } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") ASC, "id" DESC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_client_may_sort_a_forced_text_column_exactly_to_tell_its_ties_apart()
    {
        // The forced lower case and the plain column are two keys; the plain one is the client's, so it is kept.
        await ExecuteAsync("{ forced(order: [{ name: DESC }, { id: DESC }]) { id } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") ASC, "name" DESC, "id" DESC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_client_cannot_sort_the_forced_lower_case_again()
    {
        await ExecuteAsync("{ forced(order: [{ name: DESC_IGNORE_CASE }, { id: DESC }]) { id } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") ASC, "id" DESC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_server_order_may_be_written_without_a_direction()
    {
        await ExecuteAsync("{ forcedBare { id } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") ASC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_fluent_calls_of_the_resolver_may_ignore_case()
    {
        await ExecuteAsync("{ fluentDefault { id } }");
        await ExecuteAsync("{ fluentForced { id } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") DESC NULLS FIRST, "id" ASC LIMIT 100""", _runner.Statements[0]);
        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") ASC, "id" DESC LIMIT 100""", _runner.Statements[1]);
    }

    [Fact]
    public async Task The_fluent_calls_that_add_to_the_order_may_ignore_case()
    {
        await ExecuteAsync("{ fluentThenDefault { id } }");
        await ExecuteAsync("{ fluentThenForced { id } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY "age" ASC, lower("name") DESC NULLS FIRST LIMIT 100""", _runner.Statements[0]);
        Assert.Equal("""SELECT "id" FROM "people" ORDER BY "age" ASC, lower("name") ASC NULLS FIRST LIMIT 100""", _runner.Statements[1]);
    }

    [Fact]
    public async Task The_policy_does_not_bind_the_server_order()
    {
        await ExecuteAsync("{ forced { id } }", o => o.SortIgnoreCase = false);

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") ASC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Theory]
    [InlineData("Age IGNORE CASE", "`Age` in the order of the server is not text: only text can be sorted ignoring case.")]
    [InlineData("Name IGNORE", "`Name IGNORE` in the order of the server is not `Property`, then `ASC` or `DESC`, then `NULLS FIRST` or `NULLS LAST`, then `IGNORE CASE`.")]
    [InlineData("Name CASE", "`Name CASE` in the order of the server is not `Property`, then `ASC` or `DESC`, then `NULLS FIRST` or `NULLS LAST`, then `IGNORE CASE`.")]
    public async Task A_server_order_that_cannot_ignore_case_is_a_mistake_of_the_server(string order, string message)
    {
        var executor = await CreateAsync(o => o.Fields["Query.people"] = new AthenaSettings { DefaultOrder = order });
        var result = await executor.ExecuteAsync("{ people { id } }");
        var exception = Assert.IsType<InvalidOperationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Equal(message, exception.Message);
        Assert.Empty(_runner.Statements);
    }

    // ---- pages that follow the cursor

    [Theory]
    [InlineData(false, false, "Bob", "((lower(\"name\") > lower('Bob') OR lower(\"name\") IS NULL) OR (lower(\"name\") = lower('Bob') AND \"id\" > 7))")]
    [InlineData(false, true, "Bob", "(lower(\"name\") < lower('Bob') OR (lower(\"name\") = lower('Bob') AND \"id\" < 7))")]
    [InlineData(true, false, "Bob", "(lower(\"name\") > lower('Bob') OR (lower(\"name\") = lower('Bob') AND \"id\" > 7))")]
    [InlineData(true, true, "Bob", "((lower(\"name\") < lower('Bob') OR lower(\"name\") IS NULL) OR (lower(\"name\") = lower('Bob') AND \"id\" < 7))")]
    [InlineData(false, false, null, "(lower(\"name\") IS NULL AND \"id\" > 7)")]
    [InlineData(true, false, null, "(lower(\"name\") IS NOT NULL OR (lower(\"name\") IS NULL AND \"id\" > 7))")]
    public void The_condition_of_a_cursor_compares_the_lower_case_of_both_sides(bool nullsFirst, bool backward, string? value, string expected)
    {
        var map = AthenaEntityMap.For<Person>();
        AthenaSortItem[] order =
        [
            new(map.FindByColumn("name")!, Descending: false) { NullsFirst = nullsFirst, IgnoreCase = true },
            new(map.FindByColumn("id")!, Descending: false)
        ];

        Assert.Equal(expected, AthenaCursor.CreatePredicate(order, [value, 7], backward));
    }

    [Fact]
    public async Task The_cursor_holds_the_value_as_it_is_and_the_next_page_compares_the_lower_case()
    {
        var first = await ExecuteAsync("{ pages(first: 2, order: [{ name: ASC_IGNORE_CASE }]) { edges { cursor } pageInfo { endCursor hasNextPage } } }");

        Assert.Equal("""SELECT "id", "name" FROM "people" ORDER BY lower("name") ASC, "id" ASC LIMIT 3""", _runner.Statements[0]);

        var connection = JsonDocument.Parse(first).RootElement.GetProperty("data").GetProperty("pages");
        var cursor = connection.GetProperty("pageInfo").GetProperty("endCursor").GetString()!;

        // The values the rows were read with: the case is the one of the table, the comparison lowers both sides.
        Assert.Equal("""["bob",2]""", Encoding.UTF8.GetString(Convert.FromBase64String(cursor)));

        await ExecuteAsync($"{{ pages(first: 2, after: \"{cursor}\", order: [{{ name: ASC_IGNORE_CASE }}]) {{ nodes {{ id }} }} }}");

        Assert.Equal(
            """SELECT "id", "name" FROM "people" WHERE ((lower("name") > lower('bob') OR lower("name") IS NULL) OR (lower("name") = lower('bob') AND "id" > 2)) ORDER BY lower("name") ASC, "id" ASC LIMIT 3""",
            _runner.Statements[1]);
    }

    [Fact]
    public async Task A_page_backwards_reads_the_reverse_of_the_lower_case_order()
    {
        var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes("""["carl",3]"""));

        await ExecuteAsync($"{{ pages(last: 2, before: \"{cursor}\", order: [{{ name: ASC_IGNORE_CASE }}]) {{ nodes {{ id }} }} }}");

        Assert.Equal(
            """SELECT "id", "name" FROM "people" WHERE (lower("name") < lower('carl') OR (lower("name") = lower('carl') AND "id" < 3)) ORDER BY lower("name") DESC NULLS FIRST, "id" DESC LIMIT 3""",
            Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_key_that_is_text_breaks_the_ties_of_the_lower_case_order()
    {
        await ExecuteAsync("{ tags(first: 2, order: [{ code: ASC_IGNORE_CASE }]) { nodes { weight } } }");

        // `a` and `A` have the same lower case: only the key itself tells them apart, so it ends the order although it is sorted by.
        Assert.Equal("""SELECT "weight", "code" FROM "tags" ORDER BY lower("code") ASC, "code" ASC LIMIT 3""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_plain_item_on_the_same_column_is_the_tie_breaker_already()
    {
        await ExecuteAsync("{ tags(first: 2, order: [{ code: ASC_IGNORE_CASE }, { code: DESC }]) { nodes { weight } } }");

        Assert.Equal("""SELECT "weight", "code" FROM "tags" ORDER BY lower("code") ASC, "code" DESC LIMIT 3""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_cursor_of_another_order_is_refused_when_cursors_are_signed()
    {
        void Signed(AthenaOptions o) => o.CursorSigningKey = s_signingKey;

        var first = await ExecuteAsync("{ pages(first: 1, order: [{ name: ASC }]) { pageInfo { endCursor } } }", Signed);
        var cursor = JsonDocument.Parse(first).RootElement.GetProperty("data").GetProperty("pages").GetProperty("pageInfo").GetProperty("endCursor").GetString()!;

        var exact = await ExecuteAsync($"{{ pages(first: 1, after: \"{cursor}\", order: [{{ name: ASC }}]) {{ nodes {{ id }} }} }}", Signed);
        Assert.DoesNotContain("errors", exact);

        var lowered = await ExecuteAsync($"{{ pages(first: 1, after: \"{cursor}\", order: [{{ name: ASC_IGNORE_CASE }}]) {{ nodes {{ id }} }} }}", Signed, allowErrors: true);
        Assert.Contains(AthenaErrorCodes.InvalidCursor, lowered);
    }

    [Fact]
    public async Task The_default_order_of_a_connection_may_ignore_case_and_its_cursors_follow_it()
    {
        await ExecuteAsync("{ defaultedPages(first: 2) { edges { cursor } } }");

        Assert.Equal("""SELECT "id", "name" FROM "people" ORDER BY lower("name") DESC NULLS FIRST, "id" ASC LIMIT 3""", Assert.Single(_runner.Statements));
    }

    // ---- offset pages

    [Fact]
    public async Task Offset_pages_follow_the_lower_case_order()
    {
        await ExecuteAsync("{ offsetPages(skip: 2, take: 2, order: [{ name: DESC_IGNORE_CASE }]) { items { id } } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower("name") DESC OFFSET 2 LIMIT 3""", Assert.Single(_runner.Statements));
    }

    // ---- distinct rows

    [Fact]
    public async Task Distinct_rows_are_sorted_by_a_select_item_that_holds_the_lower_case()
    {
        await ExecuteAsync("{ distinctPeople(order: [{ name: ASC_IGNORE_CASE }]) { name } }");

        // The engine wants whatever DISTINCT rows are sorted by in the select list; the value that is read stays the plain one.
        Assert.Equal(
            """SELECT DISTINCT "name", lower("name") AS "athena_s1" FROM "people" ORDER BY "athena_s1" ASC LIMIT 100""",
            Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task Distinct_rows_still_have_to_select_what_they_are_sorted_by()
    {
        var json = await ExecuteAsync("{ distinctPeople(order: [{ name: ASC_IGNORE_CASE }]) { id } }", allowErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidDistinct, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Pages_of_distinct_rows_follow_the_lower_case_order()
    {
        await ExecuteAsync("{ distinctPages(first: 2, order: [{ name: ASC_IGNORE_CASE }]) { nodes { name } } }");

        // Names that differ in case only are different rows: the name itself ends the order.
        Assert.Equal(
            """SELECT DISTINCT "name", lower("name") AS "athena_s1" FROM "people" ORDER BY "athena_s1" ASC, "name" ASC LIMIT 3""",
            Assert.Single(_runner.Statements));

        var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes("""["bob","bob"]"""));

        await ExecuteAsync($"{{ distinctPages(first: 2, after: \"{cursor}\", order: [{{ name: ASC_IGNORE_CASE }}]) {{ nodes {{ name }} }} }}");

        Assert.Equal(
            """SELECT DISTINCT "name", lower("name") AS "athena_s1" FROM "people" WHERE ((lower("name") > lower('bob') OR lower("name") IS NULL) OR (lower("name") = lower('bob') AND ("name" > 'bob' OR "name" IS NULL))) ORDER BY "athena_s1" ASC, "name" ASC LIMIT 3""",
            _runner.Statements[1]);
    }

    // ---- fields of a row and of a related row

    [Fact]
    public async Task A_text_field_of_a_row_is_sorted_by_its_lower_case()
    {
        await ExecuteAsync("{ people(order: [{ address: { city: DESC_IGNORE_CASE } }]) { id } }");

        Assert.Equal("""SELECT "id" FROM "people" ORDER BY lower(("address"."city")) DESC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_field_of_a_row_that_is_not_text_cannot_ignore_case()
    {
        var json = await ExecuteAsync("{ people(order: [{ address: { zip: ASC_IGNORE_CASE } }]) { id } }", allowErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidSort, json);
        Assert.Contains("`address.zip` is not text", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_policy_covers_the_fields_of_a_row()
    {
        var json = await ExecuteAsync(
            "{ people(order: [{ address: { city: ASC_IGNORE_CASE } }]) { id } }",
            o => o.SortIgnoreCase = false,
            allowErrors: true);

        Assert.Contains(AthenaErrorCodes.SortIgnoreCaseDisabled, json);
    }

    [Fact]
    public async Task Pages_ordered_by_a_field_of_a_row_ignoring_case_hold_the_value_as_it_is()
    {
        _runner = new FakeRunner
        {
            Handler = _ => new AthenaResultSet(["id", "address.city"], [["1", "Kyiv"], ["2", "kyiv"], ["3", "Lviv"]])
        };

        var first = await ExecuteAsync("{ pages(first: 2, order: [{ address: { city: ASC_IGNORE_CASE } }]) { pageInfo { endCursor } } }");
        var cursor = JsonDocument.Parse(first).RootElement.GetProperty("data").GetProperty("pages").GetProperty("pageInfo").GetProperty("endCursor").GetString()!;

        Assert.Equal("""["kyiv",2]""", Encoding.UTF8.GetString(Convert.FromBase64String(cursor)));

        await ExecuteAsync($"{{ pages(first: 2, after: \"{cursor}\", order: [{{ address: {{ city: ASC_IGNORE_CASE }} }}]) {{ nodes {{ id }} }} }}");

        Assert.Contains("(lower((\"address\".\"city\")) > lower('kyiv')", _runner.Statements[1]);
        Assert.Contains("ORDER BY lower((\"address\".\"city\")) ASC, \"id\" ASC", _runner.Statements[1]);
    }

    [Fact]
    public async Task A_text_column_of_a_joined_row_is_sorted_by_its_lower_case()
    {
        await ExecuteAsync("{ people(order: [{ employer: { title: DESC_IGNORE_CASE } }, { id: ASC }]) { id } }");

        var sql = Assert.Single(_runner.Statements);

        Assert.Contains("LEFT JOIN", sql);
        Assert.EndsWith("""ORDER BY lower(("athena_j1_title")) DESC, "id" ASC LIMIT 100""", sql);
    }

    [Fact]
    public async Task The_policy_covers_the_columns_of_a_joined_row()
    {
        var json = await ExecuteAsync(
            "{ people(order: [{ employer: { title: ASC_IGNORE_CASE } }]) { id } }",
            o => o.SortIgnoreCase = false,
            allowErrors: true);

        Assert.Contains(AthenaErrorCodes.SortIgnoreCaseDisabled, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the rows of a related entity, a page for each parent

    [Fact]
    public async Task The_rows_of_each_parent_are_numbered_in_the_lower_case_order()
    {
        _runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"employers\"")
                ? new AthenaResultSet(["id"], [["1"]])
                : new AthenaResultSet(["id", "name", "employerid", "athena_rn"], [["1", "Bob", "1", "1"], ["2", "bob", "1", "2"], ["3", "Carl", "1", "3"]])
        };

        var json = await ExecuteAsync("{ employers { id staff(first: 2, order: [{ name: DESC_IGNORE_CASE }]) { edges { cursor } pageInfo { hasNextPage } } } }");

        var page = _runner.Statements.Last(sql => sql.Contains("\"people\""));

        Assert.Contains("""row_number() OVER (PARTITION BY "employerid" ORDER BY lower("name") DESC, "id" ASC)""", page);
        Assert.Contains("\"hasNextPage\": true", json);
    }

    [Fact]
    public async Task The_next_page_of_each_parent_compares_the_lower_case()
    {
        _runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"employers\"")
                ? new AthenaResultSet(["id"], [["1"]])
                : new AthenaResultSet(["id", "name", "employerid", "athena_rn"], [["3", "Carl", "1", "1"]])
        };

        var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes("""["bob",2]"""));

        await ExecuteAsync($"{{ employers {{ id staff(first: 2, after: \"{cursor}\", order: [{{ name: ASC_IGNORE_CASE }}]) {{ nodes {{ id }} }} }} }}");

        var page = _runner.Statements.Last(sql => sql.Contains("\"people\""));

        Assert.Contains("""((lower("name") > lower('bob') OR lower("name") IS NULL) OR (lower("name") = lower('bob') AND "id" > 2))""", page);
        Assert.Contains("""ORDER BY lower("name") ASC, "id" ASC)""", page);
    }

    [Fact]
    public async Task The_distinct_rows_of_each_parent_are_numbered_in_the_lower_case_order()
    {
        _runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"employers\"")
                ? new AthenaResultSet(["id"], [["1"]])
                : new AthenaResultSet(["name", "employerid", "athena_rn"], [["Bob", "1", "1"], ["bob", "1", "2"]])
        };

        await ExecuteAsync("{ employers { id crew(distinct: true, order: [{ name: DESC_IGNORE_CASE }], take: 2) { name } } }");

        var page = _runner.Statements.Last(sql => sql.Contains("\"people\""));

        // The rows are made distinct first and numbered after, in the order the select item "name" gives them.
        Assert.StartsWith("""SELECT * FROM (SELECT *, row_number() OVER (PARTITION BY "employerid" ORDER BY lower("name") DESC) AS "athena_rn" FROM (SELECT DISTINCT "name", "employerid" FROM "people" WHERE""", page);
        Assert.EndsWith("""WHERE "athena_rn" <= 2 ORDER BY "athena_rn" LIMIT 1001""", page);
    }

    // ---- what does not take part

    [Fact]
    public async Task The_groups_of_an_aggregate_with_a_text_key_are_sorted_by_its_lower_case()
    {
        await ExecuteAsync("{ nameTally(order: [{ name: ASC_IGNORE_CASE }]) { name total } }");

        Assert.Contains("""GROUP BY "name" ORDER BY lower("name") ASC""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_policy_covers_the_groups_of_an_aggregate()
    {
        var json = await ExecuteAsync("{ nameTally(order: [{ name: ASC_IGNORE_CASE }]) { name total } }", o => o.SortIgnoreCase = false, allowErrors: true);

        Assert.Contains(AthenaErrorCodes.SortIgnoreCaseDisabled, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the guards of the cost

    [Fact]
    public async Task Sorting_ignoring_case_is_no_partition_filter_and_asks_for_none()
    {
        var json = await ExecuteAsync("{ shifts(order: [{ site: ASC_IGNORE_CASE }]) { id } }", o => o.RequirePartitionFilter = true, allowErrors: true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);

        await ExecuteAsync(
            """{ shifts(where: { site: { eq: "north" } }, order: [{ title: DESC_IGNORE_CASE }]) { id } }""",
            o => o.RequirePartitionFilter = true);

        Assert.Equal("""SELECT "id" FROM "shifts" WHERE "site" = 'north' ORDER BY lower("title") DESC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public void The_codes_of_the_errors_are_the_ones_the_clients_are_told()
    {
        Assert.Equal("ATHENA_SORT_IGNORE_CASE_DISABLED", AthenaErrorCodes.SortIgnoreCaseDisabled);
        Assert.Equal("ATHENA_INVALID_SORT", AthenaErrorCodes.InvalidSort);
    }

    // ---- helpers

    private static string Block(string sdl, string header)
    {
        var block = sdl[sdl.IndexOf(header, StringComparison.Ordinal)..];

        return block[..block.IndexOf('}')];
    }

    // A resolver runs in a flow of its own: what it writes into the box, the test reads.
    private static readonly AsyncLocal<System.Runtime.CompilerServices.StrongBox<string?>?> s_hash = new();

    // The hash of a document, which is how the server names an operation (COST-18).
    private async Task<string> HashOfAsync(string document)
    {
        var box = new System.Runtime.CompilerServices.StrongBox<string?>();
        s_hash.Value = box;
        var executor = await CreateAsync();

        await executor.ExecuteAsync(document);

        return box.Value ?? string.Empty;
    }

    private async Task<string> ExecuteAsync(
        string query,
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? services = null,
        bool allowErrors = false)
    {
        var executor = await CreateAsync(configure, configureServices: services);
        var json = (await executor.ExecuteAsync(query)).ToJson();

        if (!allowErrors)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }

        return json;
    }

    private async Task<IRequestExecutor> CreateAsync(
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null,
        bool ignoreCase = true)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        return await TestGateway.BuildAsync(services
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddFiltering()
            .AddAthenaSorting(ignoreCase: ignoreCase));
    }

    private sealed class DenySortOfName : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo member, AthenaColumnUsage usage)
            => !(entityType == typeof(Person) && member.Name == nameof(Person.Name) && usage == AthenaColumnUsage.Sort);
    }

    public class Query
    {
        [UseSorting]
        public IExecutable<Person> GetPeople(IResolverContext context)
        {
            if (s_hash.Value is { } box)
            {
                box.Value = context.Operation.Hash;
            }

            return context.AthenaQuery<Person>("people");
        }

        [UseSorting]
        [AthenaSettings(SortIgnoreCase = false)]
        public IExecutable<Person> GetStrict(IResolverContext context) => context.AthenaQuery<Person>("people");

        [UsePaging]
        [UseSorting]
        public Task<Connection<Person>> GetPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Person>("people").ToConnectionAsync(context, cancellationToken);

        [UsePaging]
        [UseSorting]
        public Task<Connection<Person>> GetDistinctPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Person>("people").Distinct().ToConnectionAsync(context, cancellationToken);

        [UsePaging]
        public Task<Connection<Person>> GetDefaultedPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Person>("people")
                .OrderByDefault(p => p.Name, descending: true, nullsFirst: true, ignoreCase: true)
                .ToConnectionAsync(context, cancellationToken);

        [UseOffsetPaging]
        [UseSorting]
        public Task<CollectionSegment<Person>> GetOffsetPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Person>("people").ToCollectionSegmentAsync(context, cancellationToken);

        [UseSorting]
        public IExecutable<Person> GetDistinctPeople(IResolverContext context) => context.AthenaQuery<Person>("people").Distinct();

        [UseSorting]
        [AthenaSettings(DefaultOrder = "Name DESC NULLS FIRST IGNORE CASE, Id")]
        public IExecutable<Person> GetDefaulted(IResolverContext context) => context.AthenaQuery<Person>("people");

        [UseSorting]
        [AthenaSettings(ForcedOrder = "Name ASC IGNORE CASE")]
        public IExecutable<Person> GetForced(IResolverContext context) => context.AthenaQuery<Person>("people");

        [AthenaSettings(ForcedOrder = "Name IGNORE CASE")]
        public IExecutable<Person> GetForcedBare(IResolverContext context) => context.AthenaQuery<Person>("people");

        public IExecutable<Person> GetFluentDefault(IResolverContext context)
            => context.AthenaQuery<Person>("people")
                .OrderByDefault(p => p.Name, descending: true, nullsFirst: true, ignoreCase: true)
                .ThenByDefault(p => p.Id);

        public IExecutable<Person> GetFluentForced(IResolverContext context)
            => context.AthenaQuery<Person>("people").OrderBy(p => p.Name, ignoreCase: true).ThenBy(p => p.Id, descending: true);

        public IExecutable<Person> GetFluentThenDefault(IResolverContext context)
            => context.AthenaQuery<Person>("people")
                .OrderByDefault(p => p.Age)
                .ThenByDefault(p => p.Name, descending: true, nullsFirst: true, ignoreCase: true);

        public IExecutable<Person> GetFluentThenForced(IResolverContext context)
            => context.AthenaQuery<Person>("people")
                .OrderBy(p => p.Age)
                .ThenBy(p => p.Name, nullsFirst: true, ignoreCase: true);

        [UsePaging]
        [UseSorting]
        public Task<Connection<Tag>> GetTags(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Tag>("tags").ToConnectionAsync(context, cancellationToken);

        [UseFiltering]
        [UseSorting]
        public IExecutable<Shift> GetShifts(IResolverContext context) => context.AthenaQuery<Shift>("shifts");

        [UseSorting]
        public IExecutable<Employer> GetEmployers(IResolverContext context) => context.AthenaQuery<Employer>("employers");

        [UseSorting]
        public IExecutable<NameTally> GetNameTally(IResolverContext context)
            => context.AthenaAggregate<Person, NameTally>("people", b => b.Key(t => t.Name, p => p.Name).Count(t => t.Total));
    }

    public class Shift
    {
        public int Id { get; set; }

        [AthenaPartition]
        public string? Site { get; set; }

        public string? Title { get; set; }
    }

    public class Person
    {
        public int Id { get; set; }

        public string? Name { get; set; }

        public int Age { get; set; }

        public Address? Address { get; set; }

        public int? EmployerId { get; set; }

        [AthenaRelation("employers", nameof(EmployerId), nameof(Employer.Id), Join = true)]
        public Employer? Employer { get; set; }

        [AthenaExpression("upper(\"name\")")]
        public string? Shout { get; set; }
    }

    public class Address
    {
        public string? City { get; set; }

        public int Zip { get; set; }
    }

    public class Employer
    {
        public int Id { get; set; }

        public string Title { get; set; } = "";

        [AthenaRelation("people", nameof(Id), nameof(Person.EmployerId), AllowFullScan = true)]
        [UsePaging]
        [UseSorting]
        public Connection<Person> Staff { get; set; } = null!;

        [AthenaRelation("people", nameof(Id), nameof(Person.EmployerId), AllowFullScan = true)]
        [UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Distinct)]
        [UseSorting]
        public List<Person> Crew { get; set; } = [];
    }

    public class Tag
    {
        [AthenaKey]
        public string Code { get; set; } = "";

        public int Weight { get; set; }
    }

    public class NameTally
    {
        public string? Name { get; set; }

        public long Total { get; set; }
    }
}

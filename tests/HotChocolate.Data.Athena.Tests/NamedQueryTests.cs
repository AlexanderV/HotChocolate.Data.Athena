using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-27: named queries of Athena as fields. The runner is the real one, over a substituted client of Athena; nothing here ran on the real Athena.
public class NamedQueryTests
{
    private const string Report = "SELECT o.id AS id, count(*) AS visits FROM sales.orders o JOIN sales.visits v ON v.order_id = o.id GROUP BY o.id";

    private readonly SavedAthena _athena = new();
    private readonly AuditTests.Recorder _recorder = new();
    private readonly ManualTime _time = new();

    public NamedQueryTests()
    {
        _athena.Save("id-1", "monthly-report", Report);
    }

    // ---- the text becomes the table of a field

    [Fact]
    public async Task A_named_query_found_by_id_is_the_table_of_the_field_and_the_client_works_on_top_of_it()
    {
        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>(
            "monthly",
            "monthly-report",
            q =>
            {
                q.Id = "id-1";
                q.Tables.AddRange(["sales.orders", "sales.visits"]);
            },
            description: "The report."));

        var json = await RunAsync(executor, "{ monthly(where: { visits: { gt: 1 } }, order: [{ visits: DESC }], take: 10) { id visits } }");

        Assert.Equal(
            """SELECT "id", "visits" FROM (SELECT o.id AS id, count(*) AS visits FROM sales.orders o JOIN sales.visits v ON v.order_id = o.id GROUP BY o.id) WHERE "visits" > 1 ORDER BY "visits" DESC LIMIT 10""",
            Assert.Single(_athena.Starts).QueryString);
        Assert.Contains("\"z-1\"", json);
        Assert.Equal(1, _athena.Gets);
        Assert.Equal(0, _athena.Lists);
    }

    [Fact]
    public async Task A_named_query_found_by_name_is_looked_for_in_the_workgroup_page_by_page()
    {
        // The one that is looked for is on the second page.
        _athena.Remove("id-1");
        _athena.Save("id-2", "other-report", "SELECT 1 AS id, 1 AS visits");
        _athena.Save("id-3", "third-report", "SELECT 2 AS id, 2 AS visits");
        _athena.Save("id-1", "monthly-report", Report);
        _athena.Save("id-4", "elsewhere", "SELECT 3 AS id, 3 AS visits", workGroup: "other");
        _athena.PageSize = 2;

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])));

        var json = await RunAsync(executor, "{ monthly { id } }");

        Assert.Contains("\"z-1\"", json);
        Assert.Equal(0, _athena.Gets);

        // Three named queries of the workgroup in pages of two, each page described in one call.
        Assert.Equal(2, _athena.Lists);
        Assert.Equal(2, _athena.BatchGets);
        Assert.All(_athena.ListedWorkGroups, workGroup => Assert.Equal("analytics", workGroup));
        Assert.All(_athena.ListedMaxResults, max => Assert.Equal(50, max));
    }

    [Fact]
    public async Task A_workgroup_without_named_queries_is_asked_for_no_descriptions()
    {
        _athena.Remove("id-1");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.Add("sales.orders")));

        Assert.Contains(AthenaErrorCodes.NamedQueryNotFound, await RunAsync(executor, "{ monthly { id } }", expectErrors: true));
        Assert.Equal(1, _athena.Lists);
        Assert.Equal(0, _athena.BatchGets);
    }

    [Fact]
    public async Task The_declaration_may_say_the_name_in_Athena_is_another_than_its_own()
    {
        _athena.Save("id-2", "Report 2026", "SELECT o.id AS id, 1 AS visits FROM sales.orders o");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "report-of-the-year", q =>
        {
            q.Name = "Report 2026";
            q.Tables.Add("sales.orders");
        }));

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Contains("o.id AS id, 1 AS visits", Assert.Single(_athena.Starts).QueryString);
    }

    [Fact]
    public async Task The_names_of_Athena_are_exact()
    {
        _athena.Save("id-2", "Monthly-Report", "SELECT 9 AS id, 9 AS visits");
        _athena.Remove("id-1");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.Add("sales.orders")));

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.NamedQueryNotFound, json);
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task Two_named_queries_with_one_name_are_refused_and_nothing_runs()
    {
        _athena.Save("id-2", "monthly-report", "SELECT id, visits FROM secret.salaries");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])));

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.NamedQueryNotFound, json);
        Assert.DoesNotContain("salaries", json);
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task A_named_query_that_does_not_exist_is_not_found()
    {
        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
        {
            q.Id = "no-such-id";
            q.Tables.Add("sales.orders");
        }));

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.NamedQueryNotFound, json);
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task The_error_of_a_named_query_that_was_not_found_names_the_declaration_and_nothing_of_Athena()
    {
        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
        {
            q.Id = "no-such-id";
            q.Tables.Add("sales.orders");
        }));

        var result = (await executor.ExecuteAsync("{ monthly { id } }")).ExpectOperationResult();
        var error = Assert.Single(result.Errors!);

        Assert.Equal("The named query \"monthly-report\" was not found.", error.Message);
        Assert.Equal("monthly-report", error.Extensions!["namedQuery"]);
    }

    // ---- the workgroup

    [Fact]
    public async Task A_named_query_saved_in_another_workgroup_than_the_one_of_the_server_is_refused()
    {
        _athena.Save("id-w", "monthly-report", Report, workGroup: "primary");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
        {
            q.Id = "id-w";
            q.Tables.AddRange(["sales.orders", "sales.visits"]);
        }));

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.NamedQueryNotFound, json);
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task The_declaration_says_where_the_named_query_is_saved_and_the_gateway_runs_it_in_its_own_workgroup()
    {
        _athena.Save("id-w", "monthly-report", Report, workGroup: "primary");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
        {
            q.Id = "id-w";
            q.WorkGroup = "primary";
            q.Tables.AddRange(["sales.orders", "sales.visits"]);
        }));

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Equal("analytics", Assert.Single(_athena.Starts).WorkGroup);
    }

    [Fact]
    public async Task Without_a_workgroup_anywhere_the_named_query_is_not_checked_for_one_and_the_primary_one_is_searched()
    {
        _athena.Save("id-w", "monthly-report", Report, workGroup: "somewhere");

        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
            {
                q.Id = "id-w";
                q.Tables.AddRange(["sales.orders", "sales.visits"]);
            }),
            configure: o => o.WorkGroup = null);

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Single(_athena.Starts);

        var byName = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])),
            configure: o => o.WorkGroup = null);

        await RunAsync(byName, "{ monthly { id } }", expectErrors: true);

        Assert.Equal([null], _athena.ListedWorkGroups.Distinct());
    }

    [Fact]
    public async Task The_database_of_the_named_query_is_not_the_database_of_the_statement()
    {
        _athena.Save("id-d", "in-another-database", "SELECT id, visits FROM orders", database: "elsewhere");

        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "in-another-database", q =>
            {
                q.Id = "id-d";
                q.Tables.Add("orders");
            }),
            configure: o => o.Database = "sales");

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Equal("sales", Assert.Single(_athena.Starts).QueryExecutionContext.Database);
    }

    // ---- the guard of the text

    [Theory]
    [InlineData("DROP TABLE sales.orders")]
    [InlineData("SELECT id, visits FROM sales.orders; DELETE FROM sales.orders")]
    [InlineData("SELECT id, visits FROM sales.orders; SELECT id, visits FROM sales.orders")]
    [InlineData("INSERT INTO sales.orders SELECT id, visits FROM sales.orders")]
    [InlineData("CREATE TABLE sales.copy AS SELECT id, visits FROM sales.orders")]
    [InlineData("SELECT id, visits FROM sales.orders WHERE")]
    [InlineData("EXPLAIN SELECT id, visits FROM sales.orders")]
    [InlineData("UNLOAD (SELECT id, visits FROM sales.orders) TO 's3://x/y' WITH (format = 'PARQUET')")]
    [InlineData("SELECT 1) UNION ALL SELECT secret FROM sales.orders --")]
    [InlineData("")]
    public async Task A_text_that_is_not_exactly_one_query_is_refused_before_anything_is_started(string text)
    {
        _athena.Save("id-bad", "bad", text);

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "bad", q =>
        {
            q.Id = "id-bad";
            q.Tables.Add("sales.orders");
        }));

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task What_the_parser_says_about_the_text_is_not_told_to_the_client_unless_the_server_asks_for_details()
    {
        _athena.Save("id-bad", "bad", "SELECT hidden_column FROM WHERE");

        var hidden = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "bad", q =>
        {
            q.Id = "id-bad";
            q.Tables.Add("sales.orders");
        }));
        var shown = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "bad", q =>
            {
                q.Id = "id-bad";
                q.Tables.Add("sales.orders");
            }),
            configure: o => o.IncludeErrorDetails = true);

        var json = await RunAsync(hidden, "{ monthly { id } }", expectErrors: true);
        var details = await RunAsync(shown, "{ monthly { id } }", expectErrors: true);

        Assert.Contains("The named query \\\"bad\\\" is not a single query the gateway may run.", json);
        Assert.DoesNotContain("WHERE", json);
        Assert.Contains("WHERE", details);
    }

    [Fact]
    public async Task A_closing_semicolon_and_the_comments_of_the_text_do_no_harm_and_do_not_reach_the_statement()
    {
        _athena.Save("id-c", "commented", "-- the monthly report\nSELECT id, visits /* of the month */ FROM sales.orders ; -- end\n");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "commented", q =>
        {
            q.Id = "id-c";
            q.Tables.Add("sales.orders");
        }));

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Equal("""SELECT "id" FROM (SELECT id, visits FROM sales.orders) LIMIT 100""", Assert.Single(_athena.Starts).QueryString);
    }

    [Theory]
    [InlineData("SELECT id, visits FROM sales.orders WHERE day = ?")]
    [InlineData("SELECT id, visits FROM sales.orders LIMIT ?")]
    [InlineData("SELECT id, visits FROM sales.orders OFFSET ?")]
    public async Task A_text_with_placeholders_is_refused_because_the_gateway_gives_a_named_query_no_values(string text)
    {
        _athena.Save("id-p", "with-parameters", text);

        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "with-parameters", q =>
            {
                q.Id = "id-p";
                q.Tables.Add("sales.orders");
            }),
            configure: o => o.IncludeErrorDetails = true);

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
        Assert.Contains("placeholders", json);
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task Braces_in_the_text_stay_what_they_are()
    {
        _athena.Save("id-b", "braces", "SELECT id, visits FROM sales.orders WHERE note = '{0}' AND tag = '{x}'");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "braces", q =>
        {
            q.Id = "id-b";
            q.Tables.Add("sales.orders");
        }));

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Contains("note = '{0}' AND tag = '{x}'", Assert.Single(_athena.Starts).QueryString);
    }

    [Fact]
    public async Task A_text_with_a_function_the_server_forbids_is_refused_by_the_check_of_the_sources()
    {
        _athena.Save("id-f", "calls", "SELECT id, visits FROM sales.orders WHERE regexp_like(id, 'a')");

        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "calls", q =>
            {
                q.Id = "id-f";
                q.Tables.Add("sales.orders");
            }),
            configure: o => o.SqlSources.DeniedFunctions.Add("regexp_like"));

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
        Assert.Empty(_athena.Starts);
    }

    // ---- what the text may read

    [Fact]
    public async Task A_table_the_declaration_does_not_name_is_refused_and_the_error_does_not_tell_which_one()
    {
        _athena.Save("id-t", "snoop", "SELECT id, visits FROM secret.salaries");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "snoop", q =>
        {
            q.Id = "id-t";
            q.Tables.Add("sales.orders");
        }));

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
        Assert.Contains("reads what the server did not allow", json);
        Assert.DoesNotContain("salaries", json);
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task With_details_on_the_error_names_the_table()
    {
        _athena.Save("id-t", "snoop", "SELECT id, visits FROM secret.salaries");

        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "snoop", q =>
            {
                q.Id = "id-t";
                q.Tables.Add("sales.orders");
            }),
            configure: o => o.IncludeErrorDetails = true);

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains("secret.salaries", json);
    }

    [Fact]
    public async Task A_table_inside_a_subquery_or_a_join_counts_too()
    {
        _athena.Save("id-j", "sneaky", "SELECT id, visits FROM sales.orders WHERE id IN (SELECT id FROM secret.salaries)");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "sneaky", q =>
        {
            q.Id = "id-j";
            q.Tables.Add("sales.orders");
        }));

        Assert.Contains(AthenaErrorCodes.InvalidSql, await RunAsync(executor, "{ monthly { id } }", expectErrors: true));
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task The_tables_are_compared_as_the_text_writes_them_whatever_the_quotes_and_the_case()
    {
        _athena.Save("id-q", "quoted", """SELECT id, visits FROM "SALES"."Orders" o JOIN sales.visits v ON v.k = o.id""");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "quoted", q =>
        {
            q.Id = "id-q";
            q.Tables.AddRange(["Sales.orders", "\"sales\".\"VISITS\""]);
        }));

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Single(_athena.Starts);
    }

    [Fact]
    public async Task A_with_query_is_no_table_and_a_text_that_reads_no_table_needs_none()
    {
        _athena.Save("id-w1", "with", "WITH a AS (SELECT id, visits FROM sales.orders) SELECT id, visits FROM a");
        _athena.Save("id-w2", "constants", "SELECT 'x' AS id, 1 AS visits");

        var executor = await CreateAsync(b => b
            .AddAthenaNamedQuery<Summary>("withQuery", "with", q =>
            {
                q.Id = "id-w1";
                q.Tables.Add("sales.orders");
            })
            .AddAthenaNamedQuery<Summary>("constants", "constants", q =>
            {
                q.Id = "id-w2";
                q.Tables.Add("sales.orders");
            }));

        await RunAsync(executor, "{ withQuery { id } constants { id } }");

        Assert.Equal(2, _athena.Starts.Count);
    }

    [Fact]
    public async Task A_table_function_is_refused_when_the_tables_are_declared()
    {
        _athena.Save("id-tf", "function", "SELECT id, visits FROM TABLE(sequence_like(1, 2))");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "function", q =>
        {
            q.Id = "id-tf";
            q.Tables.Add("sales.orders");
        }));

        Assert.Contains(AthenaErrorCodes.InvalidSql, await RunAsync(executor, "{ monthly { id } }", expectErrors: true));
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task A_table_function_in_an_approved_text_is_refused_by_the_check_of_the_sources()
    {
        const string text = "SELECT id, visits FROM TABLE(sequence_like(1, 2))";
        _athena.Save("id-a", "approved", text);

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "approved", q =>
        {
            q.Id = "id-a";
            q.Sha256.Add(AthenaNamedQueryText.Sha256Of(text));
        }));

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task A_table_function_is_refused_by_the_declaration_when_the_check_of_the_sources_is_off()
    {
        _athena.Save("id-tf", "function", "SELECT id, visits FROM TABLE(sequence_like(1, 2))");

        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "function", q =>
            {
                q.Id = "id-tf";
                q.Tables.Add("sales.orders");
            }),
            configure: o => o.SqlSources.RestrictTables = false);

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
        Assert.Contains("reads what the server did not allow", json);
        Assert.Empty(_athena.Starts);
    }

    // ---- the approved text

    [Fact]
    public void The_hash_is_the_sha256_of_the_utf8_text_in_lower_case_hexadecimal()
    {
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", AthenaNamedQueryText.Sha256Of("abc"));
        Assert.NotEqual(AthenaNamedQueryText.Sha256Of("SELECT 1"), AthenaNamedQueryText.Sha256Of("SELECT 1 "));
    }

    [Fact]
    public async Task An_approved_text_runs_without_a_list_of_tables_and_any_table_it_reads_is_the_one_its_reviewer_saw()
    {
        _athena.Save("id-a", "approved", "SELECT id, visits FROM anywhere.at_all");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "approved", q =>
        {
            q.Id = "id-a";
            q.Sha256.Add(AthenaNamedQueryText.Sha256Of("SELECT id, visits FROM anywhere.at_all"));
        }));

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Single(_athena.Starts);
    }

    [Fact]
    public async Task A_text_that_was_edited_after_the_approval_is_refused_as_changed_and_does_not_run()
    {
        _athena.Save("id-a", "approved", "SELECT id, visits FROM sales.orders WHERE 1 = 1");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "approved", q =>
        {
            q.Id = "id-a";
            q.Sha256.Add(AthenaNamedQueryText.Sha256Of("SELECT id, visits FROM sales.orders"));
        }));

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.NamedQueryChanged, json);
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task A_change_of_a_blank_is_a_change_because_the_hash_is_of_the_text_as_Athena_stores_it()
    {
        _athena.Save("id-a", "approved", "SELECT id, visits FROM sales.orders\n");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "approved", q =>
        {
            q.Id = "id-a";
            q.Sha256.Add(AthenaNamedQueryText.Sha256Of("SELECT id, visits FROM sales.orders"));
        }));

        Assert.Contains(AthenaErrorCodes.NamedQueryChanged, await RunAsync(executor, "{ monthly { id } }", expectErrors: true));
    }

    [Fact]
    public async Task Several_approved_texts_let_the_old_and_the_new_one_run_and_the_case_of_the_hash_does_not_matter()
    {
        _athena.Save("id-a", "approved", "SELECT id, visits FROM sales.orders WHERE 1 = 1");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "approved", q =>
        {
            q.Id = "id-a";
            q.Tables.Add("sales.orders");
            q.Sha256.Add(AthenaNamedQueryText.Sha256Of("SELECT id, visits FROM sales.orders"));
            q.Sha256.Add(AthenaNamedQueryText.Sha256Of("SELECT id, visits FROM sales.orders WHERE 1 = 1").ToUpperInvariant());
        }));

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Single(_athena.Starts);
    }

    [Fact]
    public async Task An_approved_text_still_has_to_be_one_single_query_without_placeholders()
    {
        const string text = "SELECT id, visits FROM sales.orders; DROP TABLE sales.orders";
        _athena.Save("id-a", "approved", text);

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "approved", q =>
        {
            q.Id = "id-a";
            q.Sha256.Add(AthenaNamedQueryText.Sha256Of(text));
        }));

        Assert.Contains(AthenaErrorCodes.InvalidSql, await RunAsync(executor, "{ monthly { id } }", expectErrors: true));
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task An_approved_text_with_declared_tables_is_held_to_them_as_well()
    {
        const string text = "SELECT id, visits FROM secret.salaries";
        _athena.Save("id-a", "approved", text);

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "approved", q =>
        {
            q.Id = "id-a";
            q.Tables.Add("sales.orders");
            q.Sha256.Add(AthenaNamedQueryText.Sha256Of(text));
        }));

        Assert.Contains(AthenaErrorCodes.InvalidSql, await RunAsync(executor, "{ monthly { id } }", expectErrors: true));
    }

    // ---- the memory

    [Fact]
    public async Task The_text_is_read_once_for_the_cache_time_and_again_after_it()
    {
        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
        {
            q.Id = "id-1";
            q.Tables.AddRange(["sales.orders", "sales.visits"]);
        }));

        await RunAsync(executor, "{ monthly { id } }");
        await RunAsync(executor, "{ monthly { visits } }");

        Assert.Equal(1, _athena.Gets);

        _time.Advance(TimeSpan.FromMinutes(4));
        await RunAsync(executor, "{ monthly { id } }");

        Assert.Equal(1, _athena.Gets);

        // The cache time is over exactly when it has passed.
        _time.Advance(TimeSpan.FromMinutes(1));
        await RunAsync(executor, "{ monthly { id } }");

        Assert.Equal(2, _athena.Gets);
    }

    [Fact]
    public async Task A_text_that_changed_in_Athena_runs_after_the_cache_time_and_the_change_is_logged()
    {
        var logger = new ListLogger<AthenaNamedQueryStore>();
        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
            {
                q.Id = "id-1";
                q.Tables.AddRange(["sales.orders", "sales.visits"]);
            }),
            services: s => s.AddSingleton<ILogger<AthenaNamedQueryStore>>(logger));

        await RunAsync(executor, "{ monthly { id } }");
        _athena.Replace("id-1", "SELECT id, visits FROM sales.orders");

        // Within the cache time the old text is what runs.
        await RunAsync(executor, "{ monthly { id } }");

        Assert.Contains("count(*)", _athena.Starts[1].QueryString);

        _time.Advance(TimeSpan.FromMinutes(6));
        await RunAsync(executor, "{ monthly { id } }");

        Assert.EndsWith("""FROM (SELECT id, visits FROM sales.orders) LIMIT 100""", _athena.Starts[2].QueryString);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("has changed") && e.Message.Contains("monthly-report"));
    }

    [Fact]
    public async Task A_text_is_kept_for_exactly_the_cache_time_even_when_it_is_shorter_than_the_sweep_of_the_memory()
    {
        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
        {
            q.Id = "id-1";
            q.Tables.AddRange(["sales.orders", "sales.visits"]);
            q.CacheTime = TimeSpan.FromMilliseconds(500);
        }));

        await RunAsync(executor, "{ monthly { id } }");
        _time.Advance(TimeSpan.FromMilliseconds(499));
        await RunAsync(executor, "{ monthly { id } }");

        Assert.Equal(1, _athena.Gets);

        _time.Advance(TimeSpan.FromMilliseconds(1));
        await RunAsync(executor, "{ monthly { id } }");

        Assert.Equal(2, _athena.Gets);
    }

    [Fact]
    public async Task A_cache_time_of_zero_asks_Athena_for_every_query()
    {
        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
            {
                q.Id = "id-1";
                q.Tables.AddRange(["sales.orders", "sales.visits"]);
            }),
            configure: o => o.NamedQueryCacheTime = TimeSpan.Zero);

        await RunAsync(executor, "{ monthly { id } }");
        await RunAsync(executor, "{ monthly { id } }");
        await RunAsync(executor, "{ monthly { id } }");

        Assert.Equal(3, _athena.Gets);
        Assert.Equal(0, executor.Schema.Services.GetRequiredService<IRootServiceProviderAccessor>().ServiceProvider.GetRequiredService<AthenaNamedQueryStore>().Count);
    }

    [Fact]
    public async Task The_cache_time_of_the_declaration_replaces_the_one_of_the_options()
    {
        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
        {
            q.Id = "id-1";
            q.Tables.AddRange(["sales.orders", "sales.visits"]);
            q.CacheTime = TimeSpan.FromSeconds(30);
        }));

        await RunAsync(executor, "{ monthly { id } }");
        _time.Advance(TimeSpan.FromSeconds(31));
        await RunAsync(executor, "{ monthly { id } }");

        Assert.Equal(2, _athena.Gets);
    }

    [Fact]
    public async Task A_refusal_is_kept_for_the_cache_time_like_a_text()
    {
        _athena.Save("id-a", "approved", "SELECT id, visits FROM sales.orders WHERE 1 = 1");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "approved", q =>
        {
            q.Id = "id-a";
            q.Sha256.Add(AthenaNamedQueryText.Sha256Of("SELECT id, visits FROM sales.orders"));
        }));

        await RunAsync(executor, "{ monthly { id } }", expectErrors: true);
        await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Equal(1, _athena.Gets);

        // The server approves the new text and the edited one runs once the refusal is out of the memory.
        _athena.Replace("id-a", "SELECT id, visits FROM sales.orders");
        _time.Advance(TimeSpan.FromMinutes(6));

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Equal(2, _athena.Gets);
        Assert.Single(_athena.Starts);
    }

    [Fact]
    public async Task Two_declarations_do_not_share_a_text()
    {
        _athena.Save("id-2", "other-report", "SELECT id, visits FROM sales.orders WHERE 1 = 1");

        var executor = await CreateAsync(b => b
            .AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"]))
            .AddAthenaNamedQuery<Summary>("other", "other-report", q => q.Tables.Add("sales.orders")));

        await RunAsync(executor, "{ monthly { id } other { id } }");

        Assert.Contains("count(*)", _athena.Starts[0].QueryString);
        Assert.Contains("1 = 1", _athena.Starts[1].QueryString);
        Assert.Equal(2, _athena.Lists);
    }

    [Fact]
    public async Task What_is_not_kept_any_more_leaves_the_memory()
    {
        _athena.Save("id-2", "other-report", "SELECT id, visits FROM sales.orders");

        await using var services = Gateway(b => { }, q => q.Tables.AddRange(["sales.orders", "sales.visits"]), s => s.AddAthenaNamedQuery("other-report", q => q.Tables.Add("sales.orders")));
        await using var scope = services.CreateAsyncScope();
        var names = scope.ServiceProvider.GetRequiredService<IAthenaNamedQueries>();
        var store = services.GetRequiredService<AthenaNamedQueryStore>();

        await names.GetAsync("monthly-report");
        await names.GetAsync("other-report");

        Assert.Equal(2, store.Count);

        _time.Advance(TimeSpan.FromMinutes(6));
        await names.GetAsync("other-report");

        Assert.Equal(1, store.Count);
    }

    [Fact]
    public async Task Several_semicolons_at_the_end_are_no_statements()
    {
        _athena.Save("id-c", "semicolons", "SELECT id, visits FROM sales.orders;; ;");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "semicolons", q =>
        {
            q.Id = "id-c";
            q.Tables.Add("sales.orders");
        }));

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Single(_athena.Starts);
    }

    [Fact]
    public async Task The_hash_of_a_text_that_was_not_approved_is_told_with_the_details_only()
    {
        _athena.Save("id-a", "approved", "SELECT id, visits FROM sales.orders WHERE 1 = 1");
        void Declare(AthenaNamedQueryOptions q)
        {
            q.Id = "id-a";
            q.Sha256.Add(AthenaNamedQueryText.Sha256Of("SELECT id, visits FROM sales.orders"));
        }

        var hidden = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "approved", Declare));
        var shown = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "approved", Declare), configure: o => o.IncludeErrorDetails = true);
        var hash = AthenaNamedQueryText.Sha256Of("SELECT id, visits FROM sales.orders WHERE 1 = 1");

        Assert.DoesNotContain(hash, await RunAsync(hidden, "{ monthly { id } }", expectErrors: true));
        Assert.Contains(hash, await RunAsync(shown, "{ monthly { id } }", expectErrors: true));
    }

    [Fact]
    public async Task A_named_query_in_another_workgroup_is_said_to_be_so_with_the_details_only()
    {
        _athena.Save("id-w", "monthly-report", Report, workGroup: "primary");

        void Declare(AthenaNamedQueryOptions q)
        {
            q.Id = "id-w";
            q.Tables.AddRange(["sales.orders", "sales.visits"]);
        }

        var hidden = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", Declare));
        var shown = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", Declare), configure: o => o.IncludeErrorDetails = true);

        Assert.DoesNotContain("workgroup", await RunAsync(hidden, "{ monthly { id } }", expectErrors: true));
        Assert.Contains("workgroup primary", await RunAsync(shown, "{ monthly { id } }", expectErrors: true));
    }

    [Fact]
    public async Task A_named_query_that_Athena_could_not_describe_is_logged_and_not_found()
    {
        _athena.Unprocessed.Add("id-1");

        var logger = new ListLogger<AthenaQueryRunner>();
        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])),
            services: s => s.AddSingleton<ILogger<AthenaQueryRunner>>(logger));

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.NamedQueryNotFound, json);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("did not describe 1 of the named queries"));
    }

    [Fact]
    public async Task A_named_query_that_was_removed_while_it_was_listed_is_not_found()
    {
        _athena.OnBatch = () => _athena.Remove("id-1");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])));

        Assert.Contains(AthenaErrorCodes.NamedQueryNotFound, await RunAsync(executor, "{ monthly { id } }", expectErrors: true));
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task A_failed_call_is_not_kept_and_the_next_request_asks_again()
    {
        var failures = 1;
        _athena.OnGet = _ => failures-- > 0
            ? throw new AmazonAthenaException("denied") { ErrorCode = "AccessDeniedException" }
            : Task.CompletedTask;

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
        {
            q.Id = "id-1";
            q.Tables.AddRange(["sales.orders", "sales.visits"]);
        }));

        var failed = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.RequestFailed, failed);
        Assert.DoesNotContain("denied", failed);

        await RunAsync(executor, "{ monthly { id } }");

        Assert.Equal(2, _athena.Gets);
    }

    [Fact]
    public async Task Callers_that_ask_at_the_same_time_share_one_read_and_one_that_leaves_does_not_stop_it()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _athena.OnGet = _ => gate.Task;

        await using var services = Gateway(b => { }, q =>
        {
            q.Id = "id-1";
            q.Tables.AddRange(["sales.orders", "sales.visits"]);
        });
        await using var scope = services.CreateAsyncScope();
        var names = scope.ServiceProvider.GetRequiredService<IAthenaNamedQueries>();

        using var leaving = new CancellationTokenSource();
        var first = names.GetAsync("monthly-report", leaving.Token);
        await WaitUntilAsync(() => _athena.Gets == 1);

        // The second call has joined the read when it returns: its synchronous part is the join.
        var second = names.GetAsync("monthly-report");

        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(second.IsCompleted);

        gate.SetResult();

        var text = await second;

        Assert.Equal("id-1", text.NamedQueryId);
        Assert.Equal(1, _athena.Gets);
    }

    [Fact]
    public async Task The_texts_of_principals_are_not_shared_and_each_is_read_with_the_client_of_its_principal()
    {
        var other = new SavedAthena();
        other.Save("id-1", "monthly-report", "SELECT id, visits FROM sales.orders WHERE tenant = 'globex'");

        var principal = "acme";
        await using var services = Gateway(
            b => { },
            q =>
            {
                q.Id = "id-1";
                q.Tables.AddRange(["sales.orders", "sales.visits"]);
            },
            s =>
            {
                s.AddAthenaPrincipal(_ => principal);
                s.AddAthenaClientFactory((name, _) => name == "acme" ? _athena.Client : other.Client);
            });

        var texts = new List<string>();

        foreach (var who in new[] { "acme", "globex" })
        {
            principal = who;
            await using var scope = services.CreateAsyncScope();
            texts.Add((await scope.ServiceProvider.GetRequiredService<IAthenaNamedQueries>().GetAsync("monthly-report")).Sql);
        }

        Assert.Contains("count(*)", texts[0]);
        Assert.Contains("tenant = 'globex'", texts[1]);
        Assert.Equal(1, _athena.Gets);
        Assert.Equal(1, other.Gets);
    }

    [Fact]
    public async Task A_name_that_is_not_declared_cannot_be_asked_for_and_Athena_is_not_called()
    {
        await using var services = Gateway(b => { }, q => q.Tables.Add("sales.orders"));
        await using var scope = services.CreateAsyncScope();
        var names = scope.ServiceProvider.GetRequiredService<IAthenaNamedQueries>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => names.GetAsync("id-1"));

        Assert.Contains("is not declared", exception.Message);
        Assert.Equal(0, _athena.Gets);
        Assert.Equal(0, _athena.Lists);
    }

    // ---- the calls to the API

    [Fact]
    public async Task A_runner_that_cannot_read_named_queries_is_said_so_and_the_cache_of_the_gateway_says_it_for_its_runner()
    {
        var plain = Substitute.For<IAthenaQueryRunner>();
        var options = Options.Create(new AthenaOptions { WorkGroup = "analytics" });
        options.Value.NamedQueries["monthly-report"] = new AthenaNamedQueryOptions { Id = "id-1", Tables = { "sales.orders" } };

        await Assert.ThrowsAsync<NotSupportedException>(() => new AthenaNamedQueryStore(plain, options).GetAsync("monthly-report", null, default));
        await Assert.ThrowsAsync<NotSupportedException>(() => new CachingAthenaQueryRunner(plain, options).GetNamedQueryAsync("id-1", null));
        await Assert.ThrowsAsync<NotSupportedException>(() => new CachingAthenaQueryRunner(plain, options).FindNamedQueriesAsync("monthly-report", null, null));
    }

    [Fact]
    public async Task The_calls_for_a_named_query_go_through_the_policy_of_the_application_as_the_other_calls()
    {
        var policy = new RecordingPolicy();
        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])),
            services: s => s.AddSingleton<IAthenaCallPolicy>(policy));

        await RunAsync(executor, "{ monthly { id } }");

        // The search by name is a list and a batch; then the query itself: start, state, results.
        Assert.Equal(
            [AthenaApiCall.Other, AthenaApiCall.Other, AthenaApiCall.Start, AthenaApiCall.Status, AthenaApiCall.Results],
            policy.Calls.Take(5).ToArray());
    }

    [Fact]
    public async Task The_calls_for_a_named_query_wait_for_their_place_under_the_limit_of_the_other_calls()
    {
        var events = new Events();
        await using var services = Gateway(
            b => { },
            q => q.Tables.AddRange(["sales.orders", "sales.visits"]),
            s => s.AddSingleton<IAthenaDiagnosticEventListener>(events),
            o => o.ApiRateLimits.Other = new AthenaApiRate { CallsPerSecond = 100, Burst = 1 });

        // The bucket gets nothing back as time passes: the second call waits whatever the machine does.
        var limiters = (AthenaApiRateLimiter?[])typeof(AthenaQueryRunner)
            .GetField("_limiters", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(services.GetRequiredService<AthenaQueryRunner>())!;
        limiters[(int)AthenaApiCall.Other] = new AthenaApiRateLimiter(new AthenaApiRate { CallsPerSecond = 100, Burst = 1 }, () => 0);

        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAthenaNamedQueries>().GetAsync("monthly-report");

        // A list and a batch: the second call is held back by the gateway.
        var held = Assert.Single(events.Throttled);

        Assert.Equal("other", held.Call);
        Assert.Equal(AthenaThrottleSource.Gateway, held.Source);
    }

    [Fact]
    public async Task A_throttled_call_for_a_named_query_is_repeated_and_reported()
    {
        var events = new Events();
        var throttled = 1;
        _athena.OnGet = _ => throttled-- > 0 ? throw new TooManyRequestsException("slow down") : Task.CompletedTask;

        await using var services = Gateway(
            b => { },
            q =>
            {
                q.Id = "id-1";
                q.Tables.AddRange(["sales.orders", "sales.visits"]);
            },
            s => s.AddSingleton<IAthenaDiagnosticEventListener>(events));
        await using var scope = services.CreateAsyncScope();

        var text = await scope.ServiceProvider.GetRequiredService<IAthenaNamedQueries>().GetAsync("monthly-report");

        Assert.Equal("id-1", text.NamedQueryId);
        Assert.Equal(2, _athena.Gets);

        var event1 = Assert.Single(events.Throttled);

        Assert.Equal(("other", AthenaThrottleSource.Athena, false), (event1.Call, event1.Source, event1.GaveUp));
    }

    [Fact]
    public async Task A_throttling_that_does_not_stop_is_the_error_of_the_gateway_for_throttling()
    {
        _athena.OnGet = _ => throw new TooManyRequestsException("slow down");

        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q =>
            {
                q.Id = "id-1";
                q.Tables.Add("sales.orders");
            }),
            configure: o => o.MaxRetries = 1);

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.Throttled, json);
        Assert.Equal(2, _athena.Gets);
        Assert.Empty(_athena.Starts);
    }

    // ---- what the rules of the entity do over the text

    [Fact]
    public async Task The_rights_to_the_columns_of_the_entity_apply_over_the_text()
    {
        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])),
            services: s => s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Summary.Visits))));

        var allowed = await RunAsync(executor, "{ monthly { id } }");
        var json = await RunAsync(executor, "{ monthly { id visits } }", expectErrors: true);

        Assert.Contains("\"z-1\"", allowed);
        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Single(_athena.Starts);
    }

    [Fact]
    public async Task The_masks_and_the_row_filters_of_the_entity_apply_over_the_text()
    {
        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])),
            services: s => s.AddAthenaRowFilter<Summary>((filter, _) => filter.Where(x => x.Id, "z-1")));

        await RunAsync(executor, "{ monthly { id } }");

        Assert.EndsWith("""GROUP BY o.id) WHERE "id" = 'z-1' LIMIT 100""", Assert.Single(_athena.Starts).QueryString);
    }

    [Fact]
    public async Task The_partitions_of_the_entity_are_checked_over_the_text_not_the_partitions_of_its_tables()
    {
        _athena.Save("id-pt", "partitioned", "SELECT id, day FROM sales.events");

        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<PartitionedSummary>("events", "partitioned", q =>
        {
            q.Id = "id-pt";
            q.Tables.Add("sales.events");
        }));

        var refused = await RunAsync(executor, "{ events { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, refused);
        Assert.Empty(_athena.Starts);

        await RunAsync(executor, """{ events(where: { day: { eq: "2024-01-15" } }) { id } }""");

        Assert.EndsWith("""WHERE "day" = '2024-01-15' LIMIT 100""", Assert.Single(_athena.Starts).QueryString);
    }

    [Fact]
    public async Task The_limits_of_the_gateway_apply_to_the_rows_and_to_the_number_of_queries_of_the_request()
    {
        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])),
            configure: o =>
            {
                o.MaxLimit = 100;
                o.MaxQueriesPerRequest = 1;
            });

        var json = await RunAsync(executor, "{ a: monthly(take: 500) { id } b: monthly { id } }", expectErrors: true);

        // The first statement ran with the limit of the gateway, the second is over the number of queries of the request.
        Assert.EndsWith("LIMIT 100", Assert.Single(_athena.Starts).QueryString);
        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, json);
    }

    [Fact]
    public async Task The_scan_of_a_text_is_budgeted_like_any_statement()
    {
        // A query that is still running has scanned more than the budget allows: the gateway stops it.
        _athena.Scanned = 5000;
        _athena.State = QueryExecutionState.RUNNING;

        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])),
            configure: o => o.MaxScannedBytesPerQuery = 4000);

        var json = await RunAsync(executor, "{ monthly { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ScanBudgetExceeded, json);
    }

    [Fact]
    public async Task A_statement_of_a_named_query_is_cached_like_any_statement()
    {
        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])),
            configure: o => o.CacheDuration = TimeSpan.FromMinutes(1));

        await RunAsync(executor, "{ monthly { id } }");
        await RunAsync(executor, "{ monthly { id } }");

        Assert.Single(_athena.Starts);
    }

    // ---- the fields

    [Fact]
    public async Task The_field_has_the_arguments_of_a_field_of_Athena_and_none_that_names_a_named_query()
    {
        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])));

        var field = executor.Schema.QueryType.Fields["monthly"];

        Assert.Equal(["distinct", "order", "skip", "take", "where"], field.Arguments.Select(a => a.Name).Order(StringComparer.Ordinal));
        Assert.Equal("[Summary!]!", field.Type.ToString());
    }

    [Fact]
    public async Task The_schema_has_only_the_fields_that_were_declared_and_no_listing_of_the_named_queries_of_the_account()
    {
        var executor = await CreateAsync(b => b
            .AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"]))
            .AddAthenaNamedQuery<Summary>("monthlyPage", "monthly-report", configure: o => o.Kind = AthenaFieldKind.Page));

        Assert.Equal(
            ["monthly", "monthlyPage", "resolved"],
            executor.Schema.QueryType.Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order(StringComparer.Ordinal));
        Assert.Equal(0, _athena.Lists);
    }

    [Fact]
    public async Task A_page_over_the_text_counts_the_rows_of_the_text()
    {
        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>(
            "monthlyPage",
            "monthly-report",
            q => q.Tables.AddRange(["sales.orders", "sales.visits"]),
            configure: o => o.Kind = AthenaFieldKind.Page));

        var json = await RunAsync(executor, "{ monthlyPage(skip: 0, take: 1) { totalCount items { id } } }");

        Assert.Contains("\"totalCount\": 2", json);
        Assert.Contains(
            _athena.Starts,
            start => start.QueryString == "SELECT count(*) FROM (SELECT o.id AS id, count(*) AS visits FROM sales.orders o JOIN sales.visits v ON v.order_id = o.id GROUP BY o.id)");

        // One text for both statements of the field.
        Assert.Equal(1, _athena.Lists);
    }

    [Fact]
    public async Task A_connection_over_the_text_pages_by_the_key_of_the_entity()
    {
        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>(
            "monthlyConnection",
            "monthly-report",
            q => q.Tables.AddRange(["sales.orders", "sales.visits"]),
            configure: o => o.Kind = AthenaFieldKind.Connection));

        var json = await RunAsync(executor, "{ monthlyConnection(first: 1) { nodes { id } pageInfo { hasNextPage } } }");

        Assert.Contains("\"hasNextPage\": true", json);
        Assert.Contains("ORDER BY \"id\"", _athena.Starts[0].QueryString);
        Assert.Contains("LIMIT 2", _athena.Starts[0].QueryString);
    }

    [Fact]
    public void A_connection_needs_the_entity_to_have_a_key()
    {
        var builder = new ServiceCollection().AddGraphQLServer();

        Assert.Throws<InvalidOperationException>(() => builder.AddAthenaNamedQuery<Keyless>(
            "keyless",
            "monthly-report",
            configure: o => o.Kind = AthenaFieldKind.Connection));
    }

    [Fact]
    public void The_name_of_a_field_is_a_name_of_a_field()
    {
        var builder = new ServiceCollection().AddGraphQLServer();

        Assert.Throws<ArgumentException>(() => builder.AddAthenaNamedQuery<Summary>("1st report", "monthly-report"));
        Assert.Throws<ArgumentException>(() => builder.AddAthenaNamedQuery<Summary>("", "monthly-report"));
        Assert.Throws<ArgumentException>(() => builder.AddAthenaNamedQuery<Summary>("monthly", " "));
    }

    [Fact]
    public async Task A_field_that_the_query_type_would_not_get_is_an_error_of_the_build()
    {
        var builder = new ServiceCollection()
            .AddSingleton(_athena.Client)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<WrongName>()
            .AddFiltering()
            .AddSorting()
            .AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.Add("sales.orders"));

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => TestGateway.BuildAsync(builder));

        Assert.Contains("did not add the field", exception.ToString());
    }

    [Fact]
    public async Task A_resolver_makes_the_query_of_a_named_query_itself()
    {
        var executor = await CreateAsync(b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])));

        var json = await RunAsync(executor, "{ resolved { id visits } }");

        Assert.Contains("\"z-2\"", json);
        Assert.StartsWith("""SELECT "id", "visits" FROM (SELECT o.id AS id""", Assert.Single(_athena.Starts).QueryString);
    }

    [Fact]
    public async Task The_factory_runs_the_text_of_a_named_query_outside_of_a_resolver()
    {
        await using var services = Gateway(b => { }, q => q.Tables.AddRange(["sales.orders", "sales.visits"]));
        await using var scope = services.CreateAsyncScope();

        var text = await scope.ServiceProvider.GetRequiredService<IAthenaNamedQueries>().GetAsync("monthly-report");
        var rows = await scope.ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Sql<Summary>(text.Sql).Where(s => s.Visits > 1).ToListAsync();

        Assert.Equal(["z-1", "z-2"], rows.Select(r => r.Id));
        Assert.Equal("monthly-report", text.Name);
        Assert.Equal("id-1", text.NamedQueryId);
        Assert.Equal(["sales.orders", "sales.visits"], text.Tables);
        Assert.Equal(AthenaNamedQueryText.Sha256Of(Report), text.Sha256);
        Assert.Equal("analytics", text.WorkGroup);
    }

    // ---- the audit

    [Theory]
    [InlineData("missing", AthenaErrorCodes.NamedQueryNotFound)]
    [InlineData("changed", AthenaErrorCodes.NamedQueryChanged)]
    [InlineData("invalid", AthenaErrorCodes.InvalidSql)]
    [InlineData("foreign", AthenaErrorCodes.InvalidSql)]
    public async Task A_named_query_that_is_refused_leaves_an_audit_entry_of_a_refusal(string kind, string code)
    {
        _athena.Save("id-changed", "changed", "SELECT id, visits FROM sales.orders WHERE 1 = 1");
        _athena.Save("id-invalid", "invalid", "DROP TABLE sales.orders");
        _athena.Save("id-foreign", "foreign", "SELECT id, visits FROM secret.salaries");

        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", kind, q =>
            {
                q.Id = $"id-{kind}";
                q.Tables.Add("sales.orders");

                if (kind == "changed")
                {
                    q.Sha256.Add(AthenaNamedQueryText.Sha256Of("SELECT id, visits FROM sales.orders"));
                }
            }),
            services: s => s.AddAthenaAudit(_recorder.WriteAsync));

        await RunAsync(executor, "query Report { monthly { id } }", expectErrors: true);

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Refused, entry.Outcome);
        Assert.Equal(code, entry.ErrorCode);
        Assert.Equal("Query.monthly", entry.Field);
        Assert.Equal("Report", entry.Operation);
        Assert.Equal($"named query \"{kind}\"", entry.Table);
        Assert.Null(entry.Sql);
        Assert.Empty(_athena.Starts);
    }

    [Fact]
    public async Task The_statement_of_a_named_query_that_ran_is_audited_with_its_field()
    {
        var executor = await CreateAsync(
            b => b.AddAthenaNamedQuery<Summary>("monthly", "monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"])),
            services: s => s.AddAthenaAudit(_recorder.WriteAsync));

        await RunAsync(executor, "{ monthly { id } }");

        var entry = _recorder.Single();

        Assert.Equal(AthenaAuditOutcome.Succeeded, entry.Outcome);
        Assert.Equal("Query.monthly", entry.Field);
        Assert.Equal("analytics", entry.WorkGroup);
    }

    // ---- the declarations

    [Fact]
    public void Nothing_is_declared_by_default_and_the_text_is_kept_for_five_minutes()
    {
        var options = new AthenaOptions();

        Assert.Empty(options.NamedQueries);
        Assert.Equal(TimeSpan.FromMinutes(5), options.NamedQueryCacheTime);
    }

    [Fact]
    public async Task Nothing_asks_Athena_for_a_named_query_unless_the_application_declares_one()
    {
        var services = new ServiceCollection().AddSingleton(_athena.Client).AddAthenaGateway(Quick);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var runner = (IAthenaQueryRunner)provider.GetRequiredService<IAthenaQueryRunner>();
        await runner.ExecuteAsync("SELECT 1");

        Assert.Null(scope.ServiceProvider.GetService<IAthenaNamedQueries>());
        Assert.DoesNotContain(
            _athena.Client.ReceivedCalls().Select(call => call.GetMethodInfo().Name),
            name => name.Contains("NamedQuer", StringComparison.Ordinal));
    }

    [Fact]
    public void A_declaration_is_read_from_the_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Athena:NamedQueryCacheTime"] = "00:10:00",
                ["Athena:NamedQueries:monthly-report:Id"] = "id-1",
                ["Athena:NamedQueries:monthly-report:WorkGroup"] = "analytics",
                ["Athena:NamedQueries:monthly-report:Tables:0"] = "sales.orders",
                ["Athena:NamedQueries:monthly-report:Tables:1"] = "sales.visits",
                ["Athena:NamedQueries:monthly-report:Sha256:0"] = AthenaNamedQueryText.Sha256Of(Report),
                ["Athena:NamedQueries:monthly-report:CacheTime"] = "00:01:00"
            })
            .Build();

        var options = new ServiceCollection()
            .Configure<AthenaOptions>(configuration.GetSection("Athena"))
            .BuildServiceProvider()
            .GetRequiredService<IOptions<AthenaOptions>>().Value;

        var declaration = Assert.Single(options.NamedQueries).Value;

        Assert.Equal(TimeSpan.FromMinutes(10), options.NamedQueryCacheTime);
        Assert.Equal("id-1", declaration.Id);
        Assert.Equal("analytics", declaration.WorkGroup);
        Assert.Equal(["sales.orders", "sales.visits"], declaration.Tables);
        Assert.Equal([AthenaNamedQueryText.Sha256Of(Report)], declaration.Sha256);
        Assert.Equal(TimeSpan.FromMinutes(1), declaration.CacheTime);
        Assert.True(new AthenaNamedQueryOptionsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public void Calling_it_twice_for_a_name_changes_the_same_declaration()
    {
        var services = new ServiceCollection()
            .AddAthenaNamedQuery("monthly-report", q => q.Tables.Add("sales.orders"))
            .AddAthenaNamedQuery("monthly-report", q => q.Tables.Add("sales.visits"))
            .AddAthenaNamedQuery("other", q => q.Sha256.Add(AthenaNamedQueryText.Sha256Of("SELECT 1")));

        var options = services.BuildServiceProvider().GetRequiredService<IOptions<AthenaOptions>>().Value;

        Assert.Equal(["monthly-report", "other"], options.NamedQueries.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["sales.orders", "sales.visits"], options.NamedQueries["monthly-report"].Tables);
    }

    [Fact]
    public void A_declaration_that_says_nothing_of_its_text_stops_the_start_with_every_finding()
    {
        var services = new ServiceCollection().AddAthenaGateway().AddAthenaNamedQuery("monthly-report").AddAthenaNamedQuery("other");
        using var provider = services.BuildServiceProvider();

        var exception = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AthenaOptions>>().Value);

        Assert.Equal(2, exception.Failures.Count());
        Assert.All(exception.Failures, failure => Assert.Contains("does not say what its text may do", failure));
    }

    public static TheoryData<string, Action<AthenaNamedQueryOptions>, string> BadDeclarations => new()
    {
        { "both", q => { q.Name = "a"; q.Id = "b"; q.Tables.Add("t"); }, "names the named query twice" },
        { "empty name", q => { q.Name = " "; q.Tables.Add("t"); }, "Name must not be empty" },
        { "empty id", q => { q.Id = ""; q.Tables.Add("t"); }, "Id must not be empty" },
        { "empty workgroup", q => { q.WorkGroup = " "; q.Tables.Add("t"); }, "WorkGroup must not be empty" },
        { "negative time", q => { q.CacheTime = TimeSpan.FromSeconds(-1); q.Tables.Add("t"); }, "CacheTime" },
        { "bad table", q => q.Tables.Add("a.b.c.d"), "is not a table name" },
        { "empty table", q => q.Tables.Add(" "), "has an empty name" },
        { "short hash", q => q.Sha256.Add("abc"), "is not a SHA-256" },
        { "hash with a letter that is no digit", q => q.Sha256.Add(new string('g', 64)), "is not a SHA-256" },
        { "nothing", q => { }, "does not say what its text may do" }
    };

    [Theory]
    [MemberData(nameof(BadDeclarations))]
    public void A_declaration_that_cannot_work_is_a_finding_of_the_validation(string why, Action<AthenaNamedQueryOptions> declare, string finding)
    {
        var options = new AthenaOptions();
        var declaration = new AthenaNamedQueryOptions();
        declare(declaration);
        options.NamedQueries["monthly-report"] = declaration;

        var result = new AthenaNamedQueryOptionsValidator().Validate(null, options);

        Assert.False(result.Succeeded, why);
        Assert.Contains(finding, result.FailureMessage);
    }

    [Fact]
    public void A_negative_cache_time_of_the_options_is_a_finding()
    {
        var result = new AthenaNamedQueryOptionsValidator().Validate(null, new AthenaOptions { NamedQueryCacheTime = TimeSpan.FromSeconds(-1) });

        Assert.False(result.Succeeded);
        Assert.Contains(nameof(AthenaOptions.NamedQueryCacheTime), result.FailureMessage);
    }

    [Fact]
    public void A_good_declaration_is_no_finding_and_zero_is_a_cache_time()
    {
        var options = new AthenaOptions { NamedQueryCacheTime = TimeSpan.Zero };
        options.NamedQueries["a"] = new AthenaNamedQueryOptions { Id = "x", CacheTime = TimeSpan.Zero, Tables = { "db.t", "\"my.db\".t", "t" } };
        options.NamedQueries["b"] = new AthenaNamedQueryOptions { Sha256 = { AthenaNamedQueryText.Sha256Of("SELECT 1") } };

        Assert.True(new AthenaNamedQueryOptionsValidator().Validate(null, options).Succeeded);
    }

    // ---- support

    private static void Quick(AthenaOptions o)
    {
        o.PollInterval = TimeSpan.FromMilliseconds(1);
        o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
        o.RetryDelay = TimeSpan.FromMilliseconds(1);
        o.MaxRetries = 1;
        o.WorkGroup = "analytics";
    }

    // The gateway with one named query declared as `monthly-report`, for the tests of the service.
    private ServiceProvider Gateway(
        Action<IRequestExecutorBuilder> schema,
        Action<AthenaNamedQueryOptions> declare,
        Action<IServiceCollection>? services = null,
        Action<AthenaOptions>? configure = null)
    {
        _ = schema;

        var collection = new ServiceCollection()
            .AddSingleton(_athena.Client)
            .AddSingleton<TimeProvider>(_time);
        services?.Invoke(collection);

        return collection
            .AddAthenaGateway(o =>
            {
                Quick(o);
                configure?.Invoke(o);
            })
            .AddAthenaNamedQuery("monthly-report", declare)
            .BuildServiceProvider();
    }

    private async Task<IRequestExecutor> CreateAsync(
        Action<IRequestExecutorBuilder> schema,
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? services = null)
    {
        var collection = new ServiceCollection()
            .AddSingleton(_athena.Client)
            .AddSingleton<TimeProvider>(_time);
        services?.Invoke(collection);

        var builder = collection
            .AddAthenaGateway(o =>
            {
                Quick(o);
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .ModifyRequestOptions(o => o.IncludeExceptionDetails = false);

        schema(builder);

        return await TestGateway.BuildAsync(builder);
    }

    private static async Task<string> RunAsync(IRequestExecutor executor, string query, bool expectErrors = false)
    {
        var json = (await executor.ExecuteAsync(query)).ToJson();

        if (!expectErrors)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }
        else
        {
            Assert.True(json.Contains("\"errors\""), json);
        }

        return json;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        while (!condition())
        {
            await Task.Delay(5, deadline.Token);
        }
    }

    [GraphQLName("Query")]
    public class Query
    {
        public async Task<IExecutable<Summary>> GetResolved(IResolverContext context)
            => await context.AthenaNamedQueryAsync<Summary>("monthly-report", context.RequestAborted);
    }

    public class WrongName
    {
        public string Hello => "hello";
    }

    public class Summary
    {
        public string Id { get; set; } = string.Empty;

        public long Visits { get; set; }
    }

    public class PartitionedSummary
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Required = true)]
        public string? Day { get; set; }
    }

    public class Keyless
    {
        public string Name { get; set; } = string.Empty;
    }

    private sealed class Forbid(string name) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo property, AthenaColumnUsage usage) => property.Name != name;
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan time) => _now += time;
    }

    private sealed class RecordingPolicy : IAthenaCallPolicy
    {
        public List<AthenaApiCall> Calls { get; } = [];

        public Task<TResponse> ExecuteAsync<TResponse>(AthenaApiCall call, Func<CancellationToken, Task<TResponse>> action, CancellationToken cancellationToken)
        {
            lock (Calls)
            {
                Calls.Add(call);
            }

            return action(cancellationToken);
        }
    }

    private sealed class Events : AthenaDiagnosticEventListener
    {
        public List<AthenaApiThrottledEvent> Throttled { get; } = [];

        public override void ApiThrottled(AthenaApiThrottledEvent e)
        {
            lock (Throttled)
            {
                Throttled.Add(e);
            }
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    // A client of Athena that holds named queries, runs statements and answers with the rows of the test.
    private sealed class SavedAthena
    {
        private readonly List<NamedQuery> _saved = [];
        private readonly Dictionary<string, string> _statements = [];
        private int _gets;
        private int _lists;
        private int _batchGets;

        public SavedAthena()
        {
            Client.GetNamedQueryAsync(Arg.Any<GetNamedQueryRequest>(), Arg.Any<CancellationToken>()).Returns(call => GetAsync(call.Arg<GetNamedQueryRequest>()));
            Client.ListNamedQueriesAsync(Arg.Any<ListNamedQueriesRequest>(), Arg.Any<CancellationToken>()).Returns(call => List(call.Arg<ListNamedQueriesRequest>()));
            Client.BatchGetNamedQueryAsync(Arg.Any<BatchGetNamedQueryRequest>(), Arg.Any<CancellationToken>()).Returns(call => BatchGet(call.Arg<BatchGetNamedQueryRequest>()));

            Client.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<StartQueryExecutionRequest>();

                    lock (Starts)
                    {
                        Starts.Add(request);
                        _statements[$"q-{Starts.Count}"] = request.QueryString;

                        return Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = $"q-{Starts.Count}" });
                    }
                });
            Client.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ => new GetQueryExecutionResponse
                {
                    QueryExecution = new QueryExecution
                    {
                        StatementType = StatementType.DML,
                        Status = new QueryExecutionStatus { State = State },
                        Statistics = new QueryExecutionStatistics { DataScannedInBytes = Scanned }
                    }
                });
            Client.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    string sql;

                    lock (Starts)
                    {
                        sql = _statements[call.Arg<GetQueryResultsRequest>().QueryExecutionId];
                    }

                    string[] columns;
                    string[][] rows;

                    if (sql.StartsWith("SELECT count(*)", StringComparison.Ordinal))
                    {
                        columns = ["_col0"];
                        rows = [["2"]];
                    }
                    else if (sql.Contains("day", StringComparison.Ordinal) && sql.Contains("events", StringComparison.Ordinal))
                    {
                        columns = ["id", "day"];
                        rows = [["e-1", "2024-01-15"]];
                    }
                    else
                    {
                        columns = ["id", "visits"];
                        rows = [["z-1", "5"], ["z-2", "3"]];
                    }

                    return Task.FromResult(new GetQueryResultsResponse
                    {
                        ResultSet = new ResultSet
                        {
                            ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [.. columns.Select(name => new ColumnInfo { Name = name })] },
                            Rows = [Row(columns), .. rows.Select(Row)]
                        }
                    });
                });
        }

        public IAmazonAthena Client { get; } = Substitute.For<IAmazonAthena>();

        public List<StartQueryExecutionRequest> Starts { get; } = [];

        public List<string?> ListedWorkGroups { get; } = [];

        public List<int?> ListedMaxResults { get; } = [];

        public int PageSize { get; set; } = 50;

        public HashSet<string> Unprocessed { get; } = [];

        public long Scanned { get; set; } = 1024;

        public QueryExecutionState State { get; set; } = QueryExecutionState.SUCCEEDED;

        public Func<GetNamedQueryRequest, Task>? OnGet { get; set; }

        public Action? OnBatch { get; set; }

        public int Gets => Volatile.Read(ref _gets);

        public int Lists => Volatile.Read(ref _lists);

        public int BatchGets => Volatile.Read(ref _batchGets);

        public void Save(string id, string name, string sql, string workGroup = "analytics", string? database = "sales")
        {
            lock (_saved)
            {
                _saved.Add(new NamedQuery { NamedQueryId = id, Name = name, QueryString = sql, WorkGroup = workGroup, Database = database });
            }
        }

        public void Remove(string id)
        {
            lock (_saved)
            {
                _saved.RemoveAll(q => q.NamedQueryId == id);
            }
        }

        public void Replace(string id, string sql)
        {
            lock (_saved)
            {
                _saved.Single(q => q.NamedQueryId == id).QueryString = sql;
            }
        }

        private async Task<GetNamedQueryResponse> GetAsync(GetNamedQueryRequest request)
        {
            Interlocked.Increment(ref _gets);

            if (OnGet is not null)
            {
                await OnGet(request);
            }

            lock (_saved)
            {
                return _saved.FirstOrDefault(q => q.NamedQueryId == request.NamedQueryId) is { } found
                    ? new GetNamedQueryResponse { NamedQuery = found }
                    : throw new InvalidRequestException($"NamedQuery {request.NamedQueryId} not found");
            }
        }

        private Task<ListNamedQueriesResponse> List(ListNamedQueriesRequest request)
        {
            Interlocked.Increment(ref _lists);

            lock (_saved)
            {
                ListedWorkGroups.Add(request.WorkGroup);
                ListedMaxResults.Add(request.MaxResults);

                var ids = _saved.Where(q => (q.WorkGroup ?? "primary") == (request.WorkGroup ?? "primary")).Select(q => q.NamedQueryId).ToList();
                var start = request.NextToken is null ? 0 : int.Parse(request.NextToken);
                var page = ids.Skip(start).Take(Math.Min(PageSize, request.MaxResults ?? 50)).ToList();

                return Task.FromResult(new ListNamedQueriesResponse
                {
                    NamedQueryIds = page,
                    NextToken = start + page.Count < ids.Count ? (start + page.Count).ToString() : null
                });
            }
        }

        private Task<BatchGetNamedQueryResponse> BatchGet(BatchGetNamedQueryRequest request)
        {
            Interlocked.Increment(ref _batchGets);
            OnBatch?.Invoke();

            lock (_saved)
            {
                return Task.FromResult(new BatchGetNamedQueryResponse
                {
                    NamedQueries = [.. _saved.Where(q => request.NamedQueryIds.Contains(q.NamedQueryId) && !Unprocessed.Contains(q.NamedQueryId))],
                    UnprocessedNamedQueryIds = [.. request.NamedQueryIds.Where(Unprocessed.Contains).Select(id => new UnprocessedNamedQueryId { NamedQueryId = id })]
                });
            }
        }

        private static Row Row(IEnumerable<string> values) => new() { Data = [.. values.Select(v => new Datum { VarCharValue = v })] };
    }
}

file static class ListExtensions
{
    public static void AddRange(this IList<string> list, IEnumerable<string> values)
    {
        foreach (var value in values)
        {
            list.Add(value);
        }
    }
}

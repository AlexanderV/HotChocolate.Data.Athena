using System.Security.Claims;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Language;
using HotChocolate.PersistedOperations;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SEC-16: the manifest of the SQL of the operations of an application, made without sending a query
public class SqlManifestTests
{
    private readonly FakeRunner _runner = new();

    // ---- what the manifest lists

    [Fact]
    public async Task An_operation_gets_the_sql_the_gateway_builds_and_nothing_reaches_the_runner()
    {
        var manifest = await GenerateAsync(new AthenaManifestOperation
        {
            Name = "events-of-the-day",
            Query = """query Day { dayEvents { id } }"""
        });

        var operation = Assert.Single(manifest.Operations);
        var field = Assert.Single(operation.Fields!);
        var statement = Assert.Single(field.Statements);

        Assert.Equal("events-of-the-day", operation.Name);
        Assert.Equal(AthenaManifestStatus.Allowed, operation.Status);
        Assert.Equal("dayEvents", field.Path);
        Assert.Equal(AthenaManifestStatus.Allowed, field.Verdict);
        Assert.Equal("""SELECT "id" FROM "events" WHERE "day" = ? LIMIT 100""", statement.Sql);
        Assert.Equal(["events"], statement.Tables);
        Assert.Empty(_runner.Statements);
    }

    // With the values the manifest may read the plan, so that the plan is what a document that asks for it must not get.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_document_that_asks_for_a_plan_does_not_send_explain_either(bool values)
    {
        var manifest = await MakeAsync(
            [new AthenaManifestOperation { Name = "asks", Query = "query @athena(explain: true) { dayEvents { id } }" }],
            new AthenaSqlManifestOptions { IncludeValues = values },
            schema: b => b.AddAthenaDirective(o => o.Explain = true));

        Assert.Equal(AthenaManifestStatus.Allowed, Assert.Single(manifest.Operations).Status);
        Assert.Single(Assert.Single(Assert.Single(manifest.Operations).Fields!).Statements);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Making_the_manifest_leaves_no_entry_in_the_audit_of_the_gateway()
    {
        var entries = new List<AthenaAuditEntry>();
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddAthenaAudit((entry, _) =>
            {
                lock (entries)
                {
                    entries.Add(entry);
                }

                return ValueTask.CompletedTask;
            }));

        await AthenaSqlManifest.GenerateAsync(executor, [new AthenaManifestOperation { Name = "a", Query = "{ dayEvents { id } }" }]);

        Assert.Empty(entries);
        Assert.Empty(_runner.Statements);

        // The sink is wired: the same document from a client is audited.
        await executor.ExecuteAsync("{ dayEvents { id } }");

        Assert.NotEmpty(entries);
    }

    [Fact]
    public async Task The_manifest_needs_neither_the_explain_policy_nor_the_directive_of_the_schema()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        var manifest = await AthenaSqlManifest.GenerateAsync(executor, [new AthenaManifestOperation { Name = "a", Query = "{ dayEvents { id } }" }]);

        Assert.Equal(AthenaManifestStatus.Allowed, Assert.Single(manifest.Operations).Status);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_page_and_its_count_are_two_statements_of_one_field()
    {
        var manifest = await GenerateAsync(new AthenaManifestOperation
        {
            Name = "page",
            Query = """{ pages(where: { day: { eq: "2024-01-15" } }, first: 5) { nodes { id } totalCount } }"""
        });

        var field = Assert.Single(Assert.Single(manifest.Operations).Fields!);

        Assert.Equal("pages", field.Path);
        Assert.Equal(2, field.Statements.Count);
        Assert.Contains(field.Statements, s => s.Sql.StartsWith("SELECT count(*)", StringComparison.Ordinal));
        Assert.Contains(field.Statements, s => s.Sql.StartsWith("SELECT \"id\"", StringComparison.Ordinal));
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_query_of_a_factory_is_listed_without_a_field()
    {
        var manifest = await GenerateAsync(new AthenaManifestOperation { Name = "factory", Query = "{ factoryCount }" });

        var field = Assert.Single(Assert.Single(manifest.Operations).Fields!);

        Assert.Null(field.Path);
        Assert.Equal("""SELECT count(*) FROM "events" WHERE "day" = ?""", Assert.Single(field.Statements).Sql);
        Assert.Empty(_runner.Statements);
    }

    // ---- the verdicts of the guards

    [Fact]
    public async Task A_field_that_the_partition_check_refuses_is_listed_with_its_code()
    {
        var manifest = await GenerateAsync(
            new AthenaManifestOperation { Name = "scan", Query = "{ events { id } }" },
            new AthenaManifestOperation { Name = "day", Query = """{ events(where: { day: { eq: "2024-01-15" } }) { id } }""" });

        var scan = manifest.Operations.Single(o => o.Name == "scan");
        var field = Assert.Single(scan.Fields!);

        Assert.Equal(AthenaManifestStatus.Refused, scan.Status);
        Assert.Equal(AthenaManifestStatus.Refused, field.Verdict);
        Assert.Equal("events", field.Path);
        Assert.Empty(field.Statements);
        Assert.Equal(AthenaErrorCodes.PartitionFilterRequired, Assert.Single(field.Errors!).Code);
        Assert.Equal(AthenaManifestStatus.Allowed, manifest.Operations.Single(o => o.Name == "day").Status);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task One_refused_field_does_not_hide_the_statements_of_the_others()
    {
        var manifest = await GenerateAsync(new AthenaManifestOperation { Name = "mixed", Query = "{ events { id } dayEvents { id } }" });

        var operation = Assert.Single(manifest.Operations);

        Assert.Equal(AthenaManifestStatus.Refused, operation.Status);
        Assert.Equal([AthenaManifestStatus.Allowed, AthenaManifestStatus.Refused], operation.Fields!.Select(f => f.Verdict).Order(StringComparer.Ordinal));
        Assert.Single(operation.Fields!.Single(f => f.Path == "dayEvents").Statements);
    }

    [Fact]
    public async Task A_document_that_does_not_fit_the_schema_is_invalid_and_has_no_fields()
    {
        var manifest = await GenerateAsync(new AthenaManifestOperation { Name = "old", Query = "{ vanished { id } }" });

        var operation = Assert.Single(manifest.Operations);

        Assert.Equal(AthenaManifestStatus.Invalid, operation.Status);
        Assert.NotEmpty(operation.Errors!);
        Assert.Null(operation.Fields);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_variable_the_operation_needs_and_does_not_get_makes_it_invalid()
    {
        var query = "query ($day: String!) { eventsOfDay(day: $day) { id } }";

        var manifest = await GenerateAsync(
            new AthenaManifestOperation { Name = "without", Query = query },
            new AthenaManifestOperation { Name = "with", Query = query, Variables = new Dictionary<string, object?> { ["day"] = "2024-01-15" } });

        Assert.Equal(AthenaManifestStatus.Invalid, manifest.Operations.Single(o => o.Name == "without").Status);
        Assert.Equal(AthenaManifestStatus.Allowed, manifest.Operations.Single(o => o.Name == "with").Status);
    }

    [Fact]
    public async Task A_field_that_starts_a_job_or_a_stream_is_refused_because_it_cannot_be_a_dry_run()
    {
        var manifest = await GenerateAsync(new AthenaManifestOperation { Name = "job", Query = "{ job }" });

        var field = Assert.Single(Assert.Single(manifest.Operations).Fields!);

        Assert.Equal(AthenaManifestStatus.Refused, field.Verdict);
        Assert.Equal(AthenaErrorCodes.ArgumentNotAllowed, Assert.Single(field.Errors!).Code);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_user_decides_what_the_guards_say()
    {
        var anonymous = new AthenaManifestOperation { Name = "anonymous", Query = "{ tenantEvents { id } }" };
        var acme = new AthenaManifestOperation
        {
            Name = "acme",
            Query = "{ tenantEvents { id } }",
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant", "acme"), new Claim(ClaimTypes.Name, "ann"), new Claim(ClaimTypes.Role, "analyst")], "test", ClaimTypes.Name, ClaimTypes.Role))
        };

        var manifest = await GenerateAsync(anonymous, acme);

        Assert.Equal(AthenaManifestStatus.Refused, manifest.Operations.Single(o => o.Name == "anonymous").Status);
        Assert.Equal("AUTH_NOT_AUTHORIZED", manifest.Operations.Single(o => o.Name == "anonymous").Fields![0].Errors![0].Code);

        var allowed = manifest.Operations.Single(o => o.Name == "acme");

        Assert.Equal(AthenaManifestStatus.Allowed, allowed.Status);
        Assert.Equal("ann", allowed.User!.Name);
        Assert.Equal(["analyst"], allowed.User.Roles);
        Assert.Equal(["acme"], allowed.User.Claims!["tenant"]);
    }

    [Fact]
    public async Task The_principal_of_the_operation_is_the_one_the_statements_are_built_for()
    {
        var manifest = await MakeAsync(
            [
                new AthenaManifestOperation { Name = "acme", Query = "{ dayEvents { id } }", Principal = "acme" },
                new AthenaManifestOperation { Name = "nobody", Query = "{ dayEvents { id } }" }
            ],
            new AthenaSqlManifestOptions { IncludeValues = true },
            schema: b =>
            {
                b.Services.AddAthenaPrincipal(_ => "default");
                b.Services.AddAthenaUserSettings(c => new AthenaUserSettings { Query = { DefaultLimit = c.Principal == "acme" ? 5 : 9 } });
            });

        Assert.Equal("acme", manifest.Operations.Single(o => o.Name == "acme").Principal);
        Assert.Null(manifest.Operations.Single(o => o.Name == "nobody").Principal);
        Assert.EndsWith("LIMIT 5", Assert.Single(manifest.Operations.Single(o => o.Name == "acme").Fields!.Single().Statements).Sql);
        Assert.EndsWith("LIMIT 9", Assert.Single(manifest.Operations.Single(o => o.Name == "nobody").Fields!.Single().Statements).Sql);
        Assert.Empty(_runner.Statements);
    }

    // ---- what the statements show

    [Fact]
    public async Task The_values_of_the_statements_are_hidden_unless_the_options_ask_for_them()
    {
        var operation = new AthenaManifestOperation
        {
            Name = "tenant",
            Query = "{ tenantEvents(where: { kind: { eq: \"click\" } }) { id } }",
            User = Acme()
        };

        var hidden = await MakeAsync([operation], configure: o => o.UseExecutionParameters = true);
        var shown = await MakeAsync([operation], new AthenaSqlManifestOptions { IncludeValues = true }, o => o.UseExecutionParameters = true);

        var hiddenStatement = Assert.Single(Assert.Single(hidden.Operations).Fields!.Single().Statements);
        var shownStatement = Assert.Single(Assert.Single(shown.Operations).Fields!.Single().Statements);

        Assert.DoesNotContain("acme", hiddenStatement.Sql);
        Assert.DoesNotContain("click", hiddenStatement.Sql);
        Assert.Null(hiddenStatement.Parameters);
        Assert.Contains("\"tenant\" = ?", shownStatement.Sql);
        Assert.Contains("'acme'", shownStatement.Parameters!);
        Assert.Contains("'click'", shownStatement.Parameters!);
    }

    [Fact]
    public async Task Shown_values_are_in_the_sql_without_execution_parameters()
    {
        var shown = await MakeAsync(
            [new AthenaManifestOperation { Name = "day", Query = "{ dayEvents { id } }" }],
            new AthenaSqlManifestOptions { IncludeValues = true });

        Assert.Equal("""SELECT "id" FROM "events" WHERE "day" = '2024-01-15' LIMIT 100""", Assert.Single(Assert.Single(shown.Operations).Fields!.Single().Statements).Sql);
    }

    [Fact]
    public async Task The_cost_hints_are_the_partition_columns_the_filter_narrows_and_the_declared_estimate()
    {
        var manifest = await GenerateAsync(
            new AthenaManifestOperation { Name = "narrow", Query = "{ dayEvents { id } }" },
            new AthenaManifestOperation { Name = "wide", Query = "{ fullEvents { id } }" });

        var narrow = Assert.Single(manifest.Operations.Single(o => o.Name == "narrow").Fields!.Single().Statements);
        var wide = Assert.Single(manifest.Operations.Single(o => o.Name == "wide").Fields!.Single().Statements);

        Assert.Equal(["day"], narrow.PartitionColumns);
        Assert.Equal(["day"], narrow.RestrictedPartitionColumns);
        Assert.Equal(1_000_000, narrow.EstimatedScanBytes);
        Assert.Null(narrow.FullScan);

        Assert.Equal(["day"], wide.PartitionColumns);
        Assert.Empty(wide.RestrictedPartitionColumns!);
        Assert.Null(wide.EstimatedScanBytes);
        Assert.True(wide.FullScan);
    }

    [Fact]
    public async Task The_budget_of_the_operation_is_the_one_the_gateway_would_hold_it_to()
    {
        var plain = await MakeAsync(
            [new AthenaManifestOperation { Name = "a", Query = "{ dayEvents { id } }" }],
            configure: o =>
            {
                o.MaxScannedBytesPerRequest = 5_000_000;
                o.MaxQueriesPerRequest = 4;
            });

        var budget = Assert.Single(plain.Operations).Budget!;

        Assert.Equal(5_000_000, budget.MaxScannedBytes);
        Assert.Equal(4, budget.MaxQueries);
        Assert.Equal(1, budget.Statements);
        Assert.Equal(1_000_000, budget.EstimatedScanBytes);

        var hash = Assert.Single(plain.Operations).Hash;

        Assert.False(string.IsNullOrEmpty(hash));

        // The operation is known by its hash (COST-18): its own budget replaces the global one.
        var known = await MakeAsync(
            [new AthenaManifestOperation { Name = "a", Query = "{ dayEvents { id } }" }],
            configure: o =>
            {
                o.MaxScannedBytesPerRequest = 5_000_000;
                o.Operations[hash!] = new AthenaOperationSettings { MaxScannedBytesPerRequest = 9_000_000, MaxQueriesPerRequest = 2 };
            });

        Assert.Equal(9_000_000, Assert.Single(known.Operations).Budget!.MaxScannedBytes);
        Assert.Equal(2, Assert.Single(known.Operations).Budget!.MaxQueries);
    }

    [Fact]
    public async Task An_estimate_that_does_not_fit_the_budget_of_the_request_is_a_refusal_with_the_statement_listed()
    {
        var manifest = await MakeAsync(
            [new AthenaManifestOperation { Name = "dear", Query = """{ rangeEvents { id } }""" }],
            configure: o => o.MaxScannedBytesPerRequest = 5_000_000);

        var field = Assert.Single(Assert.Single(manifest.Operations).Fields!);

        Assert.Equal(AthenaManifestStatus.Refused, field.Verdict);
        Assert.Equal(AthenaErrorCodes.ScanBudgetExceeded, Assert.Single(field.Errors!).Code);
        Assert.Equal(10_000_000, Assert.Single(field.Statements).EstimatedScanBytes);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task More_statements_than_the_request_may_start_is_a_refusal()
    {
        var manifest = await MakeAsync(
            [new AthenaManifestOperation { Name = "many", Query = "{ a: dayEvents { id } b: dayEvents { id } c: dayEvents { id } }" }],
            configure: o => o.MaxQueriesPerRequest = 2);

        var operation = Assert.Single(manifest.Operations);

        Assert.Equal(AthenaManifestStatus.Refused, operation.Status);
        Assert.Single(operation.Fields!, f => f.Verdict == AthenaManifestStatus.Refused);
        Assert.Equal(AthenaErrorCodes.QueryLimitExceeded, operation.Fields!.Single(f => f.Verdict == AthenaManifestStatus.Refused).Errors![0].Code);
        Assert.Equal(3, operation.Budget!.Statements);
    }

    [Fact]
    public async Task What_is_below_a_list_is_named_because_a_dry_run_does_not_reach_it()
    {
        var manifest = await GenerateAsync(new AthenaManifestOperation
        {
            Name = "below",
            Query = """
                query Q {
                  ...Fields
                  pages(where: { day: { eq: "2024-01-15" } }, first: 2) { edges { node { id ...Detail } } }
                }
                fragment Fields on Query { dayEvents { id owner { name } } }
                fragment Detail on Event { owner { name } }
                """
        });

        var operation = Assert.Single(manifest.Operations);

        Assert.Equal(["dayEvents.owner", "pages.edges.node.owner"], operation.NotReached);
    }

    [Fact]
    public async Task A_list_that_is_not_empty_is_not_below_a_list_that_was_not_run()
    {
        var manifest = await GenerateAsync(new AthenaManifestOperation { Name = "plain", Query = "{ dayEvents { id } fixed { name } }" });

        Assert.Null(Assert.Single(manifest.Operations).NotReached);
    }

    // ---- by id

    [Fact]
    public async Task A_persisted_operation_is_read_from_the_store_by_its_id()
    {
        var manifest = await MakeAsync(
            [new AthenaManifestOperation { Id = "c9a1", Variables = new Dictionary<string, object?> { ["day"] = "2024-01-15" } }],
            schema: PersistedStore("c9a1", "query ($day: String!) { eventsOfDay(day: $day) { id } }"));

        var operation = Assert.Single(manifest.Operations);

        Assert.Equal("c9a1", operation.Name);
        Assert.Equal("c9a1", operation.Id);
        Assert.Equal(AthenaManifestStatus.Allowed, operation.Status);
        Assert.Single(Assert.Single(operation.Fields!).Statements);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_persisted_operation_the_store_does_not_know_is_invalid()
    {
        var manifest = await MakeAsync(
            [new AthenaManifestOperation { Id = "gone" }],
            schema: PersistedStore("c9a1", "{ dayEvents { id } }"));

        var operation = Assert.Single(manifest.Operations);

        Assert.Equal(AthenaManifestStatus.Invalid, operation.Status);
        Assert.NotEmpty(operation.Errors!);
    }

    [Fact]
    public async Task An_operation_with_an_id_and_a_text_goes_by_its_text_unless_the_options_say_by_id()
    {
        var operation = new AthenaManifestOperation { Id = "c9a1", Query = "{ fullEvents { id } }" };

        var byText = await MakeAsync([operation], schema: PersistedStore("c9a1", "{ dayEvents { id } }"));
        var byId = await MakeAsync([operation], new AthenaSqlManifestOptions { ById = true }, schema: PersistedStore("c9a1", "{ dayEvents { id } }"));

        Assert.Equal("fullEvents", Assert.Single(Assert.Single(byText.Operations).Fields!).Path);
        Assert.Equal("dayEvents", Assert.Single(Assert.Single(byId.Operations).Fields!).Path);
    }

    // ---- the text of the manifest

    [Fact]
    public async Task The_json_is_in_a_fixed_order_with_the_variables_sorted_and_without_what_is_empty()
    {
        var manifest = await GenerateAsync(
            new AthenaManifestOperation
            {
                Name = "zeta",
                Query = "query ($day: String!, $kind: String) { eventsOfDay(day: $day, kind: $kind) { id } }",
                Variables = new Dictionary<string, object?> { ["kind"] = "click", ["day"] = "2024-01-15" }
            },
            new AthenaManifestOperation { Name = "alpha", Query = "{ dayEvents { id } }" });

        var json = manifest.ToJson();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal("athena-sql-manifest", root.GetProperty("format").GetString());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal(["alpha", "zeta"], root.GetProperty("operations").EnumerateArray().Select(o => o.GetProperty("name").GetString()));
        Assert.Equal(["day", "kind"], root.GetProperty("operations")[1].GetProperty("variables").EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("null", json);
        Assert.DoesNotContain("\r", json);
        Assert.EndsWith("}\n", json);
        Assert.Contains("\"sql\": \"SELECT \\\"id\\\" FROM \\\"events\\\"", json);
    }

    [Fact]
    public async Task The_keys_of_the_variables_are_sorted_at_every_depth()
    {
        var manifest = await GenerateAsync(new AthenaManifestOperation
        {
            Name = "filtered",
            Query = "query ($w: EventFilterInput) { pages(where: $w, first: 2) { nodes { id } } }",
            Variables = new Dictionary<string, object?>
            {
                ["w"] = new Dictionary<string, object?>
                {
                    ["or"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["kind"] = new Dictionary<string, object?> { ["eq"] = "click" },
                            ["day"] = new Dictionary<string, object?> { ["eq"] = "2024-01-15" }
                        }
                    },
                    ["day"] = new Dictionary<string, object?> { ["eq"] = "2024-01-15" }
                }
            }
        });

        using var document = JsonDocument.Parse(manifest.ToJson());
        var filter = document.RootElement.GetProperty("operations")[0].GetProperty("variables").GetProperty("w");

        Assert.Equal(["day", "or"], filter.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["day", "kind"], filter.GetProperty("or")[0].EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task The_operation_name_picks_the_operation_of_a_document_that_has_several()
    {
        const string Document = "query First { dayEvents { id } } query Second { fullEvents { id } }";

        var manifest = await GenerateAsync(
            new AthenaManifestOperation { Name = "first", Query = Document, OperationName = "First" },
            new AthenaManifestOperation { Name = "second", Query = Document, OperationName = "Second" },
            new AthenaManifestOperation { Name = "neither", Query = Document });

        var first = manifest.Operations.Single(o => o.Name == "first");
        var second = manifest.Operations.Single(o => o.Name == "second");

        Assert.Equal("First", first.OperationName);
        Assert.Equal("dayEvents", Assert.Single(first.Fields!).Path);
        Assert.Equal("fullEvents", Assert.Single(second.Fields!).Path);
        Assert.Equal(AthenaManifestStatus.Invalid, manifest.Operations.Single(o => o.Name == "neither").Status);
    }

    [Fact]
    public async Task The_same_field_of_every_row_is_one_field_with_one_error()
    {
        var manifest = await GenerateAsync(new AthenaManifestOperation { Name = "rows", Query = "{ rows { boom } }" });

        var field = Assert.Single(Assert.Single(manifest.Operations).Fields!);

        Assert.Equal("rows.boom", field.Path);
        Assert.Equal(AthenaManifestStatus.Refused, field.Verdict);
        Assert.Equal("ROW_REFUSED", Assert.Single(field.Errors!).Code);
    }

    [Fact]
    public async Task The_budget_is_left_out_when_the_limits_of_the_request_cannot_be_read()
    {
        var manifest = await MakeAsync(
            [new AthenaManifestOperation { Name = "broken", Query = "{ dayEvents { id } }" }],
            schema: b => b.Services.AddAthenaUserSettings(_ => throw new InvalidOperationException("the settings are not available")));

        var operation = Assert.Single(manifest.Operations);

        Assert.NotEqual(AthenaManifestStatus.Allowed, operation.Status);
        Assert.Null(operation.Budget);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_same_operations_in_another_order_make_the_same_text()
    {
        var a = new AthenaManifestOperation { Name = "a", Query = "{ dayEvents { id } fullEvents { id } }" };
        var b = new AthenaManifestOperation { Name = "b", Query = "{ pages(where: { day: { eq: \"2024-01-15\" } }, first: 2) { nodes { id } totalCount } }" };

        var first = (await GenerateAsync(a, b)).ToJson();
        var second = (await GenerateAsync(b, a)).ToJson();
        var third = (await GenerateAsync(a, b)).ToJson();

        Assert.Equal(first, second);
        Assert.Equal(first, third);
    }

    [Fact]
    public async Task Two_operations_with_the_same_name_or_with_nothing_to_run_are_refused_before_anything_runs()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        var twice = await Assert.ThrowsAsync<ArgumentException>(() => AthenaSqlManifest.GenerateAsync(
            executor,
            [new AthenaManifestOperation { Name = "x", Query = "{ a }" }, new AthenaManifestOperation { Id = "x" }]));
        var empty = await Assert.ThrowsAsync<ArgumentException>(() => AthenaSqlManifest.GenerateAsync(executor, [new AthenaManifestOperation { Name = "x" }]));

        Assert.Contains("`x`", twice.Message);
        Assert.Contains("neither an id nor a text", empty.Message);
    }

    [Fact]
    public async Task Making_the_manifest_does_not_change_how_the_executor_answers_a_client()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        await AthenaSqlManifest.GenerateAsync(executor, [new AthenaManifestOperation { Name = "a", Query = "{ dayEvents { id } }" }]);
        Assert.Empty(_runner.Statements);

        var json = (await executor.ExecuteAsync("{ dayEvents { id } }")).ToJson();

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task A_client_cannot_make_a_request_a_manifest_request()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        // Hot Chocolate keeps global state out of the document and the variables: it is what the server writes.
        var json = (await executor.ExecuteAsync(OperationRequestBuilder.New()
            .SetDocument("{ dayEvents { id } }")
            .SetExtensions(new Dictionary<string, object> { ["HotChocolate.Data.Athena.Manifest"] = true })
            .Build())).ToJson();

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);
    }

    // ---- comparing

    [Fact]
    public async Task A_manifest_is_the_same_as_itself()
    {
        var json = (await GenerateAsync(new AthenaManifestOperation { Name = "a", Query = "{ dayEvents { id } }" })).ToJson();

        Assert.Empty(AthenaSqlManifest.Compare(json, json));
    }

    [Fact]
    public async Task A_changed_statement_is_one_difference_with_both_texts()
    {
        var before = (await GenerateAsync(new AthenaManifestOperation { Name = "a", Query = "{ dayEvents { id } }" })).ToJson();
        var after = (await GenerateAsync(new AthenaManifestOperation { Name = "a", Query = "{ dayEvents { id kind } }" })).ToJson();

        var differences = AthenaSqlManifest.Compare(before, after);

        var statements = differences.Where(d => d.Path.StartsWith("operations[a].fields[dayEvents].statements[", StringComparison.Ordinal)).ToArray();

        Assert.Equal(2, statements.Length);
        Assert.Equal(AthenaManifestDifferenceKind.Removed, statements[0].Kind);
        Assert.Equal(AthenaManifestDifferenceKind.Added, statements[1].Kind);
        Assert.Contains("SELECT \\\"id\\\" FROM", statements[0].Expected);
        Assert.DoesNotContain("kind", statements[0].Expected);
        Assert.Contains("SELECT \\\"id\\\", \\\"kind\\\" FROM", statements[1].Actual);

        // The document is another one: its hash is too.
        Assert.Contains(differences, d => d.Kind == AthenaManifestDifferenceKind.Changed && d.Path == "operations[a].hash");
        Assert.Equal(3, differences.Count);
    }

    [Fact]
    public void Statements_with_the_same_sql_and_other_parameters_are_two_statements()
    {
        const string Before = """{ "operations": [ { "name": "a", "fields": [ { "path": "x", "statements": [ { "sql": "SELECT 1 WHERE a = ?", "parameters": ["'1'"] } ] } ] } ] }""";

        var differences = AthenaSqlManifest.Compare(Before, Before.Replace("'1'", "'2'", StringComparison.Ordinal));

        Assert.Equal([AthenaManifestDifferenceKind.Removed, AthenaManifestDifferenceKind.Added], differences.Select(d => d.Kind));
    }

    [Fact]
    public void Two_equal_statements_are_not_the_same_as_one()
    {
        const string Statement = """{ "sql": "SELECT 1" }""";
        var two = "{ \"operations\": [ { \"name\": \"a\", \"fields\": [ { \"path\": \"x\", \"statements\": [ " + Statement + ", " + Statement + " ] } ] } ] }";
        var one = "{ \"operations\": [ { \"name\": \"a\", \"fields\": [ { \"path\": \"x\", \"statements\": [ " + Statement + " ] } ] } ] }";

        Assert.Equal(AthenaManifestDifferenceKind.Removed, Assert.Single(AthenaSqlManifest.Compare(two, one)).Kind);
        Assert.Equal(AthenaManifestDifferenceKind.Added, Assert.Single(AthenaSqlManifest.Compare(one, two)).Kind);
    }

    [Fact]
    public async Task A_changed_verdict_an_added_operation_and_a_removed_one_are_found_by_name()
    {
        var before = (await GenerateAsync(
            new AthenaManifestOperation { Name = "stays", Query = """{ events(where: { day: { eq: "2024-01-15" } }) { id } }""" },
            new AthenaManifestOperation { Name = "goes", Query = "{ dayEvents { id } }" })).ToJson();

        var after = (await GenerateAsync(
            new AthenaManifestOperation { Name = "stays", Query = "{ events { id } }" },
            new AthenaManifestOperation { Name = "comes", Query = "{ dayEvents { id } }" })).ToJson();

        var differences = AthenaSqlManifest.Compare(before, after);

        Assert.Contains(differences, d => d.Kind == AthenaManifestDifferenceKind.Removed && d.Path == "operations[goes]");
        Assert.Contains(differences, d => d.Kind == AthenaManifestDifferenceKind.Added && d.Path == "operations[comes]");
        Assert.Contains(differences, d => d.Kind == AthenaManifestDifferenceKind.Changed && d.Path == "operations[stays].status" && d.Expected == "allowed" && d.Actual == "refused");
        Assert.Contains(differences, d => d.Path == "operations[stays].fields[events].verdict");
        Assert.All(differences, d => Assert.False(string.IsNullOrWhiteSpace(d.ToString())));
    }

    [Fact]
    public void A_text_that_is_not_json_cannot_be_compared()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AthenaSqlManifest.Compare("{", "{}"));

        Assert.Contains("expected manifest", ex.Message);
    }

    [Fact]
    public void A_difference_reads_as_one_line_with_the_values_shortened()
    {
        var changed = new AthenaManifestDifference(AthenaManifestDifferenceKind.Changed, "operations[a].status", "allowed", "refused");
        var added = new AthenaManifestDifference(AthenaManifestDifferenceKind.Added, "operations[b]", null, new string('x', 400));

        Assert.Equal("changed operations[a].status: allowed -> refused", changed.ToString());
        Assert.Equal("added operations[b]: " + new string('x', 160) + "...", added.ToString());
    }

    // ---- the operations of files

    [Fact]
    public void A_list_of_operations_has_texts_variables_and_users()
    {
        var operations = AthenaManifestOperations.FromJson("""
            {
              "operations": [
                { "id": "c9a1", "name": "week", "query": "query ($p: String) { a(p: $p) }", "operationName": "Q", "variables": { "p": "WEEK", "n": [1, 2] }, "principal": "acme",
                  "user": { "name": "ann", "roles": ["admin", "analyst"], "claims": { "tenant": "acme", "region": ["eu", "us"] } } },
                { "query": "{ b }" }
              ]
            }
            """);

        Assert.Equal(2, operations.Count);
        Assert.Equal(("c9a1", "week", "query ($p: String) { a(p: $p) }", "Q", "acme"), (operations[0].Id, operations[0].Name, operations[0].Query, operations[0].OperationName, operations[0].Principal));
        Assert.Equal("WEEK", operations[0].Variables!["p"] is JsonElement p ? p.GetString() : null);
        Assert.Equal("ann", operations[0].User!.Identity!.Name);
        Assert.True(operations[0].User!.IsInRole("analyst"));
        Assert.Equal(["eu", "us"], operations[0].User!.FindAll("region").Select(c => c.Value));
        Assert.Null(operations[1].Id);
    }

    [Fact]
    public void A_manifest_of_apollo_is_read_with_the_name_as_the_name_of_the_operation()
    {
        var operations = AthenaManifestOperations.FromJson("""
            { "format": "apollo-persisted-query-manifest", "version": 1,
              "operations": [ { "id": "abc", "name": "GetEvents", "type": "query", "body": "query GetEvents { a }" } ] }
            """);

        var operation = Assert.Single(operations);

        Assert.Equal(("abc", null, "GetEvents", "query GetEvents { a }"), (operation.Id, operation.Name, operation.OperationName, operation.Query));
    }

    [Fact]
    public void A_map_of_ids_to_texts_is_read_as_persisted_operations()
    {
        var operations = AthenaManifestOperations.FromJson("""{ "a1": "query A { a }", "b2": "query B { b }" }""");

        Assert.Equal(["a1", "b2"], operations.Select(o => o.Id));
        Assert.Equal(["query A { a }", "query B { b }"], operations.Select(o => o.Query));
    }

    [Fact]
    public void A_directory_of_graphql_files_is_read_by_the_names_of_the_files()
    {
        var directory = NewDirectory();

        try
        {
            File.WriteAllText(System.IO.Path.Combine(directory, "b2.graphql"), "query B { b }");
            File.WriteAllText(System.IO.Path.Combine(directory, "a1.gql"), "query A { a }");
            File.WriteAllText(System.IO.Path.Combine(directory, "notes.txt"), "not an operation");

            var operations = AthenaManifestOperations.Read(directory);

            Assert.Equal(["a1", "b2"], operations.Select(o => o.Id));
            Assert.Equal("query A { a }", operations[0].Query);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("{", "It is not JSON")]
    [InlineData("3", "an object or a list")]
    [InlineData("""{ "a": 3 }""", "map ids to texts")]
    [InlineData("""{ "operations": 3 }""", "has to be a list")]
    [InlineData("""{ "operations": [3] }""", "#1 is not an object")]
    [InlineData("""{ "operations": [{ "name": "x" }] }""", "neither an `id` nor the text")]
    [InlineData("""{ "operations": [{ "id": 3 }] }""", "`id` of the operation #1 has to be text")]
    [InlineData("""{ "operations": [{ "id": "a", "variables": [] }] }""", "`variables` of the operation #1 have to be an object")]
    [InlineData("""{ "operations": [{ "id": "a", "user": { "mail": "x" } }] }""", "has no `mail`")]
    public void Content_that_is_not_operations_is_refused_with_a_reason(string json, string reason)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AthenaManifestOperations.FromJson(json));

        Assert.Contains(reason, ex.Message);
    }

    [Fact]
    public void A_path_that_is_neither_a_file_nor_a_directory_and_an_empty_directory_are_refused()
    {
        var directory = NewDirectory();

        try
        {
            Assert.Contains("neither a file nor a directory", Assert.Throws<InvalidOperationException>(() => AthenaManifestOperations.Read(System.IO.Path.Combine(directory, "nothing"))).Message);
            Assert.Contains("has no .graphql", Assert.Throws<InvalidOperationException>(() => AthenaManifestOperations.Read(directory)).Message);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // ---- helpers

    internal static string NewDirectory()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "athena-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        return directory;
    }

    private static ClaimsPrincipal Acme()
        => new(new ClaimsIdentity([new Claim("tenant", "acme")], "test"));

    private static Action<IRequestExecutorBuilder> PersistedStore(string id, string text)
        => b =>
        {
            b.UsePersistedOperationPipeline();
            b.ConfigureSchemaServices(services => services.AddSingleton<IOperationDocumentStorage>(new Storage(id, text)));
        };

    private Task<AthenaSqlManifest> GenerateAsync(params AthenaManifestOperation[] operations)
        => MakeAsync(operations);

    private async Task<AthenaSqlManifest> MakeAsync(
        IEnumerable<AthenaManifestOperation> operations,
        AthenaSqlManifestOptions? options = null,
        Action<AthenaOptions>? configure = null,
        Action<IRequestExecutorBuilder>? schema = null)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner, configure, schema);

        return await AthenaSqlManifest.GenerateAsync(executor, operations, options);
    }

    private sealed class Storage(string id, string text) : IOperationDocumentStorage
    {
        public ValueTask<IOperationDocument?> TryReadAsync(OperationDocumentId documentId, CancellationToken cancellationToken)
            => ValueTask.FromResult<IOperationDocument?>(documentId.Value == id ? new OperationDocumentSourceText(text) : null);

        public ValueTask SaveAsync(OperationDocumentId documentId, IOperationDocument document, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        public IExecutable<Event> GetDayEvents(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => e.Day, "2024-01-15");

        public IExecutable<Event> GetEventsOfDay(IResolverContext context, string day, string? kind = null)
        {
            var query = context.AthenaQuery<Event>("events").Where(e => e.Day, day);

            return kind is null ? query : query.Where(e => e.Kind, kind);
        }

        public IExecutable<Event> GetFullEvents(IResolverContext context) => context.AthenaQuery<Event>("events").AllowFullScan();

        public IExecutable<Event> GetRangeEvents(IResolverContext context)
            => context.AthenaQuery<Event>("events").WhereIn(e => e.Day, Enumerable.Range(1, 10).Select(i => $"2024-01-{i:00}").ToArray());

        [UseFiltering]
        public IExecutable<Event> GetTenantEvents(IResolverContext context, [GlobalState("ClaimsPrincipal")] ClaimsPrincipal? user)
        {
            var tenant = user?.FindFirst("tenant")?.Value
                ?? throw new GraphQLException(ErrorBuilder.New()
                    .SetMessage("The current user is not assigned to a tenant.")
                    .SetCode("AUTH_NOT_AUTHORIZED")
                    .Build());

            return context.AthenaQuery<Event>("events").Where(e => e.Tenant, tenant).AllowFullScan();
        }

        [UsePaging(IncludeTotalCount = true)]
        [UseFiltering]
        public Task<Connection<Event>> GetPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, cancellationToken);

        public async Task<int> GetFactoryCount([Service] IAthenaQueryFactory factory, CancellationToken cancellationToken)
            => await factory.Query<Event>("events").Where(e => e.Day, "2024-01-15").CountAsync(cancellationToken);

        public async Task<string> GetJob(IResolverContext context, CancellationToken cancellationToken)
            => await context.AthenaQuery<Event>("events").Where(e => e.Day, "2024-01-15").StartJobAsync(cancellationToken);

        public Fixed GetFixed() => new() { Name = "fixed" };

        public Row[] GetRows() => [new Row(), new Row()];

    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(ScanEstimatePerValue = 1_000_000)]
        public string? Day { get; set; }

        public int Hour { get; set; }

        public string? Tenant { get; set; }

        public string? Kind { get; set; }

        public string? OwnerId { get; set; }

        [AthenaRelation("owners", nameof(OwnerId), nameof(SqlManifestTests.Owner.Id))]
        public Owner? Owner { get; set; }
    }

    public class Owner
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }
    }

    public class Fixed
    {
        public string? Name { get; set; }
    }

    public class Row
    {
        public string? Boom => throw new GraphQLException(ErrorBuilder.New().SetMessage("Not for you.").SetCode("ROW_REFUSED").Build());
    }
}

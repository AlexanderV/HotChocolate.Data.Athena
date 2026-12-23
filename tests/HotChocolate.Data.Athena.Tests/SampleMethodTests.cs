using System.Text.RegularExpressions;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-28: the client chooses the method of sampling where the server lets it, and the server decides the rest.
public class SampleMethodTests
{
    private readonly FakeRunner _runner = new();

    // ---- the schema

    [Fact]
    public async Task The_enum_has_the_two_methods()
    {
        var sdl = await SdlAsync();

        Assert.Matches(@"(?s)enum AthenaSampleMethod \{[^}]*\bBERNOULLI\b[^}]*\bSYSTEM\b[^}]*\}", sdl);
    }

    [Theory]
    [InlineData("open", true)]
    [InlineData("history", true)]
    // `sample` alone and the default flags of a field do not bring the new argument.
    [InlineData("sampleOnly", false)]
    [InlineData("plain", false)]
    public async Task The_argument_is_on_the_fields_that_asked_for_it(string field, bool has)
    {
        var arguments = Arguments(await SdlAsync(), field);

        Assert.Equal(has, arguments.Contains("sampleMethod: AthenaSampleMethod"));
        Assert.Equal(field != "plain", arguments.Contains("sample: Float"));
    }

    [Fact]
    public void Sampling_is_the_sample_and_its_method()
        => Assert.Equal(AthenaArguments.Sample | AthenaArguments.SampleMethod, AthenaArguments.Sampling);

    [Fact]
    public async Task The_method_is_not_in_the_schema_unless_a_field_has_the_flag()
    {
        var executor = await TestGateway.CreateExecutorAsync<PlainQuery>(_runner);

        Assert.DoesNotContain("sampleMethod", executor.Schema.ToString());
        Assert.DoesNotContain("AthenaSampleMethod", executor.Schema.ToString());
    }

    [Fact]
    public async Task A_field_with_the_method_and_without_the_sample_is_a_schema_error()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<LonelyMethodQuery>(_runner));

        Assert.Contains("`sampleMethod` chooses how `sample` reads the table", failure.Message);
        Assert.Contains("AthenaArguments.Sampling", failure.Message);
    }

    [Fact]
    public async Task A_field_that_has_the_flag_without_the_sample_is_a_schema_error_on_a_generated_field_too()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<PlainQuery>(
            _runner,
            configureSchema: b => b.AddAthenaEntity<Order>("rawOrders", "orders", o => o.Arguments |= AthenaArguments.SampleMethod)));

        Assert.Contains("needs AthenaArguments.Sample too", failure.Message);
    }

    [Fact]
    public async Task Generated_fields_have_the_argument_when_asked()
    {
        var executor = await TestGateway.CreateExecutorAsync<PlainQuery>(
            _runner,
            configureSchema: b => b.AddAthenaEntity<Order>("rawOrders", "orders", o => o.Arguments |= AthenaArguments.Sampling));

        foreach (var query in new[]
        {
            "{ rawOrders(sample: 5, sampleMethod: SYSTEM) { id } }",
            "{ rawOrdersPage(sample: 5, sampleMethod: SYSTEM) { items { id } } }",
            "{ rawOrdersConnection(sample: 5, sampleMethod: SYSTEM) { nodes { id } } }"
        })
        {
            _runner.Statements.Clear();

            var json = (await executor.ExecuteAsync(query)).ToJson();

            Assert.False(json.Contains("errors"), json);
            Assert.Contains("TABLESAMPLE SYSTEM (5)", _runner.Sql);
        }
    }

    // ---- the statement

    [Theory]
    // Without the argument the method is the one it always was.
    [InlineData("open(sample: 10) { id }", "BERNOULLI (10)")]
    [InlineData("open(sample: 10, sampleMethod: BERNOULLI) { id }", "BERNOULLI (10)")]
    [InlineData("open(sample: 10, sampleMethod: SYSTEM) { id }", "SYSTEM (10)")]
    [InlineData("open(sample: 12.5, sampleMethod: SYSTEM) { id }", "SYSTEM (12.5)")]
    [InlineData("open(sample: 100, sampleMethod: SYSTEM) { id }", "SYSTEM (100)")]
    [InlineData("sampleOnly(sample: 10) { id }", "BERNOULLI (10)")]
    public async Task The_method_reaches_the_statement(string field, string clause)
    {
        var json = await ExecuteAsync($"{{ {field} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "orders" TABLESAMPLE {clause} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_method_goes_after_the_snapshot_like_the_sample_does()
    {
        var json = await ExecuteAsync("{ history(asOfVersion: 7, sample: 10, sampleMethod: SYSTEM) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" FOR VERSION AS OF 7 TABLESAMPLE SYSTEM (10) LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_field_without_the_arguments_in_the_query_reads_the_table_whole()
    {
        var json = await ExecuteAsync("{ open { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task An_explicit_null_is_the_same_as_no_method()
    {
        var json = await ExecuteAsync("{ open(sample: 10, sampleMethod: null) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" TABLESAMPLE BERNOULLI (10) LIMIT 100""", _runner.Sql);

        json = await ExecuteAsync("{ open(sampleMethod: null) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_method_without_a_sample_is_refused_before_a_query_runs()
    {
        var json = await ExecuteAsync("{ open(sampleMethod: SYSTEM) { id } }");

        Assert.Contains("`sampleMethod` chooses how `sample` reads the table: there is no sample without `sample`.", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_sample_is_checked_like_before_with_a_method()
    {
        var json = await ExecuteAsync("{ bounded(sample: 50, sampleMethod: SYSTEM) { id } }");

        Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, json);
        Assert.Contains("`sample` has to be at most 10 percent.", json);
        Assert.Empty(_runner.Statements);

        json = await ExecuteAsync("{ open(sample: 0, sampleMethod: SYSTEM) { id } }");

        Assert.Contains("`sample` has to be within (0, 100] percent.", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the default method of the server

    [Theory]
    [InlineData("systemByDefault(sample: 10) { id }", "SYSTEM (10)")]
    [InlineData("systemByDefault(sample: 10, sampleMethod: SYSTEM) { id }", "SYSTEM (10)")]
    // The client replaces the default.
    [InlineData("systemByDefault(sample: 10, sampleMethod: BERNOULLI) { id }", "BERNOULLI (10)")]
    // A field that has `sample` and no `sampleMethod` samples the way the server decided.
    [InlineData("systemWithoutArgument(sample: 10) { id }", "SYSTEM (10)")]
    public async Task The_default_method_applies_when_the_client_does_not_choose(string field, string clause)
    {
        var json = await ExecuteAsync($"{{ {field} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "orders" TABLESAMPLE {clause} LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData("defaultPercent { id }", "BERNOULLI (5)")]
    [InlineData("defaultPercent(sample: 8) { id }", "BERNOULLI (8)")]
    // The method of the client works on the percentage of the server.
    [InlineData("defaultPercent(sampleMethod: SYSTEM) { id }", "SYSTEM (5)")]
    [InlineData("defaultPercent(sample: 8, sampleMethod: SYSTEM) { id }", "SYSTEM (8)")]
    [InlineData("defaultPercentAndMethod { id }", "SYSTEM (5)")]
    [InlineData("defaultPercentAndMethod(sampleMethod: BERNOULLI) { id }", "BERNOULLI (5)")]
    public async Task The_default_sample_takes_the_method_too(string field, string clause)
    {
        var json = await ExecuteAsync($"{{ {field} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "orders" TABLESAMPLE {clause} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_server_fixes_the_percentage_and_the_client_chooses_the_method()
    {
        var json = await ExecuteAsync("{ fixedPercent(sampleMethod: SYSTEM) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" TABLESAMPLE SYSTEM (5) LIMIT 100""", _runner.Sql);

        json = await ExecuteAsync("{ fixedPercent(sample: 20) { id } }");

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Contains("The argument `sample` is not allowed here.", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_default_method_is_not_checked_against_the_methods_the_client_may_choose()
    {
        var json = await ExecuteAsync("{ dissonant(sample: 10) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" TABLESAMPLE SYSTEM (10) LIMIT 100""", _runner.Sql);

        json = await ExecuteAsync("{ dissonant(sample: 10, sampleMethod: SYSTEM) { id } }");

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- what the server allows

    [Theory]
    [InlineData("closed(sample: 5, sampleMethod: SYSTEM) { id }")]
    // Even the method that is the default: the argument itself is what is not allowed.
    [InlineData("closed(sample: 5, sampleMethod: BERNOULLI) { id }")]
    [InlineData("noMethods(sample: 5, sampleMethod: SYSTEM) { id }")]
    public async Task A_method_the_server_switched_off_is_refused(string field)
    {
        var json = await ExecuteAsync($"{{ {field} }}");

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Contains("The argument `sampleMethod` is not allowed here.", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_sample_still_works_where_the_method_is_switched_off()
    {
        var json = await ExecuteAsync("{ closed(sample: 5) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" TABLESAMPLE BERNOULLI (5) LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData("bernoulliOnly(sample: 5, sampleMethod: SYSTEM) { id }", "`sampleMethod: SYSTEM` is not allowed here. Allowed: BERNOULLI.")]
    [InlineData("systemOnly(sample: 5, sampleMethod: BERNOULLI) { id }", "`sampleMethod: BERNOULLI` is not allowed here. Allowed: SYSTEM.")]
    public async Task A_method_outside_the_allowed_set_is_refused(string field, string message)
    {
        var json = await ExecuteAsync($"{{ {field} }}");

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Contains(message, json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("bernoulliOnly(sample: 5, sampleMethod: BERNOULLI) { id }", "BERNOULLI (5)")]
    [InlineData("systemOnly(sample: 5, sampleMethod: SYSTEM) { id }", "SYSTEM (5)")]
    // Without a choice the default is used; it does not have to be in the set.
    [InlineData("bernoulliOnly(sample: 5) { id }", "BERNOULLI (5)")]
    public async Task A_method_inside_the_allowed_set_is_accepted(string field, string clause)
    {
        var json = await ExecuteAsync($"{{ {field} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "orders" TABLESAMPLE {clause} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_server_is_not_bound_by_its_own_policy()
    {
        var json = await ExecuteAsync("{ sampledByServer(sample: 5, sampleMethod: BERNOULLI) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" TABLESAMPLE SYSTEM (50) LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_method_refused_by_the_policy_does_not_run_the_server_s_sample_either()
    {
        var json = await ExecuteAsync("{ sampledByServer(sample: 5, sampleMethod: SYSTEM) { id } }");

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- variables

    [Theory]
    [InlineData("SYSTEM", "SYSTEM (10)")]
    [InlineData("BERNOULLI", "BERNOULLI (10)")]
    public async Task The_method_can_be_a_variable(string method, string clause)
    {
        var json = await ExecuteWithVariablesAsync(
            "query($m: AthenaSampleMethod, $p: Float) { open(sample: $p, sampleMethod: $m) { id } }",
            new Dictionary<string, object?> { ["m"] = method, ["p"] = 10.0 });

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "orders" TABLESAMPLE {clause} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_variable_does_not_get_round_the_allowed_set()
    {
        var json = await ExecuteWithVariablesAsync(
            "query($m: AthenaSampleMethod) { bernoulliOnly(sample: 5, sampleMethod: $m) { id } }",
            new Dictionary<string, object?> { ["m"] = "SYSTEM" });

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Contains("`sampleMethod: SYSTEM` is not allowed here. Allowed: BERNOULLI.", json);
        Assert.Empty(_runner.Statements);

        json = await ExecuteWithVariablesAsync(
            "query($m: AthenaSampleMethod) { closed(sample: 5, sampleMethod: $m) { id } }",
            new Dictionary<string, object?> { ["m"] = "BERNOULLI" });

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_variable_that_is_not_sent_means_no_choice()
    {
        var json = await ExecuteWithVariablesAsync(
            "query($m: AthenaSampleMethod) { systemByDefault(sample: 10, sampleMethod: $m) { id } }",
            []);

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "orders" TABLESAMPLE SYSTEM (10) LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_variable_with_a_value_that_is_no_method_does_not_reach_the_query()
    {
        var json = await ExecuteWithVariablesAsync(
            "query($m: AthenaSampleMethod) { open(sample: 5, sampleMethod: $m) { id } }",
            new Dictionary<string, object?> { ["m"] = "ROW" });

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the layers

    [Fact]
    public async Task The_permission_is_decided_by_the_layers_of_API_20()
    {
        // global: off
        var json = await ExecuteAsync("{ open(sample: 5, sampleMethod: SYSTEM) { id } }", o => o.Arguments.AllowSampleMethod = false);
        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);

        // the entity allows it again
        json = await ExecuteAsync("{ open(sample: 5, sampleMethod: SYSTEM) { id } }", o =>
        {
            o.Arguments.AllowSampleMethod = false;
            o.Entities["Order"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowSampleMethod = true } };
        });
        Assert.DoesNotContain("errors", json);

        // the field takes it away once more
        json = await ExecuteAsync("{ open(sample: 5, sampleMethod: SYSTEM) { id } }", o =>
        {
            o.Entities["Order"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowSampleMethod = true } };
            o.Fields["Query.open"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowSampleMethod = false } };
        });
        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);

        // the attribute of the field allows what the global options switched off
        json = await ExecuteAsync("{ reopened(sample: 5, sampleMethod: SYSTEM) { id } }", o => o.Arguments.AllowSampleMethod = false);
        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task The_allowed_set_is_decided_by_the_layers_and_a_narrower_layer_lifts_it()
    {
        const string query = "{ open(sample: 5, sampleMethod: SYSTEM) { id } }";

        var json = await ExecuteAsync(query, o => o.Arguments.AllowedSampleMethods = AthenaSampleMethods.Bernoulli);
        Assert.Contains("Allowed: BERNOULLI.", json);

        json = await ExecuteAsync(query, o =>
        {
            o.Arguments.AllowedSampleMethods = AthenaSampleMethods.Bernoulli;
            o.Entities["Order"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowedSampleMethods = AthenaSampleMethods.All } };
        });
        Assert.DoesNotContain("errors", json);

        json = await ExecuteAsync(query, o =>
        {
            o.Entities["Order"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowedSampleMethods = AthenaSampleMethods.System } };
            o.Fields["Query.open"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowedSampleMethods = AthenaSampleMethods.Bernoulli } };
        });
        Assert.Contains("Allowed: BERNOULLI.", json);
    }

    [Fact]
    public async Task The_default_method_is_decided_by_the_layers_and_a_narrower_layer_replaces_it()
    {
        const string query = "{ open(sample: 5) { id } }";

        await ExecuteAsync(query, o => o.Arguments.DefaultSampleMethod = AthenaSampleMethod.System);
        Assert.Contains("TABLESAMPLE SYSTEM (5)", _runner.Sql);

        await ExecuteAsync(query, o =>
        {
            o.Arguments.DefaultSampleMethod = AthenaSampleMethod.System;
            o.Entities["Order"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { DefaultSampleMethod = AthenaSampleMethod.Bernoulli } };
        });
        Assert.Contains("TABLESAMPLE BERNOULLI (5)", _runner.Sql);

        await ExecuteAsync(query, o =>
        {
            o.Entities["Order"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { DefaultSampleMethod = AthenaSampleMethod.Bernoulli } };
            o.Fields["Query.open"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { DefaultSampleMethod = AthenaSampleMethod.System } };
        });
        Assert.Contains("TABLESAMPLE SYSTEM (5)", _runner.Sql);
    }

    [Fact]
    public async Task A_layer_does_not_leak_into_the_other_fields()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            o => o.Fields["Query.open"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowSampleMethod = false, DefaultSampleMethod = AthenaSampleMethod.System } });

        for (var i = 0; i < 2; i++)
        {
            _runner.Statements.Clear();

            Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, (await executor.ExecuteAsync("{ open(sample: 5, sampleMethod: SYSTEM) { id } }")).ToJson());

            Assert.DoesNotContain("errors", (await executor.ExecuteAsync("{ history(sample: 5, sampleMethod: SYSTEM) { id } }")).ToJson());
            Assert.Contains("TABLESAMPLE SYSTEM (5)", _runner.Sql);

            Assert.DoesNotContain("errors", (await executor.ExecuteAsync("{ sampleOnly(sample: 5) { id } }")).ToJson());
            Assert.Contains("TABLESAMPLE BERNOULLI (5)", _runner.Sql);
        }
    }

    [Fact]
    public async Task The_policy_is_read_from_the_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Athena:Arguments:AllowedSampleMethods"] = "System",
                ["Athena:Fields:Query.history:Arguments:AllowedSampleMethods"] = "Bernoulli",
                ["Athena:Fields:Query.history:Arguments:DefaultSampleMethod"] = "System",
                ["Athena:Fields:Query.closed:Arguments:AllowSampleMethod"] = "false"
            })
            .Build();

        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        services.Configure<AthenaOptions>(configuration.GetSection("Athena"));

        var executor = await TestGateway.BuildAsync(services.AddAthenaGateway().AddGraphQLServer().AddQueryType<Query>().AddAthenaFiltering());

        // global: System only
        Assert.Contains("Allowed: SYSTEM.", (await executor.ExecuteAsync("{ open(sample: 5, sampleMethod: BERNOULLI) { id } }")).ToJson());
        Assert.DoesNotContain("errors", (await executor.ExecuteAsync("{ open(sample: 5, sampleMethod: SYSTEM) { id } }")).ToJson());

        // the field of the configuration: Bernoulli only, System by default
        Assert.Contains("Allowed: BERNOULLI.", (await executor.ExecuteAsync("{ history(sample: 5, sampleMethod: SYSTEM) { id } }")).ToJson());
        await executor.ExecuteAsync("{ history(sample: 5) { id } }");
        Assert.Contains("TABLESAMPLE SYSTEM (5)", _runner.Sql);

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, (await executor.ExecuteAsync("{ closed(sample: 5, sampleMethod: SYSTEM) { id } }")).ToJson());
    }

    // TEN-04: the layer of the user is the last word of the server.
    [Fact]
    public async Task The_server_can_decide_the_method_per_user()
    {
        var principal = "free";
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaPrincipal(_ => principal)
            .AddAthenaUserSettings(c => c.Principal == "free"
                ? new AthenaUserSettings
                {
                    Query = { Arguments = { AllowedSampleMethods = AthenaSampleMethods.Bernoulli, DefaultSampleMethod = AthenaSampleMethod.Bernoulli } }
                }
                : null)
            .AddAthenaGateway(o => o.Arguments.DefaultSampleMethod = AthenaSampleMethod.System)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering());

        Assert.Contains("Allowed: BERNOULLI.", (await executor.ExecuteAsync("{ open(sample: 5, sampleMethod: SYSTEM) { id } }")).ToJson());

        await executor.ExecuteAsync("{ open(sample: 5) { id } }");
        Assert.Contains("TABLESAMPLE BERNOULLI (5)", _runner.Sql);

        principal = "paid";

        Assert.DoesNotContain("errors", (await executor.ExecuteAsync("{ open(sample: 5, sampleMethod: SYSTEM) { id } }")).ToJson());

        await executor.ExecuteAsync("{ open(sample: 5) { id } }");
        Assert.Contains("TABLESAMPLE SYSTEM (5)", _runner.Sql);
    }

    [Fact]
    public async Task The_policy_can_be_set_in_code_at_startup()
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .ConfigureAthenaField("Query.open", s =>
            {
                s.Arguments.AllowedSampleMethods = AthenaSampleMethods.System;
                s.Arguments.DefaultSampleMethod = AthenaSampleMethod.System;
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering());

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, (await executor.ExecuteAsync("{ open(sample: 5, sampleMethod: BERNOULLI) { id } }")).ToJson());

        await executor.ExecuteAsync("{ open(sample: 5) { id } }");
        Assert.Contains("TABLESAMPLE SYSTEM (5)", _runner.Sql);
    }

    [Fact]
    public void The_attribute_holds_the_policy()
    {
        var attribute = new AthenaSettingsAttribute
        {
            AllowSampleMethod = false,
            AllowedSampleMethods = AthenaSampleMethods.System,
            DefaultSampleMethod = AthenaSampleMethod.System
        };

        Assert.False(attribute.Settings.Arguments.AllowSampleMethod);
        Assert.Equal(AthenaSampleMethods.System, attribute.Settings.Arguments.AllowedSampleMethods);
        Assert.Equal(AthenaSampleMethod.System, attribute.Settings.Arguments.DefaultSampleMethod);

        // A value that is not set is not the default of its type: it comes from the layer before.
        var untouched = new AthenaSettingsAttribute();

        Assert.Null(untouched.Settings.Arguments.AllowSampleMethod);
        Assert.Null(untouched.Settings.Arguments.AllowedSampleMethods);
        Assert.Null(untouched.Settings.Arguments.DefaultSampleMethod);
    }

    // ---- mistakes of the server

    [Fact]
    public async Task A_set_with_a_method_that_does_not_exist_is_a_mistake_of_the_server()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            o => o.Fields["Query.open"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowedSampleMethods = (AthenaSampleMethods)8 } });

        var result = await executor.ExecuteAsync("{ open(sample: 5) { id } }");
        var exception = Assert.IsType<Microsoft.Extensions.Options.OptionsValidationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains("AllowedSampleMethods names methods that do not exist: 8", exception.Message);
        Assert.Contains("Fields[\"Query.open\"].Arguments", exception.Message);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_default_that_is_no_method_is_a_mistake_of_the_server()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner, o => o.Arguments.DefaultSampleMethod = (AthenaSampleMethod)7);

        var result = await executor.ExecuteAsync("{ open(sample: 5) { id } }");
        var exception = Assert.IsType<Microsoft.Extensions.Options.OptionsValidationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains("DefaultSampleMethod is not a method of sampling: 7", exception.Message);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("lateAllow")]
    [InlineData("lateSet")]
    [InlineData("lateDefault")]
    public async Task The_policy_cannot_be_changed_after_the_arguments_were_read(string field)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        var result = await executor.ExecuteAsync($"{{ {field}(sample: 5) {{ id }} }}");
        var exception = Assert.IsType<InvalidOperationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains("Set it in [AthenaSettings]", exception.Message);
        Assert.Empty(_runner.Statements);
    }

    // ---- the partitions and the cost

    [Fact]
    public async Task A_sample_does_not_stand_for_a_filter_on_the_partitions()
    {
        foreach (var method in new[] { "BERNOULLI", "SYSTEM" })
        {
            var json = await ExecuteAsync($"{{ events(sample: 10, sampleMethod: {method}) {{ id }} }}");

            Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
            Assert.Empty(_runner.Statements);
        }
    }

    [Fact]
    public async Task A_sample_of_a_partition_is_read_with_the_filter_on_it()
    {
        var json = await ExecuteAsync("""{ events(where: { region: { eq: "eu" } }, sample: 10, sampleMethod: SYSTEM) { id } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "events" TABLESAMPLE SYSTEM (10) WHERE "region" = 'eu' LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_scan_estimate_of_the_budget_does_not_shrink_with_the_sample()
    {
        await ExecuteAsync("{ estimated { id } }");
        var whole = _runner.LastStatement!.ScanEstimate;

        await ExecuteAsync("{ estimated(sample: 10, sampleMethod: SYSTEM) { id } }");
        var sampled = _runner.LastStatement!.ScanEstimate;

        Assert.Equal(4096L, whole);
        Assert.Equal(whole, sampled);
    }

    // ---- the audit

    [Fact]
    public async Task A_refused_method_is_recorded_in_the_audit()
    {
        var recorder = new AuditTests.Recorder();
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            o => o.Arguments.AllowSampleMethod = false,
            b => b.Services.AddAthenaAudit(recorder.WriteAsync));

        var json = (await executor.ExecuteAsync("{ open(sample: 5, sampleMethod: SYSTEM) { id } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);

        var entry = recorder.Single();

        Assert.Equal(AthenaErrorCodes.ArgumentNotAllowed, entry.ErrorCode);
        Assert.Equal("Query.open", entry.Field);
    }

    // ---- relations

    [Fact]
    public async Task A_relation_can_choose_the_method_for_its_batch_query()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"")
                ? new AthenaResultSet(["id"], [["A"], ["B"]])
                : new AthenaResultSet(["species", "zone"], [["lion", "A"]])
        };

        var json = await TestGateway.ExecuteAsync<ZoneQuery>("{ zones { id logs(sample: 50, sampleMethod: SYSTEM) { species } } }", runner);

        Assert.DoesNotContain("errors", json);
        Assert.Contains(
            """SELECT "species", "zone" FROM "logs" TABLESAMPLE SYSTEM (50) WHERE "zone" IN ('A', 'B') LIMIT 1001""",
            runner.Statements);
    }

    // ---- helpers

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        _runner.Statements.Clear();

        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner, configure);

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    private async Task<string> ExecuteWithVariablesAsync(string query, Dictionary<string, object?> variables)
    {
        _runner.Statements.Clear();

        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        return (await executor.ExecuteAsync(OperationRequestBuilder.New().SetDocument(query).SetVariableValues(variables).Build())).ToJson();
    }

    private async Task<string> SdlAsync()
        => (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString();

    // The arguments of a field in the printed schema: `name(` up to `): Type`.
    private static string Arguments(string sdl, string field)
    {
        var match = Regex.Match(sdl, $@"(?s)\n  {field}(\((?<arguments>.*?)\))?: ");

        Assert.True(match.Success, $"The field {field} is not in the schema.");

        return match.Groups["arguments"].Value;
    }

    public class Query
    {
        [UseAthenaArguments(AthenaArguments.Sampling)]
        public IExecutable<Order> GetOpen(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.TimeTravel | AthenaArguments.Sampling)]
        public IExecutable<Order> GetHistory(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sample)]
        public IExecutable<Order> GetSampleOnly(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments]
        public IExecutable<Order> GetPlain(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(MaxSample = 10)]
        public IExecutable<Order> GetBounded(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(DefaultSampleMethod = AthenaSampleMethod.System)]
        public IExecutable<Order> GetSystemByDefault(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sample)]
        [AthenaSettings(DefaultSampleMethod = AthenaSampleMethod.System)]
        public IExecutable<Order> GetSystemWithoutArgument(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(DefaultSample = 5)]
        public IExecutable<Order> GetDefaultPercent(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(DefaultSample = 5, DefaultSampleMethod = AthenaSampleMethod.System)]
        public IExecutable<Order> GetDefaultPercentAndMethod(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(AllowSample = false, DefaultSample = 5)]
        public IExecutable<Order> GetFixedPercent(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(AllowedSampleMethods = AthenaSampleMethods.Bernoulli, DefaultSampleMethod = AthenaSampleMethod.System)]
        public IExecutable<Order> GetDissonant(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(AllowSampleMethod = false)]
        public IExecutable<Order> GetClosed(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(AllowSampleMethod = true)]
        public IExecutable<Order> GetReopened(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(AllowedSampleMethods = AthenaSampleMethods.None)]
        public IExecutable<Order> GetNoMethods(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(AllowedSampleMethods = AthenaSampleMethods.Bernoulli)]
        public IExecutable<Order> GetBernoulliOnly(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(AllowedSampleMethods = AthenaSampleMethods.System)]
        public IExecutable<Order> GetSystemOnly(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(AllowedSampleMethods = AthenaSampleMethods.Bernoulli)]
        public IExecutable<Order> GetSampledByServer(IResolverContext context)
            => context.AthenaQuery<Order>("orders").Sample(50, AthenaSampleMethod.System);

        [UseAthenaArguments(AthenaArguments.Sampling)]
        public IExecutable<Order> GetLateAllow(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithSettings(s => s.Arguments.AllowSampleMethod = false);

        [UseAthenaArguments(AthenaArguments.Sampling)]
        public IExecutable<Order> GetLateSet(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithSettings(s => s.Arguments.AllowedSampleMethods = AthenaSampleMethods.System);

        [UseAthenaArguments(AthenaArguments.Sampling)]
        public IExecutable<Order> GetLateDefault(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithSettings(s => s.Arguments.DefaultSampleMethod = AthenaSampleMethod.System);

        [UseFiltering]
        [UseAthenaArguments(AthenaArguments.Sampling)]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseAthenaArguments(AthenaArguments.Sampling)]
        [AthenaSettings(ScanEstimate = 4096)]
        public IExecutable<Order> GetEstimated(IResolverContext context) => context.AthenaQuery<Order>("orders");
    }

    [GraphQLName("Query")]
    public class PlainQuery
    {
        [UseAthenaArguments]
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");
    }

    public class LonelyMethodQuery
    {
        [UseAthenaArguments(AthenaArguments.SampleMethod)]
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");
    }

    public class ZoneQuery
    {
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public string? Customer { get; set; }
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Required = true)]
        public string Region { get; set; } = string.Empty;
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        [UseAthenaArguments(AthenaArguments.Sampling)]
        public List<Log> Logs { get; set; } = [];
    }

    public class Log
    {
        public string? Species { get; set; }

        public string? Zone { get; set; }
    }
}

using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// FLT-23: an operator the server does not want to offer: out of the schema, or refused where it is not wanted.
public class FilterOperatorSwitchTests
{
    private readonly FakeRunner _runner = new();

    private const string Matches = """{ events(where: { kind: { matches: "a.*" } }) { id } }""";
    private const string Contains = """{ events(where: { kind: { contains: "a" } }) { id } }""";

    // ---- out of the schema

    [Fact]
    public async Task An_operator_that_is_switched_off_for_the_schema_is_not_in_it()
    {
        var executor = await CreateExecutorAsync(disabled: ["matches", "icontains"]);
        var sdl = executor.Schema.ToString();
        var strings = sdl[sdl.IndexOf("input StringOperationFilterInput", StringComparison.Ordinal)..];
        strings = strings[..strings.IndexOf('}')];

        Assert.DoesNotContain("matches:", strings);
        Assert.DoesNotContain("icontains:", strings);
        Assert.Contains("contains:", strings);
        Assert.Contains("ieq:", strings);
    }

    [Fact]
    public async Task A_client_cannot_use_an_operator_that_the_schema_does_not_have()
    {
        var executor = await CreateExecutorAsync(disabled: ["matches"]);

        var json = (await executor.ExecuteAsync(Matches)).ToJson();

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_operators_of_the_other_types_go_too()
    {
        var sdl = (await CreateExecutorAsync(disabled: ["inLast", "year", "hasKey"])).Schema.ToString();

        Assert.DoesNotContain("inLast", sdl);
        Assert.DoesNotContain("year:", sdl);
        Assert.DoesNotContain("hasKey", sdl);
    }

    [Fact]
    public async Task The_other_operators_still_work()
    {
        var executor = await CreateExecutorAsync(disabled: ["matches"]);

        var json = (await executor.ExecuteAsync(Contains)).ToJson();

        Assert.DoesNotContain("errors", json);
    }

    // ---- refused by the policy

    [Fact]
    public async Task An_operator_that_is_switched_off_in_the_options_is_refused()
    {
        var json = await ExecuteAsync(Matches, o => o.FilterOperators["matches"] = false);

        Assert.Contains(AthenaErrorCodes.FilterOperatorDisabled, json);
        Assert.Contains("`matches`", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_others_are_not_touched()
    {
        var json = await ExecuteAsync(Contains, o => o.FilterOperators["matches"] = false);

        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task An_entity_may_switch_an_operator_off()
    {
        Action<AthenaOptions> configure = o => o.Entities["Event"] = new AthenaSettings { FilterOperators = { ["matches"] = false } };

        Assert.Contains(AthenaErrorCodes.FilterOperatorDisabled, await ExecuteAsync(Matches, configure));
        Assert.DoesNotContain("errors", await ExecuteAsync("""{ others(where: { kind: { matches: "a.*" } }) { id } }""", configure));
    }

    [Fact]
    public async Task A_field_may_switch_it_on_again()
    {
        var json = await ExecuteAsync(
            """{ reports(where: { kind: { matches: "a.*" } }) { id } }""",
            o =>
            {
                o.FilterOperators["matches"] = false;
                o.Fields["Query.reports"] = new AthenaSettings { FilterOperators = { ["matches"] = true } };
            });

        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task The_attribute_switches_operators_off_on_a_field()
    {
        var json = await ExecuteAsync("""{ restricted(where: { kind: { matches: "a.*" } }) { id } }""");

        Assert.Contains(AthenaErrorCodes.FilterOperatorDisabled, json);
        Assert.DoesNotContain("errors", await ExecuteAsync("""{ restricted(where: { kind: { contains: "a" } }) { id } }"""));
    }

    [Fact]
    public async Task The_user_layer_may_switch_operators_off_for_some_users()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaPrincipal(_ => "free")
            .AddAthenaUserSettings(c => c.Principal == "free" ? new AthenaUserSettings { Query = { FilterOperators = { ["matches"] = false } } } : null);

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());

        Assert.Contains(AthenaErrorCodes.FilterOperatorDisabled, (await executor.ExecuteAsync(Matches)).ToJson());
    }

    // ---- where an operator hides

    [Theory]
    [InlineData("""{ events(where: { kind: { eq: "a" }, or: [{ kind: { matches: "x" } }] }) { id } }""", "matches")]
    [InlineData("""{ events(where: { tags: { some: { matches: "x" } } }) { id } }""", "matches")]
    [InlineData("""{ events(where: { tags: { some: { eq: "x" } } }) { id } }""", "some")]
    [InlineData("""{ events(where: { tags: { any: true } }) { id } }""", "any")]
    [InlineData("""{ events(where: { kind: { eq: "a" }, or: [{ kind: { eq: "b" } }] }) { id } }""", "or")]
    [InlineData("""{ events(where: { kind: { eq: "a" }, and: [{ kind: { neq: "b" } }] }) { id } }""", "and")]
    [InlineData("""{ events(where: { attrs: { hasKey: "k" } }) { id } }""", "hasKey")]
    [InlineData("""{ events(where: { attrs: { some: { key: { eq: "k" } } } }) { id } }""", "some")]
    [InlineData("""{ events { id tags(where: { eq: "x" }) } }""", "eq")]
    public async Task An_operator_is_found_wherever_it_is_used(string query, string name)
    {
        var json = await ExecuteAsync(query, o => o.FilterOperators[name] = false);

        Assert.Contains(AthenaErrorCodes.FilterOperatorDisabled, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the options and the check

    [Fact]
    public void A_name_the_schema_does_not_have_is_a_finding_of_the_check()
    {
        var findings = CheckAsync(o => o.FilterOperators["mathces"] = false).GetAwaiter().GetResult();

        Assert.Contains(findings, f => f.Contains("mathces") && f.Contains("FilterOperators"));
    }

    [Fact]
    public void A_name_the_schema_has_is_no_finding()
    {
        var findings = CheckAsync(o => o.FilterOperators["matches"] = false).GetAwaiter().GetResult();

        Assert.DoesNotContain(findings, f => f.Contains("FilterOperators"));
    }

    [Fact]
    public void An_empty_name_stops_the_start_of_the_host()
    {
        var options = new AthenaOptions { FilterOperators = { [" "] = false } };

        var result = new AthenaOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("FilterOperators", string.Join(' ', result.Failures!));
    }

    [Fact]
    public void Every_operator_is_on_unless_the_server_says_otherwise()
        => Assert.Empty(new AthenaOptions().FilterOperators);

    // ---- support

    private Task<IRequestExecutor> CreateExecutorAsync(Action<AthenaOptions>? configure = null, IEnumerable<string>? disabled = null, bool check = false)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering(disabledOperators: disabled)
            .AddSorting();

        return TestGateway.BuildAsync(builder);
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
        => (await (await CreateExecutorAsync(configure)).ExecuteAsync(query)).ToJson();

    private async Task<IReadOnlyList<string>> CheckAsync(Action<AthenaOptions> configure)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure(o);
            });
        services.AddGraphQLServer().AddQueryType<Query>().AddAthenaFiltering().AddSorting();

        var provider = services.BuildServiceProvider();
        var executor = await provider.GetRequiredService<IRequestExecutorProvider>().GetExecutorAsync();

        return new AthenaSettingsChecker(provider.GetRequiredService<IOptions<AthenaOptions>>()).Check(executor.Schema);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        public IExecutable<Other> GetOthers(IResolverContext context) => context.AthenaQuery<Other>("others");

        [UseFiltering]
        public IExecutable<Other> GetReports(IResolverContext context) => context.AthenaQuery<Other>("reports");

        [UseFiltering]
        [AthenaSettings(DisabledFilterOperators = ["matches"])]
        public IExecutable<Other> GetRestricted(IResolverContext context) => context.AthenaQuery<Other>("restricted");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        [UseAthenaArrayArguments]
        public List<string>? Tags { get; set; }

        public Dictionary<string, string>? Attrs { get; set; }
    }

    public class Other
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }
}

using System.Reflection;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// FLT-13: like, nlike, ilike and nilike: the client writes % and _ itself, and takes them literally with a backslash.
// In the queries below a GraphQL string "50\\%" is the text 50\% (the escape of GraphQL comes first, then the one of LIKE).
// A backtick in the expected SQL stands for a double quote.
public class LikeOperatorTests
{
    private readonly FakeRunner _runner = new();

    // ---- the translation

    [Theory]
    [InlineData("""kind: { like: "a%" }""", """`kind` LIKE 'a%' ESCAPE '\'""")]
    [InlineData("""kind: { nlike: "a%" }""", """`kind` NOT LIKE 'a%' ESCAPE '\'""")]
    [InlineData("""kind: { ilike: "A%" }""", """lower(`kind`) LIKE lower('A%') ESCAPE '\'""")]
    [InlineData("""kind: { nilike: "A%" }""", """lower(`kind`) NOT LIKE lower('A%') ESCAPE '\'""")]
    // The wildcards of the client stay wildcards.
    [InlineData("""kind: { like: "a_c%d" }""", """`kind` LIKE 'a_c%d' ESCAPE '\'""")]
    [InlineData("""kind: { like: "%a%b%" }""", """`kind` LIKE '%a%b%' ESCAPE '\'""")]
    [InlineData("""kind: { like: "" }""", """`kind` LIKE '' ESCAPE '\'""")]
    // The escape character takes the next character literally.
    [InlineData("""kind: { like: "50\\%%" }""", """`kind` LIKE '50\%%' ESCAPE '\'""")]
    [InlineData("""kind: { like: "a\\_c" }""", """`kind` LIKE 'a\_c' ESCAPE '\'""")]
    [InlineData("""kind: { like: "a\\\\b" }""", """`kind` LIKE 'a\\b' ESCAPE '\'""")]
    [InlineData("""kind: { nilike: "\\_A%" }""", """lower(`kind`) NOT LIKE lower('\_A%') ESCAPE '\'""")]
    // A quote is doubled like in every other literal.
    [InlineData("""kind: { like: "it's%" }""", """`kind` LIKE 'it''s%' ESCAPE '\'""")]
    [InlineData("""kind: { like: "x' OR 1=1 --" }""", """`kind` LIKE 'x'' OR 1=1 --' ESCAPE '\'""")]
    // Inside of and / or, arrays and maps.
    [InlineData(
        """or: [{ kind: { like: "a%" } }, { kind: { nlike: "b%" } }]""",
        """(`kind` LIKE 'a%' ESCAPE '\' OR `kind` NOT LIKE 'b%' ESCAPE '\')""")]
    [InlineData("""kind: { like: "a%", nilike: "%B" }""", """`kind` LIKE 'a%' ESCAPE '\' AND lower(`kind`) NOT LIKE lower('%B') ESCAPE '\'""")]
    [InlineData("""tags: { some: { like: "v%" } }""", """any_match(`tags`, x -> x LIKE 'v%' ESCAPE '\')""")]
    [InlineData("""tags: { none: { ilike: "V_" } }""", """none_match(`tags`, x -> lower(x) LIKE lower('V_') ESCAPE '\')""")]
    [InlineData(
        """attrs: { some: { key: { eq: "color" }, value: { like: "r%" } } }""",
        """any_match(map_entries(`attrs`), x -> x[1] = 'color' AND x[2] LIKE 'r%' ESCAPE '\')""")]
    public async Task The_pattern_of_the_client_goes_into_like(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ events(where: {{ {where} }}) {{ id }} }}");

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal($"""SELECT "id" FROM "events" WHERE {expected.Replace('`', '"')} LIMIT 100""", _runner.Sql);
    }

    // The value of a variable is the text of the pattern itself: the JSON { "p": "50\\%%" } reads as 50\%%.
    [Theory]
    [InlineData("like", """`kind` LIKE '50\%%' ESCAPE '\'""")]
    [InlineData("nilike", """lower(`kind`) NOT LIKE lower('50\%%') ESCAPE '\'""")]
    public async Task The_pattern_may_come_in_a_variable(string name, string expected)
    {
        var executor = await CreateExecutorAsync();
        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument($"query ($p: String) {{ events(where: {{ kind: {{ {name}: $p }} }}) {{ id }} }}")
                .SetVariableValues(new Dictionary<string, object?> { ["p"] = """50\%%""" })
                .Build());

        Assert.False(result.ToJson().Contains("\"errors\""), result.ToJson());
        Assert.Equal($"""SELECT "id" FROM "events" WHERE {expected.Replace('`', '"')} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_char_column_is_compared_without_its_padding()
    {
        await ExecuteAsync("""{ places(where: { code: { like: "a%" }, name: { ilike: "B_", nilike: "Z%" }, origin: { country: { nlike: "U%" } } }) { id } }""");

        Assert.Equal(
            """
            SELECT "id" FROM "places" WHERE rtrim("code") LIKE 'a%' ESCAPE '\' AND lower(rtrim("name")) LIKE lower('B_') ESCAPE '\' AND lower(rtrim("name")) NOT LIKE lower('Z%') ESCAPE '\' AND rtrim("origin"."country") NOT LIKE 'U%' ESCAPE '\' LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    // NegationMatchesNull (FLT-07) is about neq and nin: the negations of a pattern keep the rows without a value out, like ncontains.
    [Fact]
    public async Task The_switch_that_makes_neq_null_safe_does_not_touch_the_negations_of_a_pattern()
    {
        await ExecuteAsync("""{ events(where: { kind: { nlike: "a%", nilike: "B%", neq: "x" } }) { id } }""", o => o.NegationMatchesNull = true);

        Assert.Equal(
            """
            SELECT "id" FROM "events" WHERE "kind" NOT LIKE 'a%' ESCAPE '\' AND lower("kind") NOT LIKE lower('B%') ESCAPE '\' AND ("kind" IS NULL OR "kind" <> 'x') LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task The_pattern_is_an_execution_parameter_when_the_server_uses_them()
    {
        var json = await ExecuteAsync(
            """{ events(where: { kind: { like: "50\\%_" }, tags: { some: { ilike: "x'y%" } } }) { id } }""",
            o => o.UseExecutionParameters = true);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            """SELECT "id" FROM "events" WHERE "kind" LIKE ? ESCAPE '\' AND any_match("tags", x -> lower(x) LIKE lower(?) ESCAPE '\') LIMIT 100""",
            _runner.Sql);
        Assert.Equal(["'50\\%_'", "'x''y%'"], _runner.Parameters);
    }

    // ---- a pattern that the engine would refuse

    [Theory]
    [InlineData("like", """abc\\""")]
    [InlineData("nlike", """\\""")]
    [InlineData("ilike", """a\\bc""")]
    [InlineData("nilike", """100\\%\\""")]
    [InlineData("like", """a\\'b""")]
    public async Task An_escape_character_that_escapes_nothing_is_refused_before_a_statement_is_sent(string name, string pattern)
    {
        var json = await ExecuteAsync($$"""{ events(where: { kind: { {{name}}: "{{pattern}}" } }) { id } }""");

        Assert.Contains($"The pattern of `{name}` has the escape character", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_message_says_where_the_escape_character_is_and_how_to_write_the_ones_that_work()
    {
        var message = await ErrorAsync("""{ events(where: { kind: { like: "ab\\c" } }) { id } }""");

        Assert.Contains("at position 3", message);
        Assert.Contains("write `\\\\` for a backslash, `\\%` for a percent sign and `\\_` for an underscore", message);
    }

    [Fact]
    public async Task An_escape_character_inside_of_an_array_is_refused_too()
    {
        var json = await ExecuteAsync("""{ events(where: { tags: { some: { like: "a\\" } } }) { id } }""");

        Assert.Contains("escape character", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("like")]
    [InlineData("nlike")]
    [InlineData("ilike")]
    [InlineData("nilike")]
    public async Task Null_is_no_pattern(string name)
    {
        var json = await ExecuteAsync($$"""{ events(where: { kind: { {{name}}: null } }) { id } }""");

        Assert.Contains($"The operator `{name}` does not accept null.", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the schema

    [Fact]
    public async Task The_operators_are_on_the_filter_of_text_and_nowhere_else()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();
        var strings = Block(sdl, "input StringOperationFilterInput");

        foreach (var name in new[] { "like", "nlike", "ilike", "nilike" })
        {
            Assert.True(HasField(strings, name), name);
        }

        Assert.DoesNotContain("like", Block(sdl, "input IntOperationFilterInput"));
        Assert.DoesNotContain("like", Block(sdl, "input DateTimeOperationFilterInput"));
    }

    [Theory]
    [InlineData("like")]
    [InlineData("nlike")]
    [InlineData("ilike")]
    [InlineData("nilike")]
    public async Task The_description_says_how_to_write_a_wildcard_and_how_to_take_it_literally(string name)
    {
        var type = (await CreateExecutorAsync()).Schema.Types.GetType<InputObjectType>("StringOperationFilterInput");
        var description = type.Fields[name].Description;

        Assert.NotNull(description);
        Assert.Contains("`%`", description);
        Assert.Contains("`_`", description);
        Assert.Contains("`\\%`", description);
        Assert.Contains("`\\\\`", description);
    }

    [Fact]
    public void The_ids_of_the_operations_are_unique()
    {
        var ids = typeof(AthenaFilterOperations)
            .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(f => f is { IsLiteral: true } && f.FieldType == typeof(int))
            .Select(f => (f.Name, Id: (int)f.GetRawConstantValue()!))
            .ToList();

        Assert.Equal(ids.Count, ids.Select(i => i.Id).Distinct().Count());
        Assert.Contains(ids, i => i.Name == nameof(AthenaFilterOperations.Like));
    }

    // ---- the server

    [Theory]
    [InlineData("like")]
    [InlineData("nlike")]
    [InlineData("ilike")]
    [InlineData("nilike")]
    public async Task An_operator_that_the_server_removed_is_not_in_the_schema(string name)
    {
        var executor = await CreateExecutorAsync(disabled: [name]);
        var strings = Block(executor.Schema.ToString(), "input StringOperationFilterInput");

        Assert.False(HasField(strings, name), name);
        Assert.Equal(3, new[] { "like", "nlike", "ilike", "nilike" }.Count(other => HasField(strings, other)));

        var json = (await executor.ExecuteAsync($$"""{ events(where: { kind: { {{name}}: "a%" } }) { id } }""")).ToJson();

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("like")]
    [InlineData("nlike")]
    [InlineData("ilike")]
    [InlineData("nilike")]
    public async Task An_operator_that_the_policy_switched_off_is_refused_and_the_others_work(string name)
    {
        var json = await ExecuteAsync(
            $$"""{ events(where: { kind: { {{name}}: "a%" } }) { id } }""",
            o => o.FilterOperators[name] = false);

        Assert.Contains(AthenaErrorCodes.FilterOperatorDisabled, json);
        Assert.Contains($"`{name}`", json);
        Assert.Empty(_runner.Statements);

        var other = name == "like" ? "nlike" : "like";

        Assert.False((await ExecuteAsync($$"""{ events(where: { kind: { {{other}}: "a%" } }) { id } }""", o => o.FilterOperators[name] = false)).Contains("\"errors\""));
    }

    [Fact]
    public async Task An_entity_and_a_field_may_switch_the_operator_off_and_a_narrower_layer_on_again()
    {
        Action<AthenaOptions> entity = o => o.Entities["Event"] = new AthenaSettings { FilterOperators = { ["like"] = false } };

        Assert.Contains(AthenaErrorCodes.FilterOperatorDisabled, await ExecuteAsync("""{ events(where: { kind: { like: "a%" } }) { id } }""", entity));
        Assert.DoesNotContain("errors", await ExecuteAsync("""{ others(where: { kind: { like: "a%" } }) { id } }""", entity));

        Assert.Contains(AthenaErrorCodes.FilterOperatorDisabled, await ExecuteAsync("""{ restricted(where: { kind: { ilike: "a%" } }) { id } }"""));
        Assert.DoesNotContain("errors", await ExecuteAsync("""{ restricted(where: { kind: { like: "a%" } }) { id } }"""));

        Assert.DoesNotContain(
            "errors",
            await ExecuteAsync(
                """{ events(where: { kind: { like: "a%" } }) { id } }""",
                o =>
                {
                    o.FilterOperators["like"] = false;
                    o.Entities["Event"] = new AthenaSettings { FilterOperators = { ["like"] = true } };
                }));
    }

    [Fact]
    public async Task The_policy_is_found_inside_of_an_array()
    {
        var json = await ExecuteAsync(
            """{ events(where: { tags: { some: { like: "a%" } } }) { id } }""",
            o => o.FilterOperators["like"] = false);

        Assert.Contains(AthenaErrorCodes.FilterOperatorDisabled, json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("like", "123456789")]
    [InlineData("nlike", "123456789")]
    [InlineData("ilike", "123456789")]
    [InlineData("nilike", "123456789")]
    // The length is the one of the pattern the client wrote, the escape characters count.
    [InlineData("like", """1\\%\\%\\%\\%""")]
    public async Task A_pattern_longer_than_the_limit_is_refused(string name, string pattern)
    {
        var json = await ExecuteAsync(
            $$"""{ events(where: { kind: { {{name}}: "{{pattern}}" } }) { id } }""",
            o => o.FilterLimits.MaxPatternLength = 8);

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
        Assert.Contains($"The value of `{name}` is", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_pattern_as_long_as_the_limit_goes_through_and_a_field_may_lift_the_limit()
    {
        Assert.DoesNotContain("errors", await ExecuteAsync("""{ events(where: { kind: { like: "12345678" } }) { id } }""", o => o.FilterLimits.MaxPatternLength = 8));
        Assert.DoesNotContain(
            "errors",
            await ExecuteAsync(
                """{ events(where: { kind: { like: "123456789" } }) { id } }""",
                o =>
                {
                    o.FilterLimits.MaxPatternLength = 8;
                    o.Fields["Query.events"] = new AthenaSettings { MaxFilterPatternLength = AthenaSettings.Unlimited };
                }));
    }

    [Fact]
    public async Task The_default_limit_stops_a_pattern_of_hundreds_of_characters()
    {
        var json = await ExecuteAsync($$"""{ events(where: { kind: { like: "{{new string('a', 257)}}" } }) { id } }""");

        Assert.Contains("The value of `like` is 257 characters long, at most 256 are allowed.", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the partition check

    [Theory]
    [InlineData("""like: "e%" """)]
    [InlineData("""like: "eu_%" """)]
    [InlineData("""like: "e%u%" """)]
    // The first character is a percent sign that the client wants.
    [InlineData("""like: "\\%e%" """)]
    public async Task A_pattern_that_starts_with_a_character_narrows_the_partition_like_startsWith(string condition)
    {
        var json = await ExecuteAsync($"{{ sales(where: {{ region: {{ {condition} }} }}) {{ id }} }}");

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Single(_runner.Statements);
    }

    [Theory]
    [InlineData("""like: "%e" """)]
    [InlineData("""like: "_e%" """)]
    [InlineData("""like: "%" """)]
    [InlineData("""like: "" """)]
    // Only the plain operator is counted, like startsWith and not like istartsWith.
    [InlineData("""nlike: "e%" """)]
    [InlineData("""ilike: "e%" """)]
    [InlineData("""nilike: "e%" """)]
    public async Task Another_pattern_does_not_narrow_the_partition(string condition)
    {
        var json = await ExecuteAsync($"{{ sales(where: {{ region: {{ {condition} }} }}) {{ id }} }}");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_pattern_inside_of_or_does_not_narrow_the_partition()
    {
        var json = await ExecuteAsync("""{ sales(where: { or: [{ region: { like: "e%" } }, { id: { eq: "x" } }] }) { id } }""");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
    }

    // COST-19: what every branch of or restricts counts for the whole query, a pattern with a fixed start is one of the restrictions.
    [Fact]
    public async Task A_pattern_in_every_branch_of_or_narrows_the_partition()
    {
        var json = await ExecuteAsync("""{ sales(where: { or: [{ region: { like: "e%" } }, { region: { eq: "us" } }] }) { id } }""");

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task A_pattern_that_narrows_nothing_in_one_branch_of_or_leaves_the_partition_open()
    {
        var json = await ExecuteAsync("""{ sales(where: { or: [{ region: { like: "e%" } }, { region: { like: "%u" } }] }) { id } }""");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_pattern_is_no_equality_and_no_bounded_range()
    {
        var json = await ExecuteAsync("""{ devices(where: { deviceId: { like: "d%" } }) { id } }""");

        Assert.Contains("The partition column deviceid has to be compared with `eq` or `in`, a range is not enough.", json);

        json = await ExecuteAsync("""{ ranges(where: { day: { like: "2024-01%" } }) { id } }""");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_pattern_on_a_column_that_is_not_a_partition_runs_without_a_check_for_it()
    {
        var json = await ExecuteAsync("""{ sales(where: { region: { eq: "eu" }, id: { like: "%x%" } }) { id } }""");

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal("""SELECT "id" FROM "sales" WHERE "region" = 'eu' AND "id" LIKE '%x%' ESCAPE '\' LIMIT 100""", _runner.Sql);
    }

    // ---- support

    // A field of an input type is on a line of its own: `like` is not the end of `nlike`.
    private static bool HasField(string block, string name)
        => System.Text.RegularExpressions.Regex.IsMatch(block, $@"^\s*{name}: String", System.Text.RegularExpressions.RegexOptions.Multiline);

    private static string Block(string sdl, string header)
    {
        var block = sdl[sdl.IndexOf(header, StringComparison.Ordinal)..];

        return block[..block.IndexOf("\n}", StringComparison.Ordinal)];
    }

    private Task<IRequestExecutor> CreateExecutorAsync(Action<AthenaOptions>? configure = null, IEnumerable<string>? disabled = null)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering(disabledOperators: disabled)
            .AddSorting();

        return TestGateway.BuildAsync(builder);
    }

    // The text of the first error as the client reads it, not as it is written into JSON.
    private async Task<string> ErrorAsync(string query)
    {
        _runner.Statements.Clear();

        var result = (await (await CreateExecutorAsync()).ExecuteAsync(query)).ExpectOperationResult();

        return Assert.Single(result.Errors!).Message;
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        _runner.Statements.Clear();

        return (await (await CreateExecutorAsync(configure)).ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        public IExecutable<Other> GetOthers(IResolverContext context) => context.AthenaQuery<Other>("others");

        [UseFiltering]
        [AthenaSettings(DisabledFilterOperators = ["ilike"])]
        public IExecutable<Other> GetRestricted(IResolverContext context) => context.AthenaQuery<Other>("restricted");

        [UseFiltering]
        public IExecutable<Place> GetPlaces(IResolverContext context) => context.AthenaQuery<Place>("places");

        [UseFiltering]
        public IExecutable<Sale> GetSales(IResolverContext context) => context.AthenaQuery<Sale>("sales");

        [UseFiltering]
        public IExecutable<Device> GetDevices(IResolverContext context) => context.AthenaQuery<Device>("devices");

        [UseFiltering]
        public IExecutable<Ranged> GetRanges(IResolverContext context) => context.AthenaQuery<Ranged>("ranges");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        public List<string>? Tags { get; set; }

        public Dictionary<string, string>? Attrs { get; set; }

        public int? Qty { get; set; }

        public DateTime? At { get; set; }
    }

    public class Other
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }

    public class Place
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn(FixedLength = true)]
        public string? Code { get; set; }

        [AthenaColumn(FixedLength = true)]
        public string? Name { get; set; }

        public Origin? Origin { get; set; }
    }

    public class Origin
    {
        [AthenaColumn(FixedLength = true)]
        public string? Country { get; set; }
    }

    public class Sale
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Required = true)]
        public string? Region { get; set; }
    }

    public class Device
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Equality = true)]
        public string? DeviceId { get; set; }
    }

    public class Ranged
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(BoundedRange = true)]
        public string? Day { get; set; }
    }
}

using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// FLT-09: parts of a date or a moment, without a computed column.
public class DatePartFilterTests
{
    private readonly FakeRunner _runner = new();

    [Theory]
    [InlineData("""day: { year: [2024] }""", """year("day") IN (2024)""")]
    [InlineData("""day: { year: [2023, 2024] }""", """year("day") IN (2023, 2024)""")]
    [InlineData("""day: { year: 2024 }""", """year("day") IN (2024)""")]
    [InlineData("""day: { quarter: [1, 2] }""", """quarter("day") IN (1, 2)""")]
    [InlineData("""day: { month: [12] }""", """month("day") IN (12)""")]
    [InlineData("""day: { dayOfMonth: [1, 15] }""", """day("day") IN (1, 15)""")]
    [InlineData("""day: { dayOfWeek: [6, 7] }""", """day_of_week("day") IN (6, 7)""")]
    [InlineData("""seen: { hour: [9, 10] }""", """hour("seen") IN (9, 10)""")]
    [InlineData("""created: { month: [3], hour: [0] }""", """month("created") IN (3) AND hour("created") IN (0)""")]
    public async Task A_part_of_the_date_is_compared_with_a_list(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ events(where: {{ {where} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "events" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData(
        """day: { sameMonthAs: "2024-03-15" }""",
        """date_trunc('month', "day") = date_trunc('month', DATE '2024-03-15')""")]
    [InlineData(
        """day: { sameYearAs: "2024-03-15" }""",
        """date_trunc('year', "day") = date_trunc('year', DATE '2024-03-15')""")]
    [InlineData(
        """day: { sameQuarterAs: "2024-03-15" }""",
        """date_trunc('quarter', "day") = date_trunc('quarter', DATE '2024-03-15')""")]
    [InlineData(
        """day: { sameWeekAs: "2024-03-15" }""",
        """date_trunc('week', "day") = date_trunc('week', DATE '2024-03-15')""")]
    [InlineData(
        """seen: { sameDayAs: "2024-03-15T10:30:00Z" }""",
        """date_trunc('day', "seen") = date_trunc('day', TIMESTAMP '2024-03-15 10:30:00 UTC')""")]
    [InlineData(
        """created: { sameHourAs: "2024-03-15T10:30:00Z" }""",
        """date_trunc('hour', "created") = date_trunc('hour', TIMESTAMP '2024-03-15 10:30:00')""")]
    public async Task A_moment_in_the_same_period_as_a_given_one(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ events(where: {{ {where} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "events" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_parts_go_with_the_other_conditions_and_with_or()
    {
        var json = await ExecuteAsync(
            """{ events(where: { or: [{ day: { month: [1] } }, { id: { eq: "e-1" }, seen: { dayOfWeek: [1] } }] }) { id } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Contains("""(month("day") IN (1) OR ("id" = 'e-1' AND day_of_week("seen") IN (1)))""", _runner.Sql);
    }

    [Fact]
    public async Task The_elements_of_an_array_of_dates_are_compared_too()
    {
        var json = await ExecuteAsync("{ events(where: { days: { some: { dayOfWeek: [7] } } }) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Contains("""any_match("days", x -> day_of_week(x) IN (7))""", _runner.Sql);
    }

    // ---- what the client may ask for

    [Theory]
    [InlineData("""day: { month: [13] }""", "month")]
    [InlineData("""day: { month: [0] }""", "month")]
    [InlineData("""day: { quarter: [5] }""", "quarter")]
    [InlineData("""day: { dayOfMonth: [32] }""", "dayOfMonth")]
    [InlineData("""day: { dayOfWeek: [8] }""", "dayOfWeek")]
    [InlineData("""seen: { hour: [24] }""", "hour")]
    [InlineData("""seen: { hour: [-1] }""", "hour")]
    [InlineData("""day: { year: [0] }""", "year")]
    [InlineData("""day: { year: [10000] }""", "year")]
    public async Task A_value_outside_of_the_range_of_the_part_is_refused(string where, string part)
    {
        var json = await ExecuteAsync($"{{ events(where: {{ {where} }}) {{ id }} }}");

        Assert.Contains("errors", json);
        Assert.Contains($"`{part}`", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("""day: { hour: [1] }""", "A date has no hour")]
    [InlineData("""day: { sameHourAs: "2024-03-15" }""", "A date has no hour")]
    [InlineData("""day: { year: null }""", "does not accept null")]
    [InlineData("""day: { month: [null] }""", "")]
    [InlineData("""day: { sameMonthAs: null }""", "does not accept null")]
    public async Task What_makes_no_sense_for_the_type_or_is_null_is_refused(string where, string message)
    {
        var json = await ExecuteAsync($"{{ events(where: {{ {where} }}) {{ id }} }}");

        Assert.Contains("errors", json);
        Assert.Contains(message, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task An_empty_list_matches_nothing()
    {
        await ExecuteAsync("{ events(where: { day: { month: [] } }) { id } }");

        Assert.Contains("""WHERE false""", _runner.Sql);
    }

    // ---- limits and the partition policy

    [Fact]
    public async Task The_size_of_the_list_counts_against_the_limits()
    {
        var json = await ExecuteAsync(
            "{ events(where: { day: { month: [1, 2, 3] } }) { id } }",
            o => o.FilterLimits.MaxListSize = 2);

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
    }

    [Fact]
    public async Task A_part_of_a_date_does_not_narrow_a_partition()
    {
        var json = await ExecuteAsync(
            "{ logs(where: { day: { year: [2024] } }) { id } }",
            o => o.RequirePartitionFilter = true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
    }

    // ---- the schema

    [Fact]
    public async Task Only_the_filters_of_dates_and_times_have_the_operators()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();

        Assert.Contains("year: [Int!]", sdl);
        Assert.Contains("dayOfWeek: [Int!]", sdl);
        Assert.Contains("sameMonthAs:", sdl);

        var strings = sdl[sdl.IndexOf("input StringOperationFilterInput", StringComparison.Ordinal)..];
        strings = strings[..strings.IndexOf('}')];

        Assert.DoesNotContain("year", strings);
        Assert.DoesNotContain("sameMonthAs", strings);
    }

    [Fact]
    public async Task Without_AddAthenaFiltering_there_are_no_such_operators()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        Assert.DoesNotContain("dayOfWeek", executor.Schema.ToString());
    }

    // ---- support

    private Task<IRequestExecutor> CreateExecutorAsync(Action<AthenaOptions>? configure = null)
        => TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering()
            .AddSorting());

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
        => (await (await CreateExecutorAsync(configure)).ExecuteAsync(query)).ToJson();

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public DateOnly? Day { get; set; }

        public DateTimeOffset? Seen { get; set; }

        public DateTime? Created { get; set; }

        public List<DateOnly>? Days { get; set; }
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public DateOnly? Day { get; set; }
    }
}

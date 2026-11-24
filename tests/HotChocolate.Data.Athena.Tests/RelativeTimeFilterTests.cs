using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// FLT-08: bounds of time that the engine computes: "the last 7 days".
public class RelativeTimeFilterTests
{
    private readonly FakeRunner _runner = new();

    [Theory]
    [InlineData(
        """day: { inLast: { days: 7 } }""",
        """("day" >= current_date - INTERVAL '7' DAY AND "day" <= current_date)""")]
    [InlineData(
        """day: { inNext: { days: 3 } }""",
        """("day" >= current_date AND "day" <= current_date + INTERVAL '3' DAY)""")]
    [InlineData(
        """day: { inLast: { years: 1, months: 2, days: 3 } }""",
        """("day" >= current_date - INTERVAL '1' YEAR - INTERVAL '2' MONTH - INTERVAL '3' DAY AND "day" <= current_date)""")]
    [InlineData(
        """seen: { inLast: { hours: 2 } }""",
        """("seen" >= current_timestamp - INTERVAL '2' HOUR AND "seen" <= current_timestamp)""")]
    [InlineData(
        """seen: { inNext: { days: 1, minutes: 30, seconds: 5 } }""",
        """("seen" >= current_timestamp AND "seen" <= current_timestamp + INTERVAL '1' DAY + INTERVAL '30' MINUTE + INTERVAL '5' SECOND)""")]
    [InlineData(
        """created: { inLast: { days: 1 } }""",
        """("created" >= localtimestamp - INTERVAL '1' DAY AND "created" <= localtimestamp)""")]
    public async Task A_relative_bound_is_computed_by_the_engine(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ events(where: {{ {where} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "events" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_condition_goes_with_the_others_and_with_or()
    {
        var json = await ExecuteAsync(
            """{ events(where: { or: [{ day: { inLast: { days: 1 } } }, { id: { eq: "e-1" }, seen: { inNext: { hours: 1 } } }] }) { id } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Contains(
            """(("day" >= current_date - INTERVAL '1' DAY AND "day" <= current_date) OR ("id" = 'e-1' AND ("seen" >= current_timestamp AND "seen" <= current_timestamp + INTERVAL '1' HOUR)))""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_elements_of_an_array_of_dates_are_compared_too()
    {
        var json = await ExecuteAsync("{ events(where: { days: { some: { inLast: { days: 5 } } } }) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Contains("""any_match("days", x -> (x >= current_date - INTERVAL '5' DAY AND x <= current_date))""", _runner.Sql);
    }

    // ---- the result is as old as its query

    [Fact]
    public async Task A_result_that_depends_on_the_clock_is_neither_cached_nor_reused()
    {
        var executor = await CreateExecutorAsync(o =>
        {
            o.CacheDuration = TimeSpan.FromMinutes(5);
            o.ResultReuseMaxAge = TimeSpan.FromMinutes(10);
        });

        await executor.ExecuteAsync("{ events(where: { day: { inLast: { days: 7 } } }) { id } }");

        Assert.Equal(TimeSpan.Zero, _runner.LastStatement!.CacheDuration);
        Assert.Equal(TimeSpan.Zero, _runner.LastStatement!.ResultReuseMaxAge);
    }

    // ---- what the client may ask for

    [Theory]
    [InlineData("""day: { inLast: { hours: 3 } }""", "A date has no time of day")]
    [InlineData("""day: { inNext: { minutes: 3 } }""", "A date has no time of day")]
    [InlineData("""day: { inLast: {} }""", "at least one")]
    [InlineData("""day: { inLast: { days: 0 } }""", "at least one")]
    [InlineData("""day: { inLast: { days: -1 } }""", "must not be negative")]
    [InlineData("""day: { inLast: { days: 1000000000 } }""", "at most")]
    [InlineData("""day: { inLast: null }""", "does not accept null")]
    public async Task A_span_that_does_not_make_sense_is_refused(string where, string message)
    {
        var json = await ExecuteAsync($"{{ events(where: {{ {where} }}) {{ id }} }}");

        Assert.Contains("errors", json);
        Assert.Contains(message, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_column_that_a_partition_stores_as_text_is_refused()
    {
        var json = await ExecuteAsync("{ stored(where: { day: { inLast: { days: 1 } } }) { id } }");

        Assert.Contains("errors", json);
        Assert.Contains("in another form", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the partition policy

    [Fact]
    public async Task A_relative_range_is_a_range_of_the_partition_with_both_ends()
    {
        var json = await ExecuteAsync(
            "{ logs(where: { day: { inLast: { days: 7 } } }) { id } }",
            o => o.RequirePartitionFilter = true);

        Assert.DoesNotContain("errors", json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task A_relative_range_that_is_wider_than_the_partition_allows_is_refused()
    {
        var json = await ExecuteAsync(
            "{ logs(where: { day: { inLast: { days: 90 } } }) { id } }",
            o => o.RequirePartitionFilter = true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Contains("must not be wider than 31", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_relative_range_in_one_month_counts_as_thirty_one_days_at_most()
    {
        var json = await ExecuteAsync(
            "{ logs(where: { day: { inLast: { months: 1 } } }) { id } }",
            o => o.RequirePartitionFilter = true);

        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task A_condition_on_a_column_that_is_no_partition_does_not_pass_the_check()
    {
        var json = await ExecuteAsync(
            "{ logs(where: { seen: { inLast: { days: 1 } } }) { id } }",
            o => o.RequirePartitionFilter = true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
    }

    // ---- limits and schema

    [Fact]
    public async Task A_relative_bound_is_one_condition_of_the_filter()
    {
        var json = await ExecuteAsync(
            """{ events(where: { day: { inLast: { days: 1 } }, id: { eq: "a" } }) { id } }""",
            o => o.FilterLimits.MaxPredicates = 1);

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
    }

    [Fact]
    public async Task Only_the_filters_of_dates_and_times_have_the_operators()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();

        Assert.Contains("inLast: RelativeTimeSpanInput", sdl);
        Assert.Contains("input RelativeTimeSpanInput", sdl);

        var strings = sdl[sdl.IndexOf("input StringOperationFilterInput", StringComparison.Ordinal)..];
        strings = strings[..strings.IndexOf('}')];

        Assert.DoesNotContain("inLast", strings);
    }

    [Fact]
    public async Task Without_AddAthenaFiltering_there_are_no_such_operators()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        Assert.DoesNotContain("inLast", executor.Schema.ToString());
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

        [UseFiltering]
        public IExecutable<Stored> GetStored(IResolverContext context) => context.AthenaQuery<Stored>("stored");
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

        [AthenaPartition(MaxRange = 31)]
        public DateOnly? Day { get; set; }

        public DateTimeOffset? Seen { get; set; }
    }

    public class Stored
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Format = "yyyyMMdd")]
        public DateOnly? Day { get; set; }
    }
}

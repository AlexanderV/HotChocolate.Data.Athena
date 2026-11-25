using System.Text.Json;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// TYPE-07
public class LocalDateTimeTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => new AthenaResultSet(
            ["id", "seen", "moment", "zoned"],
            [["e-1", "2024-01-15 10:30:00.123", "2024-01-15 10:30:00.123", "2024-01-15 10:30:00.123 +02:00"]])
    };

    // ---- the schema

    [Fact]
    public async Task A_date_time_is_a_local_date_time_and_a_moment_with_an_offset_stays_a_date_time()
    {
        var executor = await CreateAsync(local: true);

        var schema = executor.Schema.ToString();

        Assert.Contains("seen: LocalDateTime!", schema);
        Assert.Contains("zoned: LocalDateTime!", schema);
        Assert.Contains("moment: DateTime!", schema);
        Assert.Contains("seen: LocalDateTimeOperationFilterInput", schema);
        Assert.Contains("moment: DateTimeOperationFilterInput", schema);
        Assert.Contains("eq: LocalDateTime", schema[schema.IndexOf("input LocalDateTimeOperationFilterInput", StringComparison.Ordinal)..]);
        Assert.Contains("year", schema[schema.IndexOf("input LocalDateTimeOperationFilterInput", StringComparison.Ordinal)..]);
    }

    [Fact]
    public async Task Without_the_call_nothing_changes()
    {
        var executor = await CreateAsync(local: false);

        var schema = executor.Schema.ToString();

        Assert.Contains("seen: DateTime!", schema);
        Assert.DoesNotContain("LocalDateTime", schema);
    }

    // ---- reading

    [Fact]
    public async Task A_timestamp_without_a_zone_is_the_wall_clock_as_it_is()
    {
        var json = await ExecuteAsync("{ events { seen moment zoned } }");

        var events = JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("events");

        Assert.Equal("2024-01-15T10:30:00.123", events[0].GetProperty("seen").GetString());
        Assert.Equal("2024-01-15T10:30:00.123Z", events[0].GetProperty("moment").GetString());

        // A value with a zone is a moment: it is turned into UTC, as it always was.
        Assert.Equal("2024-01-15T08:30:00.123", events[0].GetProperty("zoned").GetString());
    }

    [Fact]
    public void The_kind_of_the_value_is_unspecified_when_asked_for_and_utc_otherwise()
    {
        var result = new AthenaResultSet(
            ["id", "seen", "zoned"],
            [["e-1", "2024-01-15 10:30:00.123", "2024-01-15 10:30:00.123 +02:00"]]);

        var local = AthenaRowMapper.Map<Event>(result, new AthenaOptions { LocalTimestamps = true }).Single();
        var utc = AthenaRowMapper.Map<Event>(result).Single();

        Assert.Equal(DateTimeKind.Unspecified, local.Seen.Kind);
        Assert.Equal(new DateTime(2024, 1, 15, 10, 30, 0, 123), local.Seen);
        Assert.Equal(DateTimeKind.Utc, local.Zoned.Kind);
        Assert.Equal(new DateTime(2024, 1, 15, 8, 30, 0, 123), local.Zoned);
        Assert.Equal(DateTimeKind.Utc, utc.Seen.Kind);
    }

    // ---- filters

    [Theory]
    [InlineData("""seen: { gt: "2024-01-15T10:30:00" }""", """`seen` > TIMESTAMP '2024-01-15 10:30:00'""")]
    [InlineData("""seen: { lte: "2024-01-15T10:30:00.5" }""", """`seen` <= TIMESTAMP '2024-01-15 10:30:00.5'""")]
    [InlineData("""seen: { in: ["2024-01-15T10:30", "2024-01-16T00:00:00"] }""", """`seen` IN (TIMESTAMP '2024-01-15 10:30:00', TIMESTAMP '2024-01-16 00:00:00')""")]
    [InlineData("""seen: { year: 2024 }""", """year("seen") IN (2024)""")]
    public async Task A_value_of_a_filter_is_the_wall_clock_too(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ events(where: {{ {where} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "events" WHERE {expected.Replace('`', '"')} LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData("2024-01-15T10:30:00Z")]
    [InlineData("2024-01-15T10:30:00+02:00")]
    [InlineData("2024-01-15")]
    [InlineData("noon")]
    public async Task A_value_with_a_zone_is_not_a_local_time(string value)
    {
        var json = await ExecuteAsync($$"""{ events(where: { seen: { eq: "{{value}}" } }) { id } }""");

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_filter_of_a_moment_with_an_offset_is_what_it_was()
    {
        await ExecuteAsync("""{ events(where: { moment: { gt: "2024-01-15T10:30:00+02:00" } }) { id } }""");

        Assert.Equal("""SELECT "id" FROM "events" WHERE "moment" > TIMESTAMP '2024-01-15 08:30:00 UTC' LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public void A_cursor_over_a_local_time_compares_the_wall_clock()
    {
        var item = new AthenaSortItem(AthenaEntityMap.For<Event>().FindByColumn("seen")!, Descending: false);

        Assert.Contains(
            "\"seen\" > TIMESTAMP '2024-01-15 10:30:00.123'",
            AthenaCursor.CreatePredicate([item], [new DateTime(2024, 1, 15, 10, 30, 0, 123, DateTimeKind.Unspecified)]));
    }

    // ---- the scalar

    [Fact]
    public void The_scalar_writes_the_wall_clock_without_a_zone_and_reads_it_back()
    {
        var type = new AthenaLocalDateTimeType();

        Assert.Equal(
            "2024-01-15T10:30:00",
            ((Language.StringValueNode)type.ValueToLiteral(new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc))).Value);
        Assert.Equal(
            "2024-01-15T10:30:00.1234567",
            ((Language.StringValueNode)type.ValueToLiteral(new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Local).AddTicks(1234567))).Value);
    }

    // ---- support

    private async Task<string> ExecuteAsync(string query)
        => (await (await CreateAsync(local: true)).ExecuteAsync(query)).ToJson();

    private async Task<IRequestExecutor> CreateAsync(bool local)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);

        var builder = services
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting();

        if (local)
        {
            builder.AddAthenaLocalDateTime();
        }

        return await TestGateway.BuildAsync(builder);
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public DateTime Seen { get; set; }

        public DateTimeOffset Moment { get; set; }

        public DateTime Zoned { get; set; }
    }
}

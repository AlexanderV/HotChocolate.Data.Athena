using System.Text.Json;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// TYPE-05
public class ValueConverterTests
{
    private const string Moment = "2023-11-14T22:13:20.000Z";

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["2"]])
            : new AthenaResultSet(
                ["id", "at", "active", "day", "due", "code"],
                [["e-1", "1700000000000", "Y", "2026-03-04", "04.03.2026", "abc"], ["e-2", null, "N", "2026-03-05", null, null]])
    };

    // ---- reading

    [Fact]
    public async Task A_value_is_read_through_the_converter_of_its_property()
    {
        var json = await ExecuteAsync("{ events { id at active day due code } }");

        var events = JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("events");

        Assert.Equal(Moment, events[0].GetProperty("at").GetDateTimeOffset().ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));
        Assert.True(events[0].GetProperty("active").GetBoolean());
        Assert.Equal("2026-03-04", events[0].GetProperty("day").GetString());
        Assert.Equal("2026-03-04", events[0].GetProperty("due").GetString());
        Assert.Equal("ABC", events[0].GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, events[1].GetProperty("at").ValueKind);
        Assert.False(events[1].GetProperty("active").GetBoolean());
        Assert.Equal(JsonValueKind.Null, events[1].GetProperty("due").ValueKind);
    }

    [Fact]
    public async Task An_enum_the_table_stores_in_its_own_way_is_read_through_a_converter()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "grade"], [["e-1", "h"], ["e-2", "l"], ["e-3", null]]) };

        var json = await ExecuteAsync("{ events { grade } }", runner);

        Assert.Contains("\"grade\": \"HIGH\"", json);
        Assert.Contains("\"grade\": \"LOW\"", json);
        Assert.Contains("\"grade\": null", json);
    }

    [Fact]
    public void The_converters_of_the_library_turn_values_both_ways()
    {
        var moment = DateTimeOffset.Parse("2023-11-14T22:13:20Z");

        Assert.Equal(1700000000000, new AthenaEpochMillisecondsConverter().ToStored(moment));
        Assert.Equal(moment, new AthenaEpochMillisecondsConverter().FromStored(1700000000000));
        Assert.Equal(1700000000, new AthenaEpochSecondsConverter().ToStored(moment));
        Assert.Equal(moment, new AthenaEpochSecondsConverter().FromStored(1700000000));
        Assert.Equal("Y", new AthenaYesNoConverter().ToStored(true));
        Assert.False(new AthenaYesNoConverter().FromStored("N"));
        Assert.Throws<FormatException>(() => new AthenaYesNoConverter().FromStored("?"));
        Assert.Equal("2026-03-04", new AthenaDateTextConverter().ToStored(new DateOnly(2026, 3, 4)));
        Assert.Equal(new DateOnly(2026, 3, 4), new DotDate().FromStored("04.03.2026"));
    }

    [Fact]
    public async Task A_value_the_converter_cannot_read_is_an_invalid_value()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "active"], [["e-1", "maybe"]]) };

        var json = await ExecuteAsync("{ events { id active } }", runner);

        Assert.Contains(AthenaErrorCodes.InvalidValue, json);
        Assert.DoesNotContain("maybe", json);
    }

    // ---- filters

    [Theory]
    [InlineData("""at: { eq: "2023-11-14T22:13:20Z" }""", """`at` = 1700000000000""")]
    [InlineData("""at: { neq: "2023-11-14T22:13:20Z" }""", """`at` <> 1700000000000""")]
    [InlineData("""at: { gt: "2023-11-14T22:13:20Z" }""", """`at` > 1700000000000""")]
    [InlineData("""at: { gte: "2023-11-14T22:13:20Z" }""", """`at` >= 1700000000000""")]
    [InlineData("""at: { lt: "2023-11-14T22:13:20Z" }""", """`at` < 1700000000000""")]
    [InlineData("""at: { lte: "2023-11-14T22:13:20Z" }""", """`at` <= 1700000000000""")]
    [InlineData("""at: { in: ["2023-11-14T22:13:20Z", "2023-11-14T22:13:21Z"] }""", """`at` IN (1700000000000, 1700000001000)""")]
    [InlineData("""at: { nin: ["2023-11-14T22:13:20Z"] }""", """`at` NOT IN (1700000000000)""")]
    [InlineData("""at: { eq: null }""", """`at` IS NULL""")]
    [InlineData("""active: { neqOrNull: true }""", """(`active` IS NULL OR `active` <> 'Y')""")]
    [InlineData("""at: { ninOrNull: ["2023-11-14T22:13:20Z"] }""", """(`at` IS NULL OR `at` NOT IN (1700000000000))""")]
    [InlineData("""active: { eq: true }""", """`active` = 'Y'""")]
    [InlineData("""active: { neq: true }""", """`active` <> 'Y'""")]
    [InlineData("""active: { eq: false }""", """`active` = 'N'""")]
    [InlineData("""day: { eq: "2026-03-04" }""", """`day` = '2026-03-04'""")]
    [InlineData("""day: { gt: "2026-03-04" }""", """`day` > '2026-03-04'""")]
    [InlineData("""day: { in: ["2026-03-04", "2026-03-05"] }""", """`day` IN ('2026-03-04', '2026-03-05')""")]
    [InlineData("""due: { lte: "2026-03-04" }""", """`due` <= '04.03.2026'""")]
    [InlineData("""code: { eq: "ABC" }""", """`code` = 'abc'""")]
    [InlineData("""grade: { eq: HIGH }""", """`grade` = 'h'""")]
    [InlineData("""grade: { in: [LOW, HIGH] }""", """`grade` IN ('l', 'h')""")]
    public async Task A_filter_compares_the_column_with_what_it_holds(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ events(where: {{ {where} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "events" WHERE {expected.Replace('`', '"')} LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData("""code: { contains: "a" }""", "contains")]
    [InlineData("""code: { startsWith: "a" }""", "startsWith")]
    [InlineData("""day: { year: 2026 }""", "year")]
    [InlineData("""at: { inLast: { days: 1 } }""", "inLast")]
    public async Task An_operator_that_works_on_the_form_of_the_value_is_refused(string where, string name)
    {
        var json = await ExecuteAsync($"{{ events(where: {{ {where} }}) {{ id }} }}");

        Assert.Contains($"`{name}` does not work on", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_sort_order_is_the_order_of_the_column()
    {
        await ExecuteAsync("{ events(order: [{ at: DESC }]) { id } }");

        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "at" DESC LIMIT 100""", _runner.Sql);
    }

    // ---- conditions of the server

    [Fact]
    public async Task A_condition_written_in_code_is_compared_with_what_the_column_holds()
    {
        await ExecuteAsync("{ recent { id } }");

        Assert.Equal(
            """SELECT "id" FROM "events" WHERE "active" = 'Y' AND "at" > 1700000000000 AND "day" <= '2026-03-04' LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task WhereEquals_and_WhereIn_turn_the_values_too()
    {
        await ExecuteAsync("{ exact { id } }");

        Assert.Equal(
            """SELECT "id" FROM "events" WHERE "day" = '2026-03-04' AND "at" IN (1700000000000, 1700000001000) LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public void A_pattern_in_a_condition_of_the_server_is_refused()
    {
        System.Linq.Expressions.Expression<Func<Event, bool>> condition = e => e.Code!.StartsWith("A");

        var ex = Assert.Throws<NotSupportedException>(() => AthenaPredicateTranslator.ToSql(condition, AthenaEntityMap.For<Event>()));

        Assert.Contains("has a converter", ex.Message);
    }

    // ---- cursors

    [Fact]
    public async Task A_cursor_over_a_converted_column_is_compared_with_what_the_column_holds()
    {
        var json = await ExecuteAsync("{ page(first: 1, order: [{ at: ASC }]) { nodes { id } pageInfo { endCursor } } }");

        var cursor = JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("page").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        await ExecuteAsync($$"""{ page(first: 1, after: "{{cursor}}", order: [{ at: ASC }]) { nodes { id } } }""");

        Assert.Contains("\"at\" > 1700000000000", _runner.Sql);
    }

    [Fact]
    public void A_converted_column_is_cast_to_the_type_it_holds()
    {
        Assert.Equal("""TRY_CAST("at" AS bigint) AS "at" """.TrimEnd(), AthenaEntityMap.For<Dirty>().FindByColumn("at")!.SelectSql);
    }

    // ---- what is refused

    [Fact]
    public void A_converter_of_another_type_than_the_property_is_refused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AthenaEntityMap.For<WrongType>());

        Assert.Contains("converts DateTimeOffset, but the property is String", ex.Message);
    }

    [Fact]
    public void A_partition_column_cannot_have_a_converter()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AthenaEntityMap.For<Partitioned>());

        Assert.Contains("partition column and has a converter", ex.Message);
    }

    [Fact]
    public void A_type_that_is_no_converter_is_refused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AthenaEntityMap.For<NotAConverter>());

        Assert.Contains("has to be a class derived from", ex.Message);
    }

    [Fact]
    public void A_converter_that_stores_a_complex_value_is_refused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AthenaEntityMap.For<Complex>());

        Assert.Contains("only a number, text, bool, date, moment or enum", ex.Message);
    }

    [Fact]
    public void A_field_of_a_row_cannot_have_a_converter()
    {
        var result = new AthenaResultSet(["id", "place"], [["a", """{"at":1700000000000}"""]]);

        var ex = Assert.ThrowsAny<Exception>(() => AthenaRowMapper.Map<Holder>(result));

        Assert.Contains("is a field of a row and has a converter", ex.ToString());
    }

    [Fact]
    public void A_key_of_a_relation_cannot_have_a_converter()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => new AthenaRelationAttribute("events", nameof(Event.Code), nameof(Event.Id)).RequirePlainKeys(typeof(Event), typeof(Event)));

        Assert.Contains("is a key of a relation", ex.Message);
    }

    [Fact]
    public void A_converted_column_is_not_aggregated_or_grouped()
    {
        Assert.DoesNotContain(AthenaAggregateSchema.Columns(typeof(Event)), c => c.Property.Name is nameof(Event.At) or nameof(Event.Active));

        var ex = Assert.Throws<InvalidOperationException>(
            () => new AthenaAggregateBuilder<Event, Stats>().Key(s => s.Day, e => e.Day));

        Assert.Contains("has a converter", ex.Message);
    }

    [Fact]
    public void The_column_holds_the_stored_type()
    {
        var map = AthenaEntityMap.For<Event>();

        Assert.Equal(typeof(long), map.FindByColumn("at")!.StoredType);
        Assert.Equal(AthenaColumnKind.Scalar, map.FindByColumn("at")!.Kind);
        Assert.Equal(typeof(string), map.FindByColumn("active")!.StoredType);
        Assert.Equal(typeof(string), map.FindByColumn("id")!.StoredType);
        Assert.Null(map.FindByColumn("id")!.Converter);
    }

    // ---- support

    private async Task<string> ExecuteAsync(string query, FakeRunner? runner = null)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner ?? _runner)
            .AddSingleton(new Recent(DateTimeOffset.Parse("2023-11-14T22:13:20Z")))
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Queries>()
            .AddAthenaFiltering()
            .AddSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    // The moment the conditions of the server are written with.
    public sealed record Recent(DateTimeOffset Since);

    public class Queries
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        public IExecutable<Event> GetRecent(IResolverContext context, [Service] Recent recent)
        {
            var since = recent.Since;

            return context.AthenaQuery<Event>("events").Where(e => e.Active && e.At > since && e.Day <= new DateOnly(2026, 3, 4));
        }

        public IExecutable<Event> GetExact(IResolverContext context, [Service] Recent recent)
            => context.AthenaQuery<Event>("events")
                .Where(e => e.Day, new DateOnly(2026, 3, 4))
                .WhereIn(e => e.At, new DateTimeOffset?[] { recent.Since, recent.Since.AddSeconds(1) });

        [UsePaging]
        [UseSorting]
        public Task<Connection<Event>> GetPage(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        [AthenaConverter(typeof(AthenaEpochMillisecondsConverter))]
        public DateTimeOffset? At { get; set; }

        [AthenaConverter(typeof(AthenaYesNoConverter))]
        public bool Active { get; set; }

        [AthenaConverter(typeof(AthenaDateTextConverter))]
        public DateOnly Day { get; set; }

        [AthenaConverter(typeof(DotDate))]
        public DateOnly? Due { get; set; }

        // The column holds lower case text.
        [AthenaConverter(typeof(UpperCase))]
        public string? Code { get; set; }

        // An enum that this table stores as text, whatever the enum itself says.
        [AthenaConverter(typeof(GradeText))]
        public Grade? Grade { get; set; }
    }

    public enum Grade
    {
        Low,
        High
    }

    public sealed class GradeText : AthenaValueConverter<Grade, string>
    {
        public override Grade FromStored(string stored) => stored == "h" ? Grade.High : Grade.Low;

        public override string ToStored(Grade model) => model == Grade.High ? "h" : "l";
    }

    public class Stats
    {
        public DateOnly Day { get; set; }
    }

    public sealed class DotDate : AthenaDateTextConverter
    {
        protected override string Format => "dd.MM.yyyy";
    }

    public sealed class UpperCase : AthenaValueConverter<string, string>
    {
        public override string FromStored(string stored) => stored.ToUpperInvariant();

        public override string ToStored(string model) => model.ToLowerInvariant();
    }

    public sealed class Holder
    {
        public string Id { get; set; } = string.Empty;

        public Place? Place { get; set; }
    }

    public sealed class Place
    {
        [AthenaConverter(typeof(AthenaEpochMillisecondsConverter))]
        public DateTimeOffset At { get; set; }
    }

    public sealed class Dirty
    {
        [AthenaColumn(TryCast = true)]
        [AthenaConverter(typeof(AthenaEpochMillisecondsConverter))]
        public DateTimeOffset? At { get; set; }
    }

    public sealed class WrongType
    {
        [AthenaConverter(typeof(AthenaEpochMillisecondsConverter))]
        public string? At { get; set; }
    }

    public sealed class Partitioned
    {
        [AthenaPartition]
        [AthenaConverter(typeof(AthenaEpochMillisecondsConverter))]
        public DateTimeOffset At { get; set; }
    }

    public sealed class NotAConverter
    {
        [AthenaConverter(typeof(string))]
        public string? At { get; set; }
    }

    public sealed class Complex
    {
        [AthenaConverter(typeof(ListConverter))]
        public List<string>? Tags { get; set; }
    }

    public sealed class ListConverter : AthenaValueConverter<List<string>, List<int>>
    {
        public override List<string> FromStored(List<int> stored) => [];

        public override List<int> ToStored(List<string> model) => [];
    }
}

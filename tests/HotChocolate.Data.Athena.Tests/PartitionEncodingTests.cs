using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// COST-08
public class PartitionEncodingTests
{
    private const string Dt = """CAST(parse_datetime("dt", 'yyyy/MM/dd') AS date)""";
    private const string Ymd = """date(format('%04d-%02d-%02d', "year", "month", "day"))""";

    private readonly FakeRunner _runner = new() { ResultSet = new AthenaResultSet(["id", "dt"], [["e-1", "2024-01-15"]]) };

    // ---- text in a format

    [Theory]
    [InlineData("""dt: { eq: "2024-01-15" }""", """ "dt" = '2024/01/15'""")]
    [InlineData("""dt: { neq: "2024-01-15" }""", """ NOT ("dt" = '2024/01/15')""")]
    [InlineData("""dt: { in: ["2024-01-15", "2024-01-16"] }""", """ ("dt" = '2024/01/15' OR "dt" = '2024/01/16')""")]
    [InlineData("""dt: { nin: ["2024-01-15", "2024-01-16"] }""", """ NOT ("dt" = '2024/01/15' OR "dt" = '2024/01/16')""")]
    [InlineData("""dt: { gte: "2024-01-01", lt: "2024-02-01" }""", """ "dt" >= '2024/01/01' AND "dt" < '2024/02/01'""")]
    [InlineData("""dt: { gt: "2024-01-01", lte: "2024-02-01" }""", """ "dt" > '2024/01/01' AND "dt" <= '2024/02/01'""")]
    public async Task A_formatted_partition_is_compared_as_text(string where, string predicate)
    {
        // The partition check is covered below: neq and nin are no partition filters.
        var json = await ExecuteAsync($"{{ formatted(where: {{ {where} }}) {{ id dt }} }}", o => o.RequirePartitionFilter = false);

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id", {Dt} AS "dt" FROM "formatted" WHERE{predicate} LIMIT 100""", _runner.Sql);
        Assert.Contains("\"dt\": \"2024-01-15\"", json);
    }

    // FLT-07: the stored form is compared, and a row without a date is there too.
    [Theory]
    [InlineData("""dt: { neq: "2024-01-15" }""", """ (({0}) IS NULL OR NOT ("dt" = '2024/01/15'))""")]
    [InlineData("""dt: { nin: ["2024-01-15", "2024-01-16"] }""", """ (({0}) IS NULL OR NOT ("dt" = '2024/01/15' OR "dt" = '2024/01/16'))""")]
    [InlineData("""dt: { neq: null }""", """ ({0}) IS NOT NULL""")]
    public async Task A_null_safe_negation_of_a_formatted_partition_is_compared_as_text(string where, string predicate)
    {
        var json = await ExecuteAsync($"{{ formatted(where: {{ {where} }}) {{ id }} }}", o =>
        {
            o.RequirePartitionFilter = false;
            o.NegationMatchesNull = true;
        });

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "formatted" WHERE{string.Format(predicate, Dt)} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_formatted_partition_is_sorted_and_paged_as_a_date()
    {
        await ExecuteAsync("""{ formatted(where: { dt: { eq: "2024-01-15" } }, order: [{ dt: DESC }]) { id } }""");

        Assert.Equal(
            $"""SELECT "id" FROM "formatted" WHERE "dt" = '2024/01/15' ORDER BY ({Dt}) DESC LIMIT 100""",
            _runner.Sql);
    }

    // In ORDER BY the name "dt" means the select item, which is the date already.
    [Fact]
    public async Task A_selected_partition_date_is_sorted_by_its_select_item()
    {
        await ExecuteAsync("""{ formatted(where: { dt: { eq: "2024-01-15" } }, order: [{ dt: DESC }]) { id dt } }""");
        Assert.EndsWith("""WHERE "dt" = '2024/01/15' ORDER BY "dt" DESC LIMIT 100""", _runner.Sql);

        await ExecuteAsync("""{ split(where: { date: { eq: "2024-01-15" } }, order: [{ date: ASC }]) { date } }""");
        Assert.EndsWith("""ORDER BY "date" ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_missing_value_is_tested_on_the_date()
    {
        var json = await ExecuteAsync("""{ formatted(where: { dt: { in: ["2024-01-15", null] } }) { id } }""", o => o.RequirePartitionFilter = false);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            $"""SELECT "id" FROM "formatted" WHERE (({Dt}) IN (DATE '2024-01-15') OR ({Dt}) IS NULL) LIMIT 100""",
            _runner.Sql);
    }

    // A format that does not sort like the dates: ranges are compared on the parsed date and prune nothing.
    [Fact]
    public async Task A_range_over_a_format_that_does_not_sort_is_no_partition_filter()
    {
        const string parsed = """CAST(parse_datetime("dt", 'dd.MM.yyyy') AS date)""";

        var json = await ExecuteAsync("""{ european(where: { dt: { gte: "2024-01-01", lt: "2024-02-01" } }) { id } }""");
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);

        json = await ExecuteAsync("""{ european(where: { dt: { gte: "2024-01-01" } }) { id } }""", o => o.RequirePartitionFilter = false);
        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "european" WHERE ({parsed}) >= DATE '2024-01-01' LIMIT 100""", _runner.Sql);

        // An equality is always compared as text.
        json = await ExecuteAsync("""{ european(where: { dt: { eq: "2024-01-15" } }) { id } }""");
        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "european" WHERE "dt" = '15.01.2024' LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_formatted_timestamp()
    {
        await ExecuteAsync("""{ hourly(where: { hour: { gte: "2024-01-15T10:00:00Z", lt: "2024-01-15T12:00:00Z" } }) { id hour } }""");

        Assert.Equal(
            """SELECT "id", CAST(parse_datetime("hour", 'yyyyMMddHH') AS timestamp) AS "hour" FROM "hourly" WHERE "hour" >= '2024011510' AND "hour" < '2024011512' LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Server_predicates_are_compared_in_the_stored_form()
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner).AddAthenaGateway().BuildServiceProvider();
        var factory = services.GetRequiredService<IAthenaQueryFactory>();

        await factory.Query<Formatted>("formatted").Where(e => e.Dt, new DateOnly(2024, 1, 15)).ToListAsync();
        Assert.EndsWith("""WHERE "dt" = '2024/01/15' LIMIT 100""", _runner.Sql);

        await factory.Query<Formatted>("formatted")
            .WhereIn(e => e.Dt, [new DateOnly(2024, 1, 15), new DateOnly(2024, 1, 16)])
            .ToListAsync();
        Assert.EndsWith("""WHERE ("dt" = '2024/01/15' OR "dt" = '2024/01/16') LIMIT 100""", _runner.Sql);

        await factory.Query<Split>("split").Where(e => e.Date, new DateOnly(2024, 1, 5)).ToListAsync();
        Assert.EndsWith("""WHERE ("year" = 2024 AND "month" = 1 AND "day" = 5) LIMIT 100""", _runner.Sql);
    }

    // ---- year, month and day

    [Theory]
    [InlineData("""date: { eq: "2024-01-05" }""", """("year" = 2024 AND "month" = 1 AND "day" = 5)""")]
    [InlineData("""date: { neq: "2024-01-05" }""", """NOT ("year" = 2024 AND "month" = 1 AND "day" = 5)""")]
    [InlineData(
        """date: { in: ["2024-01-05", "2024-02-06"] }""",
        """(("year" = 2024 AND "month" = 1 AND "day" = 5) OR ("year" = 2024 AND "month" = 2 AND "day" = 6))""")]
    [InlineData(
        """date: { gte: "2024-01-05" }""",
        """("year" > 2024 OR ("year" = 2024 AND ("month" > 1 OR ("month" = 1 AND "day" >= 5))))""")]
    [InlineData(
        """date: { gt: "2024-01-05" }""",
        """("year" > 2024 OR ("year" = 2024 AND ("month" > 1 OR ("month" = 1 AND "day" > 5))))""")]
    [InlineData(
        """date: { lt: "2024-12-31" }""",
        """("year" < 2024 OR ("year" = 2024 AND ("month" < 12 OR ("month" = 12 AND "day" < 31))))""")]
    [InlineData(
        """date: { lte: "2024-12-31" }""",
        """("year" < 2024 OR ("year" = 2024 AND ("month" < 12 OR ("month" = 12 AND "day" <= 31))))""")]
    public async Task A_date_in_three_columns_is_compared_column_by_column(string where, string predicate)
    {
        var json = await ExecuteAsync($"{{ split(where: {{ {where} }}) {{ id date }} }}", o => o.RequirePartitionFilter = false);

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id", {Ymd} AS "date" FROM "split" WHERE {predicate} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Parts_that_are_text_are_compared_with_padded_text()
    {
        await ExecuteAsync("""{ splitText(where: { date: { gte: "2024-01-05" } }) { id date } }""");

        Assert.Equal(
            """SELECT "id", date("y" || '-' || "m" || '-' || "d") AS "date" FROM "split_text" WHERE ("y" > '2024' OR ("y" = '2024' AND ("m" > '01' OR ("m" = '01' AND "d" >= '05')))) LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_date_counts_as_the_partition_column()
    {
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, await ExecuteAsync("{ split { id } }"));
        Assert.Contains(
            "The query has to filter by a partition column: date.",
            await ExecuteAsync("""{ split(where: { id: { eq: "x" } }) { id } }"""));

        // The policies of COST-06 and COST-07 see the date as one column.
        Assert.Contains(
            "`dt` needs both a lower and an upper bound",
            await ExecuteAsync("""{ formatted(where: { dt: { gte: "2024-01-01" } }) { id } }"""));
    }

    [Theory]
    [InlineData(typeof(WrongType), "needs a DateOnly or DateTime property")]
    [InlineData(typeof(WrongFormat), "may consist of yyyy, MM, dd, HH, mm, ss")]
    [InlineData(typeof(MissingPart), "needs all of Year, Month and Day")]
    [InlineData(typeof(PartsOnTimestamp), "needs a DateOnly property")]
    [InlineData(typeof(FormatAndParts), "sets both a format and parts")]
    [InlineData(typeof(WithExpression), "cannot be combined")]
    public void A_wrong_declaration_is_reported(Type entity, string message)
    {
        var exception = Assert.ThrowsAny<Exception>(() => AthenaEntityMap.For(entity));

        Assert.Contains(message, (exception.InnerException ?? exception).Message);
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        _runner.Statements.Clear();

        return await TestGateway.ExecuteAsync<Query>(query, _runner, configure);
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Formatted> GetFormatted(IResolverContext context) => context.AthenaQuery<Formatted>("formatted");

        [UseFiltering]
        public IExecutable<European> GetEuropean(IResolverContext context) => context.AthenaQuery<European>("european");

        [UseFiltering]
        public IExecutable<Hourly> GetHourly(IResolverContext context) => context.AthenaQuery<Hourly>("hourly");

        [UseFiltering]
        [UseSorting]
        public IExecutable<Split> GetSplit(IResolverContext context) => context.AthenaQuery<Split>("split");

        [UseFiltering]
        public IExecutable<SplitText> GetSplitText(IResolverContext context) => context.AthenaQuery<SplitText>("split_text");
    }

    public class Formatted
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Format = "yyyy/MM/dd", BoundedRange = true)]
        public DateOnly? Dt { get; set; }
    }

    public class European
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Format = "dd.MM.yyyy")]
        public DateOnly? Dt { get; set; }
    }

    public class Hourly
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Format = "yyyyMMddHH")]
        public DateTime? Hour { get; set; }
    }

    public class Split
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Year = "year", Month = "month", Day = "day")]
        public DateOnly? Date { get; set; }
    }

    public class SplitText
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Year = "y", Month = "m", Day = "d", TextParts = true)]
        public DateOnly? Date { get; set; }
    }

    public class WrongType
    {
        [AthenaPartition(Format = "yyyy/MM/dd")]
        public string? Dt { get; set; }
    }

    public class WrongFormat
    {
        [AthenaPartition(Format = "yyyy-MMM-dd")]
        public DateOnly Dt { get; set; }
    }

    public class MissingPart
    {
        [AthenaPartition(Year = "year", Month = "month")]
        public DateOnly Date { get; set; }
    }

    public class PartsOnTimestamp
    {
        [AthenaPartition(Year = "year", Month = "month", Day = "day")]
        public DateTime Date { get; set; }
    }

    public class FormatAndParts
    {
        [AthenaPartition(Format = "yyyy", Year = "year", Month = "month", Day = "day")]
        public DateOnly Date { get; set; }
    }

    public class WithExpression
    {
        [AthenaPartition(Format = "yyyy/MM/dd")]
        [AthenaExpression("x")]
        public DateOnly Date { get; set; }
    }
}

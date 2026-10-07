using System.Diagnostics;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Resolvers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

/// <summary>
/// BUG-19, BUG-20 and SEC-06: time zones, values nested in complex columns and values in diagnostics.
/// </summary>
public class NestedValueTests
{
    [Theory]
    [InlineData("2024-01-15 10:30:00.000", "2024-01-15T10:30:00.0000000+00:00")]
    [InlineData("2024-01-15 10:30:00.000 UTC", "2024-01-15T10:30:00.0000000+00:00")]
    [InlineData("2024-01-15 10:30:00.123456 +02:00", "2024-01-15T10:30:00.1234560+02:00")]
    [InlineData("2024-01-15 10:30:00 -05:30", "2024-01-15T10:30:00.0000000-05:30")]
    [InlineData("2024-01-15 10:30:00.000 Europe/Kyiv", "2024-01-15T10:30:00.0000000+02:00")]
    [InlineData("2024-07-15 10:30:00.000 Europe/Kyiv", "2024-07-15T10:30:00.0000000+03:00")]
    [InlineData("2024-01-15 10:30:00.000 America/New_York", "2024-01-15T10:30:00.0000000-05:00")]
    public void Timestamps_keep_their_zone(string raw, string expected)
    {
        var value = (DateTimeOffset)AthenaRowMapper.ConvertValue(raw, typeof(DateTimeOffset));

        Assert.Equal(expected, value.ToString("O"));
        Assert.Equal(value.UtcDateTime, (DateTime)AthenaRowMapper.ConvertValue(raw, typeof(DateTime)));
        Assert.Equal(DateTimeKind.Utc, ((DateTime)AthenaRowMapper.ConvertValue(raw, typeof(DateTime))).Kind);
    }

    [Fact]
    public void Unknown_zone_is_reported()
    {
        var error = Assert.Throws<FormatException>(
            () => AthenaRowMapper.ConvertValue("2024-01-15 10:30:00.000 Mars/Olympus", typeof(DateTimeOffset)));

        Assert.Contains("Mars/Olympus", error.Message);
    }

    [Fact]
    public async Task Only_the_values_that_need_it_are_converted()
    {
        var runner = new FakeRunner();

        await TestGateway.ExecuteAsync<Query>("{ visits { id days stay { from until } } }", runner);

        Assert.Equal(
            """SELECT "id", CAST("days" AS JSON) AS "days", CAST(IF("stay" IS NULL, NULL, map_from_entries(ARRAY[ROW('from', CAST("stay"."from" AS JSON)), ROW('until', CAST(CAST("stay"."until" AS varchar) AS JSON))])) AS JSON) AS "stay" FROM "visits" LIMIT 100""",
            runner.Sql);
    }

    [Fact]
    public async Task Values_the_engine_cannot_cast_are_turned_into_text()
    {
        var runner = new FakeRunner();

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ visits { times hashes badges { key value } slot { opens token note } slots { opens } byDay { key value { opens } } } }",
            runner);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            "SELECT "
            + """CAST(transform("times", x0 -> CAST(x0 AS varchar)) AS JSON) AS "times", """
            + """CAST(transform("hashes", x0 -> to_hex(x0)) AS JSON) AS "hashes", """
            + """CAST(transform_values("badges", (k0, v0) -> CAST(v0 AS varchar)) AS JSON) AS "badges", """
            + """CAST(IF("slot" IS NULL, NULL, map_from_entries(ARRAY[ROW('opens', CAST(CAST("slot"."opens" AS varchar) AS JSON)), ROW('token', CAST(to_hex("slot"."token") AS JSON)), ROW('note', CAST("slot"."note" AS JSON))])) AS JSON) AS "slot", """
            + """CAST(transform("slots", x0 -> IF(x0 IS NULL, NULL, map_from_entries(ARRAY[ROW('opens', CAST(CAST(x0."opens" AS varchar) AS JSON)), ROW('token', CAST(to_hex(x0."token") AS JSON)), ROW('note', CAST(x0."note" AS JSON))]))) AS JSON) AS "slots", """
            + """CAST(transform_values("byday", (k0, v0) -> IF(v0 IS NULL, NULL, map_from_entries(ARRAY[ROW('opens', CAST(CAST(v0."opens" AS varchar) AS JSON)), ROW('token', CAST(to_hex(v0."token") AS JSON)), ROW('note', CAST(v0."note" AS JSON))]))) AS JSON) AS "byday" """
            + """FROM "visits" LIMIT 100""",
            runner.Sql);
    }

    [Fact]
    public void Nested_values_are_read_from_json()
    {
        var visits = AthenaRowMapper.Map<Visit>(new AthenaResultSet(
            ["id", "days", "stay", "times", "hashes", "badges", "slot", "slots"],
            [[
                "v-1",
                """["2024-01-15",null]""",
                """{"from":"2024-01-15 10:30:00.000","until":"2024-01-16 08:00:00.000 Europe/Kyiv"}""",
                """["10:30:00.000"]""",
                """["0A0B"]""",
                """{"gold":"12151fd2-7586-11e9-8f9e-2a86e4085a59"}""",
                """{"opens":"09:00:00","token":"FF","note":"n"}""",
                """[null,{"opens":null,"token":null,"note":null}]"""
            ]]));

        var visit = Assert.Single(visits);

        Assert.Equal([new DateOnly(2024, 1, 15), null], visit.Days);
        Assert.Equal(new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc), visit.Stay!.From);
        Assert.Equal(DateTimeKind.Utc, visit.Stay.From.Kind);
        Assert.Equal(new DateTimeOffset(2024, 1, 16, 8, 0, 0, TimeSpan.FromHours(2)), visit.Stay.Until);
        Assert.Equal([new TimeOnly(10, 30)], visit.Times);
        Assert.Equal([0x0A, 0x0B], Assert.Single(visit.Hashes!));
        Assert.Equal(Guid.Parse("12151fd2-7586-11e9-8f9e-2a86e4085a59"), visit.Badges!["gold"]);
        Assert.Equal(new TimeOnly(9, 0), visit.Slot!.Opens);
        Assert.Equal([0xFF], visit.Slot.Token);
        Assert.Null(visit.Slots![0]);
        Assert.Null(visit.Slots[1]!.Opens);
    }

    [Theory]
    [InlineData(
        """SELECT "id" FROM "t" WHERE "name" = 'Olena' AND "age" > 30 AND "born" = DATE '1990-01-01' AND "seen" >= TIMESTAMP '2024-01-15 10:30:00 UTC' AND "h" = X'0A' AND "n" LIKE 'O%' LIMIT 100""",
        """SELECT "id" FROM "t" WHERE "name" = ? AND "age" > ? AND "born" = ? AND "seen" >= ? AND "h" = ? AND "n" LIKE ? LIMIT 100""")]
    [InlineData(
        """SELECT "id" FROM "t" WHERE any_match("tags", x -> x IN ('a', 'b')) AND "d" > now() - INTERVAL '3' DAY""",
        """SELECT "id" FROM "t" WHERE any_match("tags", x -> x IN (?, ?)) AND "d" > now() - ?""")]
    [InlineData("DROP TABLE secret_customer", "<statement hidden: not a single query>")]
    public void Redaction_removes_every_value(string sql, string expected)
        => Assert.Equal(expected, PrestoSqlAntlrProcessor.Redact(sql));

    [Theory]
    [InlineData(false, """SELECT "id" FROM "t" WHERE "name" = ?""")]
    [InlineData(true, """SELECT "id" FROM "t" WHERE "name" = 'Olena'""")]
    public async Task Logs_and_traces_get_values_only_when_asked(bool include, string expected)
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED }
                }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());

        var marker = Guid.NewGuid().ToString("N");
        var activities = new List<Activity>();

        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AthenaDiagnostics.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                lock (activities)
                {
                    activities.Add(a);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var logger = new ListLogger();
        using var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions { IncludeValuesInDiagnostics = include }),
            logger);

        // The marker is a column name: it survives redaction and tells this test's span from the others.
        await runner.ExecuteAsync($"""SELECT "id" FROM "t" WHERE "name" = 'Olena' AND "{marker}" IS NULL""");

        var suffix = $""" AND "{marker}" IS NULL""";
        Activity[] own;

        lock (activities)
        {
            own = activities.Where(a => ((string?)a.GetTagItem("db.statement"))?.Contains(marker) == true).ToArray();
        }

        Assert.Equal(expected + suffix, Assert.Single(own).GetTagItem("db.statement"));
        Assert.Contains(logger.Messages, m => m.Contains(expected + suffix));
        Assert.Equal(include, logger.Messages.Any(m => m.Contains("Olena")));
    }

    private sealed class ListLogger : ILogger<AthenaQueryRunner>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    public class Query
    {
        public IExecutable<Visit> GetVisits(IResolverContext context) => context.AthenaQuery<Visit>("visits");
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        public List<DateOnly?>? Days { get; set; }

        public Stay? Stay { get; set; }

        public List<TimeOnly>? Times { get; set; }

        public List<byte[]>? Hashes { get; set; }

        public Dictionary<string, Guid>? Badges { get; set; }

        public Slot? Slot { get; set; }

        public List<Slot?>? Slots { get; set; }

        public Dictionary<string, Slot>? ByDay { get; set; }
    }

    public class Stay
    {
        public DateTime From { get; set; }

        public DateTimeOffset Until { get; set; }
    }

    public class Slot
    {
        public TimeOnly? Opens { get; set; }

        public byte[]? Token { get; set; }

        public string? Note { get; set; }
    }
}

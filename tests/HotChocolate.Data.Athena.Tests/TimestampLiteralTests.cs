using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// BUG-03
public class TimestampLiteralTests
{
    [Fact]
    public void A_timestamp_without_zone_gets_a_literal_without_zone()
    {
        var utc = new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc).AddTicks(1234567);

        Assert.Equal("TIMESTAMP '2024-01-15 10:30:00.1234567'", PrestoSqlFormatter.FormatValue(utc));
        Assert.Equal("TIMESTAMP '2024-01-15 10:30:00'", PrestoSqlFormatter.FormatValue(new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc)));
        Assert.Equal("TIMESTAMP '2024-01-15 10:30:00'", PrestoSqlFormatter.FormatValue(new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Unspecified)));
    }

    [Fact]
    public void A_timestamp_with_zone_keeps_its_zone()
        => Assert.Equal(
            "TIMESTAMP '2024-01-15 10:30:00.5 UTC'",
            PrestoSqlFormatter.FormatValue(new DateTimeOffset(2024, 1, 15, 12, 30, 0, 500, TimeSpan.FromHours(2))));

    [Fact]
    public async Task Filters_follow_the_type_of_the_property()
    {
        var runner = new FakeRunner();

        var json = await TestGateway.ExecuteAsync<Query>(
            """{ events(where: { created: { gte: "2024-01-15T12:30:00+02:00" }, seen: { lt: "2024-01-15T12:30:00+02:00" } }) { id } }""",
            runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT "id" FROM "events" WHERE "created" >= TIMESTAMP '2024-01-15 10:30:00' AND "seen" < TIMESTAMP '2024-01-15 10:30:00 UTC' LIMIT 100""",
            runner.Sql);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        // timestamp
        public DateTime? Created { get; set; }

        // timestamp with time zone
        public DateTimeOffset? Seen { get; set; }
    }
}

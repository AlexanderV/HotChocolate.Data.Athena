using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

public class PartitionAndPredicateTests
{
    private readonly FakeRunner _runner = new();

    [Theory]
    [InlineData("""{ events(where: { day: { eq: "2024-01-15" } }) { id } }""")]
    [InlineData("""{ events(where: { day: { in: ["2024-01-15", "2024-01-16"] } }) { id } }""")]
    [InlineData("{ events(where: { hour: { gte: 5 } }) { id } }")]
    [InlineData("""{ events(where: { day: { startsWith: "2024-01" } }) { id } }""")]
    [InlineData("""{ events(where: { and: [{ kind: { eq: "click" } }, { day: { eq: "2024-01-15" } }] }) { id } }""")]
    [InlineData("{ dayEvents { id } }")]
    [InlineData("{ allEvents { id } }")]
    public async Task Accepts_queries_that_restrict_a_partition(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.DoesNotContain("errors", json);
        Assert.Single(_runner.Statements);
    }

    [Theory]
    [InlineData("{ events { id } }")]
    [InlineData("""{ events(where: { kind: { eq: "click" } }) { id } }""")]
    [InlineData("""{ events(where: { day: { neq: "2024-01-15" } }) { id } }""")]
    [InlineData("""{ events(where: { day: { eq: null } }) { id } }""")]
    [InlineData("""{ events(where: { or: [{ day: { eq: "2024-01-15" } }, { kind: { eq: "click" } }] }) { id } }""")]
    [InlineData("{ tenantEvents { id } }")]
    public async Task Rejects_queries_that_scan_all_partitions(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Partition_check_can_be_disabled()
    {
        var json = await ExecuteAsync("{ events { id } }", o => o.RequirePartitionFilter = false);

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "events" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Server_predicates_cannot_be_weakened_by_the_client()
    {
        await ExecuteAsync(
            """
            {
              tenantEvents(where: { or: [{ day: { eq: "2024-01-15" } }, { tenant: { eq: "other" } }] }) { id }
            }
            """,
            o => o.RequirePartitionFilter = false);

        Assert.Equal(
            """
            SELECT "id" FROM "events" WHERE ("day" = '2024-01-15' OR "tenant" = 'other') AND "tenant" = 'acme' AND "kind" IN ('click', 'view') LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Server_predicates_handle_null_and_empty_lists()
    {
        await ExecuteAsync("{ orphanEvents { id } }");

        Assert.Equal("""SELECT "id" FROM "events" WHERE "tenant" IS NULL AND false LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Server_predicate_values_are_escaped()
    {
        await ExecuteAsync("""{ eventsOfTenant(tenant: "a' OR '1'='1") { id } }""");

        Assert.Equal("""SELECT "id" FROM "events" WHERE "tenant" = 'a'' OR ''1''=''1' LIMIT 100""", _runner.Sql);
    }

    private Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
        => TestGateway.ExecuteAsync<Query>(query, _runner, configure);

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context)
            => context.AthenaQuery<Event>("events");

        [UseFiltering]
        public IExecutable<Event> GetTenantEvents(IResolverContext context)
            => context.AthenaQuery<Event>("events")
                .Where(e => e.Tenant, "acme")
                .WhereIn(e => e.Kind, ["click", "view"]);

        public IExecutable<Event> GetDayEvents(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => e.Day, "2024-01-15");

        public IExecutable<Event> GetAllEvents(IResolverContext context)
            => context.AthenaQuery<Event>("events").AllowFullScan();

        public IExecutable<Event> GetOrphanEvents(IResolverContext context)
            => context.AthenaQuery<Event>("events")
                .Where(e => e.Tenant, null)
                .WhereIn(e => e.Kind, Array.Empty<string>())
                .AllowFullScan();

        public IExecutable<Event> GetEventsOfTenant(IResolverContext context, string tenant)
            => context.AthenaQuery<Event>("events").Where(e => e.Tenant, tenant).AllowFullScan();
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }

        [AthenaPartition]
        public int Hour { get; set; }

        public string? Tenant { get; set; }

        public string? Kind { get; set; }
    }
}

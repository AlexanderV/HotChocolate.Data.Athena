using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// COST-06
public class PartitionPolicyTests
{
    private readonly FakeRunner _runner = new();

    // ---- [AthenaPartition(Required = true)]

    [Theory]
    [InlineData("""{ sales(where: { region: { eq: "eu" } }) { id } }""")]
    [InlineData("""{ sales(where: { region: { in: ["eu", "us"] }, day: { startsWith: "2024-01" } }) { id } }""")]
    [InlineData("""{ sales(where: { region: { startsWith: "e" } }) { id } }""")]
    [InlineData("""{ sales(where: { and: [{ day: { eq: "2024-01-15" } }, { region: { eq: "eu" } }] }) { id } }""")]
    // The server restricts the column itself.
    [InlineData("""{ salesOfRegion(where: { day: { eq: "2024-01-15" } }) { id } }""")]
    [InlineData("{ salesOfRegion { id } }")]
    [InlineData("{ allSales { id } }")]
    public async Task A_query_that_restricts_the_required_column_is_accepted(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.DoesNotContain("errors", json);
        Assert.Single(_runner.Statements);
    }

    [Theory]
    // Another partition column is not enough any more.
    [InlineData("""{ sales(where: { day: { eq: "2024-01-15" } }) { id } }""")]
    [InlineData("""{ sales(where: { day: { eq: "2024-01-15" }, or: [{ region: { eq: "eu" } }, { id: { eq: "x" } }] }) { id } }""")]
    [InlineData("""{ sales(where: { day: { eq: "2024-01-15" }, region: { neq: "eu" } }) { id } }""")]
    [InlineData("{ sales { id } }")]
    public async Task A_query_without_the_required_column_is_rejected(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Contains("The query has to filter by the partition column region.", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- [AthenaPartition(Equality = true)]

    [Theory]
    [InlineData("""{ devices(where: { deviceId: { eq: "d-1" } }) { id } }""")]
    [InlineData("""{ devices(where: { deviceId: { in: ["d-1", "d-2"] } }) { id } }""")]
    [InlineData("""{ devices(where: { and: [{ deviceId: { eq: "d-1" } }, { deviceId: { startsWith: "d" } }] }) { id } }""")]
    [InlineData("{ devicesOfUser { id } }")]
    [InlineData("{ devicesOfUsers { id } }")]
    public async Task An_equality_on_the_column_is_accepted(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.DoesNotContain("errors", json);
        Assert.Single(_runner.Statements);
    }

    [Theory]
    [InlineData("""{ devices(where: { deviceId: { startsWith: "d" } }) { id } }""")]
    // A list with a missing value asks for the rows without a partition value as well.
    [InlineData("""{ devices(where: { deviceId: { in: ["d-1", null] } }) { id } }""")]
    [InlineData("{ devicesWithMissing { id } }")]
    public async Task A_range_on_the_column_is_rejected(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Contains("The partition column deviceid has to be compared with `eq` or `in`, a range is not enough.", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_query_without_the_equality_column_is_rejected()
    {
        var json = await ExecuteAsync("""{ devices(where: { day: { eq: "2024-01-15" } }) { id } }""");

        Assert.Contains("The query has to filter by the partition column deviceid.", json);
    }

    // ---- every partition column

    [Fact]
    public async Task All_partition_columns_can_be_required_globally()
    {
        const string one = """{ events(where: { day: { eq: "2024-01-15" } }) { id } }""";
        const string both = """{ events(where: { day: { eq: "2024-01-15" }, hour: { lt: 6 } }) { id } }""";

        Assert.DoesNotContain("errors", await ExecuteAsync(one));

        var json = await ExecuteAsync(one, o => o.RequireAllPartitionFilters = true);
        Assert.Contains("The query has to filter by the partition column hour.", json);

        json = await ExecuteAsync("{ events { id } }", o => o.RequireAllPartitionFilters = true);
        Assert.Contains("The query has to filter by the partition columns day, hour.", json);

        Assert.DoesNotContain("errors", await ExecuteAsync(both, o => o.RequireAllPartitionFilters = true));
    }

    [Fact]
    public async Task All_partition_columns_can_be_required_for_an_entity_or_a_field()
    {
        const string one = """(where: { day: { eq: "2024-01-15" } }) { id } }""";

        Assert.Contains("partition column hour", await ExecuteAsync("{ strictEvents" + one));
        Assert.Contains("partition column hour", await ExecuteAsync("{ events" + one, o => o.Entities["Event"] = new AthenaSettings { RequireAllPartitionFilters = true }));
    }

    [Fact]
    public async Task The_policies_are_lifted_together_with_the_check()
    {
        Assert.DoesNotContain("errors", await ExecuteAsync("{ sales { id } }", o => o.RequirePartitionFilter = false));
        Assert.DoesNotContain("errors", await ExecuteAsync("{ devices { id } }", o => o.RequirePartitionFilter = false));
        Assert.DoesNotContain("errors", await ExecuteAsync("{ allSales { id } }", o => o.RequireAllPartitionFilters = true));
    }

    [Fact]
    public async Task The_policies_apply_to_aggregations()
    {
        var json = await ExecuteAsync("""{ salesAggregate(where: { day: { eq: "2024-01-15" } }) { count } }""");
        Assert.Contains("The query has to filter by the partition column region.", json);

        json = await ExecuteAsync("""{ salesAggregate(where: { region: { eq: "eu" } }) { count } }""");
        Assert.DoesNotContain("errors", json);
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        _runner.Statements.Clear();

        return await TestGateway.ExecuteAsync<Query>(query, _runner, configure);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        [AthenaSettings(RequireAllPartitionFilters = true)]
        public IExecutable<Event> GetStrictEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        public IExecutable<Sale> GetSales(IResolverContext context) => context.AthenaQuery<Sale>("sales");

        [UseFiltering]
        public IExecutable<Sale> GetSalesOfRegion(IResolverContext context)
            => context.AthenaQuery<Sale>("sales").Where(s => s.Region, "eu");

        public IExecutable<Sale> GetAllSales(IResolverContext context) => context.AthenaQuery<Sale>("sales").AllowFullScan();

        [UseAthenaAggregation<Sale>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetSalesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sale>("sales").ExecuteAsync(ct);

        [UseFiltering]
        public IExecutable<Device> GetDevices(IResolverContext context) => context.AthenaQuery<Device>("devices");

        public IExecutable<Device> GetDevicesOfUser(IResolverContext context)
            => context.AthenaQuery<Device>("devices").Where(d => d.DeviceId, "d-1");

        public IExecutable<Device> GetDevicesOfUsers(IResolverContext context)
            => context.AthenaQuery<Device>("devices").WhereIn(d => d.DeviceId, ["d-1", "d-2"]);

        public IExecutable<Device> GetDevicesWithMissing(IResolverContext context)
            => context.AthenaQuery<Device>("devices").WhereIn(d => d.DeviceId, ["d-1", null]);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }

        [AthenaPartition]
        public int? Hour { get; set; }
    }

    public class Sale
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }

        [AthenaPartition(Required = true)]
        public string? Region { get; set; }
    }

    public class Device
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }

        // Partition projection of the type "injected".
        [AthenaPartition(Equality = true)]
        public string? DeviceId { get; set; }
    }
}

using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-17
public class ConsistentReadTests
{
    private static readonly DateTimeOffset s_start = new(2024, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private const string Moment = "FOR TIMESTAMP AS OF TIMESTAMP '2024-03-01 12:00:10.000 UTC'";

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["2"]])
            : sql.Contains("\"logs\"")
                ? new AthenaResultSet(["id", "zone"], [["l-1", "z-1"]])
                : new AthenaResultSet(["id", "name", "keeperid"], [["z-1", "Savanna", "k-1"], ["z-2", "Jungle", null]])
    };

    [Fact]
    public async Task The_table_is_read_at_the_moment_of_the_request()
    {
        await ExecuteAsync("{ zones { id } }");

        Assert.Equal($"""SELECT "id" FROM "zones" {Moment} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Every_query_of_the_request_reads_the_same_moment_though_the_clock_goes_on()
    {
        // The clock steps ten seconds at every look: the queries are made one after another.
        await ExecuteAsync("{ zonePages(skip: 0, take: 1) { totalCount items { id logs { id } } } }");

        Assert.True(_runner.Statements.Count >= 3, string.Join("\n", _runner.Statements));
        Assert.All(_runner.Statements, sql => Assert.Contains(Moment, sql));
    }

    [Fact]
    public async Task The_subquery_of_a_filter_by_a_relation_and_the_join_read_it_too()
    {
        await ExecuteAsync("""{ zones(where: { logs: { some: { id: { eq: "l-1" } } } }) { id keeper { name } } }""");

        Assert.Contains($"""FROM "logs" {Moment} AS "athena_r" """.Trim(), _runner.Sql);
        Assert.Contains($"""FROM "keepers" {Moment})""", _runner.Sql);
        Assert.Contains($"""FROM "zones" {Moment} LEFT JOIN""", _runner.Sql);
    }

    [Fact]
    public async Task The_client_names_the_moment_for_the_whole_operation()
    {
        await ExecuteAsync("""query @athena(asOf: "2024-02-28T09:30:00Z") { zones { id logs { id } } }""", withDirective: true);

        Assert.All(_runner.Statements, sql => Assert.Contains("FOR TIMESTAMP AS OF TIMESTAMP '2024-02-28 09:30:00.000 UTC'", sql));
    }

    [Fact]
    public async Task The_policy_of_the_entity_bounds_how_far_back_the_client_may_go()
    {
        var json = await ExecuteAsync(
            """query @athena(asOf: "2023-01-01T00:00:00Z") { zones { id } }""",
            withDirective: true,
            configure: o => o.Arguments.MaxAsOfAge = TimeSpan.FromDays(30),
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, json);
        Assert.Contains("cannot be more than", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_asOf_of_a_field_is_the_moment_of_that_field()
    {
        await ExecuteAsync("""{ zonesWithAsOf(asOf: "2024-01-01T00:00:00Z") { id } }""");

        Assert.Contains("FOR TIMESTAMP AS OF TIMESTAMP '2024-01-01 00:00:00.000 UTC'", _runner.Sql);
        Assert.DoesNotContain(Moment, _runner.Sql);
    }

    [Fact]
    public async Task An_entity_that_does_not_read_consistently_is_read_as_it_is()
    {
        await ExecuteAsync("{ zones { id } }", configure: o => o.ConsistentRead = false);

        Assert.Equal("""SELECT "id" FROM "zones" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_layers_of_the_settings_choose_the_entities()
    {
        await ExecuteAsync(
            "{ zones { id } }",
            configure: o =>
            {
                o.ConsistentRead = false;
                o.Entities["Zone"] = new AthenaSettings { ConsistentRead = true };
            });

        Assert.Contains(Moment, _runner.Sql);
    }

    [Fact]
    public async Task A_select_of_the_server_has_no_table_to_travel()
    {
        await ExecuteAsync("{ derived { id } }");

        Assert.DoesNotContain("FOR TIMESTAMP", _runner.Sql);
    }

    [Fact]
    public async Task The_metadata_tables_of_iceberg_are_not_read_at_a_moment()
    {
        var executor = await CreateExecutorAsync(o => o.ConsistentRead = true, entity: true);
        var json = (await executor.ExecuteAsync("{ eventsSnapshots { snapshotId } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.DoesNotContain("FOR TIMESTAMP", _runner.Sql);
    }

    // ---- support

    private Task<IRequestExecutor> CreateExecutorAsync(Action<AthenaOptions>? configure = null, bool withDirective = false, bool entity = false)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddSingleton<TimeProvider>(new SteppingClock());

        var builder = services
            .AddAthenaGateway(o =>
            {
                o.ConsistentRead = true;
                o.RelationBatchWindow = TimeSpan.FromMilliseconds(100);
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting();

        if (withDirective)
        {
            builder.AddAthenaDirective();
        }

        if (entity)
        {
            builder.AddAthenaEntity<Zone>("events", "lake.events", o =>
            {
                o.Fields = AthenaEntityFields.None;
                o.IcebergMetadata = AthenaIcebergMetadata.Snapshots;
            });
        }

        return TestGateway.BuildAsync(builder);
    }

    private async Task<string> ExecuteAsync(
        string query,
        bool withDirective = false,
        Action<AthenaOptions>? configure = null,
        bool expectErrors = false)
    {
        var json = (await (await CreateExecutorAsync(configure, withDirective)).ExecuteAsync(query)).ToJson();

        if (!expectErrors)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }

        return json;
    }

    // Every look at the clock is ten seconds later than the one before: the first is the start of the request.
    private sealed class SteppingClock : TimeProvider
    {
        private long _calls;

        public override DateTimeOffset GetUtcNow() => s_start.AddSeconds(10 * Interlocked.Increment(ref _calls));
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");

        [UseAthenaArguments(AthenaArguments.AsOf)]
        public IExecutable<Zone> GetZonesWithAsOf(IResolverContext context) => context.AthenaQuery<Zone>("zones");

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Zone>> GetZonePages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Zone>("zones").ToCollectionSegmentAsync(context, ct);

        public IExecutable<Zone> GetDerived(IResolverContext context) => context.AthenaSql<Zone>("SELECT id, name, keeperid FROM zones");
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public string? KeeperId { get; set; }

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        public List<Log> Logs { get; set; } = [];

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id), Join = true)]
        public Keeper? Keeper { get; set; }
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;
    }

    public class Keeper
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }
    }
}

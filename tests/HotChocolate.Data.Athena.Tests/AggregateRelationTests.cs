using System.Reflection;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// MIX-09: a relation in the type of an aggregate: the key of a group leads to a row of a reference table.
public class AggregateRelationTests
{
    private readonly FakeRunner _runner = new() { Handler = Answer };

    // What the engine answers, by the table the statement reads and the groups it makes.
    private static AthenaResultSet Answer(string sql)
        => sql.StartsWith("SELECT count(*) FROM (", StringComparison.Ordinal)
            ? new AthenaResultSet(["_col0"], [["3"]])
            : sql.Contains("FROM \"zones\"", StringComparison.Ordinal) || sql.Contains("FROM \"places\"", StringComparison.Ordinal)
                ? new AthenaResultSet(["id", "name", "region", "number"], [["A", "North", "eu", "1"], ["B", "South", "eu", "2"]])
                : sql.Contains("FROM \"readings\"", StringComparison.Ordinal)
                    ? new AthenaResultSet(["id", "zone", "day"], [["r-1", "A", "2024-01-15"], ["r-2", "B", "2024-01-16"], ["r-3", "A", "2024-01-16"]])
                    : sql.Contains("max(\"zone\")", StringComparison.Ordinal)
                        ? new AthenaResultSet(["count", "topzone"], [["6", "B"]])
                        : sql.Contains("max(\"day\")", StringComparison.Ordinal)
                            ? new AthenaResultSet(["zone", "lastday"], [["A", "2024-01-16"], ["B", "2024-01-16"]])
                        : sql.Contains("GROUP BY ROLLUP", StringComparison.Ordinal)
                            ? new AthenaResultSet(["zone", "count"], [["A", "3"], ["B", "1"], [null, "4"]])
                        : sql.Contains("GROUP BY \"zone\", \"day\"", StringComparison.Ordinal)
                            ? new AthenaResultSet(["zone", "day", "count"], [["A", "2024-01-15", "2"], ["B", "2024-01-16", "1"], ["A", "2024-01-16", "1"], ["C", null, "1"]])
                            : sql.Contains("GROUP BY \"zone\", \"kind\"", StringComparison.Ordinal)
                                ? new AthenaResultSet(["zone", "kind", "count"], [["A", "x", "2"], ["A", "y", "1"], ["B", "x", "1"]])
                                : sql.Contains("GROUP BY \"region\"", StringComparison.Ordinal)
                                    ? new AthenaResultSet(["region", "number", "count"], [["eu", "1", "3"], ["eu", "2", "1"], ["eu", "3", "2"], [null, "4", "1"]])
                                    : sql.Contains("athena_pk0", StringComparison.Ordinal)
                                        ? new AthenaResultSet(["athena_pk0", "count"], [["A", "3"], ["B", "1"]])
                                        : sql.StartsWith("SELECT count(*) AS \"count\" FROM \"logs\" LIMIT", StringComparison.Ordinal)
                                            ? new AthenaResultSet(["count"], [["7"]])
                                        : sql.Contains("GROUP BY", StringComparison.Ordinal)
                                            ? new AthenaResultSet(["zone", "count"], [["A", "3"], ["B", "1"], [null, "2"]])
                                            : new AthenaResultSet(["id", "zone"], [["l-1", "A"], ["l-2", "A"], ["l-3", "B"]]);

    // ---- the row of the reference table

    [Fact]
    public async Task The_key_of_a_group_leads_to_the_row_of_a_reference_table_and_all_groups_are_read_by_one_statement()
    {
        var json = await ExecuteAsync("{ zoneStats { zone count info { id name } } }");

        Assert.Equal(
            [
                """SELECT "zone" AS "zone", count(*) AS "count" FROM "logs" GROUP BY "zone" LIMIT 100""",
                """SELECT "id", "name" FROM "zones" WHERE "id" IN ('A', 'B') LIMIT 1001"""
            ],
            _runner.Statements.Order(StringComparer.Ordinal).Reverse());

        var groups = Groups(json, "zoneStats");

        Assert.Equal("North", groups[0].GetProperty("info").GetProperty("name").GetString());
        Assert.Equal("South", groups[1].GetProperty("info").GetProperty("name").GetString());
        Assert.Equal(3, groups[0].GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task A_group_without_a_key_has_no_row_and_its_key_is_not_asked_for()
    {
        var json = await ExecuteAsync("{ zoneStats { zone info { name } } }");

        var groups = Groups(json, "zoneStats");

        // The third group is the one whose key is null (the rows without a zone, or a subtotal).
        Assert.Equal(JsonValueKind.Null, groups[2].GetProperty("zone").ValueKind);
        Assert.Equal(JsonValueKind.Null, groups[2].GetProperty("info").ValueKind);
        Assert.DoesNotContain("NULL", _runner.Statements.Single(sql => sql.Contains("\"zones\"", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_row_of_a_reference_table_is_not_read_when_the_relation_is_not_selected()
    {
        await ExecuteAsync("{ zoneStats { zone count } }");

        Assert.Equal(["""SELECT "zone" AS "zone", count(*) AS "count" FROM "logs" GROUP BY "zone" LIMIT 100"""], _runner.Statements);
    }

    [Fact]
    public async Task The_reference_table_is_read_for_the_columns_the_selection_names_and_the_key_that_matches_them()
    {
        await ExecuteAsync("{ zoneStats { info { name } } }");

        // The group key is read though nobody selected it: the relation is loaded by it.
        Assert.Contains("""SELECT "zone" AS "zone" FROM "logs" GROUP BY "zone" LIMIT 100""", _runner.Statements);
        Assert.Contains("""SELECT "name", "id" FROM "zones" WHERE "id" IN ('A', 'B') LIMIT 1001""", _runner.Statements);
    }

    [Fact]
    public async Task Groups_that_share_a_key_share_the_row_and_the_key_is_asked_once()
    {
        var json = await ExecuteAsync("{ kindStats { zone kind zoneInfo { name } } }");

        Assert.Contains("""WHERE "id" IN ('A', 'B') LIMIT 1001""", _runner.Statements.Single(sql => sql.Contains("\"zones\"", StringComparison.Ordinal)));

        var groups = Groups(json, "kindStats");

        Assert.Equal(["North", "North", "South"], groups.Select(g => g.GetProperty("zoneInfo").GetProperty("name").GetString()));
    }

    [Fact]
    public async Task A_key_of_several_columns_leads_to_the_row_that_has_all_of_them()
    {
        var json = await ExecuteAsync("{ placeStats { region number count place { name } } }");

        // The group with a part of the key that is null has no row and asks for none.
        Assert.Equal(
            """SELECT "name", "region", "number" FROM "places" WHERE ("region", "number") IN (('eu', 1), ('eu', 2), ('eu', 3)) LIMIT 1001""",
            _runner.Statements.Single(sql => sql.Contains("\"places\"", StringComparison.Ordinal)));

        var groups = Groups(json, "placeStats");

        Assert.Equal(["North", "South"], groups.Take(2).Select(g => g.GetProperty("place").GetProperty("name").GetString()));
        Assert.Equal(JsonValueKind.Null, groups[2].GetProperty("place").ValueKind);
        Assert.Equal(JsonValueKind.Null, groups[3].GetProperty("place").ValueKind);
    }

    [Fact]
    public async Task A_value_that_a_function_computes_may_be_the_key_and_is_computed_for_the_relation_alone()
    {
        var json = await ExecuteAsync("{ totalStats { topInfo { name } } }");

        Assert.Equal(
            [
                """SELECT max("zone") AS "topzone" FROM "logs" LIMIT 100""",
                """SELECT "name", "id" FROM "zones" WHERE "id" IN ('B') LIMIT 1001"""
            ],
            _runner.Statements);
        Assert.Equal("South", Groups(json, "totalStats")[0].GetProperty("topInfo").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_subtotal_has_no_key_and_so_no_row()
    {
        var json = await ExecuteAsync("{ rollupStats { zone count info { name } } }");

        Assert.Contains("""GROUP BY ROLLUP ("zone")""", _runner.Statements[0]);
        Assert.Contains("""WHERE "id" IN ('A', 'B')""", _runner.Statements.Single(sql => sql.Contains("\"zones\"", StringComparison.Ordinal)));

        var groups = Groups(json, "rollupStats");

        Assert.Equal(JsonValueKind.Null, groups[2].GetProperty("zone").ValueKind);
        Assert.Equal(JsonValueKind.Null, groups[2].GetProperty("info").ValueKind);
    }

    [Fact]
    public async Task A_key_the_aggregate_does_not_compute_leaves_the_relation_empty_and_asks_for_nothing()
    {
        var json = await ExecuteAsync("{ unkeyedStats { count info { name } } }");

        Assert.Equal(["""SELECT count(*) AS "count" FROM "logs" LIMIT 100"""], _runner.Statements);
        Assert.Equal(JsonValueKind.Null, Groups(json, "unkeyedStats")[0].GetProperty("info").ValueKind);
    }

    [Fact]
    public async Task The_group_is_keyed_by_the_real_column_though_the_entity_masks_it_for_the_client()
    {
        // An aggregate that the server writes in code computes over the real columns (SEC-10): the relation is loaded by the real key.
        var json = await ExecuteAsync("{ zoneStats { zone info { name } } }", services: s => s.AddSingleton<IAthenaColumnMasker, ZoneMasker>());

        Assert.Equal("""SELECT "zone" AS "zone" FROM "logs" GROUP BY "zone" LIMIT 100""", _runner.Statements[0]);
        Assert.Contains("""WHERE "id" IN ('A', 'B')""", _runner.Statements.Single(sql => sql.Contains("\"zones\"", StringComparison.Ordinal)));
        Assert.Equal("North", Groups(json, "zoneStats")[0].GetProperty("info").GetProperty("name").GetString());
    }

    // ---- the rows of a group

    [Fact]
    public async Task The_rows_of_a_group_are_a_relation_to_many_and_all_groups_are_read_by_one_statement()
    {
        var json = await ExecuteAsync("{ zoneStats { zone logs { id } } }");

        Assert.Equal("""SELECT "id", "zone" FROM "logs" WHERE "zone" IN ('A', 'B') LIMIT 1001""", _runner.Statements.Last());

        var groups = Groups(json, "zoneStats");

        Assert.Equal(["l-1", "l-2"], groups[0].GetProperty("logs").EnumerateArray().Select(l => l.GetProperty("id").GetString()));
        Assert.Equal(["l-3"], groups[1].GetProperty("logs").EnumerateArray().Select(l => l.GetProperty("id").GetString()));
        Assert.Empty(groups[2].GetProperty("logs").EnumerateArray());
    }

    [Fact]
    public async Task The_rows_of_every_group_are_paged_by_the_arguments_of_the_field()
    {
        await ExecuteAsync("{ zoneStats { zone logs(skip: 1, take: 1) { id } } }");

        Assert.Equal(
            """SELECT * FROM (SELECT "id", "zone", row_number() OVER (PARTITION BY "zone" ORDER BY "id" ASC) AS "athena_rn" FROM "logs" WHERE "zone" IN ('A', 'B')) WHERE "athena_rn" > 1 AND "athena_rn" <= 2 ORDER BY "athena_rn" LIMIT 1001""",
            _runner.Statements.Last());
    }

    [Fact]
    public async Task The_aggregate_of_the_rows_of_a_group_is_chosen_by_the_client()
    {
        var json = await ExecuteAsync("{ zoneStats { zone count stats { count } } }");

        Assert.Contains(
            """SELECT "zone" AS "athena_pk0", count(*) AS "count" FROM "logs" WHERE "zone" IN ('A', 'B') GROUP BY "zone" LIMIT 1001""",
            _runner.Statements);
        Assert.Equal(3, Groups(json, "zoneStats")[0].GetProperty("stats").GetProperty("count").GetInt32());
    }

    // ---- the pages of groups

    [Fact]
    public async Task The_groups_of_a_page_carry_the_row_of_their_key_too()
    {
        var json = await ExecuteAsync("{ pagedStats(skip: 0, take: 3) { items { zone info { name } } totalCount } }");

        Assert.Equal(3, JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("pagedStats").GetProperty("totalCount").GetInt32());
        Assert.Equal("""SELECT "name", "id" FROM "zones" WHERE "id" IN ('A', 'B') LIMIT 1001""", _runner.Statements.Last());
    }

    // ---- what the relation is read with

    [Fact]
    public async Task The_reference_table_is_read_with_the_rights_of_the_user_over_its_columns()
    {
        var json = await ExecuteAsync(
            "{ zoneStats { zone info { name } } }",
            services: s => s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(typeof(ZoneInfo), nameof(ZoneInfo.Name))),
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("\"zones\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_reference_table_is_read_with_the_masks_of_its_columns()
    {
        var json = await ExecuteAsync(
            "{ zoneStats { zone info { name } } }",
            services: s => s.AddSingleton<IAthenaColumnMasker, NameMasker>());

        var statement = _runner.Statements.Single(sql => sql.Contains("\"zones\"", StringComparison.Ordinal));

        Assert.DoesNotContain("SELECT \"name\"", statement);
        Assert.Contains("sha256", statement);
        Assert.NotNull(json);
    }

    [Fact]
    public async Task The_condition_of_the_server_on_the_reference_table_holds()
    {
        await ExecuteAsync("{ zoneStats { zone activeInfo { name } } }");

        Assert.Equal(
            """SELECT "name", "id" FROM "zones" WHERE ("active" = true) AND "id" IN ('A', 'B') LIMIT 1001""",
            _runner.Statements.Last());
    }

    [Fact]
    public async Task A_relation_read_by_a_join_is_read_by_a_statement_of_its_own_here_because_the_groups_have_no_row_to_join()
    {
        var json = await ExecuteAsync("{ zoneStats { zone joined { name } } }");

        Assert.Equal(2, _runner.Statements.Count);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("JOIN", StringComparison.Ordinal));
        Assert.Equal("North", Groups(json, "zoneStats")[0].GetProperty("joined").GetProperty("name").GetString());
    }

    [Fact]
    public async Task The_partition_of_the_group_narrows_the_partitioned_reference_table()
    {
        var json = await ExecuteAsync("{ zoneDays { zone day readings { id } } }", configure: o => o.RequirePartitionFilter = true);

        Assert.Equal(
            """SELECT "id", "zone", "day" FROM "readings" WHERE "day" IN ('2024-01-15', '2024-01-16') AND "zone" IN ('A', 'B') LIMIT 1001""",
            _runner.Statements.Last());

        // A reading belongs to the group with its key and its partition.
        var groups = Groups(json, "zoneDays");

        Assert.Equal(["r-1"], groups[0].GetProperty("readings").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        Assert.Equal(["r-2"], groups[1].GetProperty("readings").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        Assert.Equal(["r-3"], groups[2].GetProperty("readings").EnumerateArray().Select(r => r.GetProperty("id").GetString()));

        // The group that is in no partition has no readings and asks for none.
        Assert.Empty(groups[3].GetProperty("readings").EnumerateArray());
        Assert.DoesNotContain("'C'", _runner.Statements.Last());
    }

    [Fact]
    public async Task The_partition_may_be_a_value_a_function_computes_and_is_computed_for_the_relation_alone()
    {
        var json = await ExecuteAsync("{ zoneLastDays { readings { id } } }", configure: o => o.RequirePartitionFilter = true);

        Assert.Equal(
            [
                """SELECT "zone" AS "zone", max("day") AS "lastday" FROM "logs" GROUP BY "zone" LIMIT 100""",
                """SELECT "id", "zone", "day" FROM "readings" WHERE "day" IN ('2024-01-16') AND "zone" IN ('A', 'B') LIMIT 1001"""
            ],
            _runner.Statements);
        Assert.Equal(["r-3"], Groups(json, "zoneLastDays")[0].GetProperty("readings").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task A_partitioned_reference_table_that_the_groups_do_not_narrow_is_refused()
    {
        var json = await ExecuteAsync("{ zoneDays { zone readingsByZone { id } } }", configure: o => o.RequirePartitionFilter = true, expectErrors: true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
    }

    // ---- the schema

    [Fact]
    public async Task The_groups_are_not_filtered_or_sorted_by_their_relations()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();
        var sort = Block(sdl, "input ZoneStatsSortInput");

        Assert.Contains("zone:", sort);
        Assert.Contains("count:", sort);
        Assert.DoesNotContain("info:", sort);
        Assert.DoesNotContain("logs:", sort);

        // The `where` of the field filters the rows of the source table.
        Assert.Contains("where: LogFilterInput", sdl);
    }

    [Fact]
    public async Task A_relation_that_is_loaded_by_a_property_the_type_does_not_have_is_an_error_of_the_server()
    {
        // The schema is not built: the declaration is wrong whatever the client asks.
        var error = await Assert.ThrowsAnyAsync<Exception>(() => CreateExecutorAsync(typeof(BrokenQuery)));

        Assert.Contains("`BrokenStats` has no property `Missing`", error.ToString());

    }

    // ---- the plumbing

    private static JsonElement[] Groups(string json, string field)
    {
        using var document = JsonDocument.Parse(json);

        return [.. document.RootElement.GetProperty("data").GetProperty(field).EnumerateArray().Select(g => g.Clone())];
    }

    private static string Block(string sdl, string header)
    {
        var start = sdl.IndexOf(header + " {", StringComparison.Ordinal);

        Assert.True(start >= 0, $"The schema has no `{header}`:{Environment.NewLine}{sdl}");

        return sdl[start..sdl.IndexOf("\n}", start, StringComparison.Ordinal)];
    }

    private Task<IRequestExecutor> CreateExecutorAsync(Type? query = null, Action<IServiceCollection>? services = null, Action<AthenaOptions>? configure = null)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);

        services?.Invoke(collection);

        return TestGateway.BuildAsync(collection
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType(query ?? typeof(Query))
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering()
            .AddAthenaSorting());
    }

    private async Task<string> ExecuteAsync(string query, Action<IServiceCollection>? services = null, Action<AthenaOptions>? configure = null, bool expectErrors = false)
    {
        var json = (await (await CreateExecutorAsync(null, services, configure)).ExecuteAsync(query)).ToJson();

        Assert.True(expectErrors == json.Contains("\"errors\"", StringComparison.Ordinal), json);
        return json;
    }

    private sealed class Forbid(Type entity, string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo info, AthenaColumnUsage used) => !(entityType == entity && info.Name == property);
    }

    private sealed class ZoneMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => entityType == typeof(Log) && property.Name == nameof(Log.Zone) ? AthenaColumnMask.Sha256() : null;
    }

    private sealed class NameMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => entityType == typeof(ZoneInfo) && property.Name == nameof(ZoneInfo.Name) ? AthenaColumnMask.Sha256() : null;
    }

    public class Query
    {
        [UseFiltering(typeof(Log))]
        [UseSorting]
        public IExecutable<ZoneStats> GetZoneStats(IResolverContext context)
            => context.AthenaAggregate<Log, ZoneStats>("logs", g => g
                .Key(s => s.Zone, l => l.Zone)
                .Count(s => s.Count));

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<ZoneStats>> GetPagedStats(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregate<Log, ZoneStats>("logs", g => g
                .Key(s => s.Zone, l => l.Zone)
                .Count(s => s.Count)).ToCollectionSegmentAsync(context, ct);

        public IExecutable<KindStats> GetKindStats(IResolverContext context)
            => context.AthenaAggregate<Log, KindStats>("logs", g => g
                .Key(s => s.Zone, l => l.Zone)
                .Key(s => s.Kind, l => l.Kind)
                .Count(s => s.Count));

        public IExecutable<ZoneStats> GetRollupStats(IResolverContext context)
            => context.AthenaAggregate<Log, ZoneStats>("logs", g => g
                .Key(s => s.Zone, l => l.Zone)
                .Count(s => s.Count)
                .Rollup());

        public IExecutable<ZoneStats> GetUnkeyedStats(IResolverContext context)
            => context.AthenaAggregate<Log, ZoneStats>("logs", g => g.Count(s => s.Count));

        public IExecutable<ZoneLastDay> GetZoneLastDays(IResolverContext context)
            => context.AthenaAggregate<Log, ZoneLastDay>("logs", g => g
                .Key(s => s.Zone, l => l.Zone)
                .Max(s => s.LastDay, l => l.Day));

        public IExecutable<TotalStats> GetTotalStats(IResolverContext context)
            => context.AthenaAggregate<Log, TotalStats>("logs", g => g
                .Count(s => s.Count)
                .Max(s => s.TopZone, l => l.Zone));

        public IExecutable<PlaceStats> GetPlaceStats(IResolverContext context)
            => context.AthenaAggregate<Log, PlaceStats>("logs", g => g
                .Key(s => s.Region, l => l.Region)
                .Key(s => s.Number, l => l.Number)
                .Count(s => s.Count));

        public IExecutable<ZoneDayStats> GetZoneDays(IResolverContext context)
            => context.AthenaAggregate<Log, ZoneDayStats>("logs", g => g
                .Key(s => s.Zone, l => l.Zone)
                .Key(s => s.Day, l => l.Day)
                .Count(s => s.Count));
    }

    public class BrokenQuery
    {
        public IExecutable<BrokenStats> GetBroken(IResolverContext context)
            => context.AthenaAggregate<Log, BrokenStats>("logs", g => g
                .Key(s => s.Zone, l => l.Zone)
                .Count(s => s.Count));
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }

        public string? Kind { get; set; }

        public string? Day { get; set; }

        public string? Region { get; set; }

        public long Number { get; set; }
    }

    public class ZoneStats
    {
        public string? Zone { get; set; }

        public long Count { get; set; }

        [AthenaRelation("zones", nameof(Zone), nameof(ZoneInfo.Id))]
        public ZoneInfo? Info { get; set; }

        [AthenaRelation("zones", nameof(Zone), nameof(ZoneInfo.Id), Predicate = "\"active\" = true")]
        public ZoneInfo? ActiveInfo { get; set; }

        [AthenaRelation("zones", nameof(Zone), nameof(ZoneInfo.Id), Join = true)]
        public ZoneInfo? Joined { get; set; }

        [AthenaRelation("logs", nameof(Zone), nameof(Log.Zone), AllowFullScan = true)]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public List<Log> Logs { get; set; } = [];

        [AthenaRelationAggregate<Log>("logs", nameof(Zone), nameof(Log.Zone))]
        public AthenaAggregateRow? Stats { get; set; }
    }

    public class KindStats
    {
        public string? Zone { get; set; }

        public string? Kind { get; set; }

        public long Count { get; set; }

        [AthenaRelation("zones", nameof(Zone), nameof(ZoneInfo.Id))]
        public ZoneInfo? ZoneInfo { get; set; }
    }

    public class TotalStats
    {
        public long Count { get; set; }

        public string? TopZone { get; set; }

        [AthenaRelation("zones", nameof(TopZone), nameof(ZoneInfo.Id))]
        public ZoneInfo? TopInfo { get; set; }
    }

    public class PlaceStats
    {
        public string? Region { get; set; }

        public long Number { get; set; }

        public long Count { get; set; }

        [AthenaRelation("places", "Region,Number", "Region,Number")]
        public ZoneInfo? Place { get; set; }
    }

    public class ZoneDayStats
    {
        public string? Zone { get; set; }

        public string? Day { get; set; }

        public long Count { get; set; }

        [AthenaRelation("readings", nameof(Zone), nameof(Reading.Zone), ParentPartition = nameof(Day), ChildPartition = nameof(Reading.Day))]
        public List<Reading> Readings { get; set; } = [];

        [AthenaRelation("readings", nameof(Zone), nameof(Reading.Zone))]
        public List<Reading> ReadingsByZone { get; set; } = [];
    }

    public class ZoneLastDay
    {
        public string? Zone { get; set; }

        public string? LastDay { get; set; }

        [AthenaRelation("readings", nameof(Zone), nameof(Reading.Zone), ParentPartition = nameof(LastDay), ChildPartition = nameof(Reading.Day))]
        public List<Reading> Readings { get; set; } = [];
    }

    public class BrokenStats
    {
        public string? Zone { get; set; }

        public long Count { get; set; }

        [AthenaRelation("zones", "Missing", nameof(ZoneInfo.Id))]
        public ZoneInfo? Info { get; set; }
    }

    public class ZoneInfo
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public string? Region { get; set; }

        public long Number { get; set; }

        public bool Active { get; set; }
    }

    public class Reading
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }

        [AthenaPartition]
        public string? Day { get; set; }
    }
}

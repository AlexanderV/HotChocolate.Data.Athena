using System.Text.RegularExpressions;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-09
public partial class RelationJoinTests
{
    // Two zones: the first has a keeper, the second has none. The columns are those the statement selects.
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)") ? new AthenaResultSet(["_col0"], [["2"]]) : Result(sql)
    };

    [GeneratedRegex("^SELECT (?<items>.*?) FROM \"(zones|keepers)\"")]
    private static partial Regex Select();

    private static readonly Dictionary<string, string?[]> s_values = new()
    {
        ["id"] = ["z-1", "z-2"],
        ["name"] = ["Savanna", "Jungle"],
        ["keeperid"] = ["k-1", null],
        ["athena_j1_id"] = ["k-1", null],
        ["athena_j1_name"] = ["Olena", null],
        ["athena_j1_email"] = ["o@zoo", null],
        ["athena_j2_id"] = ["k-1", null],
        ["athena_j2_name"] = ["Olena", null]
    };

    private static AthenaResultSet Result(string sql)
    {
        if (sql.StartsWith("SELECT \"name\", \"id\" FROM \"keepers\"", StringComparison.Ordinal))
        {
            return new AthenaResultSet(["name", "id"], [["Olena", "k-1"]]);
        }

        if (sql.StartsWith("SELECT \"id\", \"keeper\" FROM \"keeper_logs\"", StringComparison.Ordinal))
        {
            return new AthenaResultSet(["id", "keeper"], [["l-1", "k-1"], ["l-2", "k-1"]]);
        }

        var items = Select().Match(sql).Groups["items"].Value
            .Split(", ", StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim('"'))
            .Where(item => !item.Contains(' ') && !item.Contains('('))
            .Select(item => item.Contains("\" AS \"") ? item[(item.LastIndexOf("\" AS \"", StringComparison.Ordinal) + 6)..] : item)
            .Where(s_values.ContainsKey)
            .ToArray();

        return new AthenaResultSet(items, [.. Enumerable.Range(0, 2).Select(row => items.Select(item => s_values[item][row]).ToArray())]);
    }

    [Fact]
    public async Task A_to_one_relation_is_read_with_its_parent()
    {
        var json = await ExecuteAsync("{ zones { name keeper { name } } }");

        Assert.Equal(
            """
            SELECT "name", "keeperid", "athena_j1_name", "athena_j1_id" FROM "zones" LEFT JOIN (SELECT "name" AS "athena_j1_name", "id" AS "athena_j1_id" FROM (SELECT "name", "id", row_number() OVER (PARTITION BY "id") AS "athena_jr" FROM "keepers") WHERE "athena_jr" = 1) AS "athena_j1" ON "athena_j1_id" = "keeperid" LIMIT 100
            """.Trim(),
            Assert.Single(_runner.Statements));

        Assert.Matches("""(?s)"name": "Savanna",\s*"keeper": \{\s*"name": "Olena"\s*\}""", json);

        // A zone without a related row has none, and nothing is asked for it afterwards.
        Assert.Matches("""(?s)"name": "Jungle",\s*"keeper": null""", json);
    }

    [Fact]
    public async Task Only_the_columns_of_the_selection_are_joined()
    {
        await ExecuteAsync("{ zones { keeper { id } } }");

        var sql = Assert.Single(_runner.Statements);

        Assert.Contains("""SELECT "id" AS "athena_j1_id" FROM""", sql);
        Assert.DoesNotContain("email", sql);
    }

    [Fact]
    public async Task A_relation_of_the_joined_row_is_read_by_a_query_of_its_own()
    {
        var json = await ExecuteAsync("{ zones { keeper { name logs { id } } } }");

        Assert.Equal(2, _runner.Statements.Count);
        Assert.Contains("LEFT JOIN", _runner.Statements[0]);
        Assert.Contains("""SELECT "id", "keeper" FROM "keeper_logs" WHERE "keeper" IN ('k-1')""", _runner.Statements[1]);
        Assert.Contains("\"l-2\"", json);
    }

    [Fact]
    public async Task A_relation_that_is_not_selected_costs_no_join()
    {
        await ExecuteAsync("{ zones { name } }");

        Assert.Equal(["""SELECT "name" FROM "zones" LIMIT 100"""], _runner.Statements);
    }

    [Fact]
    public async Task A_unique_key_needs_no_numbering()
    {
        await ExecuteAsync("{ zones { uniqueKeeper { name } } }");

        var sql = Assert.Single(_runner.Statements);

        Assert.Contains("""LEFT JOIN (SELECT "name" AS "athena_j1_name", "id" AS "athena_j1_id" FROM (SELECT "name", "id" FROM "keepers")) AS "athena_j1" ON""", sql);
        Assert.DoesNotContain("row_number", sql);
    }

    [Fact]
    public async Task The_row_filters_of_the_related_table_apply_inside_of_the_join()
    {
        await ExecuteAsync(
            "{ zones { keeper { name } } }",
            configureServices: services => services.AddAthenaRowFilter<Keeper>((filter, _) => filter.Where(k => k.Name, "Olena")));

        Assert.Contains(
            """FROM "keepers" WHERE "name" = 'Olena') WHERE "athena_jr" = 1)""",
            Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_masked_column_of_the_related_table_is_joined_as_the_user_sees_it()
    {
        await ExecuteAsync(
            "{ zones { keeper { name } } }",
            configureServices: services => services.AddScoped<IAthenaColumnMasker>(_ => new Masker(nameof(Keeper.Name))));

        Assert.Contains(
            """SELECT lower(to_hex(sha256(to_utf8("name")))) AS "name", "id", row_number()""",
            Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_column_of_the_related_table_the_user_may_not_read_is_refused()
    {
        var json = await ExecuteAsync(
            "{ zones { keeper { name } } }",
            configureServices: services => services.AddSingleton<IAthenaColumnAuthorizer>(new Deny(nameof(Keeper.Name))),
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_count_of_a_page_does_not_join()
    {
        var json = await ExecuteAsync("{ zonePages { totalCount items { name keeper { name } } } }");

        Assert.Contains("\"totalCount\": 2", json);
        Assert.Contains("LEFT JOIN", _runner.Statements.Single(sql => sql.StartsWith("SELECT \"name\"", StringComparison.Ordinal)));
        Assert.Equal("""SELECT count(*) FROM "zones" """.Trim(), _runner.Statements.Single(sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_parent_filter_and_order_see_the_columns_of_the_parent_only()
    {
        await ExecuteAsync("""{ zones(where: { name: { neq: "x" } }, order: [{ name: ASC }]) { keeper { name } } }""");

        var sql = Assert.Single(_runner.Statements);

        Assert.EndsWith("""ON "athena_j1_id" = "keeperid" WHERE "name" <> 'x' ORDER BY "name" ASC LIMIT 100""", sql);
    }

    [Fact]
    public async Task Two_joined_relations_get_names_of_their_own()
    {
        await ExecuteAsync("{ zones { keeper { name } uniqueKeeper { name } } }");

        var sql = Assert.Single(_runner.Statements);

        Assert.Contains("""AS "athena_j1" ON "athena_j1_id" = "keeperid" LEFT JOIN""", sql);
        Assert.Contains("""AS "athena_j2" ON "athena_j2_id" = "keeperid" """.Trim(), sql);
    }

    // ---- what is left to the query of its own

    [Fact]
    public async Task A_relation_that_is_not_joined_is_read_by_a_query_of_its_own()
    {
        var json = await ExecuteAsync("{ zones { name plainKeeper { name } } }");

        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("JOIN"));
        Assert.Equal(2, _runner.Statements.Count);
        Assert.Contains("\"Olena\"", json);
    }

    [Fact]
    public async Task One_relation_selected_twice_is_joined_once_with_the_columns_of_both_selections()
    {
        var json = await ExecuteAsync("{ zones { a: keeper { name } b: keeper { email } } }");

        var sql = Assert.Single(_runner.Statements);

        Assert.Equal(1, sql.Split("LEFT JOIN").Length - 1);
        Assert.Contains("\"athena_j1_name\"", sql);
        Assert.Contains("\"athena_j1_email\"", sql);
        Assert.Contains("\"Olena\"", json);
        Assert.Contains("\"o@zoo\"", json);
    }

    [Fact]
    public async Task The_switch_of_the_server_reads_every_relation_by_a_query_of_its_own()
    {
        var json = await ExecuteAsync("{ zones { name keeper { name } } }", o => o.JoinRelations = false);

        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("JOIN"));
        Assert.Equal(2, _runner.Statements.Count);
        Assert.Contains("\"Olena\"", json);
    }

    [Fact]
    public async Task The_switch_follows_the_layers_of_the_settings()
    {
        await ExecuteAsync("{ zones { keeper { name } } }", o => o.Entities["Zone"] = new AthenaSettings { JoinRelations = false });

        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("JOIN"));
    }

    [Fact]
    public async Task A_partitioned_related_table_that_nothing_narrows_is_left_to_the_query_of_its_own()
    {
        // The query of its own narrows the table by the keys of the parents and the partitions of the relation.
        var json = await ExecuteAsync("{ zones { name visit { id } } }", expectErrors: true);

        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("JOIN"));
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
    }

    [Fact]
    public async Task A_relation_that_allows_a_full_scan_is_joined_though_the_table_is_partitioned()
    {
        await ExecuteAsync("{ zones { name openVisit { id } } }");

        Assert.Contains("""FROM "visits") WHERE "athena_jr" = 1)""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_masked_key_is_left_to_the_query_of_its_own_which_explains_it()
    {
        var json = await ExecuteAsync(
            "{ zones { keeper { name } } }",
            configureServices: services => services.AddScoped<IAthenaColumnMasker>(_ => new Masker(nameof(Keeper.Id))),
            expectErrors: true);

        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("JOIN"));
        Assert.Contains("is masked", json);
    }

    // ---- the cost

    [Fact]
    public async Task The_scan_of_the_related_table_is_reserved_with_the_query()
    {
        await ExecuteAsync("{ zones { keeper { name } } }", o => o.Entities["Keeper"] = new AthenaSettings { ScanEstimate = 4096 });

        Assert.Equal(4096L, _runner.LastStatement!.ScanEstimate);
    }

    [Fact]
    public async Task The_check_of_the_sources_allows_the_related_table_and_nothing_else()
    {
        // The table of the join is the table of the query's own relation: no AllowedTables needed.
        await ExecuteAsync("{ zones { keeper { name } } }");

        Assert.Single(_runner.Statements);
    }

    // ---- the declaration

    [Fact]
    public async Task A_join_of_a_relation_to_many_rows_is_a_schema_error()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<ManyQuery>(_runner));

        Assert.Contains("reads many rows", ex.Message);
    }

    [Fact]
    public async Task A_unique_key_without_a_join_is_a_schema_error()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<UniqueQuery>(_runner));

        Assert.Contains("UniqueKey", ex.Message);
    }

    [Fact]
    public async Task A_join_cannot_be_narrowed_by_the_partitions_of_the_parents()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<PartitionedQuery>(_runner));

        Assert.Contains("does not narrow", ex.Message);
    }

    // ---- support

    private async Task<string> ExecuteAsync(
        string query,
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null,
        bool expectErrors = false)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());

        var json = (await executor.ExecuteAsync(query)).ToJson();

        if (!expectErrors)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }

        return json;
    }

    private sealed class Masker(string property) : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, System.Reflection.PropertyInfo info)
            => entityType == typeof(Keeper) && info.Name == property ? AthenaColumnMask.Sha256() : null;
    }

    private sealed class Deny(string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo member, AthenaColumnUsage usage)
            => entityType != typeof(Keeper) || member.Name != property;
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Zone>> GetZonePages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Zone>("zones").ToCollectionSegmentAsync(context, ct);
    }

    public class ManyQuery
    {
        public IExecutable<Many> GetMany(IResolverContext context) => context.AthenaQuery<Many>("many");
    }

    public class Many
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("keepers", nameof(Id), nameof(Keeper.Id), Join = true)]
        public List<Keeper> Keepers { get; set; } = [];
    }

    public class UniqueQuery
    {
        public IExecutable<Unique> GetUnique(IResolverContext context) => context.AthenaQuery<Unique>("unique");
    }

    public class Unique
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("keepers", nameof(Id), nameof(Keeper.Id), UniqueKey = true)]
        public Keeper? Keeper { get; set; }
    }

    public class PartitionedQuery
    {
        public IExecutable<Partitioned> GetPartitioned(IResolverContext context) => context.AthenaQuery<Partitioned>("partitioned");
    }

    public class Partitioned
    {
        public string Id { get; set; } = string.Empty;

        public string? Day { get; set; }

        [AthenaRelation("visits", nameof(Id), nameof(Visit.Zone), Join = true, ParentPartition = nameof(Day), ChildPartition = nameof(Visit.Day))]
        public Visit? Visit { get; set; }
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public string? KeeperId { get; set; }

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id), Join = true)]
        public Keeper? Keeper { get; set; }

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id), Join = true, UniqueKey = true)]
        public Keeper? UniqueKeeper { get; set; }

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id))]
        public Keeper? PlainKeeper { get; set; }

        [AthenaRelation("visits", nameof(Id), nameof(Visit.Zone), Join = true)]
        public Visit? Visit { get; set; }

        [AthenaRelation("visits", nameof(Id), nameof(Visit.Zone), Join = true, AllowFullScan = true)]
        public Visit? OpenVisit { get; set; }
    }

    public class Keeper
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public string? Email { get; set; }

        [AthenaRelation("keeper_logs", nameof(Id), nameof(KeeperLog.Keeper))]
        public List<KeeperLog> Logs { get; set; } = [];
    }

    public class KeeperLog
    {
        public string Id { get; set; } = string.Empty;

        public string Keeper { get; set; } = string.Empty;
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;

        [AthenaPartition(Required = true)]
        public string? Day { get; set; }
    }
}

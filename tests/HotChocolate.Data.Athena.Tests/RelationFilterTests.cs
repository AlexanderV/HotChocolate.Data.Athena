using System.Reflection;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-08
public class RelationFilterTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["2"]])
            : new AthenaResultSet(["id"], [["A"], ["B"]])
    };

    [Fact]
    public async Task Some_is_a_semi_join_of_the_related_table()
    {
        await ExecuteAsync("""{ zones(where: { logs: { some: { species: { eq: "lion" } } } }) { id } }""");

        Assert.Equal(
            """SELECT "id" FROM "zones" WHERE EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND ("species" = 'lion')) LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task None_is_the_negation_of_some()
    {
        await ExecuteAsync("""{ zones(where: { logs: { none: { species: { eq: "lion" } } } }) { id } }""");

        Assert.Contains(
            """NOT EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND ("species" = 'lion'))""",
            _runner.Sql);
    }

    [Fact]
    public async Task All_looks_for_a_related_row_that_fails_and_counts_an_unknown_as_failing()
    {
        await ExecuteAsync("""{ zones(where: { logs: { all: { species: { eq: "lion" } } } }) { id } }""");

        Assert.Contains(
            """NOT EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND NOT COALESCE(("species" = 'lion'), false))""",
            _runner.Sql);
    }

    [Fact]
    public async Task Any_asks_whether_there_is_a_related_row()
    {
        await ExecuteAsync("{ zones(where: { logs: { any: true } }) { id } }");
        Assert.Contains("""WHERE EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id") LIMIT""", _runner.Sql);

        await ExecuteAsync("{ zones(where: { logs: { any: false } }) { id } }");
        Assert.Contains("""WHERE NOT EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id") LIMIT""", _runner.Sql);
    }

    [Fact]
    public async Task All_without_a_condition_is_always_true()
    {
        await ExecuteAsync("{ zones(where: { logs: { all: {} } }) { id } }");

        Assert.Contains("WHERE true LIMIT", _runner.Sql);
    }

    [Fact]
    public async Task A_to_one_relation_is_filtered_by_the_fields_of_the_related_row()
    {
        await ExecuteAsync("""{ zones(where: { keeper: { name: { eq: "Olena" } } }) { id } }""");

        Assert.Contains(
            """EXISTS (SELECT 1 FROM "keepers" AS "athena_r" WHERE "id" = "zones"."keeperid" AND ("name" = 'Olena'))""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_conditions_combine_with_the_other_conditions_of_the_filter()
    {
        await ExecuteAsync(
            """{ zones(where: { or: [{ name: { eq: "x" } }, { logs: { some: { species: { eq: "lion" } } } }] }) { id } }""");

        Assert.Contains("""WHERE ("name" = 'x' OR EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND ("species" = 'lion'))) LIMIT""", _runner.Sql);
    }

    [Fact]
    public async Task The_total_count_and_the_pages_filter_the_same_way()
    {
        var json = await ExecuteAsync(
            """{ zonePages(where: { logs: { some: { species: { eq: "lion" } } } }) { totalCount items { id } } }""");

        Assert.All(
            _runner.Statements,
            sql => Assert.Contains("""EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND ("species" = 'lion'))""", sql));
        Assert.Contains("\"totalCount\": 2", json);
    }

    [Fact]
    public async Task The_table_of_the_parent_is_named_without_its_database()
    {
        await ExecuteAsync("""{ zoo(where: { logs: { any: true } }) { id } }""");

        Assert.Contains("""FROM "zoo_db"."zones" WHERE EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id")""", _runner.Sql);
    }

    [Fact]
    public async Task A_table_that_refers_to_itself_is_told_from_its_parent()
    {
        await ExecuteAsync("""{ trees(where: { children: { some: { name: { eq: "x" } } } }) { id } }""");

        // Inside of the subquery the table has a name of its own, the parent keeps the real one.
        Assert.Contains(
            """FROM "trees" WHERE EXISTS (SELECT 1 FROM "trees" AS "athena_r" WHERE "parentid" = "trees"."id" AND ("name" = 'x'))""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_where_of_a_relation_field_may_name_a_relation_of_the_related_table()
    {
        _runner.Statements.Clear();

        var executor = await CreateExecutorAsync();
        var json = (await executor.ExecuteAsync("{ zones { id filteredLogs(where: { zoneRef: { any: true } }) { id } } }")).ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        // The related table is the parent of this query: the subquery is correlated with it.
        Assert.Contains(
            _runner.Statements,
            sql => sql.Contains("""FROM "logs" WHERE EXISTS (SELECT 1 FROM "zones" AS "athena_r" WHERE "id" = "logs"."zone") AND "zone" IN ('A', 'B')""", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_relation_by_partitions_is_joined_by_the_key_and_the_partition()
    {
        await ExecuteAsync("""{ zones(where: { dailyVisits: { some: { day: { eq: "2024-01-15" } } } }) { id } }""");

        Assert.Contains(
            """EXISTS (SELECT 1 FROM "visits" AS "athena_r" WHERE "zone" = "zones"."id" AND "day" = "zones"."day" AND ("day" = '2024-01-15'))""",
            _runner.Sql);

        // The join narrows nothing the engine could prune by: the partition is asked for like with any relation.
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, await ExecuteAsync("{ zones(where: { dailyVisits: { any: true } }) { id } }", expectErrors: true));
    }

    [Fact]
    public async Task Keys_of_other_types_are_compared_as_text()
    {
        await ExecuteAsync("{ zones(where: { numbered: { any: true } }) { id } }");

        Assert.Contains("""WHERE CAST("zone" AS varchar) = "zones"."id")""", _runner.Sql.Replace(" LIMIT 100", ""));
    }

    // ---- what the related table demands

    [Fact]
    public async Task The_row_filters_of_the_related_table_apply_inside_of_the_subquery()
    {
        await ExecuteAsync(
            """{ zones(where: { logs: { any: true } }) { id } }""",
            configureServices: services => services.AddAthenaRowFilter<AnimalLog>((filter, _) => filter.Where(l => l.Species, "public")));

        Assert.Contains(
            """EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "species" = 'public' AND "zone" = "zones"."id")""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_column_of_the_related_table_that_the_user_may_not_filter_by_is_refused()
    {
        var json = await ExecuteAsync(
            """{ zones(where: { logs: { some: { species: { eq: "lion" } } } }) { id } }""",
            configureServices: services => services.AddSingleton<IAthenaColumnAuthorizer>(new Deny(nameof(AnimalLog.Species))),
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_masked_column_of_the_related_table_is_compared_as_the_user_sees_it()
    {
        await ExecuteAsync(
            """{ zones(where: { logs: { some: { species: { eq: "lion" } } } }) { id } }""",
            configureServices: services => services.AddScoped<IAthenaColumnMasker>(_ => new Mask(nameof(AnimalLog.Species), AthenaColumnMask.Sha256())));

        Assert.Contains("""AND ((lower(to_hex(sha256(to_utf8("species"))))) = 'lion'))""", _runner.Sql);
    }

    [Fact]
    public async Task A_masked_key_of_the_related_table_is_refused()
    {
        var json = await ExecuteAsync(
            "{ zones(where: { logs: { any: true } }) { id } }",
            configureServices: services => services.AddScoped<IAthenaColumnMasker>(_ => new Mask(nameof(AnimalLog.Zone), AthenaColumnMask.Sha256())),
            expectErrors: true);

        Assert.Contains("`Zone`, which it is joined by, is masked", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_key_of_the_parent_the_user_may_not_filter_by_is_refused()
    {
        var json = await ExecuteAsync(
            "{ zones(where: { logs: { any: true } }) { name } }",
            configureServices: services => services.AddSingleton<IAthenaColumnAuthorizer>(new Deny(nameof(Zone.Id), AthenaColumnUsage.Filter)),
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
    }

    [Fact]
    public async Task A_masked_key_of_the_parent_is_refused()
    {
        var json = await ExecuteAsync(
            "{ zones(where: { logs: { any: true } }) { name } }",
            configureServices: services => services.AddScoped<IAthenaColumnMasker>(_ => new Mask(nameof(Zone.Id), AthenaColumnMask.Sha256())),
            expectErrors: true);

        Assert.Contains("`Id`, which it is joined by, is masked", json);
    }

    [Fact]
    public async Task A_partitioned_related_table_needs_its_partition_in_the_condition()
    {
        var json = await ExecuteAsync("{ zones(where: { visits: { any: true } }) { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Contains("The filter by `visits` reads a partitioned table", json);
        Assert.Empty(_runner.Statements);

        await ExecuteAsync("""{ zones(where: { visits: { some: { day: { eq: "2024-01-15" } } } }) { id } }""");

        Assert.Contains(
            """EXISTS (SELECT 1 FROM "visits" AS "athena_r" WHERE "zone" = "zones"."id" AND ("day" = '2024-01-15'))""",
            _runner.Sql);
    }

    // COST-19: an or narrows the related table when every branch of it names the partition.
    [Fact]
    public async Task A_partitioned_related_table_is_narrowed_by_an_or_that_restricts_it_in_every_branch()
    {
        await ExecuteAsync("""{ zones(where: { visits: { some: { or: [{ day: { eq: "2024-01-15" } }, { day: { eq: "2024-01-16" } }] } } }) { id } }""");

        Assert.Contains(
            """EXISTS (SELECT 1 FROM "visits" AS "athena_r" WHERE "zone" = "zones"."id" AND (("day" = '2024-01-15' OR "day" = '2024-01-16')))""",
            _runner.Sql);

        var json = await ExecuteAsync(
            """{ zones(where: { visits: { some: { or: [{ day: { eq: "2024-01-15" } }, { id: { eq: "v-1" } }] } } }) { id } }""",
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Contains("The filter by `visits` reads a partitioned table", json);
    }

    [Fact]
    public async Task Under_all_the_partition_does_not_narrow_what_is_read()
    {
        // The rows that fail the condition are looked for: they lie in every partition.
        var json = await ExecuteAsync(
            """{ zones(where: { visits: { all: { day: { eq: "2024-01-15" } } } }) { id } }""",
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
    }

    [Fact]
    public async Task A_relation_that_allows_a_full_scan_needs_no_partition()
    {
        await ExecuteAsync("{ zones(where: { openVisits: { any: true } }) { id } }");

        Assert.Contains("""FROM "visits" AS "athena_r" WHERE "zone" = "zones"."id")""", _runner.Sql);
    }

    // ---- what the server decides

    [Fact]
    public async Task A_relation_that_is_not_filterable_is_not_in_the_schema()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();
        var filter = sdl[sdl.IndexOf("input ZoneFilterInput", StringComparison.Ordinal)..];
        filter = filter[..filter.IndexOf('}')];

        Assert.Contains("logs:", filter);
        Assert.DoesNotContain("secret", filter);
    }

    [Fact]
    public async Task The_number_of_conditions_on_related_tables_is_limited()
    {
        var query = """{ zones(where: { and: [ { logs: { any: true } }, { logs: { any: false } }, { keeper: {} } ] }) { id } }""";

        var json = await ExecuteAsync(query, o => o.FilterLimits.MaxRelationFilters = 2, expectErrors: true);

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
        Assert.Contains("more than 2 conditions on related tables", json);
        Assert.Empty(_runner.Statements);

        await ExecuteAsync(query, o => o.FilterLimits.MaxRelationFilters = 3);
        Assert.Equal(3, _runner.Sql.Split("EXISTS (SELECT 1").Length - 1);
    }

    [Fact]
    public async Task Four_conditions_are_allowed_by_default_and_a_fifth_is_not()
    {
        string Query(int n) => $"{{ zones(where: {{ and: [{string.Join(",", Enumerable.Repeat("{ logs: { any: true } }", n))}] }}) {{ id }} }}";

        await ExecuteAsync(Query(4));

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, await ExecuteAsync(Query(5), expectErrors: true));
    }

    [Fact]
    public async Task Zero_turns_the_filter_by_relations_off()
    {
        var json = await ExecuteAsync("{ zones(where: { logs: { any: true } }) { id } }", o => o.FilterLimits.MaxRelationFilters = 0, expectErrors: true);

        Assert.Contains("A filter by a related table is not available here", json);
    }

    [Fact]
    public async Task The_attribute_of_the_field_replaces_the_limit()
    {
        var json = await ExecuteAsync(
            "{ strictZones(where: { and: [{ logs: { any: true } }, { logs: { any: false } }] }) { id } }",
            expectErrors: true);

        Assert.Contains("more than 1 condition on related tables", json);
    }

    [Fact]
    public async Task The_settings_of_the_entity_replace_the_limit()
    {
        var settings = new AthenaSettings { MaxFilterRelations = 1 };

        var options = new AthenaOptions();
        settings.ApplyTo(options);

        Assert.Equal(1, options.FilterLimits.MaxRelationFilters);

        new AthenaSettings { MaxFilterRelations = AthenaSettings.Unlimited }.ApplyTo(options);
        Assert.Null(options.FilterLimits.MaxRelationFilters);
    }

    [Fact]
    public void A_negative_limit_is_a_configuration_error()
    {
        var options = new AthenaOptions();
        options.FilterLimits.MaxRelationFilters = -1;

        var result = new AthenaOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("MaxRelationFilters", result.FailureMessage);
    }

    // ---- where there is no place for a subquery

    [Fact]
    public async Task A_condition_on_a_related_table_is_not_nested_into_another()
    {
        var json = await ExecuteAsync(
            "{ zones(where: { logs: { some: { zoneRef: { any: true } } } }) { id } }",
            expectErrors: true);

        Assert.Contains("The filter by the relation `zoneRef` is not available here", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_filter_of_an_aggregate_function_has_no_place_for_a_subquery()
    {
        var json = await ExecuteAsync(
            "{ zonesAggregate { count(where: { logs: { any: true } }) } }",
            expectErrors: true);

        Assert.Contains("The filter by the relation `logs` is not available here", json);
    }

    [Fact]
    public async Task The_where_of_an_aggregation_filters_the_rows_it_groups()
    {
        await ExecuteAsync("{ zonesAggregate(where: { logs: { any: true } }) { count } }");

        Assert.Contains("""FROM "zones" WHERE EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id")""", _runner.Sql);
    }

    // ---- the same in C#

    [Fact]
    public async Task The_server_asks_for_related_rows_in_code()
    {
        await ExecuteAsync("{ lionZones { id } }");

        Assert.Equal(
            """SELECT "id" FROM "zones" WHERE EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND "species" = 'lion') LIMIT 100""",
            _runner.Sql);

        await ExecuteAsync("{ zonesWithoutLions { id } }");
        Assert.Contains("""WHERE NOT EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND "species" = 'lion') LIMIT""", _runner.Sql);

        await ExecuteAsync("{ zonesOfLionsOnly { id } }");
        Assert.Contains("""WHERE NOT EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND NOT COALESCE(("species" = 'lion'), false)) LIMIT""", _runner.Sql);

        await ExecuteAsync("{ zonesOfOlena { id } }");
        Assert.Contains("""WHERE EXISTS (SELECT 1 FROM "keepers" AS "athena_r" WHERE "id" = "zones"."keeperid" AND "name" = 'Olena') LIMIT""", _runner.Sql);
    }

    [Fact]
    public async Task The_condition_of_the_server_is_combined_with_the_filter_of_the_client()
    {
        await ExecuteAsync("""{ lionZones(where: { name: { eq: "x" } }) { id } }""");

        Assert.Contains("""WHERE "name" = 'x' AND EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND "species" = 'lion') LIMIT""", _runner.Sql);
    }

    [Fact]
    public async Task The_subquery_of_the_server_follows_the_rules_of_the_related_table()
    {
        // The row filter binds it, the permissions of the client on the columns of its own condition do not.
        await ExecuteAsync(
            "{ lionZones { id } }",
            configureServices: services => services
                .AddAthenaRowFilter<AnimalLog>((filter, _) => filter.Where(l => l.Id, "public"))
                .AddSingleton<IAthenaColumnAuthorizer>(new Deny(nameof(AnimalLog.Species))));

        Assert.Contains("""WHERE "id" = 'public' AND "zone" = "zones"."id" AND "species" = 'lion')""", _runner.Sql);

        // A partitioned table is read with its partition in the condition, or by a relation that allows the full scan.
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, await ExecuteAsync("{ zonesWithVisits { id } }", expectErrors: true));

        await ExecuteAsync("{ zonesWithVisitsOnADay { id } }");
        Assert.Contains("""AND "day" = '2024-01-15')""", _runner.Sql);
    }

    [Fact]
    public async Task A_property_that_is_no_relation_is_refused()
    {
        var executor = await CreateExecutorAsync();

        foreach (var (field, reason) in new[]
        {
            ("wrongNotRelation", "is not declared with [AthenaRelation]"),
            ("wrongManyAsOne", "is a to-many relation: use WhereRelated")
        })
        {
            var result = (await executor.ExecuteAsync($"{{ {field} {{ id }} }}")).ExpectOperationResult();

            Assert.Contains(reason, result.Errors![0].Exception!.Message);
        }
    }

    // ---- the cost

    [Fact]
    public void The_scan_of_a_subquery_comes_on_top_of_the_scan_of_the_query()
    {
        var table = AthenaQueryDefinition.Create(new AthenaTable("zones"), Metadata.AthenaEntityMap.For<Zone>());
        var options = new AthenaOptions { ScanEstimate = 1000 };

        Assert.Equal(1000, AthenaScanEstimate.For(table, options));
        Assert.Equal(1500, AthenaScanEstimate.For(table with { SubqueryScanBytes = 500 }, options));
        Assert.Equal(500, AthenaScanEstimate.For(table with { SubqueryScanBytes = 500 }, new AthenaOptions()));
        Assert.Equal(long.MaxValue, AthenaScanEstimate.For(table with { SubqueryScanBytes = long.MaxValue }, options));
    }

    [Fact]
    public async Task The_scan_of_the_related_table_is_reserved_with_the_query()
    {
        // The related table is known to scan 4 MiB for one day; the parents are not known.
        await ExecuteAsync(
            """{ zones(where: { visits: { some: { day: { eq: "2024-01-15" } } } }) { id } }""",
            o => o.PartitionScanEstimates["day"] = 4 << 20);

        Assert.Equal(4L << 20, _runner.LastStatement!.ScanEstimate);
    }

    // ---- support

    private Task<IRequestExecutor> CreateExecutorAsync(Action<AthenaOptions>? configure = null, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        return TestGateway.BuildAsync(services
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());
    }

    private async Task<string> ExecuteAsync(
        string query,
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null,
        bool expectErrors = false)
    {
        _runner.Statements.Clear();

        var json = (await (await CreateExecutorAsync(configure, configureServices)).ExecuteAsync(query)).ToJson();

        if (!expectErrors)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }

        return json;
    }

    private sealed class Deny(string property, AthenaColumnUsage? only = null) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo member, AthenaColumnUsage usage)
            => member.Name != property || (only is { } usageOnly && usage != usageOnly);
    }

    private sealed class Mask(string property, AthenaColumnMask mask) : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo info) => info.Name == property ? mask : null;
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");

        [UseFiltering]
        public IExecutable<Zone> GetLionZones(IResolverContext context)
            => context.AthenaQuery<Zone>("zones").WhereRelated(context, z => z.Logs, l => l.Species == "lion");

        public IExecutable<Zone> GetZonesWithoutLions(IResolverContext context)
            => context.AthenaQuery<Zone>("zones").WhereRelated(context, z => z.Logs, l => l.Species == "lion", AthenaRelationMatch.None);

        public IExecutable<Zone> GetZonesOfLionsOnly(IResolverContext context)
            => context.AthenaQuery<Zone>("zones").WhereRelated(context, z => z.Logs, l => l.Species == "lion", AthenaRelationMatch.All);

        public IExecutable<Zone> GetZonesOfOlena(IResolverContext context)
            => context.AthenaQuery<Zone>("zones").WhereRelatedOne(context, z => z.Keeper, k => k.Name == "Olena");

        public IExecutable<Zone> GetZonesWithVisits(IResolverContext context)
            => context.AthenaQuery<Zone>("zones").WhereRelated<Zone, Visit>(context, z => z.Visits);

        public IExecutable<Zone> GetZonesWithVisitsOnADay(IResolverContext context)
            => context.AthenaQuery<Zone>("zones").WhereRelated(context, z => z.Visits, v => v.Day == "2024-01-15");

        public IExecutable<Zone> GetWrongNotRelation(IResolverContext context)
            => context.AthenaQuery<Zone>("zones").WhereRelated(context, z => z.Plain);

        public IExecutable<Zone> GetWrongManyAsOne(IResolverContext context)
            => context.AthenaQuery<Zone>("zones").WhereRelatedOne<Zone, List<AnimalLog>>(context, z => z.Logs);

        [UseFiltering]
        [AthenaFilterLimits(MaxRelationFilters = 1)]
        public IExecutable<Zone> GetStrictZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");

        [UseFiltering]
        public IExecutable<Zone> GetZoo(IResolverContext context) => context.AthenaQuery<Zone>("zoo_db.zones");

        [UseFiltering]
        public IExecutable<Tree> GetTrees(IResolverContext context) => context.AthenaQuery<Tree>("trees");

        [UseOffsetPaging(IncludeTotalCount = true)]
        [UseFiltering]
        public Task<CollectionSegment<Zone>> GetZonePages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Zone>("zones").ToCollectionSegmentAsync(context, ct);

        [UseAthenaAggregation<Zone>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetZonesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Zone>("zones").ExecuteAsync(ct);
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public string? KeeperId { get; set; }

        [AthenaRelation("logs", nameof(Id), nameof(AnimalLog.Zone))]
        public List<AnimalLog> Logs { get; set; } = [];

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id))]
        public Keeper? Keeper { get; set; }

        [AthenaRelation("logs", nameof(Id), nameof(AnimalLog.Zone))]
        [UseFiltering]
        public List<AnimalLog> FilteredLogs { get; set; } = [];

        [AthenaRelation("visits", nameof(Id), nameof(Visit.Zone))]
        public List<Visit> Visits { get; set; } = [];

        [AthenaRelation("visits", nameof(Id), nameof(Visit.Zone), AllowFullScan = true)]
        public List<Visit> OpenVisits { get; set; } = [];

        [AthenaRelation("secrets", nameof(Id), nameof(Secret.Zone), Filterable = false)]
        public List<Secret> Secrets { get; set; } = [];

        [AthenaRelation("numbers", nameof(Id), nameof(Number.Zone))]
        public List<Number> Numbered { get; set; } = [];

        [AthenaIgnore]
        public List<AnimalLog> Plain { get; set; } = [];

        public string? Day { get; set; }

        [AthenaRelation("visits", nameof(Id), nameof(Visit.Zone), ParentPartition = nameof(Day), ChildPartition = nameof(Visit.Day))]
        public List<Visit> DailyVisits { get; set; } = [];
    }

    public class AnimalLog
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;

        public string? Species { get; set; }

        [AthenaRelation("zones", nameof(Zone), nameof(RelationFilterTests.Zone.Id))]
        public List<Zone> ZoneRef { get; set; } = [];
    }

    public class Keeper
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;

        [AthenaPartition(Required = true)]
        public string? Day { get; set; }
    }

    public class Secret
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;
    }

    public class Number
    {
        public string Id { get; set; } = string.Empty;

        public long Zone { get; set; }
    }

    public class Tree
    {
        public string Id { get; set; } = string.Empty;

        public string? ParentId { get; set; }

        public string? Name { get; set; }

        [AthenaRelation("trees", nameof(Id), nameof(ParentId))]
        public List<Tree> Children { get; set; } = [];
    }
}

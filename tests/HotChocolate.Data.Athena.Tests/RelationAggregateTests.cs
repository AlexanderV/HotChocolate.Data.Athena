using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// MIX-03: the number and the aggregates of the related rows of each parent, read with one grouped statement.
public class RelationAggregateTests
{
    private readonly FakeRunner _runner;

    // What the engine answers for the grouped statement, when a test cares about the rows.
    private Func<string, AthenaResultSet>? _groups;

    // What the engine answers for everything, when a test brings its own tables.
    private Func<string, AthenaResultSet>? _all;

    public RelationAggregateTests()
        => _runner = new FakeRunner
        {
            Handler = sql => _all?.Invoke(sql) ?? (sql.Contains("\"zones\"")
                ? new AthenaResultSet(["name", "id"], [["Savanna", "A"], ["Jungle", "B"], ["Empty", "C"]])
                : _groups?.Invoke(sql) ?? new AthenaResultSet([], []))
        };

    // ---- the statement

    [Fact]
    public async Task The_related_rows_of_all_parents_are_counted_by_one_statement()
    {
        _groups = _ => new AthenaResultSet(["athena_pk0", "count"], [["A", "2"], ["B", "1"]]);

        var json = await ExecuteAsync("{ zones { name stats { count } } }");

        Assert.Equal(
            [
                """SELECT "name", "id" FROM "zones" LIMIT 100""",
                """SELECT "zone" AS "athena_pk0", count(*) AS "count" FROM "logs" WHERE "zone" IN ('A', 'B', 'C') GROUP BY "zone" LIMIT 1001"""
            ],
            _runner.Statements.OrderByDescending(s => s.StartsWith("SELECT \"name\"", StringComparison.Ordinal)));

        // The zone that has no rows is a group of no rows, it counts none.
        Assert.Matches(@"(?s)""name"": ""Savanna"",\s*""stats"": \{\s*""count"": 2", json);
        Assert.Matches(@"(?s)""name"": ""Jungle"",\s*""stats"": \{\s*""count"": 1", json);
        Assert.Matches(@"(?s)""name"": ""Empty"",\s*""stats"": \{\s*""count"": 0", json);
    }

    [Fact]
    public async Task The_functions_the_client_selects_are_computed_per_parent()
    {
        _groups = _ => new AthenaResultSet(
            ["athena_pk0", "count", "sum_weight", "max_species", "countdistinct_species"],
            [["A", "2", "30.5", "zebra", "2"], ["B", "1", "7", "tiger", "1"]]);

        var json = await ExecuteAsync(
            "{ zones { id stats { count sum { weight } max { species } countDistinct { species } avg { weight } } } }");

        HasStatement(
            """SELECT "zone" AS "athena_pk0", count(*) AS "count", sum("weight") AS "sum_weight", max("species") AS "max_species", count(DISTINCT "species") AS "countdistinct_species", avg("weight") AS "avg_weight" FROM "logs" WHERE "zone" IN ('A', 'B', 'C') GROUP BY "zone" LIMIT 1001""");

        Assert.Matches(@"(?s)""id"": ""A"",\s*""stats"": \{\s*""count"": 2,\s*""sum"": \{\s*""weight"": 30.5", json);
        Assert.Matches(@"(?s)""max"": \{\s*""species"": ""zebra""", json);

        // The zone with no rows counts 0, the sums and the extremes of nothing are null.
        Assert.Matches(@"(?s)""id"": ""C"",\s*""stats"": \{\s*""count"": 0,\s*""sum"": \{\s*""weight"": null\s*\},\s*""max"": \{\s*""species"": null\s*\},\s*""countDistinct"": \{\s*""species"": 0", json);
    }

    [Fact]
    public async Task What_the_client_does_not_select_is_not_computed_and_a_parent_that_is_not_selected_costs_nothing()
    {
        await ExecuteAsync("{ zones { name } }");

        Assert.Equal(["""SELECT "name" FROM "zones" LIMIT 100"""], _runner.Statements);
    }

    [Fact]
    public async Task Only_the_key_of_the_parent_is_read_for_the_relation()
    {
        await ExecuteAsync("{ zones { stats { count } } }");

        Assert.Contains("""SELECT "id" FROM "zones" LIMIT 100""", _runner.Statements);
    }

    [Fact]
    public async Task The_where_of_the_field_filters_the_related_rows()
    {
        await ExecuteAsync("""{ zones { stats(where: { species: { neq: "x" } }) { count } } }""");

        HasStatement(
            """SELECT "zone" AS "athena_pk0", count(*) AS "count" FROM "logs" WHERE "species" <> 'x' AND "zone" IN ('A', 'B', 'C') GROUP BY "zone" LIMIT 1001""");
    }

    [Fact]
    public async Task The_where_of_a_function_filters_the_rows_the_function_sees()
    {
        await ExecuteAsync("""{ zones { stats { count(where: { species: { eq: "lion" } }) sum { weight } } } }""");

        var sql = _runner.Statements.Single(s => s.Contains("\"logs\""));

        Assert.Contains("count(*) FILTER (WHERE \"species\" = 'lion') AS \"count_f", sql);
        Assert.Contains("sum(\"weight\") AS \"sum_weight\"", sql);
    }

    [Fact]
    public async Task Fields_with_other_conditions_are_read_apart()
    {
        _groups = _ => new AthenaResultSet(["athena_pk0", "count"], [["A", "2"]]);

        await ExecuteAsync("""{ zones { lions: stats(where: { species: { eq: "lion" } }) { count } tigers: stats(where: { species: { eq: "tiger" } }) { count } } }""");

        var statements = _runner.Statements.Where(s => s.Contains("\"logs\"")).ToArray();

        Assert.Equal(2, statements.Length);
        Assert.Contains(statements, s => s.Contains("'lion'") && !s.Contains("'tiger'"));
        Assert.Contains(statements, s => s.Contains("'tiger'") && !s.Contains("'lion'"));
    }

    [Fact]
    public async Task The_condition_of_the_server_holds_for_the_aggregate()
    {
        await ExecuteAsync("{ zones { alive { count } } }");

        HasStatement(
            """SELECT "zone" AS "athena_pk0", count(*) AS "count" FROM "logs" WHERE ("alive" = true) AND "zone" IN ('A', 'B', 'C') GROUP BY "zone" LIMIT 1001""");
    }

    [Fact]
    public async Task A_parent_with_no_key_counts_no_rows_and_is_not_in_the_statement()
    {
        _all = sql => sql.Contains("\"camps\"")
            ? new AthenaResultSet(["name", "code"], [["Savanna", "A"], ["Nowhere", null]])
            : new AthenaResultSet(["athena_pk0", "count"], [["A", "3"]]);

        var json = await ExecuteAsync("{ camps { name stats { count } } }");

        Assert.Contains("""WHERE "zone" IN ('A') GROUP BY""", _runner.Statements.Single(s => s.Contains("\"logs\"")));
        Assert.Matches(@"(?s)""name"": ""Savanna"",\s*""stats"": \{\s*""count"": 3", json);
        Assert.Matches(@"(?s)""name"": ""Nowhere"",\s*""stats"": \{\s*""count"": 0", json);

        // No parent has a key: there is nothing to ask.
        _runner.Statements.Clear();
        _all = _ => new AthenaResultSet(["name", "code"], [["Nowhere", null]]);

        json = await ExecuteAsync("{ camps { name stats { count sum { weight } } } }");

        Assert.Single(_runner.Statements);
        Assert.Matches(@"(?s)""stats"": \{\s*""count"": 0,\s*""sum"": \{\s*""weight"": null", json);
    }

    [Fact]
    public async Task A_key_of_several_columns_groups_by_all_of_them()
    {
        _all = sql => sql.Contains("\"shelves\"")
            ? new AthenaResultSet(["id", "region", "number"], [["s-1", "north", "1"], ["s-2", "south", "2"]])
            : new AthenaResultSet(["athena_pk0", "athena_pk1", "count"], [["north", "1", "4"]]);

        var json = await ExecuteAsync("{ shelves { id books { count } } }");

        HasStatement(
            """SELECT "region" AS "athena_pk0", "number" AS "athena_pk1", count(*) AS "count" FROM "books" WHERE ("region", "number") IN (('north', 1), ('south', 2)) GROUP BY "region", "number" LIMIT 1001""");
        Assert.Matches(@"(?s)""id"": ""s-1"",\s*""books"": \{\s*""count"": 4", json);
        Assert.Matches(@"(?s)""id"": ""s-2"",\s*""books"": \{\s*""count"": 0", json);
    }

    [Fact]
    public async Task The_rows_are_read_from_the_partitions_of_the_parents()
    {
        _all = sql => sql.Contains("\"orders\"")
            ? new AthenaResultSet(["id", "day"], [["o-1", "2024-01-01"], ["o-2", "2024-01-02"], ["o-3", "2024-01-02"]])
            : new AthenaResultSet(
                ["athena_pk0", "athena_pp", "count"],
                [
                    ["o-1", "2024-01-01", "1"],
                    ["o-2", "2024-01-02", "2"],
                    // The key of one parent in the partition of another: it belongs to nobody.
                    ["o-1", "2024-01-02", "5"]
                ]);

        var json = await ExecuteAsync("{ orders { id items { count } } }");

        HasStatement(
            """SELECT "orderid" AS "athena_pk0", "day" AS "athena_pp", count(*) AS "count" FROM "items" WHERE "day" IN ('2024-01-01', '2024-01-02') AND "orderid" IN ('o-1', 'o-2', 'o-3') GROUP BY "orderid", "day" LIMIT 1001""");
        Assert.Matches(@"(?s)""id"": ""o-1"",\s*""items"": \{\s*""count"": 1", json);
        Assert.Matches(@"(?s)""id"": ""o-2"",\s*""items"": \{\s*""count"": 2", json);
        Assert.Matches(@"(?s)""id"": ""o-3"",\s*""items"": \{\s*""count"": 0", json);
    }

    [Fact]
    public async Task The_key_of_parents_in_two_partitions_is_asked_once()
    {
        _all = sql => sql.Contains("\"orders\"")
            ? new AthenaResultSet(["id", "day"], [["o-1", "2024-01-01"], ["o-1", "2024-01-02"]])
            : new AthenaResultSet(["athena_pk0", "athena_pp", "count"], [["o-1", "2024-01-01", "1"], ["o-1", "2024-01-02", "4"]]);

        var json = await ExecuteAsync("{ orders { day items { count } } }");

        Assert.Contains("\"orderid\" IN ('o-1') GROUP BY", _runner.Statements.Single(s => s.Contains("\"items\"")));
        Assert.Matches(@"(?s)""day"": ""2024-01-01"",\s*""items"": \{\s*""count"": 1", json);
        Assert.Matches(@"(?s)""day"": ""2024-01-02"",\s*""items"": \{\s*""count"": 4", json);
    }

    [Fact]
    public async Task A_partition_that_is_a_number_is_a_number_in_the_statement_and_in_the_groups()
    {
        _all = sql => sql.Contains("\"ledgers\"")
            ? new AthenaResultSet(["id", "period"], [["l-1", "7"], ["l-2", "8"]])
            : new AthenaResultSet(["athena_pk0", "athena_pp", "count"], [["l-1", "7", "3"], ["l-2", "8", "5"]]);

        var json = await ExecuteAsync("{ ledgers { id entries { count } } }");

        HasStatement(
            """SELECT "ledgerid" AS "athena_pk0", "period" AS "athena_pp", count(*) AS "count" FROM "entries" WHERE "period" IN (7, 8) AND "ledgerid" IN ('l-1', 'l-2') GROUP BY "ledgerid", "period" LIMIT 1001""");
        Assert.Matches(@"(?s)""id"": ""l-1"",\s*""entries"": \{\s*""count"": 3", json);
        Assert.Matches(@"(?s)""id"": ""l-2"",\s*""entries"": \{\s*""count"": 5", json);
    }

    [Fact]
    public async Task A_partitioned_child_table_needs_a_filter_on_a_partition_unless_the_relation_allows_a_scan()
    {
        _all = sql => sql.Contains("\"zones\"")
            ? new AthenaResultSet(["id"], [["A"]])
            : new AthenaResultSet(["athena_pk0", "count"], [["A", "1"]]);

        var json = await ExecuteAsync("{ zones { visits { count } } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);

        _runner.Statements.Clear();
        json = await ExecuteAsync("""{ zones { visits(where: { day: { eq: "2024-01-15" } }) { count } openVisits { count } } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Contains(_runner.Statements, s => s.Contains("\"day\" = '2024-01-15'") && s.Contains("GROUP BY \"zone\""));
        Assert.Contains(_runner.Statements, s => !s.Contains("\"day\"") && s.Contains("GROUP BY \"zone\""));
    }

    [Fact]
    public async Task More_groups_than_the_limit_allows_are_an_error_and_not_a_cut_off_result()
    {
        _groups = _ => new AthenaResultSet(["athena_pk0", "count"], [["A", "2"], ["B", "1"], ["C", "5"]]);

        var json = await TestGateway.ExecuteAsync<Query>("{ zones { stats { count } } }", _runner, o => { o.MaxLimit = 2; o.DefaultLimit = 2; });

        Assert.True(json.Contains(AthenaErrorCodes.ResultTruncated), json);
    }

    [Fact]
    public async Task As_many_groups_as_the_limit_allows_are_a_result()
    {
        _groups = _ => new AthenaResultSet(["athena_pk0", "count"], [["A", "2"], ["B", "1"], ["C", "5"]]);

        var json = await TestGateway.ExecuteAsync<Query>("{ zones { stats { count } } }", _runner, o => { o.MaxLimit = 3; o.DefaultLimit = 3; });

        Assert.DoesNotContain("errors", json);
        Assert.Matches(@"(?s)""stats"": \{\s*""count"": 5", json);
    }

    [Fact]
    public async Task The_counts_of_no_rows_are_zero_whatever_the_count()
    {
        _groups = _ => new AthenaResultSet(["athena_pk0", "count"], [["A", "2"]]);

        var json = await ExecuteAsync("{ zones { id stats { approxDistinct { species } countIf { alive } countDistinct { species } sum { weight } } } }");

        Assert.Matches(
            @"(?s)""id"": ""C"",\s*""stats"": \{\s*""approxDistinct"": \{\s*""species"": 0\s*\},\s*""countIf"": \{\s*""alive"": 0\s*\},\s*""countDistinct"": \{\s*""species"": 0\s*\},\s*""sum"": \{\s*""weight"": null",
            json);
    }

    [Fact]
    public async Task A_batch_that_is_too_long_for_a_statement_is_read_by_parts_a_group_in_one_of_them()
    {
        var ids = Enumerable.Range(1, 40).Select(i => $"z{i:00}").ToArray();

        _all = sql => sql.Contains("\"zones\"")
            ? new AthenaResultSet(["id"], ids.Select(id => (IReadOnlyList<string?>)[id]).ToList())
            : new AthenaResultSet(
                ["athena_pk0", "count"],
                System.Text.RegularExpressions.Regex.Matches(sql, @"'(z\d+)'").Select(m => (IReadOnlyList<string?>)[m.Groups[1].Value, "2"]).ToList());

        var json = await TestGateway.ExecuteAsync<Query>("{ zones { id stats { count } } }", _runner, o => o.MaxQueryLength = 250);

        Assert.DoesNotContain("errors", json);

        var parts = _runner.Statements.Where(sql => sql.Contains("\"logs\"")).ToArray();

        Assert.True(parts.Length > 1);
        Assert.All(parts, sql => Assert.True(sql.Length <= 250, sql));
        Assert.Equal(
            ids,
            parts.SelectMany(sql => System.Text.RegularExpressions.Regex.Matches(sql, @"'(z\d+)'").Select(m => m.Groups[1].Value)).Order());

        using var document = System.Text.Json.JsonDocument.Parse(json);

        Assert.All(
            document.RootElement.GetProperty("data").GetProperty("zones").EnumerateArray(),
            zone => Assert.Equal(2, zone.GetProperty("stats").GetProperty("count").GetInt64()));
    }

    // ---- rights and masks

    [Fact]
    public async Task The_column_of_a_function_needs_the_right_to_be_aggregated()
    {
        var json = await ExecuteAsync(
            "{ zones { stats { sum { weight } } } }",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Aggregate, nameof(AnimalLog.Weight))));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.DoesNotContain(_runner.Statements, s => s.Contains("\"logs\""));

        // The count asks for no column.
        _runner.Statements.Clear();
        json = await ExecuteAsync(
            "{ zones { stats { count } } }",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Aggregate, nameof(AnimalLog.Weight))));

        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task The_where_of_the_field_needs_the_right_to_filter()
    {
        var json = await ExecuteAsync(
            """{ zones { stats(where: { species: { eq: "x" } }) { count } } }""",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Filter, nameof(AnimalLog.Species))));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
    }

    [Fact]
    public async Task A_masked_column_is_aggregated_by_its_mask()
    {
        await ExecuteAsync(
            "{ zones { stats { max { species } } } }",
            services => services.AddScoped<IAthenaColumnMasker>(_ => new SpeciesMasker()));

        var sql = _runner.Statements.Single(s => s.Contains("\"logs\""));

        Assert.DoesNotContain("max(\"species\")", sql);
        Assert.Contains("max(", sql);
    }

    [Fact]
    public async Task The_row_filters_of_the_server_hold_for_the_aggregate()
    {
        await ExecuteAsync(
            "{ zones { stats { count } } }",
            services => services.AddAthenaRowFilter<AnimalLog>((filter, _) => filter.Where(l => l.Species, "lion")));

        HasStatement(
            """SELECT "zone" AS "athena_pk0", count(*) AS "count" FROM "logs" WHERE "species" = 'lion' AND "zone" IN ('A', 'B', 'C') GROUP BY "zone" LIMIT 1001""");
    }

    // ---- the schema

    [Fact]
    public async Task The_aggregate_is_an_object_without_keys_and_groups()
    {
        var schema = await SchemaAsync();

        var field = Block(schema, "type Zone");

        Assert.Contains("stats(where: AnimalLogFilterInput", field);
        Assert.Contains("): ZoneStatsAggregate!", field);

        var type = Block(schema, "type ZoneStatsAggregate");

        Assert.Contains("count(", type);
        Assert.Contains("sum: ZoneStatsSumFields", type);
        Assert.DoesNotContain("keys", type);
        Assert.DoesNotContain("rolledUp", type);

        // The parents are neither filtered nor sorted by an aggregate.
        Assert.DoesNotContain("stats", Block(schema, "input ZoneFilterInput"));
        Assert.DoesNotContain("stats", Block(schema, "input ZoneSortInput"));
    }

    [Fact]
    public async Task The_field_weighs_as_much_as_the_table_of_the_relation()
    {
        var executor = await CreateExecutorAsync(typeof(Query), configure: b => b.AddAthenaCostWeights(o => o.Table("logs", 40)));

        var weight = System.Text.RegularExpressions.Regex.Match(
            Block(executor.Schema.ToString().ReplaceLineEndings("\n"), "type Zone"),
            @"(?s)\nstats\(.*?@cost\(weight: ""(\d+)""\)");

        Assert.True(weight.Success);
        Assert.Equal("40", weight.Groups[1].Value);
    }

    [Fact]
    public async Task The_settings_say_what_the_client_may_aggregate()
    {
        var schema = await SchemaAsync();

        var type = Block(schema, "type NarrowAggregate");

        Assert.Contains("count", type);
        Assert.Contains("max: ", type);
        Assert.DoesNotContain("sum", type);
        Assert.DoesNotContain("countDistinct", type);
        Assert.StartsWith("weight(", Block(schema, "type NarrowMaxFields"));
        Assert.DoesNotContain("species", Block(schema, "type NarrowMaxFields"));
    }

    [Fact]
    public async Task The_type_of_the_property_has_to_be_the_aggregate_row()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaAsync(typeof(WrongTypeQuery)));

        Assert.Contains("AthenaAggregateRow", error.Message);
    }

    [Fact]
    public async Task What_is_for_the_rows_themselves_has_no_meaning_for_the_aggregate()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaAsync(typeof(JoinQuery)));

        Assert.Contains("Join", error.Message);
        Assert.Contains("MaxPerParent", error.Message);
    }

    [Fact]
    public async Task A_relation_that_is_not_a_declaration_of_the_table_is_an_error_of_the_schema()
    {
        var keys = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaAsync(typeof(KeyQuery)));

        Assert.Contains("Nothing", keys.Message);

        var types = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaAsync(typeof(KeyTypeQuery)));

        Assert.Contains("cannot be compared", types.Message);
    }

    [Theory]
    [InlineData(typeof(MismatchQuery), "do not match")]
    [InlineData(typeof(NegativeQuery), "must not be negative")]
    [InlineData(typeof(NoTableQuery), "table")]
    public async Task A_declaration_that_does_not_hold_is_an_error_of_the_schema(Type query, string message)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaAsync(query));

        Assert.Contains(message, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Nothing_to_compute_is_an_error_of_the_schema()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaAsync(typeof(NothingQuery)));

        Assert.Contains("nothing to return", error.Message);
    }

    [Fact]
    public async Task The_aggregate_field_takes_no_row_of_the_entity_for_a_column()
    {
        var map = Metadata.AthenaEntityMap.For<Zone>();

        Assert.DoesNotContain(map.Columns, c => c.Property.Name is nameof(Zone.Stats) or nameof(Zone.Alive));

        await ExecuteAsync("{ zones { id name } }");

        Assert.Equal(["""SELECT "id", "name" FROM "zones" LIMIT 100"""], _runner.Statements);
    }

    // ---- support

    private void HasStatement(string expected)
        => Assert.True(_runner.Statements.Contains(expected), "Expected:\n" + expected + "\nStatements:\n" + string.Join("\n", _runner.Statements));

    private async Task<string> SchemaAsync(Type? query = null)
        => (await CreateExecutorAsync(query ?? typeof(Query))).Schema.ToString().ReplaceLineEndings("\n");

    private async Task<string> ExecuteAsync(string query, Action<IServiceCollection>? services = null)
        => (await (await CreateExecutorAsync(typeof(Query), services)).ExecuteAsync(query)).ToJson();

    private Task<IRequestExecutor> CreateExecutorAsync(
        Type query,
        Action<IServiceCollection>? services = null,
        Action<IRequestExecutorBuilder>? configure = null)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);

        services?.Invoke(collection);

        var builder = collection
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType(query)
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering()
            .AddAthenaSorting();

        configure?.Invoke(builder);

        return TestGateway.BuildAsync(builder);
    }

    private static string Block(string schema, string start)
    {
        var index = schema.IndexOf(start + " ", StringComparison.Ordinal);
        Assert.True(index >= 0, $"`{start}` is not in the schema.");

        var block = schema[(index + start.Length + 1)..];
        block = block[(block.IndexOf('{') + 1)..];

        return string.Join('\n', block[..block.IndexOf('}')].Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");

        public IExecutable<Camp> GetCamps(IResolverContext context) => context.AthenaQuery<Camp>("camps");

        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

        public IExecutable<Shelf> GetShelves(IResolverContext context) => context.AthenaQuery<Shelf>("shelves");

        public IExecutable<Ledger> GetLedgers(IResolverContext context) => context.AthenaQuery<Ledger>("ledgers");
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        [AthenaRelationAggregate<AnimalLog>("logs", nameof(Id), nameof(AnimalLog.Zone))]
        public AthenaAggregateRow? Stats { get; set; }

        [AthenaRelationAggregate<AnimalLog>("logs", nameof(Id), nameof(AnimalLog.Zone), Predicate = "\"alive\" = true")]
        public AthenaAggregateRow? Alive { get; set; }

        [AthenaRelationAggregate<AnimalLog>(
            "logs",
            nameof(Id),
            nameof(AnimalLog.Zone),
            Name = "Narrow",
            Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Max,
            AggregateFields = [nameof(AnimalLog.Weight)])]
        public AthenaAggregateRow? NarrowStats { get; set; }

        [AthenaRelationAggregate<Visit>("visits", nameof(Id), nameof(Visit.Zone))]
        public AthenaAggregateRow? Visits { get; set; }

        [AthenaRelationAggregate<Visit>("visits", nameof(Id), nameof(Visit.Zone), AllowFullScan = true)]
        public AthenaAggregateRow? OpenVisits { get; set; }
    }

    // The key is nullable: a camp may be in no zone.
    public class Camp
    {
        public string? Name { get; set; }

        public string? Code { get; set; }

        [AthenaRelationAggregate<AnimalLog>("logs", nameof(Code), nameof(AnimalLog.Zone))]
        public AthenaAggregateRow? Stats { get; set; }
    }

    public class AnimalLog
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;

        public string? Species { get; set; }

        public decimal? Weight { get; set; }

        public bool Alive { get; set; }
    }

    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }
    }

    // A key of two columns.
    public class Shelf
    {
        public string Id { get; set; } = string.Empty;

        public string Region { get; set; } = string.Empty;

        public int Number { get; set; }

        [AthenaRelationAggregate<Book>("books", "Region,Number", "Region,Number")]
        public AthenaAggregateRow? Books { get; set; }
    }

    public class Book
    {
        public string Id { get; set; } = string.Empty;

        public string Region { get; set; } = string.Empty;

        public int Number { get; set; }
    }

    // The rows are in the partition of their parent.
    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public string? Day { get; set; }

        [AthenaRelationAggregate<Item>("items", nameof(Id), nameof(Item.OrderId), ParentPartition = nameof(Day), ChildPartition = nameof(Item.Day))]
        public AthenaAggregateRow? Items { get; set; }
    }

    public class Item
    {
        public string Sku { get; set; } = string.Empty;

        public string OrderId { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }
    }

    // The rows are in the partition of their parent, and the partition is a number.
    public class Ledger
    {
        public string Id { get; set; } = string.Empty;

        public int Period { get; set; }

        [AthenaRelationAggregate<Entry>("entries", nameof(Id), nameof(Entry.LedgerId), ParentPartition = nameof(Period), ChildPartition = nameof(Entry.Period))]
        public AthenaAggregateRow? Entries { get; set; }
    }

    public class Entry
    {
        public string LedgerId { get; set; } = string.Empty;

        [AthenaPartition]
        public int Period { get; set; }
    }

    public class MismatchQuery
    {
        public IExecutable<Mismatch> GetItems(IResolverContext context) => context.AthenaQuery<Mismatch>("zones");
    }

    public class Mismatch
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        [AthenaRelationAggregate<AnimalLog>("logs", "Id,Name", nameof(AnimalLog.Zone))]
        public AthenaAggregateRow? Stats { get; set; }
    }

    public class NegativeQuery
    {
        public IExecutable<Negative> GetItems(IResolverContext context) => context.AthenaQuery<Negative>("zones");
    }

    public class Negative
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelationAggregate<AnimalLog>("logs", nameof(Id), nameof(AnimalLog.Zone), MaxPerParent = -1)]
        public AthenaAggregateRow? Stats { get; set; }
    }

    public class NoTableQuery
    {
        public IExecutable<NoTable> GetItems(IResolverContext context) => context.AthenaQuery<NoTable>("zones");
    }

    public class NoTable
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelationAggregate<AnimalLog>(" ", nameof(Id), nameof(AnimalLog.Zone))]
        public AthenaAggregateRow? Stats { get; set; }
    }

    public class WrongTypeQuery
    {
        public IExecutable<WrongType> GetItems(IResolverContext context) => context.AthenaQuery<WrongType>("zones");
    }

    public class WrongType
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelationAggregate<AnimalLog>("logs", nameof(Id), nameof(AnimalLog.Zone))]
        public int? Stats { get; set; }
    }

    public class JoinQuery
    {
        public IExecutable<JoinType> GetItems(IResolverContext context) => context.AthenaQuery<JoinType>("zones");
    }

    public class JoinType
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelationAggregate<AnimalLog>("logs", nameof(Id), nameof(AnimalLog.Zone), MaxPerParent = 5)]
        public AthenaAggregateRow? Stats { get; set; }
    }

    public class KeyQuery
    {
        public IExecutable<KeyType> GetItems(IResolverContext context) => context.AthenaQuery<KeyType>("zones");
    }

    public class KeyType
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelationAggregate<AnimalLog>("logs", "Nothing", nameof(AnimalLog.Zone))]
        public AthenaAggregateRow? Stats { get; set; }
    }

    public class KeyTypeQuery
    {
        public IExecutable<KeyTypeType> GetItems(IResolverContext context) => context.AthenaQuery<KeyTypeType>("zones");
    }

    public class KeyTypeType
    {
        public DateTime Id { get; set; }

        [AthenaRelationAggregate<AnimalLog>("logs", nameof(Id), nameof(AnimalLog.Zone))]
        public AthenaAggregateRow? Stats { get; set; }
    }

    public class NothingQuery
    {
        public IExecutable<NothingType> GetItems(IResolverContext context) => context.AthenaQuery<NothingType>("zones");
    }

    public class NothingType
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelationAggregate<AnimalLog>("logs", nameof(Id), nameof(AnimalLog.Zone), Functions = AthenaAggregateFunctions.None)]
        public AthenaAggregateRow? Stats { get; set; }
    }

    private sealed class Forbid(AthenaColumnUsage usage, string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo info, AthenaColumnUsage used)
            => !(used == usage && entityType == typeof(AnimalLog) && info.Name == property);
    }

    private sealed class SpeciesMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, System.Reflection.PropertyInfo property)
            => entityType == typeof(AnimalLog) && property.Name == nameof(AnimalLog.Species) ? AthenaColumnMask.Null : null;
    }
}

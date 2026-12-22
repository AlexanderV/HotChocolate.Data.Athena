using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// MIX-10: a relation in `keys` of a client-shaped aggregation: the key the groups are made of leads to the related rows.
public class AggregationKeyRelationTests
{
    private readonly FakeRunner _runner = new() { Handler = Answer };

    // What the engine answers, by the table the statement reads and the groups it makes.
    private static AthenaResultSet Answer(string sql)
        => sql.Contains("FROM \"customers\"", StringComparison.Ordinal) || sql.Contains("FROM \"places\"", StringComparison.Ordinal)
            ? new AthenaResultSet(["id", "name", "region", "number"], [["A", "Acme", "eu", "1"], ["B", "Bolt", "eu", "2"]])
            : sql.Contains("FROM \"readings\"", StringComparison.Ordinal)
                ? new AthenaResultSet(["id", "customer", "day"], [["r-1", "A", "2024-01-15"], ["r-2", "B", "2024-01-16"], ["r-3", "A", "2024-01-16"]])
                : sql.Contains("athena_pk0", StringComparison.Ordinal)
                    ? new AthenaResultSet(["athena_pk0", "count"], [["A", "3"], ["B", "1"]])
                    : sql.Contains("row_number()", StringComparison.Ordinal)
                        ? new AthenaResultSet(["id", "customer"], [["s-1", "A"], ["s-2", "A"], ["s-3", "B"]])
                        : sql.Contains("GROUP BY ROLLUP", StringComparison.Ordinal)
                            ? new AthenaResultSet(["k_customer", "count"], [["A", "3"], ["B", "1"], [null, "4"]])
                            : sql.Contains("GROUP BY \"customer\", \"day\"", StringComparison.Ordinal)
                                ? new AthenaResultSet(["k_customer", "k_day", "count"], [["A", "2024-01-15", "2"], ["B", "2024-01-16", "1"], ["A", "2024-01-16", "1"], ["C", null, "1"]])
                                : sql.Contains("GROUP BY \"customer\", \"kind\"", StringComparison.Ordinal)
                                    ? new AthenaResultSet(["k_customer", "k_kind", "count"], [["A", "x", "2"], ["A", "y", "1"], ["B", "x", "1"]])
                                    : sql.Contains("GROUP BY \"region\", \"number\"", StringComparison.Ordinal)
                                        ? new AthenaResultSet(["k_region", "k_number", "count"], [["eu", "1", "3"], ["eu", "2", "1"], ["eu", "3", "2"], [null, "4", "1"]])
                                        : sql.Contains("GROUP BY \"kind\"", StringComparison.Ordinal)
                                            ? new AthenaResultSet(["k_kind", "count"], [["x", "3"], ["y", "1"]])
                                            : sql.Contains("GROUP BY \"customer\"", StringComparison.Ordinal)
                                                ? new AthenaResultSet(["k_customer", "count"], [["A", "3"], ["B", "1"]])
                                                : new AthenaResultSet(["count"], [["4"]]);

    // ---- the row of the reference table

    [Fact]
    public async Task The_key_the_groups_are_made_of_leads_to_the_related_row_and_all_groups_are_read_by_one_statement()
    {
        var json = await ExecuteAsync("{ salesAggregate(groupBy: [CUSTOMER]) { keys { customer buyer { id name } } count } }");

        Assert.Equal(2, _runner.Statements.Count);
        Assert.Equal("""SELECT "customer" AS "k_customer", count(*) AS "count" FROM "sales" GROUP BY "customer" LIMIT 100""", _runner.Statements[0]);
        Assert.StartsWith("""SELECT "id", "name" FROM "customers" WHERE "id" IN (""", _runner.Statements[1], StringComparison.Ordinal);
        Assert.EndsWith(") LIMIT 1001", _runner.Statements[1], StringComparison.Ordinal);
        Assert.Equal(["A", "B"], InList(_runner.Statements[1]));

        var groups = Groups(json, "salesAggregate");

        Assert.Equal("Acme", groups[0].GetProperty("keys").GetProperty("buyer").GetProperty("name").GetString());
        Assert.Equal("Bolt", groups[1].GetProperty("keys").GetProperty("buyer").GetProperty("name").GetString());
        Assert.Equal(3, groups[0].GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task The_key_is_read_though_the_client_did_not_select_it()
    {
        var json = await ExecuteAsync("{ salesAggregate(groupBy: [CUSTOMER]) { keys { buyer { name } } } }");

        Assert.Equal("""SELECT "customer" AS "k_customer" FROM "sales" GROUP BY "customer" LIMIT 100""", _runner.Statements[0]);
        Assert.Equal("Acme", Groups(json, "salesAggregate")[0].GetProperty("keys").GetProperty("buyer").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_relation_that_is_not_selected_is_not_read()
    {
        await ExecuteAsync("{ salesAggregate(groupBy: [CUSTOMER]) { keys { customer } count } }");

        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task A_group_the_request_did_not_make_by_the_key_has_no_related_row_and_none_is_asked_for()
    {
        var json = await ExecuteAsync("{ salesAggregate(groupBy: [KIND]) { keys { kind buyer { name } } count } }");

        Assert.Single(_runner.Statements);
        Assert.All(Groups(json, "salesAggregate"), g => Assert.Equal(JsonValueKind.Null, g.GetProperty("keys").GetProperty("buyer").ValueKind));

        // The totals are a group without keys.
        json = await ExecuteAsync("{ salesAggregate(groupBy: []) { keys { buyer { name } } count } }");

        Assert.Equal(JsonValueKind.Null, Groups(json, "salesAggregate")[0].GetProperty("keys").GetProperty("buyer").ValueKind);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("customers", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_group_whose_key_is_null_has_no_related_row_and_its_key_is_not_asked_for()
    {
        var json = await ExecuteAsync("{ salesAggregate(groupBy: [CUSTOMER], grouping: ROLLUP) { keys { customer buyer { name } } } }");

        var groups = Groups(json, "salesAggregate");

        // The third group is the subtotal: its key is null.
        Assert.Equal(JsonValueKind.Null, groups[2].GetProperty("keys").GetProperty("customer").ValueKind);
        Assert.Equal(JsonValueKind.Null, groups[2].GetProperty("keys").GetProperty("buyer").ValueKind);
        Assert.Equal(["A", "B"], InList(_runner.Statements.Single(sql => sql.Contains("\"customers\"", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task The_same_key_in_several_groups_is_read_once()
    {
        var json = await ExecuteAsync("{ salesAggregate(groupBy: [CUSTOMER, KIND]) { keys { customer kind buyer { name } } } }");

        Assert.Equal(["A", "B"], InList(_runner.Statements.Single(sql => sql.Contains("\"customers\"", StringComparison.Ordinal))));

        var groups = Groups(json, "salesAggregate");

        Assert.Equal("Acme", groups[0].GetProperty("keys").GetProperty("buyer").GetProperty("name").GetString());
        Assert.Equal("Acme", groups[1].GetProperty("keys").GetProperty("buyer").GetProperty("name").GetString());
        Assert.Equal("Bolt", groups[2].GetProperty("keys").GetProperty("buyer").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_key_of_several_columns_leads_to_the_row_that_matches_all_of_them()
    {
        var json = await ExecuteAsync("{ salesAggregate(groupBy: [REGION, NUMBER]) { keys { region number place { id name } } } }");

        var statement = _runner.Statements.Single(sql => sql.Contains("\"places\"", StringComparison.Ordinal));

        Assert.Contains("(\"region\", \"number\") IN (", statement, StringComparison.Ordinal);

        var groups = Groups(json, "salesAggregate");

        // The row that has region `eu` and number 1, the one with number 2, none for number 3, and a group without a region has none.
        Assert.Equal("Acme", groups[0].GetProperty("keys").GetProperty("place").GetProperty("name").GetString());
        Assert.Equal("Bolt", groups[1].GetProperty("keys").GetProperty("place").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, groups[2].GetProperty("keys").GetProperty("place").ValueKind);
        Assert.Equal(JsonValueKind.Null, groups[3].GetProperty("keys").GetProperty("place").ValueKind);
        Assert.DoesNotContain("NULL", statement, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_relation_to_many_rows_has_the_rows_of_the_key_of_each_group_with_skip_and_take_for_every_group()
    {
        var json = await ExecuteAsync("{ salesAggregate(groupBy: [CUSTOMER]) { keys { customer orders(skip: 1, take: 2) { id } } } }");

        var statement = _runner.Statements.Single(sql => sql.Contains("row_number()", StringComparison.Ordinal));

        Assert.Contains("PARTITION BY \"customer\"", statement, StringComparison.Ordinal);

        var groups = Groups(json, "salesAggregate");

        Assert.Equal(["s-1", "s-2"], groups[0].GetProperty("keys").GetProperty("orders").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        Assert.Equal(["s-3"], groups[1].GetProperty("keys").GetProperty("orders").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task The_aggregate_of_the_related_rows_of_a_relation_is_read_by_one_grouped_statement()
    {
        var json = await ExecuteAsync("{ salesAggregate(groupBy: [CUSTOMER]) { keys { customer buyerStats { count } } } }");

        Assert.Equal(2, _runner.Statements.Count);
        Assert.Contains("athena_pk0", _runner.Statements[1], StringComparison.Ordinal);

        var groups = Groups(json, "salesAggregate");

        Assert.Equal(3, groups[0].GetProperty("keys").GetProperty("buyerStats").GetProperty("count").GetInt32());
        Assert.Equal(1, groups[1].GetProperty("keys").GetProperty("buyerStats").GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task A_relation_that_asks_for_a_join_is_read_by_a_statement_of_its_own()
    {
        var json = await ExecuteAsync("{ salesAggregate(groupBy: [CUSTOMER]) { keys { joined { name } } } }");

        Assert.Equal(2, _runner.Statements.Count);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("JOIN", StringComparison.Ordinal));
        Assert.Equal("Acme", Groups(json, "salesAggregate")[0].GetProperty("keys").GetProperty("joined").GetProperty("name").GetString());
    }

    [Fact]
    public async Task The_condition_of_the_server_on_the_related_rows_holds()
    {
        await ExecuteAsync("{ salesAggregate(groupBy: [CUSTOMER]) { keys { activeBuyer { name } } } }");

        Assert.Contains("\"active\" = true", _runner.Statements.Single(sql => sql.Contains("\"customers\"", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_partition_of_the_group_narrows_the_partitioned_reference_table()
    {
        var json = await ExecuteAsync(
            "{ salesAggregate(groupBy: [CUSTOMER, DAY]) { keys { customer day readings { id } } } }",
            configure: o => o.RequirePartitionFilter = true);

        // The lists are in the order the groups asked, which is the order they were resolved in.
        Assert.Equal(
            """SELECT "id", "customer", "day" FROM "readings" WHERE "day" IN ('2024-01-15', '2024-01-16') AND "customer" IN ('A', 'B') LIMIT 1001""",
            Sorted(_runner.Statements.Last()));

        var groups = Groups(json, "salesAggregate");

        Assert.Equal(["r-1"], groups[0].GetProperty("keys").GetProperty("readings").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        Assert.Equal(["r-2"], groups[1].GetProperty("keys").GetProperty("readings").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        Assert.Equal(["r-3"], groups[2].GetProperty("keys").GetProperty("readings").EnumerateArray().Select(r => r.GetProperty("id").GetString()));

        // The group that is in no partition has no readings and asks for none.
        Assert.Empty(groups[3].GetProperty("keys").GetProperty("readings").EnumerateArray());
        Assert.DoesNotContain("'C'", _runner.Statements.Last(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_groups_of_a_connection_have_the_related_rows_too()
    {
        var json = await ExecuteAsync("{ pagedAggregate(groupBy: [CUSTOMER], first: 2) { nodes { keys { customer buyer { name } } } } }");

        Assert.Contains("Acme", json, StringComparison.Ordinal);
        Assert.Contains("Bolt", json, StringComparison.Ordinal);
        Assert.Equal(["A", "B"], InList(_runner.Statements.Single(sql => sql.Contains("\"customers\"", StringComparison.Ordinal))));
    }

    // ---- what the related table says

    [Fact]
    public async Task A_key_that_is_masked_for_the_client_refuses_the_relation_and_nothing_is_read_for_it()
    {
        var json = await ExecuteAsync(
            "{ salesAggregate(groupBy: [CUSTOMER]) { keys { customer buyer { name } } } }",
            services: s => s.AddSingleton<IAthenaColumnMasker, CustomerMasker>());

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json, StringComparison.Ordinal);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("\"customers\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_masked_key_is_no_trouble_while_the_relation_is_not_selected()
    {
        var json = await ExecuteAsync(
            "{ salesAggregate(groupBy: [CUSTOMER]) { keys { customer } count } }",
            services: s => s.AddSingleton<IAthenaColumnMasker, CustomerMasker>());

        Assert.DoesNotContain("errors", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_column_of_the_related_table_that_is_forbidden_is_refused_and_the_table_is_not_read()
    {
        var json = await ExecuteAsync(
            "{ salesAggregate(groupBy: [CUSTOMER]) { keys { buyer { name } } } }",
            services: s => s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(typeof(CustomerInfo), nameof(CustomerInfo.Name))));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json, StringComparison.Ordinal);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("\"customers\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_column_of_the_related_table_that_is_masked_is_masked_in_the_related_row()
    {
        await ExecuteAsync(
            "{ salesAggregate(groupBy: [CUSTOMER]) { keys { buyer { name } } } }",
            services: s => s.AddSingleton<IAthenaColumnMasker, NameMasker>());

        Assert.StartsWith("""SELECT lower(to_hex(sha256(to_utf8("name")))) AS "name", "id" FROM "customers" WHERE""", _runner.Statements.Last(), StringComparison.Ordinal);
    }

    // ---- the schema

    [Fact]
    public async Task The_relations_of_the_entity_are_fields_of_keys()
    {
        var keys = Block(await SchemaAsync(), "type SaleAggregateKeys");

        foreach (var name in new[] { "buyer: CustomerInfo", "place: CustomerInfo", "joined: CustomerInfo", "buyerStats(", "orders(", "readings:" })
        {
            Assert.Contains(name, keys, StringComparison.Ordinal);
        }

        // The arguments of the property come with it.
        var orders = keys[keys.IndexOf("orders(", StringComparison.Ordinal)..];

        Assert.Contains("skip: Int", orders[..orders.IndexOf("): ", StringComparison.Ordinal)], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_relation_whose_key_the_field_cannot_group_by_is_not_offered()
    {
        // `Customer` is no key of this field: the relations that are loaded by it are not there, the ones by `Kind` would be.
        var keys = Block(await SchemaAsync(), "type NarrowAggregateKeys");

        Assert.Contains("kind: String", keys, StringComparison.Ordinal);
        Assert.DoesNotContain("buyer", keys, StringComparison.Ordinal);
        Assert.DoesNotContain("place", keys, StringComparison.Ordinal);
        Assert.Contains("kindInfo: CustomerInfo", keys, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_relation_that_needs_a_partition_the_field_cannot_group_by_is_not_offered()
    {
        var keys = Block(await SchemaAsync(), "type NoDayAggregateKeys");

        Assert.Contains("buyer: CustomerInfo", keys, StringComparison.Ordinal);
        Assert.DoesNotContain("readings", keys, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Relations_false_takes_them_out_of_the_schema_of_the_field()
    {
        var keys = Block(await SchemaAsync(), "type PlainAggregateKeys");

        Assert.Contains("customer: String", keys, StringComparison.Ordinal);
        Assert.DoesNotContain("buyer", keys, StringComparison.Ordinal);
        Assert.DoesNotContain("orders", keys, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_relation_is_no_key_of_the_groups_and_no_column_of_the_filter_or_the_order()
    {
        var schema = await SchemaAsync();

        Assert.DoesNotContain("BUYER", Block(schema, "enum SaleField"), StringComparison.Ordinal);
        Assert.DoesNotContain("buyer", Block(schema, "input SaleAggregateOrderInput"), StringComparison.Ordinal);
    }

    // ---- the plumbing

    // The lists of values of a statement in ascending order: groups are resolved in parallel, so the order they ask in is not fixed.
    private static string Sorted(string sql)
        => Regex.Replace(sql, @"IN \(([^)]*)\)", m => "IN (" + string.Join(", ", m.Groups[1].Value.Split(", ").Order(StringComparer.Ordinal)) + ")");

    private static string[] InList(string sql)
        => [.. Regex.Match(sql, @"IN \((.*?)\) LIMIT").Groups[1].Value.Split(", ").Select(v => v.Trim('\'')).Order(StringComparer.Ordinal)];

    private static JsonElement[] Groups(string json, string field)
    {
        using var document = JsonDocument.Parse(json);

        Assert.False(document.RootElement.TryGetProperty("errors", out _), json);

        var data = document.RootElement.GetProperty("data").GetProperty(field);

        return [.. (data.ValueKind == JsonValueKind.Array ? data : data.GetProperty("nodes")).EnumerateArray().Select(g => g.Clone())];
    }

    private static string Block(string sdl, string header)
    {
        var start = sdl.IndexOf(header + " {", StringComparison.Ordinal);

        Assert.True(start >= 0, $"The schema has no `{header}`:{Environment.NewLine}{sdl}");

        return sdl[start..sdl.IndexOf("\n}", start, StringComparison.Ordinal)];
    }

    private async Task<string> SchemaAsync() => (await CreateExecutorAsync()).Schema.ToString().ReplaceLineEndings("\n");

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

    private async Task<string> ExecuteAsync(string query, Action<IServiceCollection>? services = null, Action<AthenaOptions>? configure = null)
        => (await (await CreateExecutorAsync(null, services, configure)).ExecuteAsync(query)).ToJson();

    private sealed class Forbid(Type entity, string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo info, AthenaColumnUsage used) => !(entityType == entity && info.Name == property);
    }

    private sealed class CustomerMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => entityType == typeof(Sale) && property.Name == nameof(Sale.Customer) ? AthenaColumnMask.Sha256() : null;
    }

    private sealed class NameMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => entityType == typeof(CustomerInfo) && property.Name == nameof(CustomerInfo.Name) ? AthenaColumnMask.Sha256() : null;
    }

    public class Query
    {
        [UseAthenaAggregation<Sale>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetSalesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sale>("sales").ExecuteAsync(ct);

        [UseAthenaAggregation<Sale>(Connection = true, Name = "Paged")]
        public Task<Connection<AthenaAggregateRow>> GetPagedAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sale>("sales").ToConnectionAsync(context, ct);

        [UseAthenaAggregation<Sale>(Name = "Narrow", GroupByFields = ["Kind"])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetNarrowAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sale>("sales").ExecuteAsync(ct);

        [UseAthenaAggregation<Sale>(Name = "NoDay", GroupByFields = ["Customer"])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetNoDayAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sale>("sales").ExecuteAsync(ct);

        [UseAthenaAggregation<Sale>(Name = "Plain", Relations = false)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPlainAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sale>("sales").ExecuteAsync(ct);
    }

    public class Sale
    {
        public string Id { get; set; } = string.Empty;

        public string? Customer { get; set; }

        public string? Kind { get; set; }

        public string? Region { get; set; }

        public long Number { get; set; }

        public string? Day { get; set; }

        [AthenaRelation("customers", nameof(Customer), nameof(CustomerInfo.Id))]
        public CustomerInfo? Buyer { get; set; }

        [AthenaRelation("customers", nameof(Customer), nameof(CustomerInfo.Id), Predicate = "\"active\" = true")]
        public CustomerInfo? ActiveBuyer { get; set; }

        [AthenaRelation("customers", nameof(Customer), nameof(CustomerInfo.Id), Join = true)]
        public CustomerInfo? Joined { get; set; }

        [AthenaRelation("customers", nameof(Kind), nameof(CustomerInfo.Id))]
        public CustomerInfo? KindInfo { get; set; }

        [AthenaRelation("places", "Region,Number", "Region,Number")]
        public CustomerInfo? Place { get; set; }

        [AthenaRelation("sales", nameof(Customer), nameof(Customer), AllowFullScan = true)]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public List<Sale> Orders { get; set; } = [];

        [AthenaRelation("readings", nameof(Customer), nameof(Reading.Customer), ParentPartition = nameof(Day), ChildPartition = nameof(Reading.Day))]
        public List<Reading> Readings { get; set; } = [];

        [AthenaRelationAggregate<Sale>("sales", nameof(Customer), nameof(Customer))]
        public AthenaAggregateRow? BuyerStats { get; set; }
    }

    public class CustomerInfo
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

        public string? Customer { get; set; }

        [AthenaPartition]
        public string? Day { get; set; }
    }
}

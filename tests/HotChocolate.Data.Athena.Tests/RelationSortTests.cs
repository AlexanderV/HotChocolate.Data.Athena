using System.Text.RegularExpressions;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-13
public partial class RelationSortTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)") ? new AthenaResultSet(["_col0"], [["2"]]) : Result(sql)
    };

    [GeneratedRegex("^SELECT (?<items>.*?) FROM \"zones\"")]
    private static partial Regex Select();

    private static readonly Dictionary<string, string?[]> s_values = new()
    {
        ["id"] = ["z-1", "z-2"],
        ["keeperid"] = ["k-1", null],
        ["athena_j1_id"] = ["k-1", null],
        ["athena_j1_name"] = ["Olena", null],
        ["athena_j1_email"] = ["o@zoo", null]
    };

    private static AthenaResultSet Result(string sql)
    {
        var items = Select().Match(sql).Groups["items"].Value
            .Split(", ", StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim('"'))
            .Where(s_values.ContainsKey)
            .ToArray();

        return new AthenaResultSet(items, [.. Enumerable.Range(0, 2).Select(row => items.Select(item => s_values[item][row]).ToArray())]);
    }

    [Fact]
    public async Task The_parents_are_sorted_by_a_column_of_the_related_row()
    {
        await ExecuteAsync("{ zones(order: [{ keeper: { name: DESC } }, { id: ASC }]) { id } }");

        Assert.Equal(
            """
            SELECT "id", "athena_j1_name", "athena_j1_id" FROM "zones" LEFT JOIN (SELECT "name" AS "athena_j1_name", "id" AS "athena_j1_id" FROM (SELECT "name", "id", row_number() OVER (PARTITION BY "id") AS "athena_jr" FROM "keepers") WHERE "athena_jr" = 1) AS "athena_j1" ON "athena_j1_id" = "keeperid" ORDER BY ("athena_j1_name") DESC, "id" ASC LIMIT 100
            """.Trim(),
            Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_relation_is_joined_once_for_its_selection_and_its_order()
    {
        var json = await ExecuteAsync("{ zones(order: [{ keeper: { name: ASC } }]) { id keeper { name email } } }");

        var sql = Assert.Single(_runner.Statements);

        Assert.Equal(1, sql.Split("LEFT JOIN").Length - 1);
        Assert.EndsWith("""ORDER BY ("athena_j1_name") ASC LIMIT 100""", sql);
        Assert.Contains("\"o@zoo\"", json);
    }

    [Fact]
    public async Task Several_columns_of_the_related_row_and_the_direction_of_each()
    {
        await ExecuteAsync("{ zones(order: [{ keeper: { name: ASC, email: DESC } }]) { id } }");

        Assert.EndsWith("""ORDER BY ("athena_j1_name") ASC, ("athena_j1_email") DESC LIMIT 100""", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task The_user_needs_the_right_to_sort_by_the_column()
    {
        var json = await ExecuteAsync(
            "{ zones(order: [{ keeper: { name: ASC } }]) { id } }",
            configureServices: services => services.AddSingleton<IAthenaColumnAuthorizer>(new DenySort()),
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_masked_column_is_sorted_as_the_user_sees_it()
    {
        await ExecuteAsync(
            "{ zones(order: [{ keeper: { name: ASC } }]) { id } }",
            configureServices: services => services.AddScoped<IAthenaColumnMasker>(_ => new Masker()));

        var sql = Assert.Single(_runner.Statements);

        Assert.Contains("""SELECT lower(to_hex(sha256(to_utf8("name")))) AS "name", "id", row_number()""", sql);
        Assert.EndsWith("""ORDER BY ("athena_j1_name") ASC LIMIT 100""", sql);
    }

    [Fact]
    public async Task The_pages_count_the_rows_without_the_join_and_follow_the_order()
    {
        var json = await ExecuteAsync("{ zonePages(order: [{ keeper: { name: ASC } }], skip: 0, take: 1) { totalCount items { id } } }");

        Assert.Contains("\"totalCount\": 2", json);
        Assert.Equal("""SELECT count(*) FROM "zones" """.Trim(), _runner.Statements.Single(sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)));
        Assert.Contains("ORDER BY (\"athena_j1_name\") ASC", _runner.Statements.First());
    }

    [Fact]
    public async Task Cursor_pages_are_refused_over_an_order_by_a_related_column()
    {
        var executor = await CreateExecutorAsync();
        var json = (await executor.ExecuteAsync("{ zoneCursor(first: 1, order: [{ keeper: { name: ASC } }]) { nodes { id } } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Contains("Cursor pages cannot follow an order by a column of a related row", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- what is left out of the schema, and what fails

    [Fact]
    public async Task Only_a_joined_relation_that_may_be_sorted_by_is_in_the_sort_type()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();
        var sort = sdl[sdl.IndexOf("input ZoneSortInput", StringComparison.Ordinal)..];
        sort = sort[..sort.IndexOf('}')];

        Assert.Contains("keeper:", sort);
        Assert.DoesNotContain("plainKeeper", sort);
        Assert.DoesNotContain("quietKeeper", sort);
    }

    [Fact]
    public async Task A_relation_that_cannot_be_joined_here_cannot_be_sorted_by()
    {
        var json = await ExecuteAsync(
            "{ zones(order: [{ keeper: { name: ASC } }]) { id } }",
            o => o.JoinRelations = false,
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Contains("has to be read together with them", json);
        Assert.Empty(_runner.Statements);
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
        var json = (await (await CreateExecutorAsync(configure, configureServices)).ExecuteAsync(query)).ToJson();

        if (!expectErrors)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }

        return json;
    }

    private sealed class DenySort : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo member, AthenaColumnUsage usage)
            => !(entityType == typeof(Keeper) && member.Name == nameof(Keeper.Name) && usage == AthenaColumnUsage.Sort);
    }

    private sealed class Masker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, System.Reflection.PropertyInfo info)
            => entityType == typeof(Keeper) && info.Name == nameof(Keeper.Name) ? AthenaColumnMask.Sha256() : null;
    }

    public class Query
    {
        [UseSorting]
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");

        [UseOffsetPaging(IncludeTotalCount = true)]
        [UseSorting]
        public Task<CollectionSegment<Zone>> GetZonePages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Zone>("zones").ToCollectionSegmentAsync(context, ct);

        [UsePaging]
        [UseSorting]
        public Task<Connection<Zone>> GetZoneCursor(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Zone>("zones").ToConnectionAsync(context, ct);
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        public string? KeeperId { get; set; }

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id), Join = true)]
        public Keeper? Keeper { get; set; }

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id))]
        public Keeper? PlainKeeper { get; set; }

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id), Join = true, Sortable = false)]
        public Keeper? QuietKeeper { get; set; }
    }

    public class Keeper
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public string? Email { get; set; }
    }
}

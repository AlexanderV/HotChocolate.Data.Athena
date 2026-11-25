using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-10
public class UnnestEntityTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["3"]])
            : new AthenaResultSet(["id", "tag"], [["o-1", "new"], ["o-1", "vip"], ["o-2", "new"]])
    };

    [Fact]
    public async Task The_rows_of_the_table_are_repeated_for_every_element()
    {
        var json = await ExecuteAsync("{ orderTags { id tag } }");

        Assert.Equal(
            """SELECT "id", "athena_e" AS "tag" FROM "orders" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") LIMIT 100""",
            _runner.Sql);

        Assert.Equal(3, json.Split("\"tag\"").Length - 1);
        Assert.Contains("\"vip\"", json);
    }

    [Fact]
    public async Task A_condition_on_the_element_is_a_condition_on_the_element()
    {
        await ExecuteAsync("""{ orderTags(where: { tag: { in: ["new", "vip"] }, id: { neq: "o-9" } }, order: [{ tag: DESC }]) { id tag } }""");

        Assert.Equal(
            """SELECT "id", "athena_e" AS "tag" FROM "orders" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") WHERE ("athena_e") IN ('new', 'vip') AND "id" <> 'o-9' ORDER BY ("athena_e") DESC LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_element_is_a_column_of_its_own_to_leave_unselected()
    {
        await ExecuteAsync("{ orderTags { id } }");

        // The rows are still one per element: the unnest does not depend on the element being read.
        Assert.Equal(
            """SELECT "id" FROM "orders" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_element_that_is_a_row_stays_one_value()
    {
        await ExecuteAsync("{ lineRows(where: { line: { qty: { gte: 2 } } }) { id line { sku qty } } }");

        // The engine spreads the fields of a row over columns, so the row is wrapped in a row of its own.
        Assert.Contains("""UNNEST (transform("lines", x -> ROW(x))) AS "athena_u" ("athena_e")""", _runner.Sql);
        Assert.Contains("""WHERE ("athena_e")."qty" >= 2""", _runner.Sql);
    }

    [Fact]
    public async Task Rows_without_elements_can_be_kept()
    {
        await ExecuteAsync("{ keptOrderTags { id tag } }");

        Assert.Contains("""LEFT JOIN UNNEST ("tags") AS "athena_u" ("athena_e") ON TRUE""", _runner.Sql);
    }

    [Fact]
    public async Task The_pages_follow_the_key_and_the_element_and_the_count_unnests_too()
    {
        var json = await ExecuteAsync("{ orderTagPages(skip: 0, take: 2) { totalCount items { id tag } } }");

        Assert.Contains("\"totalCount\": 3", json);
        Assert.Contains(
            """ORDER BY "id" ASC, ("athena_e") ASC OFFSET""".Replace(" OFFSET", string.Empty),
            _runner.Statements.First(sql => sql.StartsWith("SELECT \"id\"", StringComparison.Ordinal)));
        Assert.Equal(
            """SELECT count(*) FROM "orders" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e")""",
            _runner.Statements.Single(sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Cursor_pages_are_refused_because_the_rows_share_a_key()
    {
        var executor = await CreateExecutorAsync<CursorQuery>();
        var result = (await executor.ExecuteAsync("{ cursorTags(first: 2) { nodes { id } } }")).ExpectOperationResult();

        Assert.Contains("its rows share a key", result.Errors![0].Exception!.Message);
    }

    [Fact]
    public async Task The_mask_of_the_element_applies_to_the_element()
    {
        await ExecuteAsync(
            "{ orderTags { tag } }",
            configureServices: services => services.AddScoped<IAthenaColumnMasker>(_ => new Masker()));

        Assert.Equal(
            """SELECT lower(to_hex(sha256(to_utf8(("athena_e"))))) AS "tag" FROM "orders" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_permissions_of_the_element_are_those_of_its_property()
    {
        var json = await ExecuteAsync(
            "{ orderTags { id tag } }",
            configureServices: services => services.AddSingleton<IAthenaColumnAuthorizer>(new Deny()),
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task An_aggregation_groups_by_the_element()
    {
        await ExecuteAsync("{ orderTagsAggregate(groupBy: [TAG]) { keys { tag } count } }");

        Assert.Equal(
            """SELECT ("athena_e") AS "k_tag", count(*) AS "count" FROM "orders" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e") GROUP BY ("athena_e") LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_group_by_element_of_the_client_cannot_unnest_a_second_array()
    {
        var json = await ExecuteAsync("{ orderTagsAggregate(groupByElement: OTHERS) { count } }", expectErrors: true);

        Assert.Contains("the entity unnests an array already", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public void An_aggregate_cannot_unnest_a_second_array()
    {
        var builder = new AthenaAggregateBuilder<OrderTag, Counts>();

        var ex = Assert.Throws<InvalidOperationException>(() => builder.KeyOfElements(c => c.Name, (OrderTag t) => t.Others));

        Assert.Contains("unnests an array already", ex.Message);
    }

    [Fact]
    public void An_entity_unnests_one_array()
    {
        var ex = Assert.ThrowsAny<Exception>(() => AthenaEntityMap.For<TwoArrays>());

        Assert.Contains("unnests 2 arrays", ex.InnerException?.Message ?? ex.Message);
    }

    [Fact]
    public void An_element_is_a_value_or_a_row()
    {
        var ex = Assert.ThrowsAny<Exception>(() => AthenaEntityMap.For<NestedArrays>());

        Assert.Contains("neither a plain value nor a row", ex.InnerException?.Message ?? ex.Message);
    }

    // ---- support

    private Task<IRequestExecutor> CreateExecutorAsync<TQuery>(Action<IServiceCollection>? configureServices = null)
        where TQuery : class
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        return TestGateway.BuildAsync(services
            .AddAthenaGateway()
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<TQuery>()
            .AddAthenaFiltering()
            .AddSorting());
    }

    private async Task<string> ExecuteAsync(
        string query,
        Action<IServiceCollection>? configureServices = null,
        bool expectErrors = false)
    {
        var json = (await (await CreateExecutorAsync<Query>(configureServices)).ExecuteAsync(query)).ToJson();

        if (!expectErrors)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }

        return json;
    }

    private sealed class Masker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, System.Reflection.PropertyInfo info)
            => entityType == typeof(OrderTag) && info.Name == nameof(OrderTag.Tag) ? AthenaColumnMask.Sha256() : null;
    }

    private sealed class Deny : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo member, AthenaColumnUsage usage)
            => member.Name != nameof(OrderTag.Tag);
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<OrderTag> GetOrderTags(IResolverContext context) => context.AthenaQuery<OrderTag>("orders");

        [UseFiltering]
        public IExecutable<KeptOrderTag> GetKeptOrderTags(IResolverContext context) => context.AthenaQuery<KeptOrderTag>("orders");

        [UseFiltering]
        public IExecutable<LineRow> GetLineRows(IResolverContext context) => context.AthenaQuery<LineRow>("orders");

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<OrderTag>> GetOrderTagPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<OrderTag>("orders").ToCollectionSegmentAsync(context, ct);

        [UseAthenaAggregation<OrderTag>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetOrderTagsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<OrderTag>("orders").ExecuteAsync(ct);
    }

    public class CursorQuery
    {
        [UsePaging]
        public Task<Connection<OrderTag>> GetCursorTags(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<OrderTag>("orders").ToConnectionAsync(context, ct);
    }

    public class OrderTag
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("tags")]
        public string? Tag { get; set; }

        public List<string> Others { get; set; } = [];
    }

    public class LineRow
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("lines")]
        public OrderLine? Line { get; set; }
    }

    public class OrderLine
    {
        public string? Sku { get; set; }

        public long Qty { get; set; }
    }

    public class KeptOrderTag
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("tags", KeepEmpty = true)]
        public string? Tag { get; set; }
    }

    public class TwoArrays
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("tags")]
        public string? Tag { get; set; }

        [AthenaUnnest("labels")]
        public string? Label { get; set; }
    }

    public class NestedArrays
    {
        public string Id { get; set; } = string.Empty;

        [AthenaUnnest("tags")]
        public List<string>? Tag { get; set; }
    }

    public class Counts
    {
        public string? Name { get; set; }
    }
}

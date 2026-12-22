using System.Text;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// GQL-09
public class EntityKeyTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("\"zones\"")
            ? new AthenaResultSet(["id"], [["A"]])
            : new AthenaResultSet(["orderno", "id", "name", "zone"], [["n-1", "i-1", "x", "A"], ["n-2", "i-2", "y", "A"]])
    };

    [Theory]
    // No attribute: the property Id.
    [InlineData("byId", """SELECT "name", "id" FROM "plain" ORDER BY "id" ASC LIMIT 3""")]
    // The attribute wins over a property that is called Id.
    [InlineData("byAttribute", """SELECT "name", "orderno" FROM "orders" ORDER BY "orderno" ASC LIMIT 3""")]
    public async Task The_pages_are_ordered_by_the_key_of_the_entity(string field, string expected)
    {
        var json = await ExecuteAsync($"{{ {field}(first: 2) {{ nodes {{ name }} }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal(expected, _runner.Sql);
    }

    [Fact]
    public async Task The_cursor_carries_the_key_and_the_next_page_continues_after_it()
    {
        var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes("""["n-2"]"""));
        var json = await ExecuteAsync($"{{ byAttribute(first: 2, after: \"{cursor}\") {{ nodes {{ orderNo }} }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.StartsWith("""SELECT "orderno" FROM "orders" WHERE""", _runner.Sql);
        Assert.Contains("""
            "orderno" > 'n-2'
            """.Trim(), _runner.Sql);
        Assert.EndsWith("""ORDER BY "orderno" ASC LIMIT 3""", _runner.Sql);
    }

    [Fact]
    public async Task An_entity_without_a_key_cannot_be_paged_by_one()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);
        var result = await executor.ExecuteAsync("{ keyless(first: 2) { nodes { name } } }");
        var exception = Assert.IsType<InvalidOperationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains("`Keyless` has no key for the pages: mark a property with [AthenaKey] or name it `Id`.", exception.Message);
        Assert.Empty(_runner.Statements);
    }

    // Distinct rows are identified by all of their columns, the key is not asked for.
    [Fact]
    public async Task Distinct_rows_need_no_key()
    {
        var json = await ExecuteAsync("{ keylessDistinct(first: 2) { nodes { name } } }");

        Assert.DoesNotContain("errors", json);
        Assert.StartsWith("SELECT DISTINCT", _runner.Sql);
    }

    [Fact]
    public async Task The_page_can_be_read_without_the_resolver_context()
    {
        var factory = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner).AddAthenaGateway().BuildServiceProvider()
            .GetRequiredService<IAthenaQueryFactory>();

        var connection = await factory.Query<Keyed>("orders").ToConnectionAsync(first: 1, after: null);

        Assert.Equal("""SELECT "orderno", "id", "name", "zone" FROM "orders" ORDER BY "orderno" ASC LIMIT 2""", _runner.Sql);
        Assert.True(connection.Info.HasNextPage);
    }

    [Fact]
    public async Task Rows_of_a_relation_are_counted_by_the_key_when_the_client_sends_no_order()
    {
        var json = await ExecuteAsync("{ zones { keyedOrders(take: 1) { name } } }");

        Assert.DoesNotContain("errors", json);
        Assert.Contains(
            """row_number() OVER (PARTITION BY "zone" ORDER BY "orderno" ASC)""",
            _runner.Statements.Last(sql => sql.Contains("\"orders\"")));
    }

    // MIX-05: it was a mistake before the pages could follow a key of several columns.
    [Fact]
    public void Two_keys_are_one_composite_key()
    {
        var map = AthenaEntityMap.For<TwoKeys>();

        Assert.Equal(["A", "B"], map.Keys.Select(c => c.Property.Name));
        Assert.Null(map.Key);
    }

    [Fact]
    public void A_key_that_is_not_a_column_is_a_mistake()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => AthenaEntityMap.For<IgnoredKey>());

        Assert.Contains("`IgnoredKey.Hidden` has [AthenaKey] but is not a column", exception.Message);
    }

    private Task<string> ExecuteAsync(string query) => TestGateway.ExecuteAsync<Query>(query, _runner);

    public class Query
    {
        [UsePaging]
        public Task<Connection<Plain>> GetById(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Plain>("plain").ToConnectionAsync(context, ct);

        [UsePaging]
        public Task<Connection<Keyed>> GetByAttribute(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyed>("orders").ToConnectionAsync(context, ct);

        [UsePaging]
        public Task<Connection<Keyless>> GetKeyless(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("keyless").ToConnectionAsync(context, ct);

        [UsePaging]
        public Task<Connection<Keyless>> GetKeylessDistinct(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("keyless").Distinct().ToConnectionAsync(context, ct);

        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class Plain
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }
    }

    public class Keyed
    {
        [AthenaKey]
        public string OrderNo { get; set; } = string.Empty;

        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public string? Zone { get; set; }
    }

    public class Keyless
    {
        public string? Name { get; set; }
    }

    public class TwoKeys
    {
        [AthenaKey]
        public string A { get; set; } = string.Empty;

        [AthenaKey]
        public string B { get; set; } = string.Empty;
    }

    public class IgnoredKey
    {
        [AthenaKey]
        [AthenaIgnore]
        public string Hidden { get; set; } = string.Empty;
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("orders", nameof(Id), nameof(Keyed.Zone), AllowFullScan = true)]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public List<Keyed> KeyedOrders { get; set; } = [];
    }
}

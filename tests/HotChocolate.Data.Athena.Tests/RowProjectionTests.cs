using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// TYPE-03
public class RowProjectionTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("FROM \"logs\"")
            ? new AthenaResultSet(["id", "zone", "price"], [["l-1", "A", """{"currency":"EUR"}"""]])
            : sql.Contains("FROM \"zones\"")
                ? new AthenaResultSet(["id"], [["A"]])
                : new AthenaResultSet(["id", "price"], [["i-1", """{"currency":"UAH"}"""]])
    };

    [Fact]
    public async Task Only_the_selected_field_of_a_row_is_read()
    {
        var json = await ExecuteAsync("{ items { id price { currency } } }");

        Assert.Equal(
            """
            SELECT "id", CAST(IF("price" IS NULL, NULL, map_from_entries(ARRAY[ROW('currency', CAST("price"."currency" AS JSON))])) AS JSON) AS "price" FROM "items" LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"currency\": \"UAH\"", json);
    }

    [Fact]
    public async Task A_row_that_is_selected_in_full_is_read_as_it_is()
    {
        await ExecuteAsync("{ items { price { unitPrice currency } } }");

        Assert.Equal("""SELECT CAST("price" AS JSON) AS "price" FROM "items" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_fields_of_a_row_inside_a_row_are_cut_at_every_level()
    {
        await ExecuteAsync("{ items { ship { address { geo { lat } } } } }");

        Assert.Equal(
            """
            SELECT CAST(IF("ship" IS NULL, NULL, map_from_entries(ARRAY[ROW('address', CAST(IF("ship"."address" IS NULL, NULL, map_from_entries(ARRAY[ROW('geo', CAST(IF("ship"."address"."geo" IS NULL, NULL, map_from_entries(ARRAY[ROW('lat', CAST("ship"."address"."geo"."lat" AS JSON))])) AS JSON))])) AS JSON))])) AS JSON) AS "ship" FROM "items" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task A_field_that_is_read_whole_inside_a_cut_row_stays_whole()
    {
        await ExecuteAsync("{ items { ship { address { geo { lat lon } } } } }");

        // `geo` is selected in full: it is read as it is, the rows around it are rebuilt without the fields nobody selected.
        Assert.Equal(
            """
            SELECT CAST(IF("ship" IS NULL, NULL, map_from_entries(ARRAY[ROW('address', CAST(IF("ship"."address" IS NULL, NULL, map_from_entries(ARRAY[ROW('geo', CAST("ship"."address"."geo" AS JSON))])) AS JSON))])) AS JSON) AS "ship" FROM "items" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task A_row_selected_in_every_field_is_read_as_it_is_at_any_level()
    {
        await ExecuteAsync("{ items { ship { code address { zip geo { lat lon } } } } }");

        Assert.Equal("""SELECT CAST("ship" AS JSON) AS "ship" FROM "items" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_rows_of_an_array_are_cut_the_same_way()
    {
        await ExecuteAsync("{ items { history { currency } } }");

        Assert.Equal(
            """
            SELECT CAST(transform("history", x0 -> IF(x0 IS NULL, NULL, map_from_entries(ARRAY[ROW('currency', CAST(x0."currency" AS JSON))]))) AS JSON) AS "history" FROM "items" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task The_window_of_an_array_and_the_fields_of_its_rows_go_together()
    {
        await ExecuteAsync("{ items { recent(take: 2) { currency } } }");

        Assert.Equal(
            """
            SELECT CAST(transform(slice("recent", 1, 2), x0 -> IF(x0 IS NULL, NULL, map_from_entries(ARRAY[ROW('currency', CAST(x0."currency" AS JSON))]))) AS JSON) AS "recent" FROM "items" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task The_fields_of_a_row_without_names_are_addressed_by_position()
    {
        await ExecuteAsync("{ items { point { y } } }");

        Assert.Equal(
            """
            SELECT CAST(IF("point" IS NULL, NULL, map_from_entries(ARRAY[ROW('y', CAST("point"[2] AS JSON))])) AS JSON) AS "point" FROM "items" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Two_selections_of_a_row_read_the_fields_of_both()
    {
        var json = await ExecuteAsync("{ items { a: price { currency } b: price { unitPrice } } }");

        Assert.Equal(
            """
            SELECT CAST(IF("price" IS NULL, NULL, map_from_entries(ARRAY[ROW('unit_price', CAST("price"."unit_price" AS JSON)), ROW('currency', CAST("price"."currency" AS JSON))])) AS JSON) AS "price" FROM "items" LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"currency\": \"UAH\"", json);
    }

    [Fact]
    public async Task A_selection_that_needs_the_whole_row_wins_over_a_partial_one()
    {
        await ExecuteAsync("{ items { a: price { currency } b: price { unitPrice currency } } }");

        Assert.Equal("""SELECT CAST("price" AS JSON) AS "price" FROM "items" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_typename_of_a_row_asks_for_no_field()
    {
        await ExecuteAsync("{ items { price { __typename currency } } }");

        Assert.Contains("ROW('currency', CAST(\"price\".\"currency\" AS JSON))", _runner.Sql);
        Assert.DoesNotContain("unit_price", _runner.Sql);
    }

    [Fact]
    public async Task A_row_of_which_only_the_typename_is_selected_is_read_whole()
    {
        await ExecuteAsync("{ items { price { __typename } } }");

        Assert.Equal("""SELECT CAST("price" AS JSON) AS "price" FROM "items" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_resolver_that_reads_the_row_gets_it_whole()
    {
        await ExecuteAsync("{ items { price { currency } priceText } }");

        Assert.Equal("""SELECT CAST("price" AS JSON) AS "price" FROM "items" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_field_with_a_resolver_of_its_own_reads_every_column_whole()
    {
        await ExecuteAsync("{ items { price { currency } label } }");

        Assert.Contains("""CAST("price" AS JSON) AS "price" """.TrimEnd(), _runner.Sql);
        Assert.DoesNotContain("ROW('currency'", _runner.Sql);
    }

    [Fact]
    public async Task A_row_inside_a_row_is_cut_by_the_selection_of_the_related_rows()
    {
        var json = await ExecuteAsync("{ zones { id logs { price { currency } } } }");

        Assert.Contains(
            """CAST(IF("price" IS NULL, NULL, map_from_entries(ARRAY[ROW('currency', CAST("price"."currency" AS JSON))])) AS JSON) AS "price" """.TrimEnd(),
            _runner.Statements.Single(s => s.Contains("FROM \"logs\"")));
        Assert.Contains("\"currency\": \"EUR\"", json);
    }

    [Fact]
    public async Task A_row_that_an_expression_computes_is_cut_from_the_expression()
    {
        await ExecuteAsync("{ items { copy { currency } } }");

        Assert.Equal(
            """
            SELECT CAST(IF(("price") IS NULL, NULL, map_from_entries(ARRAY[ROW('currency', CAST(("price")."currency" AS JSON))])) AS JSON) AS "copy" FROM "items" LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task A_row_of_a_joined_relation_is_cut_too()
    {
        await ExecuteAsync("{ zones { keeper { price { currency } } } }");

        Assert.Contains(
            """(SELECT CAST(IF("price" IS NULL, NULL, map_from_entries(ARRAY[ROW('currency', CAST("price"."currency" AS JSON))])) AS JSON) AS "price", "id", row_number()""",
            Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task Two_selections_of_a_joined_relation_read_the_fields_of_both()
    {
        await ExecuteAsync("{ zones { a: keeper { price { currency } } b: keeper { price { unitPrice } } } }");

        var sql = Assert.Single(_runner.Statements);

        Assert.Contains("ROW('unit_price'", sql);
        Assert.Contains("ROW('currency'", sql);
    }

    [Fact]
    public async Task A_masked_row_is_the_mask_and_nothing_is_cut()
    {
        var json = await ExecuteAsync("{ items { secret { code } } }", masked: true);

        Assert.Equal("""SELECT IF(false, "secret") AS "secret" FROM "items" LIMIT 100""", _runner.Sql);
        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task Pages_of_distinct_rows_still_refuse_a_row_in_the_key()
    {
        var json = await ExecuteAsync("{ itemPages(first: 2) { nodes { price { currency } } } }");

        Assert.Contains(AthenaErrorCodes.InvalidDistinct, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- support

    private sealed class SecretMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, System.Reflection.PropertyInfo info)
            => entityType == typeof(Item) && info.Name == nameof(Item.Secret) ? AthenaColumnMask.Null : null;
    }

    private async Task<string> ExecuteAsync(string query, bool masked = false)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);

        if (masked)
        {
            services.AddScoped<IAthenaColumnMasker>(_ => new SecretMasker());
        }

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(o => o.RelationBatchWindow = TimeSpan.FromMilliseconds(100))
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Item> GetItems(IResolverContext context) => context.AthenaQuery<Item>("items");

        [UseFiltering]
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");

        [UsePaging]
        [UseSorting]
        public Task<Connection<Item>> GetItemPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Item>("items").Distinct().ToConnectionAsync(context, o => o.Id, ct);
    }

    public class Item
    {
        public string Id { get; set; } = string.Empty;

        public Price? Price { get; set; }

        [AthenaExpression("\"price\"")]
        public Price? Copy { get; set; }

        public List<Price>? History { get; set; }

        [UseAthenaArrayArguments]
        public List<Price>? Recent { get; set; }

        public Point? Point { get; set; }

        public Shipment? Ship { get; set; }

        public Secret? Secret { get; set; }

        // The resolver reads the whole row.
        [AthenaRequires(nameof(Price))]
        public string GetPriceText() => Price?.Currency ?? string.Empty;

        // A resolver that declares nothing may read anything.
        public string GetLabel() => Id + Price?.Currency;
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        public string? KeeperId { get; set; }

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        public List<Log> Logs { get; set; } = [];

        [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id), Join = true)]
        public Keeper? Keeper { get; set; }
    }

    public class Keeper
    {
        public string Id { get; set; } = string.Empty;

        public Price? Price { get; set; }
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;

        public Price? Price { get; set; }
    }

    public class Price
    {
        [AthenaColumn("unit_price")]
        public decimal UnitPrice { get; set; }

        public string? Currency { get; set; }
    }

    // row(double, double)
    [AthenaRow(Positional = true)]
    public class Point
    {
        public double X { get; set; }

        public double Y { get; set; }
    }

    public class Shipment
    {
        public string? Code { get; set; }

        public Address? Address { get; set; }
    }

    public class Address
    {
        public string? Zip { get; set; }

        public Geo? Geo { get; set; }
    }

    public class Geo
    {
        public double Lat { get; set; }

        public double Lon { get; set; }
    }

    public class Secret
    {
        public string? Code { get; set; }

        public string? Note { get; set; }
    }
}

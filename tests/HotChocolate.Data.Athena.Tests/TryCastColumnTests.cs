using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-15
public class TryCastColumnTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = _ => new AthenaResultSet(["id", "qty"], [["r-1", "5"], ["r-2", null]])
    };

    [Fact]
    public async Task The_column_is_read_as_the_type_of_the_property_and_a_value_that_does_not_fit_is_null()
    {
        var json = await ExecuteAsync("{ rows { id qty price } }");

        Assert.Equal(
            """SELECT "id", TRY_CAST("qty" AS integer) AS "qty", TRY_CAST("price" AS decimal (10, 2)) AS "price" FROM "rows" LIMIT 100""",
            _runner.Sql);
        Assert.Contains("\"qty\": null", json);
    }

    [Fact]
    public async Task A_condition_and_an_order_use_the_same_expression()
    {
        await ExecuteAsync("{ rows(where: { qty: { gt: 4 } }, order: [{ qty: DESC }]) { id } }");

        Assert.Equal(
            """SELECT "id" FROM "rows" WHERE (TRY_CAST("qty" AS integer)) > 4 ORDER BY (TRY_CAST("qty" AS integer)) DESC LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task An_aggregate_sums_the_values_that_fit()
    {
        await ExecuteAsync("{ rowsAggregate { sum { qty } } }");

        Assert.Contains("""sum((TRY_CAST("qty" AS integer)))""", _runner.Sql);
    }

    [Fact]
    public async Task The_type_comes_from_the_property_or_from_the_attribute()
    {
        await ExecuteAsync("{ rows { day moment flag } }");

        Assert.Contains("TRY_CAST(\"day\" AS date) AS \"day\"", _runner.Sql);
        Assert.Contains("TRY_CAST(\"moment\" AS timestamp with time zone) AS \"moment\"", _runner.Sql);
        Assert.Contains("TRY_CAST(\"flag\" AS boolean) AS \"flag\"", _runner.Sql);
    }

    // ---- the declaration

    [Fact]
    public void A_column_that_cannot_be_cast_is_an_error_of_the_entity()
    {
        Assert.Contains("is a partition column", Message(() => AthenaEntityMap.For<OnPartition>()));
        Assert.Contains("does not know the SQL type of Decimal", Message(() => AthenaEntityMap.For<NeedsPrecision>()));
        Assert.Contains("is not a type name", Message(() => AthenaEntityMap.For<BadType>()));
        Assert.Contains("has a CastType but not TryCast", Message(() => AthenaEntityMap.For<NoTryCast>()));
        Assert.Contains("and is computed", Message(() => AthenaEntityMap.For<Computed>()));
    }

    private static string Message(Action action)
    {
        var ex = Assert.ThrowsAny<Exception>(action);

        return ex.InnerException?.Message ?? ex.Message;
    }

    // ---- support

    private async Task<string> ExecuteAsync(string query)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());

        var json = (await executor.ExecuteAsync(query)).ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Dirty> GetRows(IResolverContext context) => context.AthenaQuery<Dirty>("rows");

        [UseAthenaAggregation<Dirty>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetRowsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Dirty>("rows").ExecuteAsync(ct);
    }

    public class Dirty
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn(TryCast = true)]
        public int? Qty { get; set; }

        [AthenaColumn(TryCast = true, CastType = "decimal(10, 2)")]
        public decimal? Price { get; set; }

        [AthenaColumn(TryCast = true)]
        public DateOnly? Day { get; set; }

        [AthenaColumn(TryCast = true)]
        public DateTimeOffset? Moment { get; set; }

        [AthenaColumn(TryCast = true)]
        public bool? Flag { get; set; }
    }

    public class OnPartition
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        [AthenaColumn(TryCast = true)]
        public int? Day { get; set; }
    }

    public class NeedsPrecision
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn(TryCast = true)]
        public decimal? Price { get; set; }
    }

    public class BadType
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn(TryCast = true, CastType = "integer); DROP TABLE x; --")]
        public int? Qty { get; set; }
    }

    public class NoTryCast
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn(CastType = "bigint")]
        public long? Qty { get; set; }
    }

    public class Computed
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("1")]
        [AthenaColumn(TryCast = true)]
        public int? Qty { get; set; }
    }
}

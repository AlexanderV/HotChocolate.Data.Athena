using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena.Tests;

// BUG-30
public class NonFiniteCursorTests
{
    private static readonly AthenaEntityMap s_map = AthenaEntityMap.For<Reading>();

    private static AthenaSortItem Value(bool descending = false) => new(s_map.GetColumn((Reading r) => r.Value), descending);

    private static AthenaSortItem Id => new(s_map.GetColumn((Reading r) => r.Id), Descending: false);

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Cursor_carries_values_that_json_has_no_numbers_for(double value)
    {
        AthenaSortItem[] orderBy = [Value(), Id];

        var cursor = AthenaCursor.Encode(new Reading { Id = "r-1", Value = value }, orderBy);

        Assert.Equal([value, "r-1"], AthenaCursor.Decode(cursor, orderBy));
    }

    [Theory]
    // After a number come the greater numbers, NaN and NULL.
    [InlineData(1.5, false, false, """(("value" > 1.5 OR is_nan("value") OR "value" IS NULL) OR ("value" = 1.5 AND "id" > 'r-1'))""")]
    [InlineData(1.5, true, false, """(("value" < 1.5 OR "value" IS NULL) OR ("value" = 1.5 AND "id" > 'r-1'))""")]
    [InlineData(1.5, false, true, """("value" < 1.5 OR ("value" = 1.5 AND "id" < 'r-1'))""")]
    [InlineData(1.5, true, true, """(("value" > 1.5 OR is_nan("value")) OR ("value" = 1.5 AND "id" < 'r-1'))""")]
    // NaN is the greatest value and equals nothing.
    [InlineData(double.NaN, false, false, """("value" IS NULL OR (is_nan("value") AND "id" > 'r-1'))""")]
    [InlineData(double.NaN, true, false, """((NOT is_nan("value") OR "value" IS NULL) OR (is_nan("value") AND "id" > 'r-1'))""")]
    [InlineData(double.NaN, false, true, """(NOT is_nan("value") OR (is_nan("value") AND "id" < 'r-1'))""")]
    [InlineData(double.NaN, true, true, """(is_nan("value") AND "id" < 'r-1')""")]
    [InlineData(double.PositiveInfinity, false, false, """(("value" > infinity() OR is_nan("value") OR "value" IS NULL) OR ("value" = infinity() AND "id" > 'r-1'))""")]
    public void Predicate_follows_the_order_of_the_engine(double value, bool descending, bool backward, string expected)
        => Assert.Equal(expected, AthenaCursor.CreatePredicate([Value(descending), Id], [value, "r-1"], backward));

    [Fact]
    public void Values_read_as_null_are_sorted_and_compared_as_null()
    {
        var item = Value() with { NonFiniteAsNull = true };

        Assert.Equal("""IF(is_finite("value"), "value") ASC""", item.Sql);
        Assert.Equal("""IF(is_finite("value"), "value") DESC NULLS FIRST""", item.Reverse().Sql);
        Assert.Equal(
            """((IF(is_finite("value"), "value") > 1.5 OR IF(is_finite("value"), "value") IS NULL) OR (IF(is_finite("value"), "value") = 1.5 AND "id" > 'r-1'))""",
            AthenaCursor.CreatePredicate([item, Id], [1.5, "r-1"]));
        Assert.Equal(
            """(IF(is_finite("value"), "value") IS NULL AND "id" > 'r-1')""",
            AthenaCursor.CreatePredicate([item, Id], [null, "r-1"]));
    }

    // NULLS FIRST would move NaN to the other end of the numbers.
    [Fact]
    public void Backward_order_is_the_exact_reverse()
    {
        Assert.Equal("""
            "value" ASC
            """.Trim(), Value().Sql);
        Assert.Equal("""
            "value" IS NULL DESC, "value" DESC
            """.Trim(), Value().Reverse().Sql);
    }

    [Fact]
    public void Distinct_pages_select_what_they_are_sorted_by()
    {
        var kept = (Value() with { IsDistinct = true }).Reverse();

        Assert.Equal("""
            "value" IS NULL AS "value$null"
            """.Trim(), kept.NullRankSelectSql);
        Assert.Equal("""
            "value$null" DESC, "value" DESC
            """.Trim(), kept.Sql);

        var replaced = Value() with { IsDistinct = true, NonFiniteAsNull = true };

        Assert.Equal("""IF(is_finite("value"), "value") AS "value"  """.Trim(), replaced.SelectSql);
        Assert.Equal("""
            "value" ASC
            """.Trim(), replaced.Sql);
        Assert.Null(replaced.Reverse().NullRankSelectSql);
    }

    [Fact]
    public async Task Pages_are_sorted_by_what_is_read()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "value"], [["r-1", "NaN"]]) };

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ readings(first: 5, order: [{ value: DESC }]) { nodes { id value } } }",
            runner,
            o => o.NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull);

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal(
            """SELECT "id", "value" FROM "readings" ORDER BY IF(is_finite("value"), "value") DESC, "id" ASC LIMIT 6""",
            runner.Sql);
    }

    [Fact]
    public async Task Order_by_a_value_replaced_with_a_default_is_rejected()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            "{ readings(first: 5, order: [{ weight: ASC }]) { nodes { id } } }",
            new FakeRunner(),
            o =>
            {
                o.NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull;
                o.NullHandling = AthenaNullHandling.UseDefault;
            });

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Contains("`Weight`", json);
    }

    public class Query
    {
        [UsePaging]
        [UseSorting]
        public Task<Connection<Reading>> GetReadings(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Reading>("readings").ToConnectionAsync(context, r => r.Id, cancellationToken);
    }

    public class Reading
    {
        public string Id { get; set; } = string.Empty;

        public double? Value { get; set; }

        public double Weight { get; set; }
    }
}

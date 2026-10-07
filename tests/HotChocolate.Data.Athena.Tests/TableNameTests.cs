using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// BUG-06
public class TableNameTests
{
    [Theory]
    [InlineData("logs", "\"logs\"")]
    [InlineData("zoo_db.logs", "\"zoo_db\".\"logs\"")]
    [InlineData(" AwsDataCatalog . zoo_db . logs ", "\"AwsDataCatalog\".\"zoo_db\".\"logs\"")]
    [InlineData("\"zoo.db\".\"lo.gs\"", "\"zoo.db\".\"lo.gs\"")]
    [InlineData("\"s3tablescatalog/my-bucket\".ns.\"daily.sales\"", "\"s3tablescatalog/my-bucket\".\"ns\".\"daily.sales\"")]
    [InlineData("zoo_db.\"we\"\"ird\"", "\"zoo_db\".\"we\"\"ird\"")]
    public void A_string_is_split_at_the_dots_outside_of_quotes(string name, string expected)
        => Assert.Equal(expected, AthenaTable.Parse(name).ToSql());

    [Theory]
    [InlineData("")]
    [InlineData("zoo_db.")]
    [InlineData(".logs")]
    [InlineData("a.b.c.d")]
    [InlineData("\"zoo.logs")]
    public void A_string_that_is_not_a_name_is_rejected(string name)
        => Assert.Throws<ArgumentException>(() => AthenaTable.Parse(name));

    [Fact]
    public void Parts_are_kept_as_they_are()
    {
        var table = new AthenaTable("daily.sales", "my.ns", "s3tablescatalog/my-bucket");

        Assert.Equal("\"s3tablescatalog/my-bucket\".\"my.ns\".\"daily.sales\"", table.ToSql());
        Assert.Equal("\"my.ns\".\"a\"\"b\"", new AthenaTable("a\"b", "my.ns").ToSql());
        Assert.Equal(new AthenaTable("logs", "zoo_db"), (AthenaTable)"zoo_db.logs");
        Assert.Throws<ArgumentException>(() => new AthenaTable("logs", catalog: "AwsDataCatalog"));
        Assert.Throws<ArgumentException>(() => new AthenaTable(" "));
    }

    [Theory]
    [InlineData("{ sales { id } }", """SELECT "id" FROM "s3tablescatalog/my-bucket"."my.ns"."daily.sales" LIMIT 100""")]
    [InlineData("{ quoted { id } }", """SELECT "id" FROM "my.ns"."daily.sales" LIMIT 100""")]
    [InlineData("{ totals { count } }", """SELECT count(*) AS "count" FROM "s3tablescatalog/my-bucket"."my.ns"."daily.sales" LIMIT 100""")]
    [InlineData(
        "{ salesAggregate { count } }",
        """SELECT count(*) AS "count" FROM "s3tablescatalog/my-bucket"."my.ns"."daily.sales" LIMIT 100""")]
    public async Task Queries_and_aggregations_accept_the_parts(string query, string expected)
    {
        var runner = new FakeRunner();

        var json = await TestGateway.ExecuteAsync<Query>(query, runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(expected, runner.Sql);
    }

    [Fact]
    public async Task A_relation_accepts_the_parts()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("lines")
                ? new AthenaResultSet(["id", "sale"], [["l-1", "s-1"]])
                : new AthenaResultSet(["id"], [["s-1"]])
        };

        var json = await TestGateway.ExecuteAsync<Query>("{ sales { id lines { id } } }", runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT "id", "sale" FROM "s3tablescatalog/my-bucket"."my.ns"."sale.lines" WHERE "sale" IN ('s-1') LIMIT 1001""",
            runner.Sql);
    }

    public class Query
    {
        private static readonly AthenaTable s_sales = new("daily.sales", "my.ns", "s3tablescatalog/my-bucket");

        public IExecutable<Sale> GetSales(IResolverContext context) => context.AthenaQuery<Sale>(s_sales);

        public IExecutable<Sale> GetQuoted(IResolverContext context)
            => context.AthenaQuery<Sale>("\"my.ns\".\"daily.sales\"");

        public IExecutable<Totals> GetTotals(IResolverContext context)
            => context.AthenaAggregate<Sale, Totals>(s_sales, g => g.Count(t => t.Count));

        [UseAthenaAggregation<Sale>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetSalesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Sale>(s_sales).ExecuteAsync(ct);
    }

    public class Sale
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("sale.lines", nameof(Id), nameof(Line.Sale), Database = "my.ns", Catalog = "s3tablescatalog/my-bucket")]
        public List<Line> Lines { get; set; } = [];
    }

    public class Line
    {
        public string Id { get; set; } = string.Empty;

        public string? Sale { get; set; }
    }

    public class Totals
    {
        public long Count { get; set; }
    }
}

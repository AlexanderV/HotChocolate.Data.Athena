using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Data.Athena.Grammar;

namespace HotChocolate.Data.Athena.Tests;

public class PrestoSqlAntlrProcessorTests
{
    [Theory]
    [InlineData(
        """SELECT  "id",count( * )   FROM "zoo_db" . "logs" WHERE ( "age" > -3 )""",
        """SELECT "id", count(*) FROM "zoo_db"."logs" WHERE ("age" > -3)""")]
    [InlineData(
        "select a from t where b like '%x%' escape '\\' order by a desc offset 5 limit 10",
        "select a from t where b like '%x%' escape '\\' order by a desc offset 5 limit 10")]
    public void Normalizes_valid_queries(string sql, string expected)
        => Assert.Equal(expected, PrestoSqlAntlrProcessor.ValidateAndOptimize(sql));

    [Fact]
    public void Strips_comments()
        => Assert.Equal(
            "SELECT a FROM t",
            PrestoSqlAntlrProcessor.ValidateAndOptimize("SELECT a /* hidden */ FROM t -- tail"));

    [Theory]
    [InlineData("SELECT a FROM t; DROP TABLE t")]
    [InlineData("SELECT a FROM t;")]
    [InlineData("DROP TABLE t")]
    [InlineData("DELETE FROM t")]
    [InlineData("SELECT a FROM t WHERE")]
    [InlineData("SELECT a FROM t WHERE b = 'x")]
    [InlineData("SELECT a FROM t WHERE (b = 1")]
    [InlineData("")]
    public void Rejects_everything_but_a_single_query(string sql)
    {
        var exception = Assert.ThrowsAny<GraphQLException>(() => PrestoSqlAntlrProcessor.ValidateAndOptimize(sql));

        Assert.Equal(AthenaErrorCodes.InvalidSql, exception.Errors[0].Code);
    }

    [Fact]
    public void Optimizer_can_rewrite_the_statement()
    {
        var sql = PrestoSqlAntlrProcessor.ValidateAndOptimize("SELECT a FROM logs", new TableRenamer());

        Assert.Equal("SELECT a FROM logs_v2", sql);
    }

    private sealed class TableRenamer : PrestoOptimizationVisitor
    {
        public override string VisitTableName(TrinoParser.TableNameContext context)
            => base.VisitTableName(context) + "_v2";
    }
}

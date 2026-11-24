using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// API-21: DATE, TIMESTAMP and TIME literals as execution parameters.
public class TypedLiteralParameterTests
{
    [Theory]
    [InlineData("DATE '2024-01-15'", "CAST(? AS DATE)", "'2024-01-15'")]
    [InlineData("date '2024-01-15'", "CAST(? AS DATE)", "'2024-01-15'")]
    [InlineData("TIMESTAMP '2024-01-15 10:30:00'", "CAST(? AS TIMESTAMP)", "'2024-01-15 10:30:00'")]
    [InlineData("TIMESTAMP '2024-01-15 10:30:00.123'", "CAST(? AS TIMESTAMP)", "'2024-01-15 10:30:00.123'")]
    [InlineData("TIMESTAMP '2024-01-15 10:30:00.1234567'", "CAST(? AS TIMESTAMP(7))", "'2024-01-15 10:30:00.1234567'")]
    [InlineData("TIMESTAMP '2024-01-15 10:30:00.123 UTC'", "CAST(? AS TIMESTAMP WITH TIME ZONE)", "'2024-01-15 10:30:00.123 UTC'")]
    [InlineData("TIMESTAMP '2024-01-15 10:30:00.123456 +02:00'", "CAST(? AS TIMESTAMP(6) WITH TIME ZONE)", "'2024-01-15 10:30:00.123456 +02:00'")]
    [InlineData("TIME '10:30:00'", "CAST(? AS TIME)", "'10:30:00'")]
    [InlineData("TIME '10:30:00.123456'", "CAST(? AS TIME(6))", "'10:30:00.123456'")]
    public void A_typed_literal_becomes_a_cast_of_a_parameter(string literal, string expected, string parameter)
    {
        var statement = PrestoSqlAntlrProcessor.ValidateAndParameterize($"SELECT a FROM t WHERE b = {literal}", parameterizeTypedLiterals: true);

        Assert.Equal($"SELECT a FROM t WHERE b = {expected}", statement.Sql);
        Assert.Equal([parameter], statement.Parameters);
    }

    [Fact]
    public void The_parameters_keep_the_order_of_the_statement()
    {
        var statement = PrestoSqlAntlrProcessor.ValidateAndParameterize(
            "SELECT a FROM t WHERE x = 1 AND d >= DATE '2024-01-01' AND s = 'k' AND d < DATE '2024-02-01'",
            parameterizeTypedLiterals: true);

        Assert.Equal("SELECT a FROM t WHERE x = ? AND d >= CAST(? AS DATE) AND s = ? AND d < CAST(? AS DATE)", statement.Sql);
        Assert.Equal(["1", "'2024-01-01'", "'k'", "'2024-02-01'"], statement.Parameters);
    }

    [Theory]
    [InlineData("DATE '2024-1-5'")]
    [InlineData("DATE '2024-01-15 10:00:00'")]
    [InlineData("TIMESTAMP '2024-01-15'")]
    [InlineData("TIMESTAMP '2024-01-15 10:30:00 Europe/Kyiv'")]
    [InlineData("TIME '10:30:00 +02:00'")]
    [InlineData("TIME '10:30'")]
    [InlineData("UUID '12151fd2-7586-11e9-8f9e-2a86e4085a59'")]
    [InlineData("DECIMAL '1.5'")]
    public void A_literal_of_another_shape_stays_in_the_statement(string literal)
    {
        var statement = PrestoSqlAntlrProcessor.ValidateAndParameterize($"SELECT a FROM t WHERE b = {literal}", parameterizeTypedLiterals: true);

        Assert.Equal($"SELECT a FROM t WHERE b = {literal}", statement.Sql);
        Assert.Empty(statement.Parameters);
    }

    [Fact]
    public void Time_travel_describes_the_table_and_its_values_stay()
    {
        var statement = PrestoSqlAntlrProcessor.ValidateAndParameterize(
            "SELECT a FROM t FOR TIMESTAMP AS OF TIMESTAMP '2024-01-15 10:30:00 UTC' WHERE d > DATE '2024-01-01'",
            parameterizeTypedLiterals: true);

        Assert.Contains("FOR TIMESTAMP AS OF TIMESTAMP '2024-01-15 10:30:00 UTC'", statement.Sql);
        Assert.Contains("d > CAST(? AS DATE)", statement.Sql);
        Assert.Equal(["'2024-01-01'"], statement.Parameters);
    }

    [Fact]
    public void Without_the_switch_nothing_changes()
    {
        var statement = PrestoSqlAntlrProcessor.ValidateAndParameterize("SELECT a FROM t WHERE b = DATE '2024-01-15'");

        Assert.Equal("SELECT a FROM t WHERE b = DATE '2024-01-15'", statement.Sql);
        Assert.Empty(statement.Parameters);
    }

    [Fact]
    public async Task The_gateway_sends_the_dates_of_a_filter_as_parameters()
    {
        var runner = new FakeRunner();

        var json = await TestGateway.ExecuteAsync<Query>(
            """{ logs(where: { day: { gte: "2024-01-16" } }) { id } }""",
            runner,
            o =>
            {
                o.UseExecutionParameters = true;
                o.ParameterizeTypedLiterals = true;
            });

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Contains("\"day\" >= CAST(? AS DATE)", runner.Sql);
        Assert.Equal(["'2024-01-16'"], runner.Parameters);
    }

    [Fact]
    public async Task The_switch_does_nothing_without_execution_parameters()
    {
        var runner = new FakeRunner();

        await TestGateway.ExecuteAsync<Query>(
            """{ logs(where: { day: { gte: "2024-01-16" } }) { id } }""",
            runner,
            o => o.ParameterizeTypedLiterals = true);

        Assert.Contains("\"day\" >= DATE '2024-01-16'", runner.Sql);
        Assert.Empty(runner.Parameters);
    }

    [Fact]
    public async Task A_field_may_choose_for_itself()
    {
        var runner = new FakeRunner();

        await TestGateway.ExecuteAsync<Query>(
            """{ typed(where: { day: { gte: "2024-01-16" } }) { id } }""",
            runner,
            o => o.UseExecutionParameters = true);

        Assert.Contains("\"day\" >= CAST(? AS DATE)", runner.Sql);
        Assert.Equal(["'2024-01-16'"], runner.Parameters);
    }

    [Fact]
    public async Task The_default_is_that_dates_stay_in_the_text()
    {
        var runner = new FakeRunner();

        await TestGateway.ExecuteAsync<Query>(
            """{ logs(where: { day: { gte: "2024-01-16" } }) { id } }""",
            runner,
            o => o.UseExecutionParameters = true);

        Assert.Contains("\"day\" >= DATE '2024-01-16'", runner.Sql);
        Assert.False(new AthenaOptions().ParameterizeTypedLiterals);
        Assert.Null(new AthenaSettings().ParameterizeTypedLiterals);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<DayLog> GetLogs(IResolverContext context) => context.AthenaQuery<DayLog>("logs");

        [UseFiltering]
        [AthenaSettings(ParameterizeTypedLiterals = true)]
        public IExecutable<DayLog> GetTyped(IResolverContext context) => context.AthenaQuery<DayLog>("logs");
    }

    public class DayLog
    {
        public string Id { get; set; } = string.Empty;

        public DateOnly Day { get; set; }
    }
}

using System.Numerics;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// BUG-02
public class LargeDecimalTests
{
    private const string Large = "123456789012345678901234567890123456.78";

    [Theory]
    [InlineData("0", "0")]
    [InlineData("-0.50", "-0.50")]
    [InlineData("+12.5", "12.5")]
    [InlineData("0.001", "0.001")]
    [InlineData("1.5E3", "1500")]
    [InlineData("125e-4", "0.0125")]
    [InlineData(Large, Large)]
    [InlineData("-" + Large, "-" + Large)]
    public void Parses_and_prints_every_digit(string text, string expected)
        => Assert.Equal(expected, AthenaDecimal.Parse(text).ToString());

    [Theory]
    [InlineData("")]
    [InlineData("-")]
    [InlineData("1.2.3")]
    [InlineData("1,5")]
    [InlineData(" 1")]
    [InlineData("NaN")]
    [InlineData("1e")]
    public void Rejects_what_is_not_a_number(string text) => Assert.False(AthenaDecimal.TryParse(text, out _));

    [Fact]
    public void Compares_by_value()
    {
        Assert.Equal(AthenaDecimal.Parse("1.0"), AthenaDecimal.Parse("1.00"));
        Assert.Equal(AthenaDecimal.Parse("1.0").GetHashCode(), AthenaDecimal.Parse("1.00").GetHashCode());
        Assert.True(AthenaDecimal.Parse(Large) > AthenaDecimal.Parse("9.999"));
        Assert.True(AthenaDecimal.Parse("-" + Large) < 0);
        Assert.Equal(12.5m, (decimal)AthenaDecimal.Parse("12.50"));
        Assert.Equal("12.50", ((AthenaDecimal)12.50m).ToString());
        Assert.Equal("12345", new AthenaDecimal(new BigInteger(12345)).ToString());
        Assert.Throws<OverflowException>(() => AthenaDecimal.Parse(Large).ToDecimal());
    }

    [Fact]
    public async Task Reads_all_digits_as_a_string()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(
                ["id", "balance", "history", "limits"],
                [["a", Large, $"[{Large},1.5]", $$"""{"daily":{{Large}}}"""], ["b", null, null, null]])
        };

        var json = await ExecuteAsync("{ accounts { id balance history limits { daily } } }", runner);

        Assert.Equal(
            """SELECT "id", "balance", CAST("history" AS JSON) AS "history", CAST("limits" AS JSON) AS "limits" FROM "accounts" LIMIT 100""",
            runner.Sql);
        Assert.Contains($"\"balance\": \"{Large}\"", json);
        Assert.Contains($"\"daily\": \"{Large}\"", json);
        Assert.Contains("\"1.5\"", json);
        Assert.Contains("\"balance\": null", json);
        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task Filters_and_sorts_with_typed_literals()
    {
        var runner = new FakeRunner();

        var json = await ExecuteAsync(
            $$"""{ accounts(where: { balance: { gt: "{{Large}}", in: [1, 2.5, null] } }, order: [{ balance: DESC }]) { id } }""",
            runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            $"""SELECT "id" FROM "accounts" WHERE "balance" > DECIMAL '{Large}' AND ("balance" IN (DECIMAL '1', DECIMAL '2.5') OR "balance" IS NULL) ORDER BY "balance" DESC LIMIT 100""",
            runner.Sql);
    }

    [Theory]
    [InlineData(Large)]
    [InlineData(1.25)]
    [InlineData(7)]
    public async Task Accepts_a_string_or_a_number_as_a_variable(object value)
    {
        var runner = new FakeRunner();
        var executor = await CreateExecutorAsync(runner);

        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("query($min: BigDecimal) { accounts(where: { balance: { gte: $min } }) { id } }")
                .SetVariableValues(new Dictionary<string, object?> { ["min"] = value })
                .Build());

        Assert.DoesNotContain("errors", result.ToJson());
        Assert.Equal(
            $"""SELECT "id" FROM "accounts" WHERE "balance" >= DECIMAL '{Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)}' LIMIT 100""",
            runner.Sql);
    }

    [Fact]
    public async Task Rejects_text_that_is_not_a_number()
    {
        var runner = new FakeRunner();

        var json = await ExecuteAsync("""{ accounts(where: { balance: { gt: "1; DROP" } }) { id } }""", runner);

        Assert.Contains("errors", json);
        Assert.Empty(runner.Statements);
    }

    [Fact]
    public async Task Typed_literals_stay_in_the_text_of_a_parameterized_query()
    {
        var runner = new FakeRunner();

        await ExecuteAsync("""{ accounts(where: { balance: { gt: 5 } }) { id } }""", runner, o => o.UseExecutionParameters = true);

        Assert.Equal("""SELECT "id" FROM "accounts" WHERE "balance" > DECIMAL '5' LIMIT 100""", runner.Sql);
    }

    [Fact]
    public async Task System_decimal_reports_values_it_cannot_hold()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "balance"], [["a", Large]]) };

        var json = await ExecuteAsync("{ narrowAccounts { id balance } }", runner);

        Assert.Contains(AthenaErrorCodes.ValueOutOfRange, json);
        Assert.Contains("The value of `balance` in row 1 does not fit into Decimal", json);
        Assert.Contains(nameof(AthenaDecimal), json);
    }

    [Fact]
    public async Task Sums_keep_all_digits()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(["sum_balance", "max_balance", "sum_small"], [[Large, Large, Large]])
        };

        var json = await ExecuteAsync("{ accountsAggregate { sum { balance } max { balance } } }", runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(2, json.Split($"\"balance\": \"{Large}\"").Length - 1);

        json = await ExecuteAsync("{ narrowAccountsAggregate { sum { balance } } }", runner);

        Assert.Contains(AthenaErrorCodes.ValueOutOfRange, json);
    }

    private static async Task<string> ExecuteAsync(string query, FakeRunner runner, Action<AthenaOptions>? configure = null)
        => (await (await CreateExecutorAsync(runner, configure)).ExecuteAsync(query)).ToJson();

    private static Task<IRequestExecutor> CreateExecutorAsync(FakeRunner runner, Action<AthenaOptions>? configure = null)
        => TestGateway.BuildAsync(
            new ServiceCollection()
                .AddSingleton<IAthenaQueryRunner>(runner)
                .AddAthenaGateway(configure)
                .AddGraphQLServer()
                .AddQueryType<Query>()
                .AddAthenaFiltering()
                .AddSorting());

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Account> GetAccounts(IResolverContext context) => context.AthenaQuery<Account>("accounts");

        public IExecutable<NarrowAccount> GetNarrowAccounts(IResolverContext context)
            => context.AthenaQuery<NarrowAccount>("accounts");

        [UseAthenaAggregation<Account>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetAccountsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Account>("accounts").ExecuteAsync(ct);

        [UseAthenaAggregation<NarrowAccount>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetNarrowAccountsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<NarrowAccount>("accounts").ExecuteAsync(ct);
    }

    public class Account
    {
        public string Id { get; set; } = string.Empty;

        public AthenaDecimal? Balance { get; set; }

        public List<AthenaDecimal>? History { get; set; }

        public Limits? Limits { get; set; }
    }

    public class Limits
    {
        public AthenaDecimal Daily { get; set; }
    }

    public class NarrowAccount
    {
        public string Id { get; set; } = string.Empty;

        public decimal Balance { get; set; }
    }
}

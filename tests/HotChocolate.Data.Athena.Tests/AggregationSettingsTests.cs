using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

/// <summary>AGG-21: what the server allows a client to do with an aggregation field.</summary>
public class AggregationSettingsTests
{
    private readonly FakeRunner _runner = new();

    [Fact]
    public async Task What_is_not_allowed_is_not_in_the_schema()
    {
        var schema = await SchemaAsync<Query>();

        Assert.Equal("DAY, CUSTOMER, CREATED", Values(schema, "enum SalesKeyField"));
        Assert.Equal("AMOUNT", Values(schema, "enum SalesValueField"));
        Assert.Equal("DAY, CREATED", Values(schema, "enum SalesTimeField"));
        Assert.Equal("COUNT, SUM, AVG", Values(schema, "enum SalesAggregateFunction"));
        Assert.Equal("DEFAULT, ROLLUP", Values(schema, "enum SalesGroupingMode"));
        Assert.Equal("DAY, MONTH", Values(schema, "enum SalesTimeUnit"));

        var group = Block(schema, "type SalesAggregate ");
        Assert.Contains("keys: SalesAggregateKeys!", group);
        Assert.Matches(@"(?s)count(\(.*?\))?: Long", group);
        Assert.Contains("sum: SalesSumFields!", group);
        Assert.Contains("avg: SalesAvgFields!", group);
        Assert.DoesNotContain("min", group);
        Assert.DoesNotContain("max", group);
        Assert.DoesNotContain("countDistinct", group);
        Assert.DoesNotContain("approxPercentile", group);

        Assert.Matches(@"(?s)^amount(\(.*?\))?: Decimal", Block(schema, "type SalesSumFields").Trim());

        var keys = Block(schema, "type SalesAggregateKeys");
        Assert.Contains("day", keys);
        Assert.Contains("customer", keys);
        Assert.Contains("created", keys);
        Assert.DoesNotContain("region", keys);
        Assert.DoesNotContain("amount", keys);

        var arguments = Block(schema, "salesAggregate(", ')');
        Assert.Contains("groupBy: [SalesKeyField!]", arguments);
        Assert.Contains("timeBuckets: [SalesTimeBucketInput!]", arguments);
        Assert.Contains("grouping: SalesGroupingMode", arguments);

        var condition = Block(schema, "input SalesAggregateConditionInput");
        Assert.Contains("function: SalesAggregateFunction!", condition);
        Assert.Contains("field: SalesValueField", condition);

        var order = Block(schema, "input SalesAggregateOrderInput");
        Assert.Contains("key: SalesKeyField", order);
        Assert.Contains("field: SalesValueField", order);
    }

    [Fact]
    public async Task A_field_without_settings_keeps_the_whole_schema()
    {
        var schema = await SchemaAsync<Query>();

        Assert.Equal("ID, DAY, CUSTOMER, REGION, AMOUNT, QTY, CREATED", Values(schema, "enum OrderField"));
        Assert.Equal(
            "COUNT, COUNT_DISTINCT, APPROX_DISTINCT, SUM, AVG, MIN, MAX, APPROX_PERCENTILE, STDDEV_SAMP, STDDEV_POP, VAR_SAMP, VAR_POP, SKEWNESS, KURTOSIS, GEOMETRIC_MEAN",
            Values(schema, "enum AthenaAggregateFunction"));
        Assert.Equal("DEFAULT, ROLLUP, CUBE", Values(schema, "enum AthenaGroupingMode"));
        Assert.DoesNotContain("OrderKeyField", schema);
        Assert.DoesNotContain("OrderValueField", schema);

        // Two fields that allow the same things share their types.
        Assert.Contains("limitedAggregate(", schema);
        Assert.Equal(2, schema.Split("type OrderAggregate {").Length);
    }

    [Fact]
    public async Task Arguments_with_nothing_to_choose_from_are_removed()
    {
        var schema = await SchemaAsync<Query>();
        var arguments = Block(schema, "plainAggregate(", ')');

        Assert.Contains("groupBy: [PlainKeyField!]", arguments);
        Assert.Contains("having: [PlainAggregateConditionInput!]", arguments);
        Assert.DoesNotContain("grouping", arguments);
        Assert.DoesNotContain("timeBuckets", arguments);

        var group = Block(schema, "type PlainAggregate ");
        Assert.Contains("keys", group);
        Assert.Contains("count", group);
        Assert.DoesNotContain("sum", group);

        Assert.Equal("COUNT", Values(schema, "enum PlainAggregateFunction"));

        // Nothing to group by: no keys, no order by a key.
        var totals = Block(schema, "totalsAggregate(", ')');
        Assert.DoesNotContain("groupBy", totals);
        Assert.DoesNotContain("grouping", totals);
        Assert.DoesNotContain("keys", Block(schema, "type TotalsAggregate "));
        Assert.DoesNotContain("key:", Block(schema, "input TotalsAggregateOrderInput"));
    }

    [Theory]
    [InlineData("{ salesAggregate(groupBy: [REGION]) { count } }")]
    [InlineData("{ salesAggregate { max { amount } } }")]
    [InlineData("{ salesAggregate { sum { qty } } }")]
    [InlineData("{ salesAggregate(grouping: CUBE) { count } }")]
    [InlineData("{ salesAggregate(timeBuckets: [{ field: CREATED, unit: HOUR }]) { count } }")]
    [InlineData("{ salesAggregate(having: [{ function: MAX, field: AMOUNT, gt: 1 }]) { count } }")]
    [InlineData("{ salesAggregate(order: [{ function: SUM, field: QTY }]) { count } }")]
    [InlineData("{ plainAggregate(grouping: ROLLUP) { count } }")]
    [InlineData("{ totalsAggregate(groupBy: [DAY]) { count } }")]
    public async Task A_request_beyond_the_schema_fails_the_validation(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.Contains("\"errors\"", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task What_is_allowed_works()
    {
        await ExecuteAsync(
            """
            {
              salesAggregate(
                groupBy: [CUSTOMER]
                timeBuckets: [{ field: DAY, unit: MONTH }]
                grouping: ROLLUP
                having: [{ function: SUM, field: AMOUNT, gt: 10 }]
                order: [{ key: DAY }, { function: AVG, field: AMOUNT, direction: DESC }]
              ) { keys { day customer } count sum { amount } avg { amount } }
            }
            """);

        Assert.Equal(
            """
            SELECT "athena_g1" AS "k_day", "customer" AS "k_customer", count(*) AS "count", sum("amount") AS "sum_amount", avg("amount") AS "avg_amount" FROM (SELECT *, date_trunc('month', "day") AS "athena_g1" FROM "orders") GROUP BY ROLLUP ("athena_g1", "customer") HAVING sum("amount") > 10 ORDER BY "athena_g1" ASC, avg("amount") DESC LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Fact]
    public async Task Default_keys_group_a_request_that_names_none()
    {
        await ExecuteAsync("{ salesAggregate { keys { day } count } }");
        Assert.Equal("""SELECT "day" AS "k_day", count(*) AS "count" FROM "orders" GROUP BY "day" LIMIT 100""", _runner.Sql);

        // An empty list asks for the totals.
        await ExecuteAsync("{ salesAggregate(groupBy: []) { count } }");
        Assert.Equal("""SELECT count(*) AS "count" FROM "orders" LIMIT 100""", _runner.Sql);

        await ExecuteAsync("{ salesAggregate(groupBy: [CUSTOMER]) { count } }");
        Assert.Equal("""SELECT "customer" AS "k_customer", count(*) AS "count" FROM "orders" GROUP BY "customer" LIMIT 100""", _runner.Sql);

        // Buckets are keys too.
        await ExecuteAsync("{ salesAggregate(timeBuckets: [{ field: DAY, unit: MONTH }]) { count } }");
        Assert.Equal(
            """SELECT date_trunc('month', "day") AS "k_day", count(*) AS "count" FROM "orders" GROUP BY date_trunc('month', "day") LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_number_of_keys_is_limited()
    {
        await ExecuteAsync("{ salesAggregate(groupBy: [DAY, CUSTOMER]) { count } }");

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ salesAggregate(groupBy: [DAY, CUSTOMER], timeBuckets: [{ field: CREATED, unit: DAY }]) { count } }",
            _runner);

        Assert.Contains("grouped by 3 keys, `salesAggregate` allows 2", json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task Time_zones_are_the_ones_of_the_server()
    {
        // The default zone of the field.
        await ExecuteAsync("{ salesAggregate(timeBuckets: [{ field: CREATED, unit: DAY }]) { count } }");
        Assert.Contains("""date_trunc('day', "created" AT TIME ZONE 'Europe/Kyiv')""", _runner.Sql);

        await ExecuteAsync("""{ salesAggregate(timeBuckets: [{ field: CREATED, unit: DAY, timeZone: "UTC" }]) { count } }""");
        Assert.Contains("""date_trunc('day', "created" AT TIME ZONE 'UTC')""", _runner.Sql);

        // A date has no zone, the default one is not applied to it.
        await ExecuteAsync("{ salesAggregate(timeBuckets: [{ field: DAY, unit: DAY }]) { count } }");
        Assert.Contains("""date_trunc('day', "day")""", _runner.Sql);

        var json = await TestGateway.ExecuteAsync<Query>(
            """{ salesAggregate(timeBuckets: [{ field: CREATED, unit: DAY, timeZone: "+03:00" }]) { count } }""",
            _runner);

        Assert.Contains("the time zone is not allowed here. Use one of: UTC, Europe/Kyiv", json);
        Assert.Equal(3, _runner.Statements.Count);
    }

    [Fact]
    public async Task The_limits_of_a_field_come_from_its_settings()
    {
        await ExecuteAsync("{ limitedAggregate(groupBy: [DAY]) { count } }");
        Assert.EndsWith("LIMIT 5", _runner.Sql);

        await ExecuteAsync("{ limitedAggregate(groupBy: [DAY], take: 6) { count } }");
        Assert.EndsWith("LIMIT 6", _runner.Sql);

        await ExecuteAsync("{ limitedAggregate(groupBy: [DAY], take: 50) { count } }");
        Assert.EndsWith("LIMIT 7", _runner.Sql);
    }

    [Fact]
    public async Task A_field_of_a_code_first_type_takes_the_same_settings()
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType(d => d
                .Name("Query")
                .Field("report")
                .UseAthenaAggregation<Order>(s =>
                {
                    s.Name = "Report";
                    s.Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Max;
                    s.GroupByFields = [nameof(Order.Region)];
                    s.MaxGroupKeys = 1;
                })
                .Resolve(async context => await context.AthenaAggregation<Order>("orders").ExecuteAsync(context.RequestAborted)))
            .AddFiltering()
            .AddSorting());

        var schema = executor.Schema.ToString().ReplaceLineEndings("\n");

        Assert.Equal("REGION", Values(schema, "enum ReportKeyField"));
        Assert.Equal("COUNT, MAX", Values(schema, "enum ReportAggregateFunction"));

        var json = (await executor.ExecuteAsync(
            """{ report(where: { qty: { gt: 1 } }, groupBy: [REGION]) { keys { region } count max { qty } } }""")).ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            """SELECT "region" AS "k_region", count(*) AS "count", max("qty") AS "max_qty" FROM "orders" WHERE "qty" > 1 GROUP BY "region" LIMIT 100""",
            _runner.Sql);
    }

    [Theory]
    [InlineData(typeof(UnknownKey), "`GroupByFields` names `Nope`")]
    [InlineData(typeof(UnknownValue), "`AggregateFields` names `Tags`")]
    [InlineData(typeof(DefaultOutsideKeys), "`DefaultGroupBy` names `Region`")]
    [InlineData(typeof(TooManyDefaults), "`DefaultGroupBy` has more keys than `MaxGroupKeys` allows")]
    [InlineData(typeof(UnknownZone), "The time zone `Mars/Olympus` is not known")]
    [InlineData(typeof(DefaultZoneNotAllowed), "`DefaultTimeZone` is not among `TimeZones`")]
    [InlineData(typeof(SameNameDifferentRules), "Give one of them a name of its own")]
    [InlineData(typeof(NothingAllowed), "Neither a key nor a function is allowed")]
    public async Task A_wrong_setting_fails_the_schema(Type query, string expected)
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType(query)
            .AddFiltering()
            .AddSorting()));

        Assert.Contains(expected, exception.ToString());
    }

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    private async Task<string> SchemaAsync<TQuery>() where TQuery : class
        => (await TestGateway.CreateExecutorAsync<TQuery>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

    private static string Block(string schema, string start, char end = '}')
    {
        var index = schema.IndexOf(start, StringComparison.Ordinal);
        Assert.True(index >= 0, $"`{start}` is not in the schema.");

        var block = schema[(index + start.Length)..];
        return block[..block.IndexOf(end)].TrimStart(' ', '{').Trim();
    }

    private static string Values(string schema, string start)
        => string.Join(", ", Block(schema, start + " ").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    public class Query
    {
        [UseAthenaAggregation<Order>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetOrdersAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);

        [UseAthenaAggregation<Order>(
            Name = "Sales",
            Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Sum | AthenaAggregateFunctions.Avg,
            GroupByFields = [nameof(Order.Day), nameof(Order.Customer), nameof(Order.Created)],
            AggregateFields = [nameof(Order.Amount)],
            Groupings = AthenaGroupings.Rollup,
            MaxGroupKeys = 2,
            DefaultGroupBy = [nameof(Order.Day)],
            TimeUnits = AthenaTimeUnits.Day | AthenaTimeUnits.Month,
            TimeZones = ["UTC", "Europe/Kyiv"],
            DefaultTimeZone = "Europe/Kyiv")]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetSalesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);

        [UseAthenaAggregation<Order>(
            Name = "Plain",
            Functions = AthenaAggregateFunctions.Count,
            GroupByFields = [nameof(Order.Day)],
            Groupings = AthenaGroupings.None,
            TimeUnits = AthenaTimeUnits.None)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPlainAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);

        [UseAthenaAggregation<Order>(Name = "Totals", GroupByFields = [])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetTotalsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);

        [UseAthenaAggregation<Order>]
        [AthenaSettings(DefaultLimit = 5, MaxLimit = 7)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetLimitedAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
    }

    public class UnknownKey
    {
        [UseAthenaAggregation<Order>(GroupByFields = ["Nope"])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetA(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
    }

    public class UnknownValue
    {
        // A list is not a value an aggregation can use.
        [UseAthenaAggregation<Order>(AggregateFields = [nameof(Order.Tags)])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetA(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
    }

    public class DefaultOutsideKeys
    {
        [UseAthenaAggregation<Order>(GroupByFields = [nameof(Order.Day)], DefaultGroupBy = [nameof(Order.Region)])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetA(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
    }

    public class TooManyDefaults
    {
        [UseAthenaAggregation<Order>(MaxGroupKeys = 1, DefaultGroupBy = [nameof(Order.Day), nameof(Order.Region)])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetA(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
    }

    public class UnknownZone
    {
        [UseAthenaAggregation<Order>(TimeZones = ["Mars/Olympus"])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetA(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
    }

    public class DefaultZoneNotAllowed
    {
        [UseAthenaAggregation<Order>(TimeZones = ["UTC"], DefaultTimeZone = "Europe/Kyiv")]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetA(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
    }

    public class NothingAllowed
    {
        [UseAthenaAggregation<Order>(Functions = AthenaAggregateFunctions.None, GroupByFields = [])]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetA(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
    }

    public class SameNameDifferentRules
    {
        [UseAthenaAggregation<Order>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetA(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);

        [UseAthenaAggregation<Order>(Functions = AthenaAggregateFunctions.Count)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetB(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public DateOnly? Day { get; set; }

        public string? Customer { get; set; }

        public string? Region { get; set; }

        public decimal Amount { get; set; }

        public int Qty { get; set; }

        public DateTimeOffset Created { get; set; }

        public List<string>? Tags { get; set; }
    }
}

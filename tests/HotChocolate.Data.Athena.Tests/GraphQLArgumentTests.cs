using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

public class GraphQLArgumentTests
{
    private readonly FakeRunner _runner = new();

    [Theory]
    [InlineData("orders(distinct: true, take: 20, skip: 40) { customer day }", """SELECT DISTINCT "customer", "day" FROM "orders" ORDER BY "customer" ASC, "day" ASC OFFSET 40 LIMIT 20""")]
    [InlineData("orders(distinct: false) { customer }", """SELECT "customer" FROM "orders" LIMIT 100""")]
    [InlineData("orders { customer }", """SELECT "customer" FROM "orders" LIMIT 100""")]
    [InlineData("history(asOf: \"2024-01-15T12:30:00+02:00\") { id }", """SELECT "id" FROM "orders" FOR TIMESTAMP AS OF TIMESTAMP '2024-01-15 10:30:00.000 UTC' LIMIT 100""")]
    [InlineData("history(asOfVersion: 4218657654876543210) { id }", """SELECT "id" FROM "orders" FOR VERSION AS OF 4218657654876543210 LIMIT 100""")]
    [InlineData("history(sample: 2.5) { id }", """SELECT "id" FROM "orders" TABLESAMPLE BERNOULLI (2.5) LIMIT 100""")]
    [InlineData("history { id }", """SELECT "id" FROM "orders" LIMIT 100""")]
    // BUG-22: time travel and sampling are separate clauses, in the order the engine accepts.
    [InlineData("history(sample: 2.5, asOf: \"2024-01-15T12:30:00Z\") { id }", """SELECT "id" FROM "orders" FOR TIMESTAMP AS OF TIMESTAMP '2024-01-15 12:30:00.000 UTC' TABLESAMPLE BERNOULLI (2.5) LIMIT 100""")]
    [InlineData("history(asOfVersion: 7, sample: 50) { id }", """SELECT "id" FROM "orders" FOR VERSION AS OF 7 TABLESAMPLE BERNOULLI (50) LIMIT 100""")]
    [InlineData("pinned(sample: 50) { id }", """SELECT "id" FROM "orders" FOR VERSION AS OF 9 TABLESAMPLE BERNOULLI (50) LIMIT 100""")]
    [InlineData("pinned(asOf: \"2024-01-15T12:30:00Z\") { id }", """SELECT "id" FROM "orders" FOR VERSION AS OF 9 LIMIT 100""")]
    [InlineData("sampled(asOfVersion: 7, sample: 50) { id }", """SELECT "id" FROM "orders" FOR VERSION AS OF 7 TABLESAMPLE SYSTEM (10) LIMIT 100""")]
    [InlineData("manual(take: 3, distinct: true) { id }", """SELECT DISTINCT "id" FROM "orders" LIMIT 3""")]
    public async Task Field_arguments_shape_the_query(string field, string expected)
    {
        var json = await TestGateway.ExecuteAsync<Query>($"{{ {field} }}", _runner);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(expected, _runner.Sql);
    }

    [Theory]
    [InlineData("orders(asOf: \"2024-01-15T12:30:00Z\") { id }")]
    [InlineData("orders(sample: 5) { id }")]
    [InlineData("history(distinct: true) { id }")]
    public async Task Arguments_that_were_not_enabled_do_not_exist(string field)
    {
        var json = await TestGateway.ExecuteAsync<Query>($"{{ {field} }}", _runner);

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("history(sample: 0) { id }")]
    [InlineData("history(sample: 150) { id }")]
    [InlineData("orders(take: -1) { id }")]
    [InlineData("history(asOf: \"2024-01-15T12:30:00Z\", asOfVersion: 7) { id }")]
    public async Task Invalid_values_are_rejected(string field)
    {
        var json = await TestGateway.ExecuteAsync<Query>($"{{ {field} }}", _runner);

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    public class Query
    {
        [UseAthenaArguments]
        public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.TimeTravel | AthenaArguments.Sample)]
        public IExecutable<Order> GetHistory(IResolverContext context) => context.AthenaQuery<Order>("orders");

        // What the server sets replaces the same setting of the client and leaves the other one alone.
        [UseAthenaArguments(AthenaArguments.TimeTravel | AthenaArguments.Sample)]
        public IExecutable<Order> GetPinned(IResolverContext context) => context.AthenaQuery<Order>("orders").AsOfVersion(9);

        [UseAthenaArguments(AthenaArguments.TimeTravel | AthenaArguments.Sample)]
        public IExecutable<Order> GetSampled(IResolverContext context)
            => context.AthenaQuery<Order>("orders").Sample(10, AthenaSampleMethod.System);

        // Arguments declared by hand are picked up by their names.
        public IExecutable<Order> GetManual(IResolverContext context, int? take, bool? distinct)
            => context.AthenaQuery<Order>("orders");
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public string? Customer { get; set; }

        public string? Day { get; set; }
    }
}

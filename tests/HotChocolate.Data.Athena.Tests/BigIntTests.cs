using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// TYPE-04
public class BigIntTests
{
    // 2^53 + 1: a JavaScript number cannot hold it.
    private const string Big = "9007199254740993";

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("count(*)")
            ? new AthenaResultSet(["count", "sum_big"], [["3", Big]])
            : new AthenaResultSet(["id", "big", "small", "tagged"], [["e-1", Big, null, Big]])
    };

    [Fact]
    public async Task By_default_a_long_is_a_number()
    {
        var executor = await CreateExecutorAsync(asString: false);
        var json = (await executor.ExecuteAsync("{ events { big } }")).ToJson();

        Assert.Contains("big: Long!", executor.Schema.ToString());
        Assert.Contains($"\"big\": {Big}", json);
    }

    [Fact]
    public async Task The_server_writes_every_long_as_a_string()
    {
        var executor = await CreateExecutorAsync(asString: true);
        var schema = executor.Schema.ToString();
        var json = (await executor.ExecuteAsync("{ events { big small } }")).ToJson();

        Assert.Contains("big: BigInt!", schema);
        Assert.Contains("small: BigInt", schema);
        Assert.Contains("scalar BigInt", schema);
        // The filters of Hot Chocolate keep the declaration of Long in the schema, but nothing uses it.
        Assert.DoesNotContain(": Long", schema);
        Assert.DoesNotContain("[Long", schema);
        Assert.Contains("big: BigIntOperationFilterInput", schema);
        Assert.Contains($"\"big\": \"{Big}\"", json);
        Assert.Contains("\"small\": null", json);
    }

    [Fact]
    public async Task One_field_can_be_a_string_alone()
    {
        var executor = await CreateExecutorAsync(asString: false);
        var schema = executor.Schema.ToString();
        var json = (await executor.ExecuteAsync("{ events { big tagged } }")).ToJson();

        Assert.Contains("big: Long!", schema);
        Assert.Contains("tagged: BigInt!", schema);
        Assert.Contains($"\"big\": {Big}", json);
        Assert.Contains($"\"tagged\": \"{Big}\"", json);
    }

    [Theory]
    [InlineData($$"""{ events(where: { big: { eq: "{{Big}}" } }) { id } }""")]
    [InlineData($$"""{ events(where: { big: { eq: {{Big}} } }) { id } }""")]
    public async Task A_filter_takes_the_value_as_a_string_or_a_number(string query)
    {
        var executor = await CreateExecutorAsync(asString: true);
        var json = (await executor.ExecuteAsync(query)).ToJson();

        Assert.False(json.Contains("errors"), json);
        Assert.Equal($"""SELECT "id" FROM "events" WHERE "big" = {Big} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_order_of_the_calls_does_not_matter()
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaLongAsString()
            .AddAthenaFiltering());

        Assert.Contains("big: BigIntOperationFilterInput", executor.Schema.ToString());
    }

    [Fact]
    public async Task A_variable_carries_the_value_as_a_string()
    {
        var executor = await CreateExecutorAsync(asString: true);
        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("query ($v: BigInt) { events(where: { big: { gt: $v } }) { id } }")
                .SetVariableValues(new Dictionary<string, object?> { ["v"] = Big })
                .Build());

        Assert.False(result.ToJson().Contains("errors"), result.ToJson());
        Assert.Equal($"""SELECT "id" FROM "events" WHERE "big" > {Big} LIMIT 100""", _runner.Sql);
    }

    [Theory]
    [InlineData("\"12a\"")]
    [InlineData("\"9223372036854775808\"")]
    [InlineData("1.5")]
    public async Task A_value_that_is_not_a_64_bit_integer_is_refused(string value)
    {
        var executor = await CreateExecutorAsync(asString: true);
        var json = (await executor.ExecuteAsync($"{{ events(where: {{ big: {{ eq: {value} }} }}) {{ id }} }}")).ToJson();

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Aggregates_of_a_long_and_the_count_are_strings_too()
    {
        var executor = await CreateExecutorAsync(asString: true);
        var json = (await executor.ExecuteAsync("{ eventsAggregate { count sum { big } } }")).ToJson();

        Assert.False(json.Contains("errors"), json);
        Assert.Contains("\"count\": \"3\"", json);
        Assert.Contains($"\"big\": \"{Big}\"", json);
    }

    [Fact]
    public async Task A_snapshot_of_Iceberg_is_given_as_a_string()
    {
        var executor = await CreateExecutorAsync(asString: true);
        var json = (await executor.ExecuteAsync($$"""{ history(asOfVersion: "{{Big}}") { id } }""")).ToJson();

        Assert.False(json.Contains("errors"), json);
        Assert.Contains($"FOR VERSION AS OF {Big}", _runner.Sql);
    }

    private Task<IRequestExecutor> CreateExecutorAsync(bool asString)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering()
            .AddSorting();

        if (asString)
        {
            builder.AddAthenaLongAsString();
        }

        return TestGateway.BuildAsync(builder);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(ct);

        [UseAthenaArguments(AthenaArguments.AsOfVersion)]
        public IExecutable<Event> GetHistory(IResolverContext context) => context.AthenaQuery<Event>("events");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public long Big { get; set; }

        public long? Small { get; set; }

        [GraphQLType<NonNullType<AthenaBigIntType>>]
        public long Tagged { get; set; }
    }
}

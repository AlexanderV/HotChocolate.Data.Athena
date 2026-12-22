using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// GQL-26: the client says that it wants the whole table to be read, where the server lets it.
public class FullScanArgumentTests
{
    public class Event
    {
        public int Id { get; set; }

        [AthenaPartition(Equality = true)]
        public string Region { get; set; } = "";

        [AthenaPartition(Required = true, MaxRange = 31)]
        public DateOnly Day { get; set; }

        [AthenaRelation("tags", nameof(Id), nameof(Tag.EventId))]
        [UseAthenaArguments(AthenaArguments.FullScan)]
        public List<Tag> Tags { get; set; } = [];
    }

    public class Tag
    {
        public int EventId { get; set; }

        public string? Name { get; set; }

        [AthenaPartition]
        public string? Shard { get; set; }
    }

    public class Query
    {
        [UseFiltering]
        [UseAthenaArguments(AthenaArguments.FullScan | AthenaArguments.Take)]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        public IExecutable<Event> GetStrict(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseAthenaArguments(AthenaArguments.FullScan)]
        [AthenaSettings(AllowFullScan = false)]
        public IExecutable<Event> GetForbidden(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseAthenaAggregation<Event>(FullScan = true)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventStats(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(cancellationToken);
    }

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("FROM \"tags\"")
            ? new AthenaResultSet(["name", "eventid"], [["a", "1"]])
            : sql.Contains("count(*)")
                ? new AthenaResultSet(["count"], [["3"]])
                : new AthenaResultSet(["id"], [["1"]])
    };

    private Task<IRequestExecutor> CreateAsync(Action<AthenaOptions>? configure = null, Action<IRequestExecutorBuilder>? schema = null)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false);

        schema?.Invoke(builder);

        return TestGateway.BuildAsync(builder);
    }

    private async Task<string> RunAsync(string query, Action<AthenaOptions>? configure = null)
        => (await (await CreateAsync(configure)).ExecuteAsync(query)).ToJson();

    [Fact]
    public async Task With_consent_the_table_is_read_without_partition_filters()
    {
        var json = await RunAsync("{ events(fullScan: true) { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Equal("SELECT \"id\" FROM \"events\" LIMIT 100", Assert.Single(_runner.Statements));
    }

    [Theory]
    [InlineData("{ events { id } }")]
    [InlineData("{ events(fullScan: false) { id } }")]
    [InlineData("{ events(fullScan: null) { id } }")]
    public async Task Without_consent_the_check_stands_and_says_how_to_give_it(string query)
    {
        var json = await RunAsync(query);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Contains("fullScan: true", json);
        Assert.Empty(_runner.Statements);
    }

    // A filter that does not satisfy the check stays a filter: the consent only lifts the check.
    [Fact]
    public async Task The_filter_of_the_client_still_applies()
    {
        await RunAsync("{ events(fullScan: true, where: { id: { gt: 5 } }, take: 3) { id } }");

        Assert.Equal("SELECT \"id\" FROM \"events\" WHERE \"id\" > 5 LIMIT 3", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_field_without_the_argument_has_none_and_says_nothing_about_it()
    {
        var unknown = await RunAsync("{ strict(fullScan: true) { id } }");
        var refused = await RunAsync("{ strict { id } }");

        Assert.Contains("errors", unknown);
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, refused);
        Assert.DoesNotContain("fullScan", refused);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_policy_of_the_server_takes_the_consent_away()
    {
        var consent = await RunAsync("{ forbidden(fullScan: true) { id } }");
        var without = await RunAsync("{ forbidden { id } }");

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, consent);
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, without);
        Assert.DoesNotContain("fullScan: true", without);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_global_policy_forbids_every_field()
    {
        var json = await RunAsync("{ events(fullScan: true) { id } }", o => o.Arguments.AllowFullScan = false);

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_consent_can_come_in_a_variable()
    {
        var executor = await CreateAsync();
        var request = OperationRequestBuilder.New()
            .SetDocument("query($whole: Boolean) { events(fullScan: $whole) { id } }")
            .SetVariableValues(new Dictionary<string, object?> { ["whole"] = true });

        var json = (await executor.ExecuteAsync(request.Build())).ToJson();

        Assert.False(json.Contains("errors"), json);
    }

    [Fact]
    public async Task An_aggregation_takes_the_consent_too()
    {
        var without = await RunAsync("{ eventStats { count } }");
        var with = await RunAsync("{ eventStats(fullScan: true) { count } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, without);
        Assert.Contains("fullScan: true", without);
        Assert.False(with.Contains("errors"), with);
        Assert.Contains("FROM \"events\"", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_relation_takes_the_consent_for_the_related_table()
    {
        _runner.Statements.Clear();

        var without = await RunAsync("{ events(fullScan: true) { tags { name } } }");
        var with = await RunAsync("{ events(fullScan: true) { tags(fullScan: true) { name } } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, without);
        Assert.False(with.Contains("errors"), with);
        Assert.Contains(_runner.Statements, sql => sql.Contains("FROM \"tags\""));
    }

    [Fact]
    public async Task Generated_fields_have_the_argument_when_asked()
    {
        var executor = await CreateAsync(schema: b => b.AddAthenaEntity<Event>("rawEvents", "events", o => o.Arguments |= AthenaArguments.FullScan));

        foreach (var query in new[]
        {
            "{ rawEvents(fullScan: true) { id } }",
            "{ rawEventsPage(fullScan: true) { items { id } } }",
            "{ rawEventsConnection(fullScan: true) { nodes { id } } }",
            "{ rawEventsAggregate(fullScan: true) { count } }"
        })
        {
            var json = (await executor.ExecuteAsync(query)).ToJson();

            Assert.False(json.Contains("errors"), json);
        }
    }

    [Fact]
    public async Task The_consent_goes_with_the_arguments_of_a_page()
    {
        var executor = await CreateAsync(schema: b => b.AddAthenaEntity<Event>("rawEvents", "events", o => o.Arguments |= AthenaArguments.FullScan));

        var json = (await executor.ExecuteAsync("{ rawEventsPage(fullScan: true, skip: 2, take: 3) { items { id } } }")).ToJson();

        Assert.False(json.Contains("errors"), json);
        Assert.Equal("SELECT \"id\" FROM \"events\" ORDER BY \"id\" ASC OFFSET 2 LIMIT 4", Assert.Single(_runner.Statements));
    }

    // A default of the server on a column that is no partition is a condition like any other: the consent does not take it away
    // (the default on a partition column goes with the consent, MIX-12).
    [Fact]
    public async Task A_default_filter_on_another_column_applies_with_the_consent_too()
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaDefaultFilter<Event>(_ => e => e.Id > 0)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        await executor.ExecuteAsync("{ events(fullScan: true) { id } }");

        Assert.Equal("SELECT \"id\" FROM \"events\" WHERE \"id\" > 0 LIMIT 100", Assert.Single(_runner.Statements));
    }

    // The consent lifts the partition check only.
    [Fact]
    public async Task The_other_limits_stay()
    {
        var json = await RunAsync("{ a: events(fullScan: true) { id } b: events(fullScan: true) { id } }", o => o.MaxQueriesPerRequest = 1);

        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, json);
    }
}

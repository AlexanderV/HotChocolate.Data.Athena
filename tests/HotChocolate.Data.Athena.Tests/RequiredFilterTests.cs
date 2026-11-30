using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// GQL-12: the schema says which partition columns a query has to restrict.
public class RequiredFilterTests
{
    public class Event
    {
        public int Id { get; set; }

        [AthenaPartition(Required = true, MaxRange = 31)]
        public DateOnly Day { get; set; }

        [AthenaPartition(Equality = true)]
        public string Region { get; set; } = "";

        [AthenaPartition]
        public string? Source { get; set; }

        public string? Kind { get; set; }

        [AthenaRelation("tags", nameof(Id), nameof(Tag.EventId))]
        public List<Tag> Tags { get; set; } = [];
    }

    public class Tag
    {
        public int EventId { get; set; }

        public string? Name { get; set; }
    }

    // The only partition column is the one that is required, marked or not.
    public class Click
    {
        public int Id { get; set; }

        [AthenaPartition(BoundedRange = true)]
        public DateOnly Day { get; set; }
    }

    public class Ambiguous
    {
        [AthenaPartition]
        public DateOnly Day { get; set; }

        [AthenaPartition]
        public string Region { get; set; } = "";
    }

    public class Query
    {
        [UseAthenaRequiredFiltering<Event>]
        [UseSorting]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UsePaging(IncludeTotalCount = true)]
        [UseAthenaRequiredFiltering<Event>]
        public Task<HotChocolate.Types.Pagination.Connection<Event>> GetEventPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, cancellationToken);

        [UseFiltering]
        public IExecutable<Event> GetAnyEvents(IResolverContext context) => context.AthenaQuery<Event>("events").AllowFullScan();

        [UseAthenaAggregation<Event>(RequiredFiltering = true)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventStats(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(cancellationToken);

        [UseAthenaRequiredFiltering<Click>]
        public IExecutable<Click> GetClicks(IResolverContext context) => context.AthenaQuery<Click>("clicks");
    }

    public class AmbiguousQuery
    {
        [UseAthenaRequiredFiltering<Ambiguous>]
        public IExecutable<Ambiguous> GetRows(IResolverContext context) => context.AthenaQuery<Ambiguous>("rows");
    }

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
            ? new AthenaResultSet(["_col0"], [["1"]])
            : new AthenaResultSet(["id"], [["1"]])
    };

    private Task<IRequestExecutor> CreateAsync(Action<IRequestExecutorBuilder>? schema = null)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false);

        schema?.Invoke(builder);

        return TestGateway.BuildAsync(builder);
    }

    private async Task<string> RunAsync(string query) => (await (await CreateAsync()).ExecuteAsync(query)).ToJson();

    // The fields of an input type of the schema, one a line, without descriptions and directives.
    private static string[] Fields(string sdl, string input)
    {
        var start = sdl.IndexOf($"input {input} {{", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No input {input}:\n{sdl}");

        return [.. sdl[start..sdl.IndexOf("\n}", start, StringComparison.Ordinal)]
            .Split('\n')
            .Skip(1)
            .Select(line => line.Trim())
            .Where(line => line.Contains(": ") && !line.StartsWith('"'))
            .Select(line => line.Split(" @")[0])];
    }

    [Fact]
    public async Task The_schema_marks_the_required_columns_and_the_argument()
    {
        var sdl = (await CreateAsync()).Schema.ToString().Replace("\r", "");
        System.IO.File.WriteAllText(@"C:\Users\Public\gql12.graphql", sdl);
        System.IO.File.WriteAllText(@"C:\Users\Public\gql12.json", await RunAsync("{ events(where: { day: { eq: \"2024-01-01\" }, region: { eq: \"eu\" } }) { id } }"));

        Assert.Contains("events(where: EventRequiredFilterInput!", sdl.Replace("\n    ", ""));

        var required = Fields(sdl, "EventRequiredFilterInput");
        Assert.Contains("day: LocalDateOperationFilterInput!", required);
        Assert.Contains("region: StringOperationFilterInput!", required);
        Assert.Contains("source: StringOperationFilterInput", required);
        Assert.Contains("kind: StringOperationFilterInput", required);
        Assert.Contains("and: [EventBranchFilterInput!]", required);
        Assert.Contains("or: [EventBranchFilterInput!]", required);

        var branch = Fields(sdl, "EventBranchFilterInput");
        Assert.Contains("day: LocalDateOperationFilterInput", branch);
        Assert.Contains("and: [EventBranchFilterInput!]", branch);

        // A field of the same entity that asks for nothing keeps the ordinary filter.
        Assert.Contains("day: LocalDateOperationFilterInput", Fields(sdl, "EventFilterInput"));
        Assert.Contains("day: LocalDateOperationFilterInput!", Fields(sdl, "ClickRequiredFilterInput"));
    }

    [Fact]
    public async Task The_schema_says_what_is_asked_of_a_partition_column()
    {
        var sdl = (await CreateAsync()).Schema.ToString();

        Assert.Contains("every query has to restrict it. A range needs both bounds and may be at most 31 wide.", sdl);
        Assert.Contains("every query has to compare it with `eq` or `in`.", sdl);
        Assert.Contains("a query has to restrict a partition column.", sdl);
        Assert.Contains("a query has to restrict a partition column. A range needs both bounds.", sdl);
        Assert.Contains("Required. Partition column", sdl);
    }

    [Theory]
    [InlineData("{ events { id } }")]
    [InlineData("{ events(where: { kind: { eq: \"x\" } }) { id } }")]
    [InlineData("{ events(where: { day: { eq: \"2024-01-01\" } }) { id } }")]
    [InlineData("{ events(where: { or: [{ day: { eq: \"2024-01-01\" } }], region: { eq: \"eu\" } }) { id } }")]
    [InlineData("{ eventPages(first: 1) { nodes { id } } }")]
    public async Task A_query_without_the_required_columns_does_not_pass_validation(string query)
    {
        var json = await RunAsync(query);

        Assert.Contains("errors", json);
        Assert.DoesNotContain("ATHENA_", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task And_and_or_take_conditions_without_the_required_columns()
    {
        var json = await RunAsync(
            "{ events(where: { day: { eq: \"2024-01-01\" }, region: { eq: \"eu\" }, "
            + "or: [{ kind: { eq: \"a\" } }, { and: [{ id: { gt: 1 } }, { kind: { eq: \"b\" } }] }] }, order: { id: ASC }) { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Equal(
            "SELECT \"id\" FROM \"events\" WHERE \"day\" = DATE '2024-01-01' AND \"region\" = 'eu' AND "
            + "(\"kind\" = 'a' OR (\"id\" > 1 AND \"kind\" = 'b')) ORDER BY \"id\" ASC LIMIT 100",
            Assert.Single(_runner.Statements));
    }

    // The conditions joined at the top count for the partition check, as they do with the built-in `and`.
    [Fact]
    public async Task A_condition_inside_and_restricts_a_partition_like_one_at_the_top()
    {
        var json = await RunAsync(
            "{ events(where: { day: { neq: \"2024-01-01\" }, region: { eq: \"eu\" }, and: [{ day: { eq: \"2024-02-01\" } }] }) { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);
    }

    // The type of the schema cannot say more than that the column is there: what it holds is checked as before.
    [Theory]
    [InlineData("{ events(where: { day: {}, region: { eq: \"eu\" } }) { id } }")]
    [InlineData("{ events(where: { day: { gte: \"2024-01-01\" }, region: { eq: \"eu\" } }) { id } }")]
    public async Task The_partition_check_stays(string query)
    {
        var json = await RunAsync(query);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_filter_can_be_a_variable_and_counts_the_pages()
    {
        var executor = await CreateAsync();
        var request = OperationRequestBuilder.New()
            .SetDocument("query($where: EventRequiredFilterInput!) { eventPages(first: 1, where: $where) { totalCount nodes { id } } }")
            .SetVariableValues(new Dictionary<string, object?>
            {
                ["where"] = new Dictionary<string, object?>
                {
                    ["day"] = new Dictionary<string, object?> { ["eq"] = "2024-01-01" },
                    ["region"] = new Dictionary<string, object?> { ["eq"] = "eu" }
                }
            });

        var json = (await executor.ExecuteAsync(request.Build())).ToJson();

        Assert.False(json.Contains("errors"), json);
        Assert.Contains("SELECT count(*) FROM \"events\" WHERE \"day\" = DATE '2024-01-01' AND \"region\" = 'eu'", _runner.Statements);
    }

    [Fact]
    public async Task An_aggregation_can_require_the_columns_too()
    {
        var without = await RunAsync("{ eventStats { count } }");
        await RunAsync("{ eventStats(where: { day: { eq: \"2024-01-01\" }, region: { eq: \"eu\" } }) { count } }");

        Assert.Contains("errors", without);
        Assert.Contains("FROM \"events\" WHERE \"day\" = DATE '2024-01-01' AND \"region\" = 'eu'", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_condition_on_related_rows_stands_in_the_required_filter()
    {
        var json = await RunAsync(
            "{ events(where: { day: { eq: \"2024-01-01\" }, region: { eq: \"eu\" }, tags: { some: { name: { eq: \"x\" } } } }) { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Contains("EXISTS", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task Generated_fields_can_require_the_columns_too()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Click>("rawClicks", "clicks", o => o.RequiredFiltering = true));

        var without = (await executor.ExecuteAsync("{ rawClicks { id } }")).ToJson();
        var with = (await executor.ExecuteAsync("{ rawClicks(where: { day: { gte: \"2024-01-01\", lte: \"2024-01-02\" } }) { id } }")).ToJson();
        var aggregation = (await executor.ExecuteAsync("{ rawClicksAggregate { count } }")).ToJson();

        Assert.Contains("`where` is required", aggregation);

        Assert.Contains("errors", without);
        Assert.DoesNotContain("errors", with);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task Several_partition_columns_and_none_required_cannot_make_the_contract()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(async () => await new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<AmbiguousQuery>()
            .AddAthenaFiltering()
            .BuildRequestExecutorAsync());

        Assert.Contains("none marked as required", error.ToString());
    }
}

using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Filters;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SEC-05
public class FilterLimitTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("\"parents\"") ? new AthenaResultSet(["id"], [["p-1"]]) : new AthenaResultSet([], [])
    };

    [Theory]
    // Conditions: every operator of every field.
    [InlineData("""events(where: { id: { eq: "a", neq: "b" }, kind: { eq: "c", neq: "d" } })""", "more than 3 conditions")]
    [InlineData("""events(where: { or: [{ id: { eq: "a" } }, { id: { eq: "b" } }, { id: { eq: "c" } }, { id: { eq: "d" } }] })""", "more than 3 conditions")]
    [InlineData("""events(where: { tags: { any: true, some: { eq: "a", neq: "b", contains: "c" } } })""", "more than 3 conditions")]
    [InlineData("""events(where: { lines: { some: { sku: { eq: "a", neq: "b" }, qty: { gt: 1, lt: 5 } } } })""", "more than 3 conditions")]
    [InlineData("""events(where: { place: { city: { eq: "a", neq: "b", contains: "c", startsWith: "d" } } })""", "more than 3 conditions")]
    // Nesting of and / or / some / all / none.
    [InlineData("""events(where: { or: [{ and: [{ or: [{ id: { eq: "a" } }] }] }] })""", "deeper than 2 levels")]
    [InlineData("""events(where: { or: [{ lines: { some: { labels: { all: { eq: "a" } } } } }] })""", "deeper than 2 levels")]
    // Lists.
    [InlineData("""events(where: { id: { in: ["a", "b", "c", "d", "e"] } })""", "The list of `in` has 5 values, at most 4")]
    [InlineData("""events(where: { qty: { nin: [1, 2, 3, 4, 5] } })""", "The list of `nin` has 5 values, at most 4")]
    [InlineData("""events(where: { tags: { some: { in: ["a", "b", "c", "d", "e"] } } })""", "The list of `in` has 5 values, at most 4")]
    // Patterns.
    [InlineData("""events(where: { id: { contains: "123456789" } })""", "The value of `contains` is 9 characters long, at most 8")]
    [InlineData("""events(where: { id: { nstartsWith: "123456789" } })""", "The value of `nstartsWith` is 9 characters long, at most 8")]
    [InlineData("""events(where: { id: { matches: "^(a|b|c)+$" } })""", "The value of `matches` is 10 characters long, at most 8")]
    [InlineData("""events(where: { id: { iendsWith: "123456789" } })""", "The value of `iendsWith` is 9 characters long, at most 8")]
    [InlineData("""events(where: { tags: { none: { endsWith: "123456789" } } })""", "The value of `endsWith` is 9 characters long, at most 8")]
    [InlineData("""events(where: { id: { soundsLike: "123456789" } })""", "The value of `soundsLike` is 9 characters long, at most 8")]
    public async Task A_filter_beyond_a_limit_is_rejected_before_athena_sees_it(string field, string expected)
    {
        var json = await ExecuteAsync($"{{ {field} {{ id }} }}", Tight);

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
        Assert.Contains(expected, json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("""events(where: { id: { eq: "a", neq: "b" }, kind: { eq: "c" } })""")]
    [InlineData("""events(where: { or: [{ and: [{ id: { eq: "a" } }] }, { and: [{ id: { eq: "b" } }] }] })""")]
    [InlineData("""events(where: { lines: { some: { labels: { all: { eq: "a" } } } } })""")]
    [InlineData("""events(where: { id: { in: ["a", "b", "c", "d"] } })""")]
    [InlineData("""events(where: { id: { contains: "12345678" } })""")]
    // A value is not a pattern.
    [InlineData("""events(where: { id: { eq: "a value of any length" } })""")]
    [InlineData("""events(where: { id: { ieq: "a value of any length" } })""")]
    [InlineData("""events(where: { id: { in: ["a value of any length"] } })""")]
    // A nested object is not a level.
    [InlineData("""events(where: { or: [{ and: [{ place: { city: { eq: "a" } } }] }] })""")]
    public async Task A_filter_within_the_limits_runs(string field)
    {
        var json = await ExecuteAsync($"{{ {field} {{ id }} }}", Tight);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task The_defaults_let_an_ordinary_filter_through()
    {
        var ids = string.Join(", ", Enumerable.Range(0, 1000).Select(i => $"\"{i}\""));

        var json = await ExecuteAsync($$"""{ events(where: { id: { in: [{{ids}}] } }) { id } }""");

        Assert.False(json.Contains("\"errors\""), json);
    }

    [Theory]
    [InlineData(1001, null, "at most 1000")]
    [InlineData(1, 257, "at most 256")]
    public async Task The_defaults_stop_an_oversized_filter(int listSize, int? patternLength, string expected)
    {
        var ids = string.Join(", ", Enumerable.Range(0, listSize).Select(i => $"\"{i}\""));
        var pattern = patternLength is { } length ? ", kind: { contains: \"" + new string('x', length) + "\" }" : "";

        var json = await ExecuteAsync($$"""{ events(where: { id: { in: [{{ids}}] }{{pattern}} }) { id } }""");

        Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
        Assert.Contains(expected, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_limit_can_be_lifted()
    {
        var ids = string.Join(", ", Enumerable.Range(0, 1500).Select(i => $"\"{i}\""));

        var json = await ExecuteAsync(
            $$"""{ events(where: { id: { in: [{{ids}}] } }) { id } }""",
            o => o.FilterLimits.MaxListSize = null);

        Assert.False(json.Contains("\"errors\""), json);
    }

    // The attribute of a field replaces what it sets and leaves the rest as configured.
    [Theory]
    [InlineData("""export(where: { id: { in: ["a", "b", "c", "d", "e", "f"] } }) { id }""", null)]
    [InlineData("""export(where: { id: { in: ["a", "b", "c", "d", "e", "f", "g"] } }) { id }""", "at most 6")]
    [InlineData("""export(where: { id: { contains: "123456789" } }) { id }""", "at most 8")]
    [InlineData("""simple(where: { id: { eq: "a" } }) { id }""", null)]
    [InlineData("""simple(where: { id: { eq: "a", neq: "b" } }) { id }""", "more than 1 conditions")]
    [InlineData("""simple(where: { or: [{ id: { eq: "a" } }] }) { id }""", "deeper than 0 levels")]
    [InlineData("""open(where: { or: [{ and: [{ or: [{ id: { contains: "123456789", in: ["a", "b", "c", "d", "e"] }, kind: { eq: "a", neq: "b" } }] }] }] }) { id }""", null)]
    [InlineData("""parents { children(where: { id: { in: ["a", "b", "c", "d", "e", "f"] } }) { id } }""", null)]
    [InlineData("""parents { children(where: { id: { in: ["a", "b", "c", "d", "e", "f", "g"] } }) { id } }""", "at most 6")]
    public async Task A_field_replaces_the_limits(string field, string? error)
    {
        var json = await ExecuteAsync($"{{ {field} }}", Tight);

        if (error is null)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }
        else
        {
            Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
            Assert.Contains(error, json);
        }
    }

    [Theory]
    [InlineData("{ totals(having: [{ function: COUNT, gt: 1, lt: 9 }, { function: SUM, field: QTY, gte: 1 }]) { count } }", null)]
    [InlineData("{ totals(having: [{ function: COUNT, gt: 1, lt: 9 }, { function: SUM, field: QTY, gte: 1, lte: 5 }]) { count } }", "`having` has more than 3 conditions")]
    [InlineData("""{ totals(where: { id: { in: ["a", "b", "c", "d", "e"] } }) { count } }""", "at most 4")]
    public async Task Aggregations_are_limited_too(string query, string? error)
    {
        var json = await ExecuteAsync(query, Tight);

        if (error is null)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }
        else
        {
            Assert.Contains(AthenaErrorCodes.FilterTooComplex, json);
            Assert.Contains(error, json);
            Assert.Empty(_runner.Statements);
        }
    }

    // What the server adds is not counted.
    [Fact]
    public async Task Server_predicates_are_not_limited()
    {
        var json = await ExecuteAsync("{ pinned { id } }", Tight);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Contains("""IN ('a', 'b', 'c', 'd', 'e', 'f')""", _runner.Sql);
    }

    private static void Tight(AthenaOptions options)
        => options.FilterLimits = new AthenaFilterLimits
        {
            MaxPredicates = 3,
            MaxDepth = 2,
            MaxListSize = 4,
            MaxPatternLength = 8
        };

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddSingleton<PrestoFilterVisitor, BackwardPagingAndOperatorTests.SoundexVisitor>()
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            // The limits of the library are tested here, not the cost analysis of Hot Chocolate.
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering(c =>
            {
                c.Operation(BackwardPagingAndOperatorTests.SoundexVisitor.SoundsLike).Name("soundsLike");
                c.Configure<StringOperationFilterInputType>(
                    t => t.Operation(BackwardPagingAndOperatorTests.SoundexVisitor.SoundsLike).Type<StringType>());
            })
            .AddSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        [AthenaFilterLimits(MaxListSize = 6)]
        public IExecutable<Event> GetExport(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        [AthenaFilterLimits(MaxPredicates = 1, MaxDepth = 0)]
        public IExecutable<Event> GetSimple(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        [AthenaFilterLimits(
            MaxPredicates = AthenaFilterLimitsAttribute.Unlimited,
            MaxDepth = AthenaFilterLimitsAttribute.Unlimited,
            MaxListSize = AthenaFilterLimitsAttribute.Unlimited,
            MaxPatternLength = AthenaFilterLimitsAttribute.Unlimited)]
        public IExecutable<Event> GetOpen(IResolverContext context) => context.AthenaQuery<Event>("events");

        public IExecutable<Event> GetPinned(IResolverContext context)
            => context.AthenaQuery<Event>("events").WhereIn(e => e.Id, ["a", "b", "c", "d", "e", "f"]);

        public IExecutable<Parent> GetParents(IResolverContext context) => context.AthenaQuery<Parent>("parents");

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetTotals(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(ct);
    }

    public class Parent
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("events", nameof(Id), nameof(Event.Kind))]
        [UseFiltering]
        [AthenaFilterLimits(MaxListSize = 6)]
        public List<Event> Children { get; set; } = [];
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        public int Qty { get; set; }

        public List<string> Tags { get; set; } = [];

        public List<Line> Lines { get; set; } = [];

        public Place? Place { get; set; }
    }

    public class Line
    {
        public string Sku { get; set; } = string.Empty;

        public int Qty { get; set; }

        public List<string> Labels { get; set; } = [];
    }

    public class Place
    {
        public string? City { get; set; }
    }
}

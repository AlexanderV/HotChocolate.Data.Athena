using System.Text;
using System.Text.RegularExpressions;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-08
public class QueryLengthTests
{
    private const int MaxLength = 90;

    private static readonly string[] s_kinds = Enumerable.Range(1, 10).Select(i => $"k-{i:00}").ToArray();

    // Every statement returns one row per value of its list.
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [[Values(sql).Count.ToString()]])
            : new AthenaResultSet(["id", "kind"], Values(sql).Select(v => (IReadOnlyList<string?>)[$"e-{v}", v]).ToArray())
    };

    [Fact]
    public async Task A_statement_that_fits_is_sent_as_it_is()
    {
        var events = await Events(maxLength: 262_144).WhereIn(e => e.Kind, s_kinds).ToListAsync();

        Assert.Single(_runner.Statements);
        Assert.Equal(10, events.Count);
    }

    [Fact]
    public async Task A_long_list_is_split_into_statements_that_fit()
    {
        var events = await Events().WhereIn(e => e.Kind, s_kinds).ToListAsync();

        Assert.True(_runner.Statements.Count > 1);
        Assert.All(_runner.Statements, sql => Assert.True(Encoding.UTF8.GetByteCount(sql) <= MaxLength, sql));
        Assert.All(_runner.Statements, sql => Assert.StartsWith("""SELECT "id", "kind" FROM "events" WHERE "kind" IN ('k-""", sql));
        Assert.All(_runner.Statements, sql => Assert.EndsWith(" LIMIT 100", sql));

        // Every value is asked for once, and the rows of all parts come back.
        Assert.Equal(s_kinds, _runner.Statements.SelectMany(Values).Order());
        Assert.Equal(s_kinds, events.Select(e => e.Kind).Order());
    }

    [Fact]
    public async Task The_other_predicates_stay_in_every_part()
    {
        await Events().Where(e => e.Id, "x").WhereIn(e => e.Kind, s_kinds).ToListAsync();

        Assert.True(_runner.Statements.Count > 1);
        Assert.All(_runner.Statements, sql => Assert.Contains("""WHERE "id" = 'x' AND "kind" IN (""", sql));
    }

    [Fact]
    public async Task Repeated_values_are_asked_for_once()
    {
        var events = await Events().WhereIn(e => e.Kind, s_kinds.Concat(s_kinds)).ToListAsync();

        Assert.Equal(s_kinds, _runner.Statements.SelectMany(Values).Order());
        Assert.Equal(10, events.Count);
    }

    [Fact]
    public async Task A_missing_value_in_the_list_stays_in_one_part()
    {
        await Events().WhereIn(e => e.Kind, s_kinds.Append(null)).ToListAsync();

        Assert.Single(_runner.Statements, sql => sql.Contains("\"kind\" IS NULL"));
        Assert.Equal(s_kinds, _runner.Statements.SelectMany(Values).Order());
    }

    [Fact]
    public async Task The_limit_applies_to_the_rows_of_all_parts()
    {
        var events = await Events().WhereIn(e => e.Kind, s_kinds).Take(4).ToListAsync();

        Assert.Equal(4, events.Count);
        Assert.All(_runner.Statements, sql => Assert.EndsWith(" LIMIT 4", sql));
    }

    [Fact]
    public async Task A_result_that_is_cut_off_is_noticed_across_the_parts()
    {
        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            async () => await Events().WhereIn(e => e.Kind, s_kinds).Take(9).RequireComplete().ToListAsync());

        Assert.Equal(AthenaErrorCodes.ResultTruncated, exception.Errors[0].Code);

        Assert.Equal(10, (await Events().WhereIn(e => e.Kind, s_kinds).Take(10).RequireComplete().ToListAsync()).Count);
    }

    [Fact]
    public async Task The_counts_of_the_parts_are_added()
    {
        var count = await Events().WhereIn(e => e.Kind, s_kinds).CountAsync();

        Assert.Equal(10, count);
        Assert.True(_runner.Statements.Count > 1);
        Assert.All(_runner.Statements, sql => Assert.StartsWith("SELECT count(*) FROM", sql));
    }

    [Fact]
    public async Task Distinct_rows_are_split_when_the_column_of_the_list_is_selected()
    {
        var events = await Events().WhereIn(e => e.Kind, s_kinds).Distinct().ToListAsync();

        Assert.Equal(10, events.Count);
        Assert.All(_runner.Statements, sql => Assert.StartsWith("SELECT DISTINCT", sql));
    }

    [Fact]
    public async Task The_longest_list_is_the_one_that_is_split()
    {
        await Events(maxLength: 130).WhereIn(e => e.Id, ["a", "b"]).WhereIn(e => e.Kind, s_kinds).ToListAsync();

        Assert.True(_runner.Statements.Count > 1);
        Assert.All(_runner.Statements, sql => Assert.Contains("""WHERE "id" IN ('a', 'b') AND "kind" IN (""", sql));
    }

    // Parts cannot be put together into a sorted, skipped or grouped result.
    [Fact]
    public async Task A_query_that_cannot_be_split_is_rejected()
    {
        var factory = Factory();
        var query = factory.Query<Event>("events").WhereIn(e => e.Kind, s_kinds);

        Func<Task>[] rejected =
        [
            async () => await query.Skip(1).ToListAsync(),
            () => query.ToCollectionSegmentAsync(5, 5),
            () => query.ToConnectionAsync(e => e.Id, 5, null),
            // No list at all.
            async () => await factory.Query<Event>("events").Where(e => e.Kind, new string('x', 100)).ToListAsync(),
            // One value that is too long by itself.
            async () => await factory.Query<Event>("events").WhereIn(e => e.Kind, [new string('x', 100), "y"]).ToListAsync()
        ];

        foreach (var run in rejected)
        {
            var exception = await Assert.ThrowsAnyAsync<GraphQLException>(run);
            Assert.Equal(AthenaErrorCodes.QueryTooLarge, exception.Errors[0].Code);
        }

        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_filter_of_the_client_that_is_too_long_is_rejected()
    {
        var json = await TestGateway.ExecuteAsync<Query>(
            $$"""{ events(where: { kind: { in: [{{string.Join(", ", s_kinds.Select(k => $"\"{k}\""))}}] } }) { id } }""",
            _runner,
            o => o.MaxQueryLength = MaxLength);

        Assert.Contains(AthenaErrorCodes.QueryTooLarge, json);
        Assert.Contains("Athena accepts 90", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task With_execution_parameters_the_statement_without_the_values_is_measured()
    {
        await Events(o => o.UseExecutionParameters = true).WhereIn(e => e.Kind, s_kinds).ToListAsync();

        Assert.Equal(
            ["""SELECT "id", "kind" FROM "events" WHERE "kind" IN (?, ?, ?, ?, ?, ?, ?, ?, ?, ?) LIMIT 100"""],
            _runner.Statements);
    }

    // The children are grouped by their key, so the order only matters among the children of one parent.
    [Fact]
    public async Task The_keys_of_a_sorted_relation_are_split()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"")
                ? new AthenaResultSet(["id"], s_kinds.Select(k => (IReadOnlyList<string?>)[k]).ToArray())
                : new AthenaResultSet(
                    ["id", "kind"],
                    Values(sql).SelectMany(v => new IReadOnlyList<string?>[] { [$"a-{v}", v], [$"b-{v}", v] }).ToArray())
        };

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ zones { id events(order: [{ id: ASC }]) { id } } }",
            runner,
            o => o.MaxQueryLength = 110);

        var children = runner.Statements.Where(sql => sql.Contains("\"events\"")).ToArray();

        Assert.False(json.Contains("\"errors\""), json);
        Assert.True(children.Length > 1);
        Assert.All(children, sql => Assert.EndsWith("""ORDER BY "id" ASC LIMIT 1001""", sql));
        Assert.Equal(s_kinds, children.SelectMany(Values).Order());

        foreach (var kind in s_kinds)
        {
            Assert.Matches($"\"id\": \"{kind}\",\\s+\"events\": \\[\\s+{{\\s+\"id\": \"a-{kind}\"\\s+}},\\s+{{\\s+\"id\": \"b-{kind}\"", json);
        }
    }

    [Fact]
    public async Task The_runner_does_not_send_a_statement_that_is_too_long()
    {
        var athena = Substitute.For<IAmazonAthena>();
        var runner = new AthenaQueryRunner(athena, Options.Create(new AthenaOptions()));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => runner.ExecuteAsync($"SELECT '{new string('ї', 131_072)}'"));

        // Athena counts bytes, the letter takes two.
        Assert.Equal(AthenaErrorCodes.QueryTooLarge, exception.Errors[0].Code);
        await athena.DidNotReceive().StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    private static List<string> Values(string sql)
        => Regex.Matches(sql, "'(k-\\d\\d)'").Select(m => m.Groups[1].Value).ToList();

    private AthenaPrestoExecutable<Event> Events(int maxLength = MaxLength) => Events(o => o.MaxQueryLength = maxLength);

    private AthenaPrestoExecutable<Event> Events(Action<AthenaOptions> configure)
        => Factory(o =>
        {
            o.MaxQueryLength = MaxLength;
            configure(o);
        }).Query<Event>("events");

    private IAthenaQueryFactory Factory(Action<AthenaOptions>? configure = null)
        => new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(configure ?? (o => o.MaxQueryLength = MaxLength))
            .BuildServiceProvider()
            .GetRequiredService<IAthenaQueryFactory>();

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("events", nameof(Id), nameof(Event.Kind))]
        [UseSorting]
        public List<Event> Events { get; set; } = [];
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }
}

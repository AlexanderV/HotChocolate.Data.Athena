using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// COST-19
public class PartitionOrTests
{
    private static readonly DateOnly s_a = new(2024, 1, 1);
    private static readonly DateOnly s_b = new(2024, 1, 2);
    private static readonly DateOnly s_c = new(2024, 1, 10);

    private readonly FakeRunner _runner = new();

    // ---- what narrows

    [Theory]
    // The same column in every branch.
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-01-02" } }]""")]
    [InlineData("""or: [{ day: { in: ["2024-01-01", "2024-01-02"] } }, { day: { eq: "2024-01-03" } }]""")]
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { day: { gte: "2024-02-01", lt: "2024-03-01" } }]""")]
    [InlineData("""or: [{ day: { gt: "2024-01-01" } }, { day: { lte: "2023-01-01" } }]""")]
    [InlineData("""or: [{ region: { eq: "eu" } }, { region: { startsWith: "u" } }]""")]
    // One branch is enough: it is the whole condition.
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }]""")]
    // The branch may say more than the partition.
    [InlineData("""or: [{ day: { eq: "2024-01-01" }, kind: { eq: "a" } }, { day: { eq: "2024-01-02" } }]""")]
    [InlineData("""or: [{ and: [{ day: { eq: "2024-01-01" } }, { kind: { eq: "a" } }] }, { and: [{ kind: { eq: "b" } }, { day: { eq: "2024-01-02" } }] }]""")]
    // Two partition columns: the one that is in every branch carries the query.
    [InlineData("""or: [{ day: { eq: "2024-01-01" }, region: { eq: "eu" } }, { day: { eq: "2024-01-02" } }]""")]
    [InlineData("""or: [{ day: { eq: "2024-01-01" }, region: { eq: "eu" } }, { region: { eq: "us" }, day: { eq: "2024-01-02" } }]""")]
    // The restriction is inside of a nested group.
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { or: [{ day: { eq: "2024-01-02" } }, { day: { eq: "2024-01-03" } }] }]""")]
    [InlineData("""or: [{ and: [{ or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-01-02" } }] }, { kind: { eq: "a" } }] }, { day: { eq: "2024-01-03" } }]""")]
    // Another branch does not weaken a condition that holds for every row.
    [InlineData("""day: { eq: "2024-01-01" }, or: [{ kind: { eq: "a" } }, { kind: { eq: "b" } }]""")]
    [InlineData("""and: [{ or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-01-02" } }] }, { kind: { eq: "a" } }]""")]
    public async Task An_or_whose_every_branch_restricts_a_partition_column_is_accepted(string where)
    {
        var json = await ExecuteAsync("{ events(where: { " + where + " }) { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task The_statement_of_an_accepted_or_is_the_one_the_filter_says()
    {
        await ExecuteAsync("""{ events(where: { or: [{ day: { eq: "2024-01-01" } }, { and: [{ day: { in: ["2024-01-02", "2024-01-03"] } }, { kind: { eq: "a" } }] }] }) { id } }""");

        Assert.Equal(
            """
            SELECT "id" FROM "events" WHERE ("day" = DATE '2024-01-01' OR ("day" IN (DATE '2024-01-02', DATE '2024-01-03') AND "kind" = 'a')) LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Theory]
    // A branch that says nothing about a partition.
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { kind: { eq: "a" } }]""")]
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { and: [{ kind: { eq: "a" } }, { qty: { gt: 1 } }] }]""")]
    [InlineData("""or: [{ kind: { eq: "a" } }, { kind: { eq: "b" } }]""")]
    // An empty condition and an empty list are branches without a restriction.
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, {}]""")]
    [InlineData("""or: []""")]
    // A negation, a missing value and a branch that is not a restriction do not count.
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { day: { neq: "2024-01-02" } }]""")]
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { day: { nin: ["2024-01-02"] } }]""")]
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { day: { eq: null } }]""")]
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { day: { ngt: "2024-01-02" } }]""")]
    // The inner group has a branch that does not restrict.
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { or: [{ day: { eq: "2024-01-02" } }, { kind: { eq: "a" } }] }]""")]
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { and: [{ or: [{ day: { eq: "2024-01-02" } }, { kind: { eq: "a" } }] }, { qty: { gt: 1 } }] }]""")]
    public async Task An_or_with_a_branch_that_restricts_no_partition_is_rejected(string where)
    {
        var json = await ExecuteAsync("{ events(where: { " + where + " }) { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Contains("The query has to filter by a partition column: day, region.", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    // Each branch names a partition column, but not the same one: no column is narrowed for every row.
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { region: { eq: "eu" } }]""")]
    [InlineData("""or: [{ day: { eq: "2024-01-01" }, region: { eq: "eu" } }, { region: { eq: "us" } }, { day: { eq: "2024-01-02" } }]""")]
    public async Task Different_partition_columns_in_the_branches_narrow_nothing(string where)
    {
        var json = await ExecuteAsync("{ events(where: { " + where + " }) { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Conditions_on_other_columns_beside_an_or_change_nothing()
    {
        var json = await ExecuteAsync("""{ events(where: { or: [{ region: { eq: "eu" } }, { region: { eq: "us" } }], kind: { eq: "a" } }) { id } }""");

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task The_check_can_still_be_lifted()
    {
        var json = await ExecuteAsync("""{ events(where: { or: [{ kind: { eq: "a" } }, { kind: { eq: "b" } }] }) { id } }""", o => o.RequirePartitionFilter = false);

        Assert.False(json.Contains("errors"), json);
    }

    // ---- the policies of the columns

    [Theory]
    [InlineData("""or: [{ region: { eq: "eu" } }, { region: { eq: "us" } }]""", true)]
    [InlineData("""or: [{ region: { eq: "eu" }, day: { eq: "2024-01-01" } }, { region: { in: ["us", "ap"] } }]""", true)]
    [InlineData("""day: { eq: "2024-01-01" }, or: [{ region: { eq: "eu" } }, { region: { eq: "us" } }]""", true)]
    // The required column is in one branch only.
    [InlineData("""or: [{ region: { eq: "eu" } }, { day: { eq: "2024-01-01" } }]""", false)]
    [InlineData("""or: [{ region: { eq: "eu" } }, { day: { eq: "2024-01-01" }, region: { neq: "us" } }]""", false)]
    [InlineData("""day: { eq: "2024-01-01" }, or: [{ region: { eq: "eu" } }, { kind: { eq: "a" } }]""", false)]
    public async Task A_required_column_has_to_be_restricted_in_every_branch(string where, bool accepted)
    {
        var json = await ExecuteAsync("{ sales(where: { " + where + " }) { id } }");

        if (accepted)
        {
            Assert.False(json.Contains("errors"), json);
            Assert.Single(_runner.Statements);
        }
        else
        {
            Assert.Contains("The query has to filter by the partition column region.", json);
            Assert.Empty(_runner.Statements);
        }
    }

    [Theory]
    [InlineData("""or: [{ deviceId: { eq: "d-1" } }, { deviceId: { in: ["d-2", "d-3"] } }]""", true)]
    [InlineData("""or: [{ deviceId: { eq: "d-1" } }, { deviceId: { startsWith: "d-2" } }]""", false)]
    [InlineData("""or: [{ deviceId: { eq: "d-1" } }, { deviceId: { in: ["d-2", null] } }]""", false)]
    public async Task An_equality_column_needs_an_equality_in_every_branch(string where, bool accepted)
    {
        var json = await ExecuteAsync("{ devices(where: { " + where + " }) { id } }");

        if (accepted)
        {
            Assert.False(json.Contains("errors"), json);
            Assert.Single(_runner.Statements);
        }
        else
        {
            Assert.Contains("The partition column deviceid has to be compared with `eq` or `in`, a range is not enough.", json);
            Assert.Empty(_runner.Statements);
        }
    }

    [Theory]
    [InlineData("""or: [{ day: { eq: "2024-01-01" }, hour: { eq: 1 } }, { day: { eq: "2024-01-02" }, hour: { lt: 6 } }]""", true)]
    [InlineData("""or: [{ day: { eq: "2024-01-01" }, hour: { eq: 1 } }, { day: { eq: "2024-01-02" } }]""", false)]
    [InlineData("""hour: { eq: 1 }, or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-01-02" } }]""", true)]
    [InlineData("""hour: { eq: 1 }, or: [{ day: { eq: "2024-01-01" } }, { kind: { eq: "a" } }]""", false)]
    public async Task Every_partition_column_has_to_be_restricted_in_every_branch(string where, bool accepted)
    {
        var json = await ExecuteAsync("{ slots(where: { " + where + " }) { id } }", o => o.RequireAllPartitionFilters = true);

        if (accepted)
        {
            Assert.False(json.Contains("errors"), json);
            Assert.Single(_runner.Statements);
        }
        else
        {
            Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
            Assert.Empty(_runner.Statements);
        }
    }

    // ---- the width of a range

    [Theory]
    // Equalities are not ranges.
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-06-01" } }]""")]
    [InlineData("""or: [{ day: { in: ["2024-01-01", "2024-06-01"] } }, { day: { eq: "2023-01-01" } }]""")]
    // The ranges together stay within the limit: from the lowest lower bound to the highest upper bound.
    [InlineData("""or: [{ day: { gte: "2024-01-01", lt: "2024-01-10" } }, { day: { gte: "2024-01-05", lte: "2024-01-20" } }]""")]
    [InlineData("""or: [{ day: { gte: "2024-01-01", lt: "2024-01-10" } }, { day: { eq: "2024-01-20" } }]""")]
    [InlineData("""or: [{ day: { gte: "2024-01-01", lt: "2024-01-10" } }, { day: { in: ["2024-01-15", "2024-01-31"] } }]""")]
    public async Task Ranges_in_the_branches_are_measured_together_and_accepted_within_the_limit(string where)
    {
        var json = await ExecuteAsync("{ logs(where: { " + where + " }) { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);
    }

    [Theory]
    // Two narrow ranges far from each other: the check measures the whole of them.
    [InlineData(
        """or: [{ day: { gte: "2024-01-01", lt: "2024-01-03" } }, { day: { gte: "2024-03-01", lt: "2024-03-03" } }]""",
        "the range of `day` must not be wider than 31")]
    [InlineData(
        """or: [{ day: { gte: "2024-01-01", lt: "2024-01-03" } }, { day: { eq: "2024-03-01" } }]""",
        "the range of `day` must not be wider than 31")]
    // A branch without an end leaves the end of the whole open.
    [InlineData(
        """or: [{ day: { gte: "2024-01-01", lt: "2024-01-03" } }, { day: { gte: "2024-01-05" } }]""",
        "`day` needs both a lower and an upper bound, or `eq` / `in`")]
    // The ends of the branches are of the same column only.
    [InlineData(
        """or: [{ day: { gte: "2024-01-01" } }, { day: { lt: "2024-01-03" } }]""",
        "`day` needs both a lower and an upper bound, or `eq` / `in`")]
    public async Task A_range_that_is_too_wide_or_open_in_one_branch_does_not_count(string where, string reason)
    {
        var json = await ExecuteAsync("{ logs(where: { " + where + " }) { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Contains("A filter does not count: " + reason, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_bound_beside_the_or_narrows_the_ranges_of_the_branches()
    {
        // The or alone spans from the first of January to the third of March.
        var json = await ExecuteAsync(
            """{ logs(where: { or: [{ day: { gte: "2024-01-01", lt: "2024-01-03" } }, { day: { gte: "2024-01-05", lt: "2024-03-03" } }] }) { id } }""");

        Assert.Contains("the range of `day` must not be wider than 31", json);

        // The upper bound of the whole query is the twentieth: it is tighter than the one of the or.
        json = await ExecuteAsync(
            """{ logs(where: { day: { lt: "2024-01-20" }, or: [{ day: { gte: "2024-01-01", lt: "2024-01-03" } }, { day: { gte: "2024-01-05", lt: "2024-03-03" } }] }) { id } }""");

        Assert.False(json.Contains("errors"), json);
    }

    [Theory]
    [InlineData("""or: [{ shard: { eq: 1 } }, { shard: { in: [2, 3] } }]""", true)]
    [InlineData("""or: [{ shard: { eq: 1 } }, { shard: { gte: 2, lte: 3 } }]""", false)]
    [InlineData("""or: [{ shard: { gte: 1, lte: 2 } }, { shard: { gte: 2, lte: 3 } }]""", false)]
    public async Task A_hashed_column_is_narrowed_by_equalities_only(string where, bool accepted)
    {
        var json = await ExecuteAsync("{ hits(where: { " + where + " }) { id } }");

        if (accepted)
        {
            Assert.False(json.Contains("errors"), json);
            Assert.Single(_runner.Statements);
        }
        else
        {
            Assert.Contains("`shard` is spread over buckets, only `eq` and `in` narrow it", json);
            Assert.Empty(_runner.Statements);
        }
    }

    // FLT-08: the range is measured at the time of the query.
    [Fact]
    public async Task A_relative_range_counts_in_every_branch()
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());

        var json = (await executor.ExecuteAsync("{ logs(where: { or: [{ day: { inLast: { days: 3 } } }, { day: { inNext: { days: 2 } } }] }) { id } }")).ToJson();

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);

        _runner.Statements.Clear();
        json = (await executor.ExecuteAsync("""{ logs(where: { or: [{ day: { inLast: { days: 3 } } }, { id: { eq: "x" } }] }) { id } }""")).ToJson();

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);

        // Together the two ranges span more than the limit of 31 days.
        json = (await executor.ExecuteAsync("{ logs(where: { or: [{ day: { inLast: { days: 40 } } }, { day: { inNext: { days: 2 } } }] }) { id } }")).ToJson();

        Assert.Contains("the range of `day` must not be wider than 31", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the estimate of the scan

    [Theory]
    // The values of all the branches, each counted once.
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-01-02" } }]""", 200L)]
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-01-01" } }]""", 100L)]
    [InlineData("""or: [{ day: { in: ["2024-01-01", "2024-01-02"] } }, { day: { eq: "2024-01-03" } }, { day: { in: ["2024-01-02"] } }]""", 300L)]
    // The column with the fewest bytes wins, as it does without an or.
    [InlineData("""or: [{ day: { eq: "2024-01-01" }, region: { eq: "eu" } }, { day: { eq: "2024-01-01" }, region: { eq: "us" } }]""", 100L)]
    [InlineData("""or: [{ day: { eq: "2024-01-01" }, region: { eq: "eu" } }, { day: { eq: "2024-01-02" }, region: { eq: "eu" } }]""", 200L)]
    [InlineData("""or: [{ day: { eq: "2024-01-01" }, region: { eq: "eu" } }, { day: { eq: "2024-01-02" }, region: { in: ["eu", "us"] } }]""", 200L)]
    // A column that is not narrowed in every branch gives no estimate.
    [InlineData("""or: [{ day: { eq: "2024-01-01" }, region: { eq: "eu" } }, { day: { eq: "2024-01-02" } }, { day: { eq: "2024-01-03" } }]""", 300L)]
    [InlineData("""or: [{ region: { eq: "eu" } }, { region: { in: ["eu", "us"] } }]""", 2000L)]
    // The ranges of the branches together: from the lowest bound to the highest, both days counted.
    [InlineData("""or: [{ day: { gte: "2024-01-01", lte: "2024-01-03" } }, { day: { gte: "2024-01-01", lte: "2024-01-02" } }]""", 300L)]
    [InlineData("""or: [{ day: { gte: "2024-01-01", lte: "2024-01-07" } }, { day: { eq: "2024-01-10" } }]""", 1000L)]
    [InlineData("""or: [{ day: { gte: "2024-01-05", lte: "2024-01-07" } }, { day: { in: ["2024-01-01", "2024-01-02"] } }]""", 700L)]
    // One branch with no end gives no estimate for the day; the region of both branches does: two values.
    [InlineData("""or: [{ day: { gte: "2024-01-01", lte: "2024-01-03" }, region: { eq: "eu" } }, { day: { gte: "2024-01-05" }, region: { eq: "us" } }]""", 2000L)]
    // The conditions beside the or narrow it further.
    [InlineData("""day: { eq: "2024-01-01" }, or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-01-02" } }]""", 100L)]
    [InlineData("""day: { in: ["2024-01-01", "2024-01-02", "2024-01-03"] }, or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-01-02" } }]""", 200L)]
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-01-02" } }], and: [{ or: [{ day: { eq: "2024-01-02" } }, { day: { eq: "2024-01-03" } }, { day: { eq: "2024-01-04" } }] }]""", 200L)]
    public async Task The_estimate_counts_what_all_the_branches_leave(string where, long expected)
    {
        var json = await ExecuteAsync("{ events(where: { " + where + " }) { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Equal(expected, _runner.LastStatement!.ScanEstimate);
    }

    [Theory]
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-01-02" } }]""", 200L)]
    [InlineData("""or: [{ day: { eq: "2024-01-01" } }, { kind: { eq: "a" } }]""", 50_000L)]
    [InlineData("""or: [{ day: { gte: "2024-01-01" } }, { day: { eq: "2024-01-02" } }]""", 50_000L)]
    [InlineData("""or: [{ day: { neq: "2024-01-01" } }, { day: { eq: "2024-01-02" } }]""", 50_000L)]
    public async Task Without_the_check_a_branch_that_narrows_nothing_leaves_the_estimate_of_the_table(string where, long expected)
    {
        var json = await ExecuteAsync("{ looseEvents(where: { " + where + " }) { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Equal(expected, _runner.LastStatement!.ScanEstimate);
    }

    // ---- other places that read a filter

    [Fact]
    public async Task An_aggregation_takes_an_or_the_same_way()
    {
        var json = await ExecuteAsync("""{ eventsAggregate(where: { or: [{ day: { eq: "2024-01-01" } }, { day: { eq: "2024-01-02" } }] }) { count } }""");

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);

        json = await ExecuteAsync("""{ eventsAggregate(where: { or: [{ day: { eq: "2024-01-01" } }, { kind: { eq: "a" } }] }) { count } }""");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the conditions of the server

    [Theory]
    [InlineData("eitherDay", 200L)]
    [InlineData("dayOrDayWithKind", 200L)]
    [InlineData("regionsInOrOneMore", 3000L)]
    [InlineData("rangeOrDay", 1000L)]
    [InlineData("prefixOrEquality", 100L)]
    [InlineData("nestedOrs", 300L)]
    public async Task A_server_predicate_with_a_restriction_in_every_branch_is_accepted(string field, long expected)
    {
        var json = await ExecuteAsync("{ " + field + " { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);
        Assert.Equal(expected, _runner.LastStatement!.ScanEstimate);
    }

    [Fact]
    public async Task The_sql_of_a_server_predicate_does_not_change()
    {
        await ExecuteAsync("{ dayOrDayWithKind { id } }");

        Assert.Equal(
            """
            SELECT "id" FROM "events" WHERE (("day" = DATE '2024-01-01' AND "kind" = 'x') OR "day" = DATE '2024-01-02') LIMIT 100
            """.Trim(),
            _runner.Sql);
    }

    [Theory]
    [InlineData("dayOrKind")]
    [InlineData("negatedOr")]
    [InlineData("dayOrNotDay")]
    [InlineData("dayOrNotEqual")]
    [InlineData("dayAndKindOrKind")]
    [InlineData("differentColumns")]
    public async Task A_server_predicate_with_a_branch_that_restricts_nothing_is_rejected(string field)
    {
        var json = await ExecuteAsync("{ " + field + " { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_server_predicate_and_a_filter_of_the_client_are_both_counted()
    {
        // The server restricts the day with an or; the or of the client on the kind adds nothing and takes nothing away.
        var json = await ExecuteAsync("""{ eitherDay(where: { or: [{ kind: { eq: "a" } }, { kind: { eq: "b" } }] }) { id } }""");

        Assert.False(json.Contains("errors"), json);
        Assert.Equal(200L, _runner.LastStatement!.ScanEstimate);
    }

    [Fact]
    public async Task A_server_list_with_a_missing_value_is_no_equality()
    {
        // The list asks for the rows without a partition value as well: the equality column is not narrowed to values.
        var json = await ExecuteAsync("{ missingOrOne { id } }");

        Assert.Contains("The partition column deviceid has to be compared with `eq` or `in`, a range is not enough.", json);
        Assert.Empty(_runner.Statements);

        json = await ExecuteAsync("{ listOrOne { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task A_server_list_that_is_empty_narrows_to_no_count_of_values()
    {
        var json = await ExecuteAsync("{ emptyOrRegion { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Null(_runner.LastStatement!.ScanEstimate);
    }

    [Fact]
    public async Task A_prefix_in_every_branch_restricts_a_required_column()
    {
        var json = await ExecuteAsync("{ prefixRegions { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);
    }

    // ---- the merge of the branches

    [Fact]
    public void Only_the_columns_that_every_branch_restricts_are_left()
    {
        var first = Restricting("day", "region");
        var second = Restricting("day");

        Assert.Equal(["day"], AthenaPartitionRestrictions.AnyOf([first, second]).Columns);
        Assert.Empty(AthenaPartitionRestrictions.AnyOf([first, new AthenaPartitionRestrictions()]).Columns);
        Assert.Empty(AthenaPartitionRestrictions.AnyOf([]).Columns);
    }

    [Fact]
    public void A_single_branch_stands_for_the_whole()
    {
        var branch = Restricting("day");
        branch.AddEquality("day", [1, 2]);

        var merged = AthenaPartitionRestrictions.AnyOf([branch]);

        Assert.Equal(["day"], merged.Equalities);
        Assert.Equal(2, merged.ValueCounts["day"]);
    }

    [Fact]
    public void The_ranges_of_the_branches_are_put_together_from_the_lowest_to_the_highest_end()
    {
        var first = Restricting("n");
        first.AddBound("n", 1, lower: true);
        first.AddBound("n", 5, lower: false);

        var second = Restricting("n");
        second.AddBound("n", 3, lower: true);
        second.AddBound("n", 9, lower: false);

        var bounds = AthenaPartitionRestrictions.AnyOf([first, second]).Bounds["n"];

        Assert.Equal(new AthenaRangeBounds(1, 9), bounds);
    }

    [Fact]
    public void An_equality_stands_for_the_range_from_its_lowest_value_to_its_highest()
    {
        var range = Restricting("n");
        range.AddBound("n", 10, lower: true);
        range.AddBound("n", 20, lower: false);

        var values = Restricting("n");
        values.AddEquality("n", [30, 2, 25]);

        var merged = AthenaPartitionRestrictions.AnyOf([range, values]);

        Assert.Empty(merged.Equalities);
        Assert.Equal(new AthenaRangeBounds(2, 30), merged.Bounds["n"]);
    }

    [Fact]
    public void An_end_that_a_branch_leaves_open_stays_open()
    {
        var closed = Restricting("n");
        closed.AddBound("n", 1, lower: true);
        closed.AddBound("n", 5, lower: false);

        var open = Restricting("n");
        open.AddBound("n", 3, lower: true);

        Assert.Equal(new AthenaRangeBounds(1, null), AthenaPartitionRestrictions.AnyOf([closed, open]).Bounds["n"]);
        Assert.Equal(new AthenaRangeBounds(1, null), AthenaPartitionRestrictions.AnyOf([open, closed]).Bounds["n"]);

        // A restriction without an end of its own, like a prefix, leaves both open.
        Assert.False(AthenaPartitionRestrictions.AnyOf([closed, Restricting("n")]).Bounds.ContainsKey("n"));
    }

    [Fact]
    public void Ends_of_different_types_or_that_cannot_be_ordered_are_left_open()
    {
        var ints = Restricting("n");
        ints.AddBound("n", 1, lower: true);
        ints.AddBound("n", 5, lower: false);

        var longs = Restricting("n");
        longs.AddBound("n", 2L, lower: true);
        longs.AddBound("n", 6L, lower: false);

        Assert.False(AthenaPartitionRestrictions.AnyOf([ints, longs]).Bounds.ContainsKey("n"));

        var unordered = Restricting("n");
        unordered.AddEquality("n", [new object()]);

        Assert.False(AthenaPartitionRestrictions.AnyOf([ints, unordered]).Bounds.ContainsKey("n"));
        Assert.False(AthenaPartitionRestrictions.AnyOf([unordered, ints]).Bounds.ContainsKey("n"));
    }

    [Fact]
    public void Equalities_of_all_the_branches_count_their_values_once()
    {
        var first = Restricting("n");
        first.AddEquality("n", [1, 2]);

        var second = Restricting("n");
        second.AddEquality("n", [2, 3]);

        var merged = AthenaPartitionRestrictions.AnyOf([first, second]);

        Assert.Equal(["n"], merged.Equalities);
        Assert.Equal(3, merged.ValueCounts["n"]);
        Assert.Empty(merged.Bounds);
    }

    [Fact]
    public void Conditions_that_hold_together_keep_the_tightest_bound_and_the_fewest_values()
    {
        var all = Restricting("n");
        all.AddBound("n", 1, lower: true);
        all.AddBound("n", 50, lower: false);
        all.AddEquality("m", [1, 2, 3]);

        var other = Restricting("n", "k");
        other.AddBound("n", 10, lower: true);
        other.AddBound("n", 60, lower: false);
        other.AddEquality("m", [1, 2]);
        other.AddEquality("k", [7]);

        all.And(other);

        Assert.Equal(new AthenaRangeBounds(10, 50), all.Bounds["n"]);
        Assert.Equal(2, all.ValueCounts["m"]);
        Assert.Equal(1, all.ValueCounts["k"]);
        Assert.Equal(["k", "m"], all.Equalities.Order());
        Assert.Equal(["k", "n"], all.Columns.Order());
    }

    private static AthenaPartitionRestrictions Restricting(params string[] columns)
    {
        var restrictions = new AthenaPartitionRestrictions();

        foreach (var column in columns)
        {
            restrictions.Columns.Add(column);
        }

        return restrictions;
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        _runner.Statements.Clear();

        return await TestGateway.ExecuteAsync<Query>(query, _runner, configure);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        public IExecutable<Slot> GetSlots(IResolverContext context) => context.AthenaQuery<Slot>("slots");

        [UseFiltering]
        public IExecutable<Open> GetLooseEvents(IResolverContext context) => context.AthenaQuery<Open>("events");

        [UseFiltering]
        public IExecutable<Sale> GetSales(IResolverContext context) => context.AthenaQuery<Sale>("sales");

        [UseFiltering]
        public IExecutable<Device> GetDevices(IResolverContext context) => context.AthenaQuery<Device>("devices");

        [UseFiltering]
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");

        [UseFiltering]
        public IExecutable<Hit> GetHits(IResolverContext context) => context.AthenaQuery<Hit>("hits");

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(ct);

        // ---- the conditions of the server

        [UseFiltering]
        public IExecutable<Event> GetEitherDay(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => e.Day == s_a || e.Day == s_b);

        public IExecutable<Event> GetDayOrDayWithKind(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => (e.Day == s_a && e.Kind == "x") || e.Day == s_b);

        public IExecutable<Event> GetRegionsInOrOneMore(IResolverContext context)
        {
            string[] regions = ["eu", "us"];

            return context.AthenaQuery<Event>("events").Where(e => regions.Contains(e.Region) || e.Region == "ap");
        }

        public IExecutable<Event> GetRangeOrDay(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => (e.Day >= s_a && e.Day <= s_b.AddDays(1)) || e.Day == s_c);

        public IExecutable<Event> GetPrefixOrEquality(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => (e.Region!.StartsWith("e") && e.Day == s_c) || (e.Region == "us" && e.Day == s_c));

        public IExecutable<Event> GetNestedOrs(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => e.Day == s_a || (e.Day == s_b || (e.Day == s_c && e.Kind == "x")) && e.Qty > 0 || e.Day == s_c);

        public IExecutable<Event> GetDayOrKind(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => e.Day == s_a || e.Kind == "x");

        public IExecutable<Event> GetNegatedOr(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => !(e.Day == s_a || e.Day == s_b));

        public IExecutable<Event> GetDayOrNotDay(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => e.Day == s_a || !(e.Day == s_b));

        public IExecutable<Event> GetDayOrNotEqual(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => e.Day == s_a || e.Day != s_b);

        public IExecutable<Event> GetDayAndKindOrKind(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => (e.Day == s_a && e.Kind == "x") || e.Kind == "y");

        public IExecutable<Sale> GetPrefixRegions(IResolverContext context)
            => context.AthenaQuery<Sale>("sales").Where(s => s.Region!.StartsWith("e") || s.Region == "us");

        public IExecutable<Device> GetMissingOrOne(IResolverContext context)
        {
            string?[] ids = ["d-1", null];

            return context.AthenaQuery<Device>("devices").Where(d => ids.Contains(d.DeviceId) || d.DeviceId == "d-2");
        }

        public IExecutable<Device> GetListOrOne(IResolverContext context)
        {
            string?[] ids = ["d-1", "d-3"];

            return context.AthenaQuery<Device>("devices").Where(d => ids.Contains(d.DeviceId) || d.DeviceId == "d-2");
        }

        public IExecutable<Event> GetEmptyOrRegion(IResolverContext context)
        {
            string[] none = [];

            return context.AthenaQuery<Event>("events").Where(e => none.Contains(e.Region) || e.Region == "us");
        }

        public IExecutable<Event> GetDifferentColumns(IResolverContext context)
            => context.AthenaQuery<Event>("events").Where(e => e.Day == s_a || e.Region == "eu");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        public int? Qty { get; set; }

        [AthenaPartition(ScanEstimatePerValue = 100)]
        public DateOnly? Day { get; set; }

        [AthenaPartition(ScanEstimatePerValue = 1000)]
        public string? Region { get; set; }
    }

    public class Slot
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        [AthenaPartition]
        public DateOnly? Day { get; set; }

        [AthenaPartition]
        public int? Hour { get; set; }
    }

    [AthenaSettings(ScanEstimate = 50_000, RequirePartitionFilter = false)]
    public class Open
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        [AthenaPartition(ScanEstimatePerValue = 100)]
        public DateOnly? Day { get; set; }
    }

    public class Sale
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        [AthenaPartition]
        public DateOnly? Day { get; set; }

        [AthenaPartition(Required = true)]
        public string? Region { get; set; }
    }

    public class Device
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }

        [AthenaPartition(Equality = true)]
        public string? DeviceId { get; set; }
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(MaxRange = 31)]
        public DateOnly? Day { get; set; }
    }

    public class Hit
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Transform = AthenaPartitionTransform.Bucket)]
        public int? Shard { get; set; }
    }
}

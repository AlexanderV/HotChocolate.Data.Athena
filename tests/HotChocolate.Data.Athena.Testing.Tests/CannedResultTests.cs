using System.Text.RegularExpressions;
using HotChocolate.Data.Athena.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Testing.Tests;

// The results the fake runner answers with, and how a statement picks its rule.
public class CannedResultTests
{
    [Fact]
    public async Task Rows_of_the_default_result_become_the_entities_of_the_response()
    {
        var fake = new FakeAthenaRunner().Returns(
            AthenaResults.Of(["id", "species", "age"], ["a-1", "lion", 7], ["a-2", null, 3]));
        var executor = await Zoo.BuildAsync(fake);

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id species age } }");

        Assert.Null(Zoo.ErrorCode(json));
        Assert.Contains("\"id\": \"a-1\"", json);
        Assert.Contains("\"species\": \"lion\"", json);
        Assert.Contains("\"age\": 7", json);
        Assert.Contains("\"species\": null", json);
    }

    [Fact]
    public async Task Typed_rows_become_the_rows_of_the_result()
    {
        var fake = new FakeAthenaRunner().Returns(new[]
        {
            new AnimalLog { Id = "a-1", Species = "lion", Zone = "A", Age = 7, LoggedAt = new DateTimeOffset(2024, 1, 15, 10, 30, 0, TimeSpan.Zero) },
            new AnimalLog { Id = "a-2", Species = null, Zone = "B", Age = 3 }
        });
        var executor = await Zoo.BuildAsync(fake);

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id species zone age loggedAt } }");

        Assert.Null(Zoo.ErrorCode(json));
        Assert.Contains("\"id\": \"a-2\"", json);
        Assert.Contains("\"zone\": \"B\"", json);
        Assert.Contains("\"loggedAt\": \"2024-01-15T10:30:00Z\"", json);
        Assert.Contains("\"loggedAt\": null", json);
    }

    [Fact]
    public async Task A_result_without_rows_gives_an_empty_list()
    {
        var fake = new FakeAthenaRunner();
        var executor = await Zoo.BuildAsync(fake);

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Null(Zoo.ErrorCode(json));
        Assert.Contains("\"animals\": []", json);
    }

    [Fact]
    public async Task The_rule_of_a_table_answers_its_statements_and_the_default_the_rest()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a-1"]));
        fake.When("FROM \"zoo_db\".\"keepers\"").Returns(AthenaResults.Of(["id", "name"], ["k-1", "Mira"]));
        var executor = await Zoo.BuildAsync(fake);

        var animals = await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        var keepers = await Zoo.ExecuteAsync(executor, "{ keepers { id name } }");

        Assert.Contains("\"id\": \"a-1\"", animals);
        Assert.Contains("\"name\": \"Mira\"", keepers);
        Assert.DoesNotContain("a-1", keepers);
    }

    [Fact]
    public void A_fragment_matches_whatever_the_spaces_and_the_case_of_the_statement()
    {
        var fake = new FakeAthenaRunner();
        fake.When("from   \"ZOO_DB\".\"Animals\"").Returns(AthenaResults.Of(["n"], ["1"]));

        var hit = fake.ExecuteAsync("SELECT 1\nFROM \"zoo_db\".\"animals\"").Result;
        var miss = fake.ExecuteAsync("SELECT 1 FROM \"zoo_db\".\"keepers\"").Result;

        Assert.Single(hit.Rows);
        Assert.Empty(miss.Rows);
    }

    [Fact]
    public void A_rule_can_match_by_a_regular_expression()
    {
        var fake = new FakeAthenaRunner();
        fake.When(new Regex(@"LIMIT (5|10)$")).Returns(AthenaResults.Of(["n"], ["1"]));

        Assert.Single(fake.ExecuteAsync("SELECT 1 LIMIT 10").Result.Rows);
        Assert.Empty(fake.ExecuteAsync("SELECT 1 LIMIT 100").Result.Rows);
    }

    [Fact]
    public void A_rule_can_match_by_any_property_of_the_statement()
    {
        var fake = new FakeAthenaRunner();
        fake.When(s => s.Principal == "tenant-1").Returns(AthenaResults.Of(["n"], ["1"]));
        fake.When(s => s.Parameters.Count > 0).Returns(AthenaResults.Of(["n"], ["2"], ["3"]));

        Assert.Equal([["1"]], fake.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "tenant-1" }).Result.Rows);
        Assert.Equal(2, fake.ExecuteAsync(new AthenaStatement("SELECT ?", ["1"])).Result.Rows.Count);
        Assert.Empty(fake.ExecuteAsync("SELECT 3").Result.Rows);
    }

    [Fact]
    public void The_rule_added_last_wins_over_the_earlier_ones()
    {
        var fake = new FakeAthenaRunner();
        fake.When("animals").Returns(AthenaResults.Of(["n"], ["old"]));
        fake.When("animals").Returns(AthenaResults.Of(["n"], ["new"]));

        Assert.Equal([["new"]], fake.ExecuteAsync("SELECT 1 FROM animals").Result.Rows);
    }

    [Fact]
    public void The_default_is_asked_last_whatever_was_added_after_it()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["n"], ["default"]));
        fake.When("animals").Returns(AthenaResults.Of(["n"], ["animals"]));

        Assert.Equal([["animals"]], fake.ExecuteAsync("SELECT 1 FROM animals").Result.Rows);
        Assert.Equal([["default"]], fake.ExecuteAsync("SELECT 1 FROM keepers").Result.Rows);
    }

    [Fact]
    public void A_new_default_replaces_the_old_one()
    {
        var fake = new FakeAthenaRunner()
            .Returns(AthenaResults.Of(["n"], ["first"]))
            .Returns(AthenaResults.Of(["n"], ["second"]));

        Assert.Equal([["second"]], fake.ExecuteAsync("SELECT 1").Result.Rows);
    }

    [Fact]
    public void A_rule_computes_the_result_from_the_statement()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Returns(statement => AthenaResults.Of(["sql"], [statement.Sql.ToUpperInvariant()]));

        Assert.Equal([["SELECT 1"]], fake.ExecuteAsync("select 1").Result.Rows);
    }

    [Fact]
    public void A_rule_with_times_answers_that_many_statements_and_then_the_next_step_does()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny()
            .Returns(AthenaResults.Of(["n"], ["first"]), times: 2)
            .Returns(AthenaResults.Of(["n"], ["then"]));

        var rows = Enumerable.Range(0, 4).Select(_ => (string)fake.ExecuteAsync("SELECT 1").Result.Rows[0][0]!).ToArray();

        Assert.Equal(["first", "first", "then", "then"], rows);
    }

    [Fact]
    public void A_rule_that_is_used_up_leaves_the_statements_to_the_older_rules()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["n"], ["default"]));
        fake.WhenAny().Returns(AthenaResults.Of(["n"], ["once"]), times: 1);

        var rows = Enumerable.Range(0, 3).Select(_ => (string)fake.ExecuteAsync("SELECT 1").Result.Rows[0][0]!).ToArray();

        Assert.Equal(["once", "default", "default"], rows);
    }

    [Fact]
    public void A_step_after_a_step_without_a_limit_is_refused_because_it_would_never_be_reached()
    {
        var rule = new FakeAthenaRunner().WhenAny().Returns(AthenaResults.Empty);

        var exception = Assert.Throws<InvalidOperationException>(() => rule.Returns(AthenaResults.Empty));

        Assert.Contains("never", exception.Message);
        Assert.Throws<InvalidOperationException>(() => rule.Throws(AthenaFailures.Throttled(), times: 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Times_has_to_be_positive(int times)
    {
        var rule = new FakeAthenaRunner().WhenAny();

        Assert.Throws<ArgumentOutOfRangeException>(() => rule.Returns(AthenaResults.Empty, times));
        Assert.Throws<ArgumentOutOfRangeException>(() => rule.Throws(AthenaFailures.Throttled(), times));
    }

    [Fact]
    public void A_rule_counts_the_statements_it_answered()
    {
        var fake = new FakeAthenaRunner();
        var animals = fake.When("animals").Returns(AthenaResults.Empty);
        var other = fake.When("keepers").Returns(AthenaResults.Empty);

        fake.ExecuteAsync("SELECT 1 FROM animals").Wait();
        fake.ExecuteAsync("SELECT 2 FROM animals").Wait();
        fake.ExecuteAsync("SELECT 1 FROM keepers").Wait();

        Assert.Equal(2, animals.Calls);
        Assert.Equal(1, other.Calls);
    }

    [Fact]
    public void A_rule_that_was_reset_is_empty_again()
    {
        var fake = new FakeAthenaRunner();
        var rule = fake.WhenAny().Returns(AthenaResults.Of(["n"], ["1"]));

        rule.Reset().Returns(AthenaResults.Of(["n"], ["2"]));

        Assert.Equal([["2"]], fake.ExecuteAsync("SELECT 1").Result.Rows);
    }

    [Fact]
    public void A_reset_rule_has_no_calls_either()
    {
        var fake = new FakeAthenaRunner();
        var rule = fake.WhenAny().Returns(AthenaResults.Empty);
        fake.ExecuteAsync("SELECT 1").Wait();

        rule.Reset();

        Assert.Equal(0, rule.Calls);
    }

    [Fact]
    public void A_failure_made_by_a_function_is_new_for_every_statement()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Throws(statement => AthenaFailures.QueryFailed($"no table in {statement.Sql}"));

        var first = Assert.Throws<AggregateException>(() => fake.ExecuteAsync("SELECT 1").Wait()).InnerException;
        var second = Assert.Throws<AggregateException>(() => fake.ExecuteAsync("SELECT 2").Wait()).InnerException;

        Assert.NotSame(first, second);
        Assert.Contains("SELECT 1", ((AthenaQueryException)((GraphQLException)first!).Errors[0].Exception!).Message);
        Assert.Contains("SELECT 2", ((AthenaQueryException)((GraphQLException)second!).Errors[0].Exception!).Message);
    }

    [Fact]
    public async Task A_result_can_be_made_asynchronously_and_the_gate_of_the_test_holds_the_statement()
    {
        var gate = new TaskCompletionSource();
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Returns(async (statement, _) =>
        {
            await gate.Task;

            return AthenaResults.Of(["sql"], [statement.Sql]);
        });

        var run = fake.ExecuteAsync("SELECT 1");

        Assert.False(run.IsCompleted);
        Assert.False(fake.Statements.Single().IsCompleted);

        gate.SetResult();

        Assert.Equal([["SELECT 1"]], (await run).Rows);
    }

    [Fact]
    public async Task The_token_of_the_caller_reaches_a_result_that_is_made_asynchronously()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Returns(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);

            return AthenaResults.Empty;
        });
        using var cancel = new CancellationTokenSource();

        var run = fake.ExecuteAsync("SELECT 1", cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task A_delay_of_nothing_does_not_wait_for_the_clock()
    {
        var fake = new FakeAthenaRunner(new ManualTime());
        fake.WhenAny().Returns(AthenaResults.Of(["n"], [1]), delay: TimeSpan.Zero);

        Assert.Single((await fake.ExecuteAsync("SELECT 1")).Rows);
    }

    [Fact]
    public void A_delay_is_not_negative()
    {
        var rule = new FakeAthenaRunner().WhenAny();

        Assert.Throws<ArgumentOutOfRangeException>(() => rule.Returns(AthenaResults.Empty, delay: TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => rule.Throws(AthenaFailures.Throttled(), delay: TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public async Task A_statement_no_rule_answers_gets_nothing_unless_the_fake_is_strict()
    {
        var lenient = new FakeAthenaRunner();
        var strict = new FakeAthenaRunner { Strict = true };
        strict.When("keepers").Returns(AthenaResults.Empty);

        Assert.Empty((await lenient.ExecuteAsync("SELECT 1 FROM animals")).Rows);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => strict.ExecuteAsync("SELECT 1 FROM animals"));
        Assert.Contains("SELECT 1 FROM animals", exception.Message);
        Assert.True(strict.Statements.Single().Failed);

        Assert.Empty((await strict.ExecuteAsync("SELECT 1 FROM keepers")).Rows);
    }

    [Fact]
    public async Task A_strict_fake_answers_with_its_default_when_it_has_one()
    {
        var strict = new FakeAthenaRunner { Strict = true }.Returns(AthenaResults.Of(["n"], ["1"]));

        Assert.Single((await strict.ExecuteAsync("SELECT 1")).Rows);
    }

    [Fact]
    public async Task The_result_has_statistics_of_a_query_unless_it_brings_its_own()
    {
        var fake = new FakeAthenaRunner();
        fake.When("keepers").Returns(AthenaResults.Empty.WithScannedBytes(5_000, "mine"));

        var generated = await fake.ExecuteAsync("SELECT 1 FROM animals");
        var again = await fake.ExecuteAsync("SELECT 1 FROM animals");
        var own = await fake.ExecuteAsync("SELECT 1 FROM keepers");

        Assert.Equal("fake-query-1", generated.Statistics!.QueryExecutionId);
        Assert.Equal("fake-query-2", again.Statistics!.QueryExecutionId);
        Assert.Equal(0, generated.Statistics.DataScannedInBytes);
        Assert.Equal("mine", own.Statistics!.QueryExecutionId);
        Assert.Equal(5_000, own.Statistics.DataScannedInBytes);
    }

    [Fact]
    public async Task Statistics_can_be_switched_off()
    {
        var fake = new FakeAthenaRunner { GenerateStatistics = false };

        Assert.Null((await fake.ExecuteAsync("SELECT 1")).Statistics);
    }

    [Fact]
    public async Task The_statistics_of_the_result_reach_the_response_of_the_gateway()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a-1"]).WithScannedBytes(2_000, "q-mine"));
        var executor = await Zoo.BuildAsync(fake, o => o.IncludeStatisticsInExtensions = true, configureSchema: b => b.AddAthenaStatistics());

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Null(Zoo.ErrorCode(json));
        Assert.Contains("\"dataScannedInBytes\": 2000", json);
        Assert.Contains("q-mine", json);
    }
}

using HotChocolate.Data.Athena.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Testing.Tests;

// What the fake runner writes down about the statements the application sends, and the view the tests assert on.
public class RecordingTests
{
    [Fact]
    public async Task Records_the_statement_a_resolver_sends()
    {
        var fake = new FakeAthenaRunner();
        var executor = await Zoo.BuildAsync(fake);

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id species } }");

        Assert.Null(Zoo.ErrorCode(json));
        var statement = fake.Statements.Single();
        Assert.Equal("""SELECT "id", "species" FROM "zoo_db"."animals" LIMIT 100""", statement.Sql);
        Assert.Equal(FakeAthenaCallKind.Execute, statement.Kind);
        Assert.Empty(statement.Parameters);
    }

    [Fact]
    public async Task Records_statements_in_the_order_they_were_sent()
    {
        var fake = new FakeAthenaRunner();
        var executor = await Zoo.BuildAsync(fake);

        await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        await Zoo.ExecuteAsync(executor, "{ keepers { id } }");
        await Zoo.ExecuteAsync(executor, "{ animals(take: 5) { id } }");

        Assert.Equal(
            [
                """SELECT "id" FROM "zoo_db"."animals" LIMIT 100""",
                """SELECT "id" FROM "zoo_db"."keepers" LIMIT 100""",
                """SELECT "id" FROM "zoo_db"."animals" LIMIT 5"""
            ],
            fake.Statements.Sql);
        Assert.Equal([0, 1, 2], fake.Statements.Select(s => s.Index));
    }

    [Fact]
    public async Task Records_the_values_of_the_filter_as_parameters_when_the_options_ask_for_them()
    {
        var fake = new FakeAthenaRunner();
        var executor = await Zoo.BuildAsync(fake, o => o.UseExecutionParameters = true);

        await Zoo.ExecuteAsync(executor, """{ animals(where: { species: { eq: "lion" }, age: { gt: 3 } }) { id } }""");

        var statement = fake.Statements.Single();
        Assert.Contains("?", statement.Sql);
        Assert.DoesNotContain("lion", statement.Sql);
        Assert.Equal(["'lion'", "3"], statement.Parameters);
    }

    [Fact]
    public async Task Records_the_principal_the_statement_runs_for()
    {
        var fake = new FakeAthenaRunner();
        var executor = await Zoo.BuildAsync(fake, configureServices: s => s.AddAthenaPrincipal(_ => "tenant-7"));

        await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        var statement = fake.Statements.Single();
        Assert.Equal("tenant-7", statement.Principal);
        Assert.Equal("tenant-7", statement.Statement.Principal);
    }

    [Fact]
    public async Task Gives_the_statement_with_its_other_properties()
    {
        var fake = new FakeAthenaRunner();
        var executor = await Zoo.BuildAsync(fake, o => o.QueryTimeout = TimeSpan.FromMinutes(3));

        await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Equal(TimeSpan.FromMinutes(3), fake.Statements.Single().Statement.QueryTimeout);
    }

    [Fact]
    public void Gives_the_workgroup_and_the_parameters_of_the_statement()
    {
        var fake = new FakeAthenaRunner();
        fake.ExecuteAsync(new AthenaStatement("SELECT ?", ["'x'"]) { WorkGroup = "reports" }).Wait();

        var statement = fake.Statements.Single();

        Assert.Equal("reports", statement.WorkGroup);
        Assert.Equal(["'x'"], statement.Parameters);
        Assert.Equal("SELECT ? [parameters: 'x']", statement.ToString());
        Assert.Null(statement.Principal);
    }

    [Fact]
    public async Task Records_the_result_a_statement_got()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a-1"]));
        var executor = await Zoo.BuildAsync(fake);

        await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        var statement = fake.Statements.Single();
        Assert.True(statement.IsCompleted);
        Assert.False(statement.Failed);
        Assert.Null(statement.Exception);
        Assert.Equal([["a-1"]], statement.Result!.Rows);
    }

    [Fact]
    public async Task Records_the_failure_a_statement_got()
    {
        var failure = AthenaFailures.Throttled();
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Throws(failure);
        var executor = await Zoo.BuildAsync(fake);

        await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        var statement = fake.Statements.Single();
        Assert.True(statement.IsCompleted);
        Assert.True(statement.Failed);
        Assert.Same(failure, statement.Exception);
        Assert.Null(statement.Result);
    }

    [Fact]
    public async Task A_statement_is_written_down_when_it_arrives_and_completed_when_it_is_answered()
    {
        var time = new ManualTime();
        var fake = new FakeAthenaRunner(time);
        fake.WhenAny().Returns(AthenaResults.Of(["id"], ["a-1"]), delay: TimeSpan.FromSeconds(20));

        var run = fake.ExecuteAsync("SELECT 1");

        var statement = fake.Statements.Single();
        Assert.False(statement.IsCompleted);
        Assert.Null(statement.Result);

        time.Advance(TimeSpan.FromSeconds(20));
        await run;

        Assert.True(statement.IsCompleted);
        Assert.NotNull(statement.Result);
    }

    [Fact]
    public async Task A_statement_that_was_cancelled_while_it_waited_is_a_failure_of_its_own()
    {
        var time = new ManualTime();
        var fake = new FakeAthenaRunner(time);
        fake.WhenAny().Returns(AthenaResults.Empty, delay: TimeSpan.FromSeconds(20));
        using var cancel = new CancellationTokenSource();

        var run = fake.ExecuteAsync("SELECT 1", cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.IsAssignableFrom<OperationCanceledException>(fake.Statements.Single().Exception);
    }

    [Fact]
    public async Task A_statement_is_not_written_down_when_the_call_was_cancelled_before_it_started()
    {
        var fake = new FakeAthenaRunner();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fake.ExecuteAsync("SELECT 1", new CancellationToken(canceled: true)));

        Assert.Empty(fake.Statements);
    }

    [Fact]
    public void Finds_the_statements_that_hold_a_fragment_whatever_the_spaces_and_the_case()
    {
        var fake = new FakeAthenaRunner();
        fake.ExecuteAsync("SELECT \"id\"\n   FROM \"zoo_db\".\"animals\" WHERE \"age\" > 3").Wait();
        fake.ExecuteAsync("SELECT \"id\" FROM \"zoo_db\".\"keepers\"").Wait();

        Assert.True(fake.Statements.Contains("from \"zoo_db\".\"animals\""));
        Assert.True(fake.Statements.Contains("\"id\" FROM \"zoo_db\".\"keepers\""));
        Assert.False(fake.Statements.Contains("\"zoo_db\".\"events\""));
        Assert.Single(fake.Statements.Matching("WHERE \"age\" > 3"));
        Assert.Equal(2, fake.Statements.Matching("SELECT").Count);
        Assert.Equal("""SELECT "id" FROM "zoo_db"."keepers" """.Trim(), fake.Statements.Single("keepers").Sql);
    }

    [Fact]
    public void A_fragment_does_not_join_words_the_statement_keeps_apart()
    {
        var fake = new FakeAthenaRunner();
        fake.ExecuteAsync("SELECT \"id\"\n   FROM \"zoo_db\".\"animals\"").Wait();

        Assert.False(fake.Statements.Contains("\"id\"FROM"));
        Assert.False(fake.Statements.Contains("SELECT\"id\""));
        Assert.True(fake.Statements.Contains("\"id\" FROM"));
    }

    [Fact]
    public void Single_says_what_was_recorded_when_there_is_not_exactly_one_statement()
    {
        var fake = new FakeAthenaRunner();
        fake.ExecuteAsync("SELECT 1 FROM a").Wait();
        fake.ExecuteAsync("SELECT 2 FROM b").Wait();

        var two = Assert.Throws<InvalidOperationException>(() => fake.Statements.Single());
        var none = Assert.Throws<InvalidOperationException>(() => fake.Statements.Single("zebra"));

        Assert.Contains("2 statements", two.Message);
        Assert.Contains("SELECT 1 FROM a", two.Message);
        Assert.Contains("SELECT 2 FROM b", two.Message);
        Assert.Contains("zebra", none.Message);
        Assert.Contains("SELECT 1 FROM a", none.Message);
    }

    [Fact]
    public void Single_with_a_fragment_refuses_a_fragment_that_two_statements_hold()
    {
        var fake = new FakeAthenaRunner();
        fake.ExecuteAsync("SELECT 1 FROM animals").Wait();
        fake.ExecuteAsync("SELECT 2 FROM animals").Wait();
        fake.ExecuteAsync("SELECT 3 FROM keepers").Wait();

        var exception = Assert.Throws<InvalidOperationException>(() => fake.Statements.Single("animals"));

        Assert.Contains("2 have it", exception.Message);
        Assert.Contains("SELECT 3 FROM keepers", exception.Message);
    }

    [Fact]
    public void A_statement_knows_whether_its_text_holds_a_fragment()
    {
        var fake = new FakeAthenaRunner();
        fake.ExecuteAsync("SELECT  1\nFROM animals").Wait();

        var statement = fake.Statements.Single();

        Assert.True(statement.Matches("select 1 from ANIMALS"));
        Assert.False(statement.Matches("keepers"));
    }

    [Fact]
    public void Last_is_the_statement_that_arrived_last()
    {
        var fake = new FakeAthenaRunner();

        Assert.Null(fake.Statements.Last);

        fake.ExecuteAsync("SELECT 1").Wait();
        fake.ExecuteAsync("SELECT 2").Wait();

        Assert.Equal("SELECT 2", fake.Statements.Last!.Sql);
    }

    [Fact]
    public void Clear_forgets_the_statements_and_keeps_the_rules()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["n"], ["1"]));
        fake.ExecuteAsync("SELECT 1").Wait();

        fake.Statements.Clear();
        var result = fake.ExecuteAsync("SELECT 2").Result;

        Assert.Equal("SELECT 2", fake.Statements.Single().Sql);
        Assert.Equal(0, fake.Statements.Single().Index);
        Assert.Equal([["1"]], result.Rows);
    }

    [Fact]
    public void The_text_of_the_list_numbers_the_statements_for_the_message_of_a_failed_assertion()
    {
        var fake = new FakeAthenaRunner();
        Assert.Contains("no statements", fake.Statements.ToString(), StringComparison.OrdinalIgnoreCase);

        fake.ExecuteAsync("SELECT 1").Wait();
        fake.ExecuteAsync(new AthenaStatement("SELECT ?", ["5"])).Wait();

        var text = fake.Statements.ToString();

        Assert.Contains("1. SELECT 1", text);
        Assert.Contains("2. SELECT ?", text);
        Assert.Contains("[parameters: 5]", text);
    }

    [Fact]
    public async Task The_list_can_be_read_while_statements_arrive()
    {
        var fake = new FakeAthenaRunner();

        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => fake.ExecuteAsync($"SELECT {i}"))));

        Assert.Equal(200, fake.Statements.Count);
        Assert.Equal(200, fake.Statements.Sql.Distinct().Count());
        Assert.Equal(Enumerable.Range(0, 200), fake.Statements.Select(s => s.Index).Order());
    }
}

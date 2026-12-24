using System.Text;
using System.Text.Json;
using HotChocolate.Data.Athena.Testing;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Testing.Tests;

// The statements that are started and read later: results read page by page, and queries that run in the background.
public class StoredResultTests
{
    private static readonly byte[] s_key = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");

    [Fact]
    public async Task A_started_query_is_recorded_and_its_rows_are_read_page_by_page()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a"], ["b"], ["c"], ["d"], ["e"]));

        var statistics = await ((IAthenaStoredResultRunner)fake).StartAsync("SELECT id FROM t");
        var first = await ((IAthenaStoredResultRunner)fake).ReadAsync(statistics.QueryExecutionId, null, 2);
        var second = await ((IAthenaStoredResultRunner)fake).ReadAsync(statistics.QueryExecutionId, first.NextToken, 2);
        var third = await ((IAthenaStoredResultRunner)fake).ReadAsync(statistics.QueryExecutionId, second.NextToken, 2);

        Assert.Equal(FakeAthenaCallKind.Start, fake.Statements.Single().Kind);
        Assert.Equal([["a"], ["b"]], first.Result.Rows);
        Assert.Equal([["c"], ["d"]], second.Result.Rows);
        Assert.Equal([["e"]], third.Result.Rows);
        Assert.NotNull(first.NextToken);
        Assert.NotNull(second.NextToken);
        Assert.Null(third.NextToken);
        Assert.Equal(["id"], third.Result.Columns);
    }

    [Fact]
    public async Task The_page_of_a_result_that_ends_exactly_has_no_next_token()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a"], ["b"]));
        var runner = (IAthenaStoredResultRunner)fake;

        var statistics = await runner.StartAsync("SELECT id FROM t");
        var page = await runner.ReadAsync(statistics.QueryExecutionId, null, 2);

        Assert.Null(page.NextToken);
    }

    [Fact]
    public async Task Two_started_queries_keep_their_results_apart()
    {
        var fake = new FakeAthenaRunner();
        fake.When("one").Returns(AthenaResults.Of(["n"], ["1"]));
        fake.When("two").Returns(AthenaResults.Of(["n"], ["2"]));
        var runner = (IAthenaStoredResultRunner)fake;

        var one = await runner.StartAsync("SELECT n FROM one");
        var two = await runner.StartAsync("SELECT n FROM two");

        Assert.NotEqual(one.QueryExecutionId, two.QueryExecutionId);
        Assert.Equal([["2"]], (await runner.ReadAsync(two.QueryExecutionId, null, 10)).Result.Rows);
        Assert.Equal([["1"]], (await runner.ReadAsync(one.QueryExecutionId, null, 10)).Result.Rows);
    }

    [Fact]
    public async Task Reading_a_query_the_fake_did_not_start_is_a_refused_request()
    {
        var runner = (IAthenaStoredResultRunner)new FakeAthenaRunner();

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ReadAsync("nobody", null, 10));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Errors[0].Code);
    }

    [Fact]
    public async Task A_token_that_the_fake_did_not_give_is_a_refused_request()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a"]));
        var runner = (IAthenaStoredResultRunner)fake;
        var statistics = await runner.StartAsync("SELECT id FROM t");

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ReadAsync(statistics.QueryExecutionId, "garbage", 10));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Errors[0].Code);
    }

    [Fact]
    public async Task A_token_that_points_beyond_the_end_of_the_result_is_a_refused_request()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a"], ["b"]));
        var runner = (IAthenaStoredResultRunner)fake;
        var statistics = await runner.StartAsync("SELECT id FROM t");

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ReadAsync(statistics.QueryExecutionId, "fake-token-3", 10));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Errors[0].Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public async Task A_page_has_one_to_999_rows(int maxRows)
    {
        var runner = (IAthenaStoredResultRunner)new FakeAthenaRunner();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => runner.ReadAsync("q", null, maxRows));
    }

    [Fact]
    public async Task A_page_of_999_rows_is_the_largest()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.From(Enumerable.Range(1, 1500).Select(i => new AnimalLog { Id = $"a-{i}" })));
        var runner = (IAthenaStoredResultRunner)fake;
        var statistics = await runner.StartAsync("SELECT id FROM t");

        var page = await runner.ReadAsync(statistics.QueryExecutionId, null, 999);

        Assert.Equal(999, page.Result.Rows.Count);
        Assert.NotNull(page.NextToken);
        Assert.Equal(501, (await runner.ReadAsync(statistics.QueryExecutionId, page.NextToken, 999)).Result.Rows.Count);
    }

    [Fact]
    public async Task Two_queries_begun_in_the_background_have_ids_and_results_of_their_own()
    {
        var fake = new FakeAthenaRunner();
        fake.When("one").Returns(AthenaResults.Of(["n"], ["1"]));
        fake.When("two").Returns(AthenaResults.Of(["n"], ["2"]));
        var jobs = (IAthenaJobRunner)fake;
        var stored = (IAthenaStoredResultRunner)fake;

        var one = await jobs.BeginAsync("SELECT n FROM one");
        var two = await jobs.BeginAsync("SELECT n FROM two");

        Assert.NotEqual(one, two);
        Assert.Equal([["1"]], (await stored.ReadAsync(one, null, 10)).Result.Rows);
        Assert.Equal([["2"]], (await stored.ReadAsync(two, null, 10)).Result.Rows);
    }

    [Fact]
    public async Task A_query_that_has_finished_cannot_be_cancelled()
    {
        var fake = new FakeAthenaRunner();
        var runner = (IAthenaJobRunner)fake;
        var id = await runner.BeginAsync("SELECT 1");

        var state = await runner.CancelAsync(id);

        Assert.Equal(AthenaJobStatus.Succeeded, state.Status);
        Assert.True(state.IsFinished);
        Assert.Null(state.ErrorCode);
    }

    [Theory]
    [InlineData(AthenaJobStatus.Failed, AthenaErrorCodes.QueryFailed)]
    [InlineData(AthenaJobStatus.Queued, null)]
    [InlineData(AthenaJobStatus.Running, null)]
    public async Task A_job_in_another_state_says_so_with_the_code_of_the_real_runner(AthenaJobStatus status, string? code)
    {
        var fake = new FakeAthenaRunner { JobStatus = status };
        var runner = (IAthenaJobRunner)fake;
        var id = await runner.BeginAsync("SELECT 1");

        var state = await runner.GetStateAsync(id);

        Assert.Equal(status, state.Status);
        Assert.Equal(code, state.ErrorCode);
        Assert.Equal(id, state.QueryExecutionId);
        Assert.NotNull(state.Statistics);
    }

    [Fact]
    public async Task A_cancelled_job_says_it_was_cancelled()
    {
        var fake = new FakeAthenaRunner { JobStatus = AthenaJobStatus.Queued };
        var runner = (IAthenaJobRunner)fake;
        var id = await runner.BeginAsync("SELECT 1");

        var state = await runner.CancelAsync(id);

        Assert.Equal(AthenaJobStatus.Cancelled, state.Status);
        Assert.Equal(AthenaErrorCodes.QueryCancelled, state.ErrorCode);
        Assert.True(state.IsFinished);
    }

    [Fact]
    public async Task The_statistics_of_a_started_query_keep_the_scanned_bytes_of_the_result_under_an_id_of_their_own()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Empty.WithScannedBytes(8_000, "same"));
        var runner = (IAthenaStoredResultRunner)fake;

        var first = await runner.StartAsync("SELECT 1");
        var second = await runner.StartAsync("SELECT 1");

        Assert.Equal(8_000, first.DataScannedInBytes);
        Assert.NotEqual("same", first.QueryExecutionId);
        Assert.NotEqual(first.QueryExecutionId, second.QueryExecutionId);
        Assert.Equal(first.QueryExecutionId, fake.Statements[0].Result!.Statistics!.QueryExecutionId);
    }

    [Fact]
    public async Task A_failure_can_be_given_to_a_started_query()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Throws(AthenaFailures.Throttled(), times: 1);
        var runner = (IAthenaStoredResultRunner)fake;

        await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.StartAsync("SELECT 1"));
        var statistics = await runner.StartAsync("SELECT 1");

        Assert.NotNull(statistics.QueryExecutionId);
        Assert.Equal([true, false], fake.Statements.Select(s => s.Failed));
    }

    [Fact]
    public async Task A_resolver_streams_the_rows_of_a_result_that_is_read_in_pages()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.From(Enumerable.Range(1, 2500).Select(i => new AnimalLog { Id = $"a-{i}", Zone = "A" })));
        var executor = await BuildAsync(fake);

        var json = await Zoo.ExecuteAsync(executor, "{ streamed }");

        using var document = JsonDocument.Parse(json);
        Assert.Equal("2500 a-1 a-2500", document.RootElement.GetProperty("data").GetProperty("streamed").GetString());
        Assert.Equal(FakeAthenaCallKind.Start, fake.Statements.Single().Kind);
    }

    [Fact]
    public async Task A_job_is_begun_asked_about_and_read_by_its_handle()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id", "zone"], ["a-1", "A"], ["a-2", "B"]));
        var executor = await BuildAsync(fake);

        var handle = Field(await Zoo.ExecuteAsync(executor, "{ startJob }"), "startJob");
        var state = Field(await Zoo.ExecuteAsync(executor, $"{{ jobState(handle: \"{handle}\") }}"), "jobState");
        var rows = Field(await Zoo.ExecuteAsync(executor, $"{{ jobRows(handle: \"{handle}\") }}"), "jobRows");

        Assert.Equal(FakeAthenaCallKind.Begin, fake.Statements.Single().Kind);
        Assert.StartsWith("Succeeded fake-query-", state);
        Assert.Equal("a-1,a-2", rows);
    }

    [Fact]
    public async Task A_job_can_be_given_a_state_other_than_finished()
    {
        var fake = new FakeAthenaRunner { JobStatus = AthenaJobStatus.Running };
        var executor = await BuildAsync(fake);

        var handle = Field(await Zoo.ExecuteAsync(executor, "{ startJob }"), "startJob");
        var state = Field(await Zoo.ExecuteAsync(executor, $"{{ jobState(handle: \"{handle}\") }}"), "jobState");
        var rows = await Zoo.ExecuteAsync(executor, $"{{ jobRows(handle: \"{handle}\") }}");

        Assert.StartsWith("Running ", state);
        Assert.Equal(AthenaErrorCodes.JobNotFinished, Zoo.ErrorCode(rows));
    }

    [Fact]
    public async Task A_job_is_cancelled_by_its_handle()
    {
        var fake = new FakeAthenaRunner { JobStatus = AthenaJobStatus.Running };
        var executor = await BuildAsync(fake);

        var handle = Field(await Zoo.ExecuteAsync(executor, "{ startJob }"), "startJob");
        var cancelled = Field(await Zoo.ExecuteAsync(executor, $"{{ cancelJob(handle: \"{handle}\") }}"), "cancelJob");
        var state = Field(await Zoo.ExecuteAsync(executor, $"{{ jobState(handle: \"{handle}\") }}"), "jobState");

        Assert.StartsWith("Cancelled ", cancelled);
        Assert.StartsWith("Cancelled ", state);
    }

    [Fact]
    public async Task A_failure_on_the_start_of_a_job_is_the_failure_of_the_resolver()
    {
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Throws(AthenaFailures.Throttled(), times: 1);
        var executor = await BuildAsync(fake);

        var json = await Zoo.ExecuteAsync(executor, "{ startJob }");

        Assert.Equal(AthenaErrorCodes.Throttled, Zoo.ErrorCode(json));
    }

    [Fact]
    public async Task A_job_that_the_fake_did_not_begin_has_no_state()
    {
        var runner = (IAthenaJobRunner)new FakeAthenaRunner();

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.GetStateAsync("nobody"));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Errors[0].Code);
    }

    [Fact]
    public async Task What_the_fake_does_not_do_is_said_by_the_library()
    {
        var fake = new FakeAthenaRunner();
        var services = new ServiceCollection().AddAthenaGateway().AddFakeAthena(fake);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var history = scope.ServiceProvider.GetRequiredService<IAthenaHistory>();

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => history.ListAsync());
        Assert.Contains(nameof(FakeAthenaRunner), exception.Message);
        Assert.Contains(nameof(IAthenaHistoryRunner), exception.Message);
    }

    private static string Field(string json, string field)
        => JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty(field).GetString()!;

    private static Task<IRequestExecutor> BuildAsync(FakeAthenaRunner fake)
        => new ServiceCollection()
            .AddAthenaGateway(o => o.CursorSigningKey = s_key)
            .AddFakeAthena(fake)
            .AddGraphQLServer()
            .AddQueryType<JobQuery>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .BuildRequestExecutorAsync()
            .AsTask();

    public class JobQuery
    {
        public async Task<string> GetStreamed(IResolverContext context, CancellationToken ct)
        {
            var ids = new List<string>();

            await foreach (var animal in context.AthenaQuery<AnimalLog>("zoo_db.animals").Take(5000).StreamAsync(ct))
            {
                ids.Add(animal.Id);
            }

            return $"{ids.Count} {ids[0]} {ids[^1]}";
        }

        public Task<string> GetStartJob(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<AnimalLog>("zoo_db.animals").StartJobAsync(ct);

        public async Task<string> GetJobState(string handle, [Service] IAthenaJobs jobs, CancellationToken ct)
        {
            var state = await jobs.GetStateAsync(handle, ct);

            return $"{state.Status} {state.QueryExecutionId}";
        }

        public async Task<string> GetCancelJob(string handle, [Service] IAthenaJobs jobs, CancellationToken ct)
        {
            var state = await jobs.CancelAsync(handle, ct);

            return $"{state.Status} {state.QueryExecutionId}";
        }

        public async Task<string> GetJobRows(string handle, [Service] IAthenaJobs jobs, CancellationToken ct)
        {
            var page = await jobs.ReadAsync(handle, null, 100, ct);

            return string.Join(',', Metadata.AthenaRowMapper.Map<AnimalLog>(page.Result).Select(a => a.Id));
        }
    }
}

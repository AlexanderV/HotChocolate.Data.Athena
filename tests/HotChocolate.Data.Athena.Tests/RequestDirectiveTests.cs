using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// GQL-25
public class RequestDirectiveTests
{
    private const long Megabyte = 1024 * 1024;

    private static readonly DateTimeOffset s_start = new(2024, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly Clock _clock = new(s_start);
    private readonly FakeRunner _runner;

    public RequestDirectiveTests()
    {
        _runner = new FakeRunner
        {
            Handler = sql =>
            {
                // Every query takes 11 seconds of the clock of the test.
                _clock.Now += TimeSpan.FromSeconds(11);

                return new AthenaResultSet(
                    ["id"],
                    [["a"]],
                    new AthenaQueryStatistics($"q-{sql.Length}-{_clock.Now.Ticks}", 4 * Megabyte, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false));
            }
        };
    }

    private const string ThreeReads = "{ a: read(table: \"t1\") { id } b: read(table: \"t2\") { id } c: read(table: \"t3\") { id } }";

    // ---- the directive exists only when the server adds it

    [Fact]
    public async Task Without_the_directive_in_the_schema_the_operation_is_refused()
    {
        var json = await ExecuteAsync("query @athena(maxQueries: 1) { logs { id } }", addDirective: false);

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task An_argument_the_server_switched_off_is_not_in_the_schema()
    {
        var json = await ExecuteAsync("query @athena(maxAge: 5) { logs { id } }", configureDirective: o => o.MaxAge = false);

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);

        json = await ExecuteAsync("query @athena(maxQueries: 5) { logs { id } }", configureDirective: o => o.MaxAge = false);

        Assert.DoesNotContain("errors", json);
    }

    // ---- the number of queries

    [Fact]
    public async Task maxQueries_stops_the_operation_at_its_number()
    {
        var json = await ExecuteAsync($"mutation @athena(maxQueries: 2) {ThreeReads}");

        Assert.Equal(2, _runner.Statements.Count);
        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, json);
    }

    [Fact]
    public async Task The_client_cannot_raise_the_limit_of_the_server()
    {
        await ExecuteAsync($"mutation @athena(maxQueries: 5) {ThreeReads}", o => o.MaxQueriesPerRequest = 1);

        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task The_client_can_ask_for_less_when_the_server_has_no_limit()
    {
        await ExecuteAsync($"mutation @athena(maxQueries: 1) {ThreeReads}", o => o.MaxQueriesPerRequest = null);

        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task The_directive_works_on_a_query_too()
    {
        var json = await ExecuteAsync("query @athena(maxQueries: 1) { a: logs { id } b: logs { id } }");

        Assert.Single(_runner.Statements);
        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, json);
    }

    // ---- the bytes

    [Fact]
    public async Task maxScannedBytes_is_the_budget_of_the_operation()
    {
        // 4 MB, 8 MB >= 6 MB, then the third is refused.
        var json = await ExecuteAsync($"mutation @athena(maxScannedBytes: {6 * Megabyte}) {ThreeReads}");

        Assert.Equal(2, _runner.Statements.Count);
        Assert.Contains(AthenaErrorCodes.ScanBudgetExceeded, json);
        // The second query could scan what the first had left of the budget.
        Assert.Equal(2 * Megabyte, _runner.LastStatement!.MaxScannedBytes);
    }

    [Fact]
    public async Task A_variable_can_carry_the_value()
    {
        var executor = await CreateExecutorAsync(null, true, null);
        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("mutation ($bytes: Long) @athena(maxScannedBytes: $bytes) " + ThreeReads)
                .SetVariableValues(new Dictionary<string, object?> { ["bytes"] = 6 * Megabyte })
                .Build());

        Assert.Equal(2, _runner.Statements.Count);
        Assert.Contains(AthenaErrorCodes.ScanBudgetExceeded, result.ToJson());
    }

    [Fact]
    public async Task The_client_cannot_raise_the_budget_of_the_server()
    {
        await ExecuteAsync($"mutation @athena(maxScannedBytes: {100 * Megabyte}) {ThreeReads}", o => o.MaxScannedBytesPerRequest = 6 * Megabyte);

        Assert.Equal(2, _runner.Statements.Count);
    }

    // ---- the time

    [Fact]
    public async Task timeout_is_given_to_the_statement_and_counts_for_the_whole_operation()
    {
        var json = await ExecuteAsync("mutation @athena(timeout: 15) " + ThreeReads);

        // The first query had 15 s, took 11 of them; 4 s were left for the second, which took 11 again.
        Assert.Equal(2, _runner.Statements.Count);
        Assert.Contains(AthenaErrorCodes.QueryTimeout, json);
        Assert.Equal(TimeSpan.FromSeconds(4), _runner.LastStatement!.Timeout);
    }

    [Theory]
    // the server's own limit is shorter
    [InlineData(5, 10, 5)]
    // the client's is shorter
    [InlineData(30, 10, 10)]
    public async Task The_shorter_time_applies(int serverSeconds, int clientSeconds, int expected)
    {
        await ExecuteAsync($"query @athena(timeout: {clientSeconds}) {{ logs {{ id }} }}", o => o.TotalTimeout = TimeSpan.FromSeconds(serverSeconds));

        Assert.Equal(TimeSpan.FromSeconds(expected), _runner.LastStatement!.Timeout);
    }

    [Fact]
    public async Task Without_a_server_timeout_the_client_gives_one()
    {
        await ExecuteAsync("query @athena(timeout: 10) { logs { id } }", o => o.TotalTimeout = null);

        Assert.Equal(TimeSpan.FromSeconds(10), _runner.LastStatement!.Timeout);
    }

    // ---- the age

    [Theory]
    // older results than the server allows stay refused; 1 h is more than both of its settings
    [InlineData(3600, 600, 30)]
    // narrower than both
    [InlineData(120, 120, 2)]
    [InlineData(60, 60, 1)]
    // Athena counts whole minutes: under one the reuse is off
    [InlineData(59, 59, 0)]
    // fresh data
    [InlineData(0, 0, 0)]
    public async Task maxAge_narrows_the_cache_and_the_reuse(int maxAge, int expectedCacheSeconds, int expectedReuseMinutes)
    {
        await ExecuteAsync($"query @athena(maxAge: {maxAge}) {{ logs {{ id }} }}", o =>
        {
            o.CacheDuration = TimeSpan.FromMinutes(10);
            o.ResultReuseMaxAge = TimeSpan.FromMinutes(30);
        });

        var statement = _runner.LastStatement!;

        Assert.Equal(TimeSpan.FromSeconds(expectedCacheSeconds), statement.CacheDuration);
        Assert.Equal(TimeSpan.FromMinutes(expectedReuseMinutes), statement.ResultReuseMaxAge);
    }

    [Fact]
    public async Task maxAge_cannot_turn_on_a_cache_the_server_has_off()
    {
        await ExecuteAsync("query @athena(maxAge: 600) { logs { id } }");

        var statement = _runner.LastStatement!;

        Assert.Null(statement.CacheDuration);
        Assert.Null(statement.ResultReuseMaxAge);
    }

    // ---- values

    [Theory]
    [InlineData("timeout: 0")]
    [InlineData("maxScannedBytes: 0")]
    [InlineData("maxQueries: 0")]
    [InlineData("maxAge: -1")]
    public async Task A_value_that_cannot_be_a_limit_is_refused(string argument)
    {
        var json = await ExecuteAsync($"query @athena({argument}) {{ logs {{ id }} }}");

        Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task An_operation_without_the_directive_is_as_before()
    {
        var json = await ExecuteAsync("{ logs { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal(TimeSpan.FromMinutes(2), _runner.LastStatement!.QueryTimeout);
        Assert.Null(_runner.LastStatement.Timeout);
    }

    // ---- the server fills the limits itself

    [Fact]
    public async Task The_server_can_set_the_limits_from_another_source()
    {
        // The directive is not even registered: a gateway in front sets the limits.
        await ExecuteAsync(
            ThreeReads.Insert(0, "mutation "),
            addDirective: false,
            provider: new Provider(new AthenaRequestLimits { MaxQueries = 1 }));

        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task The_smaller_of_the_directive_and_the_provider_applies()
    {
        await ExecuteAsync($"mutation @athena(maxQueries: 2) {ThreeReads}", provider: new Provider(new AthenaRequestLimits { MaxQueries = 3 }));
        Assert.Equal(2, _runner.Statements.Count);

        _runner.Statements.Clear();

        await ExecuteAsync($"mutation @athena(maxQueries: 3) {ThreeReads}", provider: new Provider(new AthenaRequestLimits { MaxQueries = 1 }));
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task The_provider_is_asked_once_per_request()
    {
        var provider = new Provider(new AthenaRequestLimits { MaxQueries = 5 });

        await ExecuteAsync(ThreeReads.Insert(0, "mutation "), provider: provider);

        Assert.Equal(1, provider.Calls);
    }

    private Task<string> ExecuteAsync(
        string query,
        Action<AthenaOptions>? configure = null,
        bool addDirective = true,
        Action<AthenaDirectiveOptions>? configureDirective = null,
        IAthenaRequestLimitsProvider? provider = null)
        => ExecuteCoreAsync(query, configure, addDirective, configureDirective, provider);

    private async Task<string> ExecuteCoreAsync(
        string query,
        Action<AthenaOptions>? configure,
        bool addDirective,
        Action<AthenaDirectiveOptions>? configureDirective,
        IAthenaRequestLimitsProvider? provider)
    {
        var executor = await CreateExecutorAsync(configure, addDirective, configureDirective, provider);

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    private Task<IRequestExecutor> CreateExecutorAsync(
        Action<AthenaOptions>? configure,
        bool addDirective = true,
        Action<AthenaDirectiveOptions>? configureDirective = null,
        IAthenaRequestLimitsProvider? provider = null)
        => TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configure,
            builder =>
            {
                builder.AddMutationType<Mutation>();
                builder.Services.AddSingleton<TimeProvider>(_clock);

                if (provider is not null)
                {
                    builder.Services.AddSingleton(provider);
                }

                if (addDirective)
                {
                    builder.AddAthenaDirective(configureDirective);
                }
            });

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Provider(AthenaRequestLimits limits) : IAthenaRequestLimitsProvider
    {
        public int Calls { get; private set; }

        public AthenaRequestLimits? GetLimits(IResolverContext context)
        {
            Calls++;
            return limits;
        }
    }

    public class Query
    {
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("logs");
    }

    // Mutation fields run one after the other.
    public class Mutation
    {
        public IExecutable<Log> Read(IResolverContext context, string table) => context.AthenaQuery<Log>(table);
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;
    }
}

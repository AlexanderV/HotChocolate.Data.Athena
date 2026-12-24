using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// COST-22
public class LimitOverflowTests
{
    private static readonly byte[] s_key = new byte[32];

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("\"zones\"")
            ? new AthenaResultSet(["id"], [["z-1"]])
            : sql.StartsWith("SELECT count(*)")
                ? new AthenaResultSet(["_col0"], [["57"]])
                : new AthenaResultSet(["id", "zone"], [["e-1", "z-1"]])
    };

    // ---- take: lowered by default, as before

    [Theory]
    [InlineData("{ events(take: 5000) { id } }", """SELECT "id" FROM "events" LIMIT 1000""")]
    [InlineData("{ pages(take: 5000) { items { id } } }", """SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 1001""")]
    [InlineData("{ connection(first: 5000) { nodes { id } } }", """SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 1001""")]
    [InlineData("{ eventsAggregate(groupBy: [KIND], take: 5000) { count } }", """SELECT "kind" AS "k_kind", count(*) AS "count" FROM "events" GROUP BY "kind" LIMIT 1000""")]
    public async Task By_default_a_take_above_the_limit_is_lowered(string query, string expected)
    {
        var json = await ExecuteAsync(query);

        Assert.False(json.Contains("errors"), json);
        Assert.Equal(expected, _runner.Sql);
    }

    // ---- take: refused when the server says so

    [Theory]
    [InlineData("{ events(take: 5000) { id } }", "take")]
    [InlineData("{ pages(take: 5000) { items { id } } }", "take")]
    [InlineData("{ connection(first: 5000) { nodes { id } } }", "first")]
    [InlineData("{ connection(last: 5000) { nodes { id } } }", "last")]
    [InlineData("{ eventsAggregate(groupBy: [KIND], take: 5000) { count } }", "take")]
    public async Task The_server_can_refuse_a_take_above_the_limit(string query, string argument)
    {
        var json = await ExecuteAsync(query, o => o.TakeOverLimit = AthenaLimitHandling.Refuse);

        Assert.Contains(AthenaErrorCodes.LimitTooLarge, json);
        Assert.Contains($"`{argument}` must not exceed 1000", json);
        Assert.Empty(_runner.Statements);
    }

    [Theory]
    [InlineData("{ events(take: 1000) { id } }")]
    [InlineData("{ events { id } }")]
    [InlineData("{ pages { items { id } } }")]
    [InlineData("{ connection { nodes { id } } }")]
    public async Task A_take_within_the_limit_and_no_take_at_all_still_run(string query)
    {
        var json = await ExecuteAsync(query, o => o.TakeOverLimit = AthenaLimitHandling.Refuse);

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);
    }

    // The client did not ask for DefaultLimit or for the DefaultPageSize of Hot Chocolate: they are lowered.
    // A field that lowers MaxLimit alone keeps the DefaultLimit (100) and the DefaultPageSize (10) of the others.
    [Theory]
    [InlineData("{ events { id } }", """SELECT "id" FROM "events" LIMIT 5""")]
    [InlineData("{ pages { items { id } } }", """SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 6""")]
    public async Task A_default_above_the_limit_is_lowered_even_when_the_server_refuses(string query, string expected)
    {
        var json = await ExecuteAsync(query, o =>
        {
            o.TakeOverLimit = AthenaLimitHandling.Refuse;
            o.Fields["Query.events"] = new AthenaSettings { MaxLimit = 5 };
            o.Fields["Query.pages"] = new AthenaSettings { MaxLimit = 5 };
        });

        Assert.False(json.Contains("errors"), json);
        Assert.Equal(expected, _runner.Sql);
    }

    [Fact]
    public async Task The_take_of_a_relation_counts_the_rows_of_each_parent_and_is_refused_too()
    {
        var json = await ExecuteAsync("{ zones { logs(take: 5000) { id } } }", o => o.TakeOverLimit = AthenaLimitHandling.Refuse);

        Assert.Contains(AthenaErrorCodes.LimitTooLarge, json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task The_take_of_a_relation_is_lowered_by_default()
    {
        var json = await ExecuteAsync("{ zones { logs(take: 5000) { id } } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Contains("\"athena_rn\" <= 1000", _runner.Sql);
    }

    [Fact]
    public async Task A_page_of_a_stored_result_is_refused_too()
    {
        var runner = new StoredRunner();
        var query = new AthenaPrestoExecutable<Event>(
            runner,
            new AthenaOptions { CursorSigningKey = s_key, TakeOverLimit = AthenaLimitHandling.Refuse },
            Sql.AthenaQueryDefinition.Create("events", Metadata.AthenaEntityMap.For<Event>()));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => query.ToStoredResultConnectionAsync(5000, null));

        Assert.Equal(AthenaErrorCodes.LimitTooLarge, exception.Errors[0].Code);
        Assert.Empty(runner.Started);
    }

    // ---- skip: refused by default, as before; lowered when the server says so

    [Theory]
    [InlineData("{ events(skip: 20000) { id } }", """SELECT "id" FROM "events" ORDER BY "id" ASC OFFSET 10000 LIMIT 100""")]
    [InlineData("{ pages(skip: 20000, take: 5) { items { id } } }", """SELECT "id" FROM "events" ORDER BY "id" ASC OFFSET 10000 LIMIT 6""")]
    [InlineData("{ eventsAggregate(groupBy: [KIND], skip: 20000) { count } }", """SELECT "kind" AS "k_kind", count(*) AS "count" FROM "events" GROUP BY "kind" ORDER BY "kind" ASC OFFSET 10000 LIMIT 100""")]
    public async Task The_server_can_lower_a_skip_above_the_limit(string query, string expected)
    {
        var json = await ExecuteAsync(query, o => o.SkipOverLimit = AthenaLimitHandling.Clamp);

        Assert.False(json.Contains("errors"), json);
        Assert.Equal(expected, _runner.Sql);
    }

    [Fact]
    public async Task A_lowered_skip_still_tells_that_there_are_rows_before_the_page()
    {
        var json = await ExecuteAsync("{ pages(skip: 20000, take: 5) { pageInfo { hasPreviousPage } } }", o => o.SkipOverLimit = AthenaLimitHandling.Clamp);

        Assert.Contains("\"hasPreviousPage\": true", json);
    }

    // ---- layers: entity, field

    [Fact]
    public async Task A_field_sets_its_own_handling()
    {
        var json = await ExecuteAsync("{ strict(take: 5000) { id } }");

        Assert.Contains(AthenaErrorCodes.LimitTooLarge, json);

        json = await ExecuteAsync("{ lenient(skip: 20000) { id } }");

        Assert.False(json.Contains("errors"), json);
        Assert.Contains("OFFSET 10000", _runner.Sql);
    }

    [Fact]
    public async Task A_field_can_lift_what_the_gateway_set()
    {
        var json = await ExecuteAsync("{ relaxed(take: 5000) { id } }", o => o.TakeOverLimit = AthenaLimitHandling.Refuse);

        Assert.False(json.Contains("errors"), json);
        Assert.Contains("LIMIT 1000", _runner.Sql);
    }

    [Fact]
    public async Task The_settings_of_a_query_set_it_too()
    {
        var json = await ExecuteAsync("{ refusedInCode(take: 5000) { id } }");

        Assert.Contains(AthenaErrorCodes.LimitTooLarge, json);
    }

    [Fact]
    public async Task The_settings_of_the_options_set_it_for_a_field()
    {
        var json = await ExecuteAsync(
            "{ events(take: 5000) { id } }",
            o => o.Fields["Query.events"] = new AthenaSettings { TakeOverLimit = AthenaLimitHandling.Refuse });

        Assert.Contains(AthenaErrorCodes.LimitTooLarge, json);
    }

    // ---- the client asks for strictness

    [Theory]
    [InlineData("query @athena(strict: true) { events(take: 5000) { id } }", AthenaErrorCodes.LimitTooLarge)]
    [InlineData("query @athena(strict: true) { pages(take: 5000) { items { id } } }", AthenaErrorCodes.LimitTooLarge)]
    [InlineData("query @athena(strict: true) { zones { logs(take: 5000) { id } } }", AthenaErrorCodes.LimitTooLarge)]
    [InlineData("query @athena(strict: true) { lenient(skip: 20000) { id } }", AthenaErrorCodes.OffsetTooLarge)]
    public async Task The_client_asks_for_an_error_instead_of_fewer_or_other_rows(string query, string code)
    {
        var json = await ExecuteAsync(query, addDirective: true);

        Assert.Contains(code, json);
    }

    [Theory]
    [InlineData("query @athena(strict: false) { events(take: 5000) { id } }")]
    [InlineData("query @athena(strict: true) { events(take: 1000) { id } }")]
    public async Task Without_strictness_or_within_the_limits_the_query_runs(string query)
    {
        var json = await ExecuteAsync(query, addDirective: true);

        Assert.False(json.Contains("errors"), json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task A_variable_can_carry_strictness()
    {
        var executor = await CreateExecutorAsync(null, addDirective: true);
        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("query ($strict: Boolean) @athena(strict: $strict) { events(take: 5000) { id } }")
                .SetVariableValues(new Dictionary<string, object?> { ["strict"] = true })
                .Build());

        Assert.Contains(AthenaErrorCodes.LimitTooLarge, result.ToJson());
    }

    [Fact]
    public async Task The_client_cannot_turn_off_what_the_server_refuses()
    {
        var json = await ExecuteAsync(
            "query @athena(strict: false) { events(take: 5000) { id } }",
            o => o.TakeOverLimit = AthenaLimitHandling.Refuse,
            addDirective: true);

        Assert.Contains(AthenaErrorCodes.LimitTooLarge, json);
    }

    [Fact]
    public async Task The_server_can_take_the_argument_away()
    {
        var json = await ExecuteAsync(
            "query @athena(strict: true) { events { id } }",
            addDirective: true,
            configureDirective: o => o.Strict = false);

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_server_can_make_a_request_strict_from_another_source()
    {
        var json = await ExecuteAsync(
            "{ events(take: 5000) { id } }",
            configureSchema: b => b.Services.AddSingleton<IAthenaRequestLimitsProvider>(new Provider(new AthenaRequestLimits { Strict = true })));

        Assert.Contains(AthenaErrorCodes.LimitTooLarge, json);
    }

    [Fact]
    public void Strictness_of_either_side_holds()
    {
        Assert.True(new AthenaRequestLimits { Strict = true }.Narrow(new AthenaRequestLimits()).Strict);
        Assert.True(new AthenaRequestLimits().Narrow(new AthenaRequestLimits { Strict = true }).Strict);
        Assert.False(new AthenaRequestLimits().Narrow(new AthenaRequestLimits()).Strict);
    }

    private async Task<string> ExecuteAsync(
        string query,
        Action<AthenaOptions>? configure = null,
        bool addDirective = false,
        Action<AthenaDirectiveOptions>? configureDirective = null,
        Action<IRequestExecutorBuilder>? configureSchema = null)
    {
        var executor = await CreateExecutorAsync(configure, addDirective, configureDirective, configureSchema);

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    private Task<IRequestExecutor> CreateExecutorAsync(
        Action<AthenaOptions>? configure,
        bool addDirective = false,
        Action<AthenaDirectiveOptions>? configureDirective = null,
        Action<IRequestExecutorBuilder>? configureSchema = null)
        => TestGateway.CreateExecutorAsync<Query>(
            _runner,
            o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            },
            builder =>
            {
                builder
                    .ModifyPagingOptions(o => o.MaxPageSize = 10_000)
                    .ModifyCostOptions(o => o.EnforceCostLimits = false);

                if (addDirective)
                {
                    builder.AddAthenaDirective(configureDirective);
                }

                configureSchema?.Invoke(builder);
            });

    private sealed class Provider(AthenaRequestLimits limits) : IAthenaRequestLimitsProvider
    {
        public AthenaRequestLimits? GetLimits(IResolverContext context) => limits;
    }

    private sealed class StoredRunner : IAthenaQueryRunner, IAthenaStoredResultRunner
    {
        public List<string> Started { get; } = [];

        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Not expected.");

        public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        {
            Started.Add(statement.Sql);
            throw new InvalidOperationException("Not expected.");
        }

        public Task<AthenaResultPage> ReadAsync(
            string queryExecutionId,
            string? pageToken,
            int maxRows,
            string? principal = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Not expected.");
    }

    public class Query
    {
        [UseAthenaArguments]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Event>> GetPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, cancellationToken);

        [UsePaging]
        public Task<Connection<Event>> GetConnection(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, cancellationToken);

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(ct);

        [UseAthenaArguments]
        [AthenaSettings(TakeOverLimit = AthenaLimitHandling.Refuse)]
        public IExecutable<Event> GetStrict(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseAthenaArguments]
        [AthenaSettings(SkipOverLimit = AthenaLimitHandling.Clamp)]
        public IExecutable<Event> GetLenient(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseAthenaArguments]
        [AthenaSettings(TakeOverLimit = AthenaLimitHandling.Clamp)]
        public IExecutable<Event> GetRelaxed(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseAthenaArguments]
        public IExecutable<Event> GetRefusedInCode(IResolverContext context)
            => context.AthenaQuery<Event>("events").WithSettings(s => s.TakeOverLimit = AthenaLimitHandling.Refuse);

        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("events", nameof(Id), nameof(Log.Zone), AllowFullScan = true)]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public List<Log> Logs { get; set; } = [];
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string? Zone { get; set; }
    }
}

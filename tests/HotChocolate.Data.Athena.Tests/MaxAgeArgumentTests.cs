using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// PERF-09: the client says how old a result may be; it only shortens what the server keeps
public class MaxAgeArgumentTests
{
    private readonly FakeRunner _runner = new();

    // ---- the client narrows the cache and the reuse

    [Theory]
    // older than the server allows stays refused: an hour is more than both of its settings
    [InlineData(3600, 600, 30)]
    [InlineData(120, 120, 2)]
    [InlineData(60, 60, 1)]
    // Athena counts whole minutes: under one the reuse is off
    [InlineData(59, 59, 0)]
    // fresh data
    [InlineData(0, 0, 0)]
    public async Task maxAge_narrows_the_cache_and_the_reuse(int maxAge, int expectedCacheSeconds, int expectedReuseMinutes)
    {
        var json = await ExecuteAsync($"{{ feed(maxAge: {maxAge}) {{ id }} }}", Server);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(TimeSpan.FromSeconds(expectedCacheSeconds), _runner.LastStatement!.CacheDuration);
        Assert.Equal(TimeSpan.FromMinutes(expectedReuseMinutes), _runner.LastStatement.ResultReuseMaxAge);
    }

    [Theory]
    [InlineData("feed { id }")]
    [InlineData("feed(maxAge: null) { id }")]
    public async Task Without_the_argument_the_server_decides(string field)
    {
        await ExecuteAsync($"{{ {field} }}", Server);

        Assert.Equal(TimeSpan.FromMinutes(10), _runner.LastStatement!.CacheDuration);
        Assert.Equal(TimeSpan.FromMinutes(30), _runner.LastStatement.ResultReuseMaxAge);
    }

    [Fact]
    public async Task maxAge_cannot_turn_on_a_cache_the_server_has_off()
    {
        await ExecuteAsync("{ feed(maxAge: 600) { id } }");

        Assert.Null(_runner.LastStatement!.CacheDuration);
        Assert.Null(_runner.LastStatement.ResultReuseMaxAge);
    }

    [Fact]
    public async Task A_field_without_the_argument_does_not_have_it()
    {
        var json = await ExecuteAsync("{ plain(maxAge: 5) { id } }", Server);

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- what the server allows

    [Fact]
    public async Task The_server_can_switch_the_argument_off()
    {
        var json = await ExecuteAsync("{ closed(maxAge: 5) { id } }", Server);

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
        Assert.Contains("The argument `maxAge` is not allowed here.", json);
        Assert.Empty(_runner.Statements);

        // Even the value that changes nothing: the argument itself is what is not allowed.
        json = await ExecuteAsync("{ closed(maxAge: 100000) { id } }", Server);

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);

        json = await ExecuteAsync("{ closed { id } }", Server);

        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task The_layers_decide_in_the_order_of_API_20()
    {
        var json = await ExecuteAsync("{ feed(maxAge: 5) { id } }", o => o.Arguments.AllowMaxAge = false);
        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);

        json = await ExecuteAsync("{ feed(maxAge: 5) { id } }", o =>
        {
            o.Arguments.AllowMaxAge = false;
            o.Entities["Order"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowMaxAge = true } };
        });
        Assert.DoesNotContain("errors", json);

        json = await ExecuteAsync("{ feed(maxAge: 5) { id } }", o =>
        {
            o.Entities["Order"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowMaxAge = true } };
            o.Fields["Query.feed"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { AllowMaxAge = false } };
        });
        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json);
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(29, false)]
    [InlineData(30, true)]
    [InlineData(600, true)]
    public async Task The_server_can_forbid_data_fresher_than_a_floor(int maxAge, bool allowed)
    {
        var json = await ExecuteAsync($"{{ floored(maxAge: {maxAge}) {{ id }} }}", Server);

        if (allowed)
        {
            Assert.DoesNotContain("errors", json);
            Assert.NotEmpty(_runner.Statements);
        }
        else
        {
            Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, json);
            Assert.Contains("`maxAge` has to be at least 30 seconds.", json);
            Assert.Empty(_runner.Statements);
        }
    }

    [Fact]
    public async Task A_negative_age_is_refused()
    {
        var json = await ExecuteAsync("{ feed(maxAge: -1) { id } }", Server);

        Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, json);
        Assert.Contains("`maxAge` must not be negative.", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the default

    [Theory]
    [InlineData("defaulted { id }", 120)]
    [InlineData("defaulted(maxAge: 5) { id }", 5)]
    // The default is no bound: the client may ask for more, up to what the server keeps.
    [InlineData("defaulted(maxAge: 400) { id }", 400)]
    public async Task The_server_can_set_an_age_that_the_client_replaces(string field, int expectedSeconds)
    {
        await ExecuteAsync($"{{ {field} }}", Server);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), _runner.LastStatement!.CacheDuration);
    }

    [Fact]
    public async Task A_narrower_layer_lifts_the_default()
    {
        await ExecuteAsync("{ defaulted { id } }", o =>
        {
            Server(o);
            o.Fields["Query.defaulted"] = new AthenaSettings { Arguments = new AthenaArgumentPolicy { DefaultMaxAge = Timeout.InfiniteTimeSpan } };
        });

        Assert.Equal(TimeSpan.FromMinutes(10), _runner.LastStatement!.CacheDuration);
    }

    [Fact]
    public async Task The_default_is_for_the_fields_that_have_the_argument()
    {
        void Configure(AthenaOptions o)
        {
            Server(o);
            o.Arguments.DefaultMaxAge = TimeSpan.FromSeconds(10);
        }

        await ExecuteAsync("{ plain { id } }", Configure);
        Assert.Equal(TimeSpan.FromMinutes(10), _runner.LastStatement!.CacheDuration);

        await ExecuteAsync("{ feed { id } }", Configure);
        Assert.Equal(TimeSpan.FromSeconds(10), _runner.LastStatement!.CacheDuration);
    }

    // ---- the server in code

    [Theory]
    [InlineData("byServer { id }", 45, 0)]
    // Both narrow, the shorter wins.
    [InlineData("both(maxAge: 20) { id }", 20, 0)]
    [InlineData("both(maxAge: 100) { id }", 45, 0)]
    [InlineData("both { id }", 45, 0)]
    public async Task WithMaxAge_narrows_as_the_client_does_and_the_shorter_one_wins(string field, int expectedSeconds, int expectedReuseMinutes)
    {
        var json = await ExecuteAsync($"{{ {field} }}", Server);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), _runner.LastStatement!.CacheDuration);
        Assert.Equal(TimeSpan.FromMinutes(expectedReuseMinutes), _runner.LastStatement.ResultReuseMaxAge);
    }

    [Fact]
    public async Task WithMaxAge_does_not_ask_the_policy_of_the_client()
    {
        var json = await ExecuteAsync("{ byServerOnClosed { id } }", Server);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(TimeSpan.FromSeconds(45), _runner.LastStatement!.CacheDuration);
    }

    [Fact]
    public void A_negative_age_in_code_is_a_mistake()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(Server)
            .BuildServiceProvider();
        var query = services.GetRequiredService<IAthenaQueryFactory>().Query<Order>("orders");

        Assert.Throws<ArgumentOutOfRangeException>(() => query.WithMaxAge(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public async Task The_factory_takes_the_age_too()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(Server)
            .BuildServiceProvider();

        await services.GetRequiredService<IAthenaQueryFactory>().Query<Order>("orders").WithMaxAge(TimeSpan.FromSeconds(120)).ToListAsync();

        Assert.Equal(TimeSpan.FromSeconds(120), _runner.LastStatement!.CacheDuration);
        Assert.Equal(TimeSpan.FromMinutes(2), _runner.LastStatement.ResultReuseMaxAge);
    }

    [Theory]
    [InlineData("{ feed { id } }", 1)]
    [InlineData("{ feed(maxAge: 300) { id } }", 1)]
    // fresh data is never answered from the cache of the gateway
    [InlineData("{ feed(maxAge: 0) { id } }", 3)]
    public async Task The_cache_of_the_gateway_follows_the_age(string query, int expectedRuns)
    {
        var cache = new CachingAthenaQueryRunner(_runner, Options.Create(Server()));
        var executor = await TestGateway.CreateExecutorAsync<Query>(cache, Server);

        for (var i = 0; i < 3; i++)
        {
            var json = (await executor.ExecuteAsync(query)).ToJson();

            Assert.DoesNotContain("errors", json);
        }

        Assert.Equal(expectedRuns, _runner.Statements.Count);
    }

    // ---- the request directive

    [Fact]
    public async Task The_request_and_the_field_narrow_together()
    {
        async Task<TimeSpan?> CacheAsync(string query)
        {
            var executor = await TestGateway.CreateExecutorAsync<Query>(_runner, Server, b => b.AddAthenaDirective());
            await executor.ExecuteAsync(query);

            return _runner.LastStatement!.CacheDuration;
        }

        Assert.Equal(TimeSpan.FromSeconds(30), await CacheAsync("query @athena(maxAge: 30) { feed(maxAge: 100) { id } }"));
        Assert.Equal(TimeSpan.FromSeconds(20), await CacheAsync("query @athena(maxAge: 100) { feed(maxAge: 20) { id } }"));
        Assert.Equal(TimeSpan.FromSeconds(30), await CacheAsync("query @athena(maxAge: 30) { feed { id } }"));
    }

    // ---- the settings

    [Fact]
    public void The_attribute_takes_seconds()
    {
        var attribute = new AthenaSettingsAttribute { MinMaxAgeSeconds = 30, DefaultMaxAgeSeconds = 120, AllowMaxAge = false };

        Assert.Equal(TimeSpan.FromSeconds(30), attribute.Settings.Arguments.MinMaxAge);
        Assert.Equal(TimeSpan.FromSeconds(120), attribute.Settings.Arguments.DefaultMaxAge);
        Assert.False(attribute.Settings.Arguments.AllowMaxAge);

        attribute.DefaultMaxAgeSeconds = -1;

        Assert.Equal(Timeout.InfiniteTimeSpan, attribute.Settings.Arguments.DefaultMaxAge);
    }

    [Fact]
    public void The_policy_knows_it_is_set()
    {
        Assert.False(new AthenaArgumentPolicy().IsSet);
        Assert.True(new AthenaArgumentPolicy { AllowMaxAge = false }.IsSet);
        Assert.True(new AthenaArgumentPolicy { MinMaxAge = TimeSpan.FromSeconds(1) }.IsSet);
        Assert.True(new AthenaArgumentPolicy { DefaultMaxAge = TimeSpan.Zero }.IsSet);
    }

    [Theory]
    [InlineData("MinMaxAge", "MinMaxAge must not be negative")]
    [InlineData("DefaultMaxAge", "DefaultMaxAge must not be negative")]
    public async Task A_negative_bound_is_a_mistake_of_the_server(string which, string message)
    {
        var executor = await CreateAsync(o => o.Fields["Query.feed"] = new AthenaSettings
        {
            Arguments = which == "MinMaxAge"
                ? new AthenaArgumentPolicy { MinMaxAge = TimeSpan.FromSeconds(-1) }
                : new AthenaArgumentPolicy { DefaultMaxAge = TimeSpan.FromSeconds(-1) }
        });

        var result = await executor.ExecuteAsync("{ feed(maxAge: 5) { id } }");
        // DX-01: the options are checked when they are first read.
        var exception = Assert.IsType<Microsoft.Extensions.Options.OptionsValidationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains(message, exception.Message);
        Assert.Empty(_runner.Statements);
    }

    // ---- the registered entities

    [Fact]
    public async Task A_registered_entity_has_the_argument_when_the_server_chooses_it()
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => { o.CacheDuration = TimeSpan.FromMinutes(10); })
            .AddGraphQLServer()
            .AddQueryType(d => d.Name("Query"))
            .AddAthenaFiltering()
            .AddAthenaSorting()
            .AddAthenaEntity<Order>("orders", "sales.orders", o =>
            {
                o.Fields = AthenaEntityFields.List | AthenaEntityFields.Page;
                o.Arguments = AthenaArguments.Take | AthenaArguments.MaxAge;
            });
        var executor = await TestGateway.BuildAsync(builder);

        Assert.Contains("maxAge", executor.Schema.QueryType.Fields["orders"].Arguments.Select(a => a.Name));
        Assert.Contains("maxAge", executor.Schema.QueryType.Fields["ordersPage"].Arguments.Select(a => a.Name));

        var json = (await executor.ExecuteAsync("{ orders(maxAge: 7) { id } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal(TimeSpan.FromSeconds(7), _runner.LastStatement!.CacheDuration);
    }

    [Fact]
    public async Task A_policy_of_the_age_cannot_be_changed_after_the_argument_was_read()
    {
        var executor = await CreateAsync(Server);

        var result = await executor.ExecuteAsync("{ late(maxAge: 5) { id } }");
        var exception = Assert.IsType<InvalidOperationException>(Assert.Single(result.ExpectOperationResult().Errors!).Exception);

        Assert.Contains("Set it in [AthenaSettings]", exception.Message);
        Assert.Empty(_runner.Statements);
    }

    // ---- helpers

    private static AthenaOptions Server()
    {
        var options = new AthenaOptions();

        Server(options);

        return options;
    }

    private static void Server(AthenaOptions o)
    {
        o.CacheDuration = TimeSpan.FromMinutes(10);
        o.ResultReuseMaxAge = TimeSpan.FromMinutes(30);
    }

    private Task<IRequestExecutor> CreateAsync(Action<AthenaOptions>? configure)
        => TestGateway.CreateExecutorAsync<Query>(_runner, configure);

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        _runner.Statements.Clear();

        var executor = await CreateAsync(configure);

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseAthenaArguments(AthenaArguments.MaxAge)]
        public IExecutable<Order> GetFeed(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.Take)]
        public IExecutable<Order> GetPlain(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.MaxAge)]
        [AthenaSettings(AllowMaxAge = false)]
        public IExecutable<Order> GetClosed(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.MaxAge)]
        [AthenaSettings(MinMaxAgeSeconds = 30)]
        public IExecutable<Order> GetFloored(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.MaxAge)]
        [AthenaSettings(DefaultMaxAgeSeconds = 120)]
        public IExecutable<Order> GetDefaulted(IResolverContext context) => context.AthenaQuery<Order>("orders");

        [UseAthenaArguments(AthenaArguments.MaxAge)]
        public IExecutable<Order> GetLate(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithSettings(s => s.Arguments.AllowMaxAge = false);

        public IExecutable<Order> GetByServer(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithMaxAge(TimeSpan.FromSeconds(45));

        [UseAthenaArguments(AthenaArguments.MaxAge)]
        public IExecutable<Order> GetBoth(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithMaxAge(TimeSpan.FromSeconds(45));

        [UseAthenaArguments(AthenaArguments.MaxAge)]
        [AthenaSettings(AllowMaxAge = false)]
        public IExecutable<Order> GetByServerOnClosed(IResolverContext context)
            => context.AthenaQuery<Order>("orders").WithMaxAge(TimeSpan.FromSeconds(45));
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;
    }
}

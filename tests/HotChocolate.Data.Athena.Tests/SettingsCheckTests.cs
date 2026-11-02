using System.Text.RegularExpressions;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// HC-01
public partial class SettingsCheckTests
{
    private static readonly TimeSpan s_threeMinutes = TimeSpan.FromMinutes(3);

    private readonly FakeRunner _runner = new()
    {
        // The statement asks for as many rows as the page needs; the runner has plenty.
        Handler = sql => new AthenaResultSet(
            ["id"],
            Enumerable.Range(0, Limit(sql)).Select(i => new string?[] { $"e-{i}" }).ToArray())
    };

    private static int Limit(string sql)
        => LimitPattern().Match(sql) is { Success: true } match ? int.Parse(match.Groups[1].Value) : 1;

    [GeneratedRegex(@"LIMIT (\d+)")]
    private static partial Regex LimitPattern();

    // ---- the timeout of Hot Chocolate against the timeouts of the gateway

    [Fact]
    public async Task The_default_timeout_of_Hot_Chocolate_is_shorter_than_the_default_query_timeout()
    {
        var finding = Assert.Single(await CheckAsync<PagedQuery>());

        Assert.Contains("00:00:30 (ExecutionTimeout)", finding);
        Assert.Contains("`AthenaOptions` lets an Athena statement run for QueryTimeout (00:02:00)", finding);
        Assert.DoesNotContain("TotalTimeout", finding);
    }

    [Fact]
    public async Task A_timeout_of_Hot_Chocolate_that_is_long_enough_is_consistent()
        => Assert.Empty(await CheckAsync<PagedQuery>(executionTimeout: s_threeMinutes));

    [Fact]
    public async Task A_timeout_of_Hot_Chocolate_equal_to_the_query_timeout_is_consistent()
        => Assert.Empty(await CheckAsync<PagedQuery>(o => o.QueryTimeout = s_threeMinutes, executionTimeout: s_threeMinutes));

    [Fact]
    public async Task A_total_timeout_longer_than_the_execution_timeout_is_found()
    {
        var finding = Assert.Single(await CheckAsync<PagedQuery>(
            o =>
            {
                o.QueryTimeout = TimeSpan.FromSeconds(10);
                o.TotalTimeout = TimeSpan.FromMinutes(5);
            }));

        Assert.Contains("TotalTimeout (00:05:00)", finding);
        Assert.DoesNotContain("QueryTimeout", finding);
    }

    [Fact]
    public async Task Both_timeouts_are_named_in_one_finding()
    {
        var finding = Assert.Single(await CheckAsync<PagedQuery>(o => o.TotalTimeout = TimeSpan.FromMinutes(5)));

        Assert.Contains("QueryTimeout (00:02:00) and TotalTimeout (00:05:00)", finding);
    }

    [Fact]
    public async Task An_infinite_total_timeout_is_no_limit()
        => Assert.Empty(await CheckAsync<PagedQuery>(
            o =>
            {
                o.QueryTimeout = TimeSpan.FromSeconds(10);
                o.TotalTimeout = Timeout.InfiniteTimeSpan;
            }));

    [Fact]
    public async Task A_layer_in_the_options_is_found_on_its_own()
    {
        var findings = await CheckAsync<PagedQuery>(
            o =>
            {
                o.QueryTimeout = TimeSpan.FromSeconds(10);
                o.Fields[$"{nameof(PagedQuery)}.events"] = new AthenaSettings { QueryTimeout = TimeSpan.FromMinutes(5) };
                o.Entities["Event"] = new AthenaSettings { TotalTimeout = TimeSpan.FromMinutes(6) };
                o.Entities["Unrelated"] = new AthenaSettings { MaxLimit = 5 };
            });

        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, f => f.Contains("`AthenaOptions.Fields[PagedQuery.events]` lets an Athena statement run for QueryTimeout (00:05:00)"));
        Assert.Contains(findings, f => f.Contains("`AthenaOptions.Entities[Event]` lets an Athena statement run for TotalTimeout (00:06:00)"));
    }

    [Fact]
    public async Task A_layer_that_shortens_the_timeouts_is_consistent()
        => Assert.Empty(await CheckAsync<PagedQuery>(
            o => o.Fields[$"{nameof(PagedQuery)}.events"] = new AthenaSettings { QueryTimeout = TimeSpan.FromSeconds(20) },
            executionTimeout: s_threeMinutes));

    [Fact]
    public async Task A_layer_is_judged_by_the_timeouts_it_sets_itself()
    {
        var finding = Assert.Single(await CheckAsync<PagedQuery>(
            o =>
            {
                o.QueryTimeout = TimeSpan.FromSeconds(10);
                o.TotalTimeout = TimeSpan.FromMinutes(5);
                o.Fields[$"{nameof(PagedQuery)}.events"] = new AthenaSettings { QueryTimeout = TimeSpan.FromSeconds(20) };
            },
            executionTimeout: TimeSpan.FromMinutes(1)));

        // The layer sets only a query timeout, and that one is fine; the total timeout of the options is their own finding.
        Assert.Contains("`AthenaOptions` lets an Athena statement run for TotalTimeout (00:05:00)", finding);
    }

    [Fact]
    public async Task AthenaSettings_on_a_resolver_and_on_an_entity_are_found()
    {
        var findings = await CheckAsync<TimeoutQuery>(o => o.QueryTimeout = TimeSpan.FromSeconds(10));

        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, f => f.Contains("`[AthenaSettings]` on `TimeoutQuery.slowEvents` lets an Athena statement run for QueryTimeout (00:10:00)"));
        Assert.Contains(findings, f => f.Contains("`[AthenaSettings]` on `SlowEvent` lets an Athena statement run for TotalTimeout (00:15:00)"));
    }

    [Fact]
    public async Task An_entity_reached_through_two_fields_is_found_once()
    {
        var findings = await CheckAsync<TwoSlowQuery>(o => o.QueryTimeout = TimeSpan.FromSeconds(10));

        Assert.Single(findings, f => f.Contains("`[AthenaSettings]` on `SlowEvent`"));
    }

    // ---- the page size of Hot Chocolate against MaxLimit

    [Fact]
    public async Task The_default_page_sizes_of_Hot_Chocolate_fit_the_default_limit()
        => Assert.Empty(await CheckAsync<PagedQuery>(executionTimeout: s_threeMinutes));

    [Fact]
    public async Task A_max_page_size_above_MaxLimit_is_found_on_a_connection()
    {
        var finding = Assert.Single(await CheckAsync<BigConnectionQuery>(executionTimeout: s_threeMinutes));

        Assert.Contains("The field `BigConnectionQuery.events` accepts pages of up to 5000 rows (MaxPageSize of Hot Chocolate)", finding);
        Assert.Contains("returns at most 1000 rows per query (MaxLimit)", finding);
    }

    [Fact]
    public async Task A_max_page_size_above_MaxLimit_is_found_on_an_offset_page()
    {
        var finding = Assert.Single(await CheckAsync<BigOffsetQuery>(executionTimeout: s_threeMinutes));

        Assert.Contains("The field `BigOffsetQuery.page` accepts pages of up to 5000 rows", finding);
    }

    [Fact]
    public async Task A_default_page_size_the_gateway_does_not_use_is_found()
    {
        var finding = Assert.Single(await CheckAsync<DefaultPageQuery>(executionTimeout: s_threeMinutes));

        Assert.Equal(
            "The field `DefaultPageQuery.events` shows 100 rows when the client sends no `first` (DefaultLimit of the gateway), "
            + "not the 20 of DefaultPageSize in Hot Chocolate. Set DefaultLimit of the field to 20 "
            + "(ConfigureAthenaField or [AthenaSettings]) or DefaultPageSize to 100.",
            finding);
    }

    [Fact]
    public async Task A_default_page_size_equal_to_DefaultLimit_is_consistent()
        => Assert.Empty(await CheckAsync<DefaultPageQuery>(o => o.DefaultLimit = 20, executionTimeout: s_threeMinutes));

    [Fact]
    public async Task DefaultLimit_set_in_a_layer_of_the_field_counts()
        => Assert.Empty(await CheckAsync<DefaultPageQuery>(
            o => o.Fields[$"{nameof(DefaultPageQuery)}.events"] = new AthenaSettings { DefaultLimit = 20 },
            executionTimeout: s_threeMinutes));

    [Fact]
    public async Task The_page_size_of_Hot_Chocolate_that_nobody_changed_is_not_a_finding()
    {
        // 10 is what Hot Chocolate itself uses, DefaultLimit is 100: every untouched field would be reported.
        Assert.Empty(await CheckAsync<PagedQuery>(executionTimeout: s_threeMinutes));
    }

    [Fact]
    public async Task A_max_page_size_set_for_the_schema_reaches_every_field_with_pages()
    {
        var findings = await CheckAsync<PagedQuery>(
            executionTimeout: s_threeMinutes,
            configureSchema: b => b.ModifyPagingOptions(o => o.MaxPageSize = 5000));

        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, f => f.Contains("`PagedQuery.events`"));
        Assert.Contains(findings, f => f.Contains("`PagedQuery.eventsPage`"));
    }

    [Fact]
    public async Task The_MaxLimit_of_the_field_after_all_layers_counts()
    {
        // Both fields return Event, so the layer of the entity reaches both.
        var findings = await CheckAsync<PagedQuery>(
            o => o.Entities["Event"] = new AthenaSettings { MaxLimit = 20 },
            executionTimeout: s_threeMinutes);

        Assert.Equal(2, findings.Count);
        Assert.All(findings, f => Assert.Contains("returns at most 20 rows per query", f));
        Assert.Contains(findings, f => f.Contains("The field `PagedQuery.events` accepts pages of up to 50 rows"));
    }

    [Fact]
    public async Task A_layer_that_raises_MaxLimit_removes_the_finding()
        => Assert.Empty(await CheckAsync<BigConnectionQuery>(
            o => o.Fields[$"{nameof(BigConnectionQuery)}.events"] = new AthenaSettings { MaxLimit = 5000 },
            executionTimeout: s_threeMinutes));

    [Fact]
    public async Task A_max_page_size_below_MaxLimit_is_consistent()
        => Assert.Empty(await CheckAsync<PagedQuery>(o => o.MaxLimit = 100_000, executionTimeout: s_threeMinutes));

    [Fact]
    public async Task Fields_without_pages_are_not_looked_at()
        => Assert.Empty(await CheckAsync<TimeoutQuery>(
            o => o.MaxLimit = 1,
            executionTimeout: TimeSpan.FromHours(1)));

    // ---- what the finding says about the behaviour of the gateway

    [Fact]
    public async Task A_connection_page_is_cut_at_MaxLimit_when_Hot_Chocolate_allows_more()
    {
        var executor = await CreateAsync<BigConnectionQuery>(o => o.MaxLimit = 100);

        var json = (await executor.ExecuteAsync("{ events(first: 500) { nodes { id } pageInfo { hasNextPage } } }")).ToJson();

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 101""", _runner.Sql);
        Assert.Equal(100, Regex.Matches(json, "\"e-").Count);
        Assert.Contains("\"hasNextPage\": true", json);
    }

    [Fact]
    public async Task An_offset_page_is_cut_at_MaxLimit_when_Hot_Chocolate_allows_more()
    {
        var executor = await CreateAsync<BigOffsetQuery>(o => o.MaxLimit = 100);

        var json = (await executor.ExecuteAsync("{ page(take: 500) { items { id } pageInfo { hasNextPage } } }")).ToJson();

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal("""SELECT "id" FROM "events" LIMIT 101""", _runner.Sql);
        Assert.Equal(100, Regex.Matches(json, "\"e-").Count);
        Assert.Contains("\"hasNextPage\": true", json);
    }

    [Fact]
    public async Task A_page_without_first_has_DefaultLimit_rows_and_not_DefaultPageSize_of_Hot_Chocolate()
    {
        var executor = await CreateAsync<PagedQuery>(o => o.DefaultLimit = 300);

        var json = (await executor.ExecuteAsync("{ events { nodes { id } } }")).ToJson();

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 301""", _runner.Sql);
    }

    // ---- AddAthenaSettingsCheck

    [Fact]
    public async Task Findings_are_logged_as_warnings_by_default_and_the_schema_starts()
    {
        var logs = new LogCapture();

        var executor = await CreateAsync<PagedQuery>(configureSchema: b => b.AddAthenaSettingsCheck().Services.AddLogging(l => l.AddProvider(logs)));

        var warning = Assert.Single(logs.Warnings);
        Assert.Contains("ExecutionTimeout", warning);
        Assert.Contains("HotChocolate.Data.Athena.AthenaSettingsChecker", logs.Categories);
        Assert.DoesNotContain("\"errors\"", (await executor.ExecuteAsync("{ events { nodes { id } } }")).ToJson());
    }

    [Fact]
    public async Task Findings_stop_the_executor_in_fail_mode()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateAsync<PagedQuery>(
                o => o.SettingsCheck.Mode = AthenaStartupCheckMode.Fail,
                configureSchema: b => b.AddAthenaSettingsCheck()));

        Assert.StartsWith("The Athena settings check failed:", exception.Message);
        Assert.Contains("ExecutionTimeout", exception.Message);
    }

    [Fact]
    public async Task Findings_stop_the_start_of_the_host_in_fail_mode()
    {
        // Hot Chocolate creates the executors of its schemas when the host starts.
        var services = new ServiceCollection();
        services.AddSingleton<IAthenaQueryRunner>(_runner);
        services.AddAthenaGateway(o => o.SettingsCheck.Mode = AthenaStartupCheckMode.Fail);
        services.AddGraphQLServer().AddQueryType<PagedQuery>().AddFiltering().AddSorting().AddAthenaSettingsCheck();

        await using var provider = services.BuildServiceProvider();

        var exception = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            foreach (var service in provider.GetServices<IHostedService>())
            {
                await service.StartAsync(CancellationToken.None);
            }
        });

        Assert.Contains("The Athena settings check failed:", exception.ToString());
    }

    [Fact]
    public async Task Consistent_settings_start_in_fail_mode_and_log_nothing()
    {
        var logs = new LogCapture();

        await CreateAsync<PagedQuery>(
            o => o.SettingsCheck.Mode = AthenaStartupCheckMode.Fail,
            executionTimeout: s_threeMinutes,
            configureSchema: b => b.AddAthenaSettingsCheck().Services.AddLogging(l => l.AddProvider(logs)));

        Assert.Empty(logs.Warnings);
    }

    [Fact]
    public async Task The_check_can_be_switched_off()
    {
        var logs = new LogCapture();

        await CreateAsync<PagedQuery>(
            o => o.SettingsCheck.Mode = AthenaStartupCheckMode.Off,
            configureSchema: b => b.AddAthenaSettingsCheck().Services.AddLogging(l => l.AddProvider(logs)));

        Assert.Empty(logs.Warnings);
    }

    [Fact]
    public async Task Without_AddAthenaSettingsCheck_nothing_is_checked()
    {
        var logs = new LogCapture();

        await CreateAsync<PagedQuery>(
            o => o.SettingsCheck.Mode = AthenaStartupCheckMode.Fail,
            configureSchema: b => b.Services.AddLogging(l => l.AddProvider(logs)));

        Assert.Empty(logs.Warnings);
    }

    // ---- support

    private async Task<IRequestExecutor> CreateAsync<TQuery>(
        Action<AthenaOptions>? configure = null,
        TimeSpan? executionTimeout = null,
        Action<IRequestExecutorBuilder>? configureSchema = null)
        where TQuery : class
        => await TestGateway.CreateExecutorAsync<TQuery>(
            _runner,
            configure,
            builder =>
            {
                builder.ModifyRequestOptions(o => o.ExecutionTimeout = executionTimeout ?? TimeSpan.FromSeconds(30));
                builder.ModifyCostOptions(o => o.EnforceCostLimits = false);
                configureSchema?.Invoke(builder);
            });

    private async Task<IReadOnlyList<string>> CheckAsync<TQuery>(
        Action<AthenaOptions>? configure = null,
        TimeSpan? executionTimeout = null,
        Action<IRequestExecutorBuilder>? configureSchema = null)
        where TQuery : class
    {
        var executor = await CreateAsync<TQuery>(configure, executionTimeout, configureSchema);
        var services = executor.Schema.Services.GetRequiredService<IRootServiceProviderAccessor>().ServiceProvider;

        return new AthenaSettingsChecker(services.GetRequiredService<IOptions<AthenaOptions>>()).Check(executor.Schema);
    }

    private sealed class LogCapture : ILoggerProvider
    {
        private readonly List<(string Category, LogLevel Level, string Message)> _entries = [];

        public IEnumerable<string> Warnings
        {
            get
            {
                lock (_entries)
                {
                    return _entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToArray();
                }
            }
        }

        public IEnumerable<string> Categories
        {
            get
            {
                lock (_entries)
                {
                    return _entries.Select(e => e.Category).Distinct().ToArray();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(LogCapture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!category.StartsWith("HotChocolate.Data.Athena", StringComparison.Ordinal))
                {
                    return;
                }

                lock (owner._entries)
                {
                    owner._entries.Add((category, logLevel, formatter(state, exception)));
                }
            }
        }
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }

    [AthenaSettings(TotalTimeoutSeconds = 900)]
    public class SlowEvent
    {
        public string Id { get; set; } = string.Empty;
    }

    public class PagedQuery
    {
        [UsePaging]
        public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, cancellationToken);

        [UseOffsetPaging]
        public Task<CollectionSegment<Event>> GetEventsPage(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, cancellationToken);

        public string Name => "paged";
    }

    public class BigConnectionQuery
    {
        [UsePaging(MaxPageSize = 5000)]
        public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, cancellationToken);
    }

    public class DefaultPageQuery
    {
        [UsePaging(DefaultPageSize = 20)]
        public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, cancellationToken);
    }

    public class BigOffsetQuery
    {
        [UseOffsetPaging(MaxPageSize = 5000)]
        public Task<CollectionSegment<Event>> GetPage(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, cancellationToken);
    }

    public class TimeoutQuery
    {
        [AthenaSettings(QueryTimeoutSeconds = 600)]
        public IExecutable<Event> GetSlowEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        public IExecutable<SlowEvent> GetOtherEvents(IResolverContext context) => context.AthenaQuery<SlowEvent>("slow_events");
    }

    public class TwoSlowQuery
    {
        public IExecutable<SlowEvent> GetFirst(IResolverContext context) => context.AthenaQuery<SlowEvent>("slow_events");

        public Task<IExecutable<SlowEvent>> GetSecond(IResolverContext context)
            => Task.FromResult<IExecutable<SlowEvent>>(context.AthenaQuery<SlowEvent>("slow_events"));
    }
}

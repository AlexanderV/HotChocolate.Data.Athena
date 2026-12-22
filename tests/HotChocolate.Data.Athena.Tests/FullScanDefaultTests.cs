using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// MIX-12: the consent of the client to a full scan (GQL-26) leaves out the default conditions on partition columns (GQL-13).
public class FullScanDefaultTests
{
    public class Event
    {
        public int Id { get; set; }

        [AthenaPartition]
        public DateOnly Day { get; set; }

        public string? Region { get; set; }

        public string? Kind { get; set; }

        [AthenaRelation("tags", nameof(Id), nameof(Tag.EventId))]
        [UseAthenaArguments(AthenaArguments.FullScan)]
        public List<Tag> Tags { get; set; } = [];
    }

    public class Tag
    {
        public int EventId { get; set; }

        public string? Name { get; set; }

        [AthenaPartition]
        public DateOnly Day { get; set; }
    }

    private static readonly DateOnly s_from = new(2024, 3, 1);

    private const string Default = "\"day\" >= DATE '2024-03-01'";

    public class Query
    {
        [UseFiltering]
        [UseAthenaArguments(AthenaArguments.FullScan)]
        public IExecutable<Event> GetEvents(IResolverContext context)
            => context.AthenaQuery<Event>("events").WhereByDefault(e => e.Day >= s_from);

        [UseFiltering]
        [UseAthenaArguments(AthenaArguments.FullScan)]
        public IExecutable<Event> GetPlain(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UseFiltering]
        [UseAthenaArguments(AthenaArguments.FullScan)]
        [AthenaSettings(AllowFullScan = false)]
        public IExecutable<Event> GetForbidden(IResolverContext context)
            => context.AthenaQuery<Event>("events").WhereByDefault(e => e.Day >= s_from);

        // The server itself reads without the check here: that is not the consent of a client.
        [UseFiltering]
        [UseAthenaArguments(AthenaArguments.FullScan)]
        public IExecutable<Event> GetOpen(IResolverContext context)
            => context.AthenaQuery<Event>("events").AllowFullScan().WhereByDefault(e => e.Day >= s_from);

        [UseFiltering]
        [UseAthenaArguments(AthenaArguments.FullScan)]
        public IExecutable<Event> GetTogether(IResolverContext context)
            => context.AthenaQuery<Event>("events").WhereByDefault(e => e.Day >= s_from && e.Region == "eu");

        [UsePaging(IncludeTotalCount = true)]
        [UseFiltering]
        [UseAthenaArguments(AthenaArguments.FullScan)]
        public Task<Connection<Event>> GetPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, cancellationToken);

        [UseAthenaAggregation<Event>(FullScan = true)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetStats(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(cancellationToken);

        [UseAthenaAggregation<Event>(FullScan = true)]
        public async Task<IReadOnlyList<AthenaAggregateRow>> GetRecentStats(IResolverContext context, CancellationToken cancellationToken)
            => await context.AthenaAggregation<Event>("events").WhereByDefault(e => e.Day >= s_from).ExecuteAsync(cancellationToken);
    }

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
            ? new AthenaResultSet(["_col0"], [["2"]])
            : sql.Contains("FROM \"tags\"", StringComparison.Ordinal)
                ? new AthenaResultSet(["name", "eventid"], [["a", "1"]])
                : new AthenaResultSet(["id"], [["1"], ["2"]])
    };

    private Task<IRequestExecutor> CreateAsync(Action<IServiceCollection>? services = null, Action<AthenaOptions>? configure = null)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner).AddAthenaGateway(configure);
        services?.Invoke(collection);

        return TestGateway.BuildAsync(collection
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));
    }

    private async Task<string> RunAsync(string query, Action<IServiceCollection>? services = null, Action<AthenaOptions>? configure = null)
        => (await (await CreateAsync(services, configure)).ExecuteAsync(query)).ToJson();

    private static void LastDays(IServiceCollection services)
        => services.AddAthenaDefaultFilter<Event>(_ => e => e.Day >= s_from);

    [Fact]
    public async Task The_consent_leaves_out_the_default_of_the_resolver_on_a_partition_column()
    {
        var without = await RunAsync("{ events { id } }");
        var with = await RunAsync("{ events(fullScan: true) { id } }");

        Assert.DoesNotContain("errors", without, StringComparison.Ordinal);
        Assert.DoesNotContain("errors", with, StringComparison.Ordinal);
        Assert.Equal(
            [$"SELECT \"id\" FROM \"events\" WHERE {Default} LIMIT 100", "SELECT \"id\" FROM \"events\" LIMIT 100"],
            _runner.Statements);
    }

    [Fact]
    public async Task The_consent_leaves_out_a_registered_default_on_a_partition_column_and_keeps_the_others()
    {
        await RunAsync("{ plain(fullScan: true) { id } }", s =>
        {
            LastDays(s);
            s.AddAthenaDefaultFilter<Event>(_ => e => e.Region == "eu");
            s.AddAthenaDefaultFilter<Event>(_ => e => e.Kind != "test");
        });

        Assert.Equal("SELECT \"id\" FROM \"events\" WHERE \"region\" = 'eu' AND \"kind\" <> 'test' LIMIT 100", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_default_that_reads_a_partition_column_among_others_is_left_out_as_a_whole()
    {
        await RunAsync("{ together(fullScan: true) { id } }");

        Assert.Equal("SELECT \"id\" FROM \"events\" LIMIT 100", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task Without_the_consent_the_default_stays_and_so_does_the_condition_of_the_client()
    {
        await RunAsync("{ events(fullScan: false, where: { kind: { eq: \"x\" } }) { id } }");
        await RunAsync("{ events(fullScan: true, where: { kind: { eq: \"x\" } }) { id } }");

        Assert.Equal(
            [$"SELECT \"id\" FROM \"events\" WHERE \"kind\" = 'x' AND {Default} LIMIT 100", "SELECT \"id\" FROM \"events\" WHERE \"kind\" = 'x' LIMIT 100"],
            _runner.Statements);
    }

    [Fact]
    public async Task A_condition_of_the_client_on_the_partition_column_is_what_is_read_under_the_consent()
    {
        await RunAsync("{ events(fullScan: true, where: { day: { eq: \"2020-01-01\" } }) { id } }");

        Assert.Equal("SELECT \"id\" FROM \"events\" WHERE \"day\" = DATE '2020-01-01' LIMIT 100", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task What_the_server_reads_without_the_check_is_no_consent_and_keeps_its_default()
    {
        await RunAsync("{ open { id } }");

        Assert.Equal($"SELECT \"id\" FROM \"events\" WHERE {Default} LIMIT 100", Assert.Single(_runner.Statements));
    }

    [Fact]
    public async Task A_consent_the_server_forbids_is_refused_and_nothing_is_read()
    {
        var json = await RunAsync("{ forbidden(fullScan: true) { id } }");

        Assert.Contains(AthenaErrorCodes.ArgumentNotAllowed, json, StringComparison.Ordinal);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_default_of_an_aggregation_goes_the_same_way()
    {
        await RunAsync("{ stats(fullScan: true) { count } }", LastDays);
        await RunAsync("{ recentStats(fullScan: true) { count } }");
        await RunAsync("{ recentStats { count } }");

        Assert.DoesNotContain("\"day\"", _runner.Statements[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\"day\"", _runner.Statements[1], StringComparison.Ordinal);
        Assert.Contains($"WHERE {Default}", _runner.Statements[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_count_of_a_page_and_its_rows_both_leave_it_out()
    {
        await RunAsync("{ pages(first: 1, fullScan: true) { totalCount nodes { id } } }", LastDays);

        Assert.All(_runner.Statements, sql => Assert.DoesNotContain("\"day\"", sql, StringComparison.Ordinal));
        Assert.Equal(2, _runner.Statements.Count);
    }

    [Fact]
    public async Task A_cursor_of_a_page_read_with_the_default_is_not_taken_by_a_page_read_without_it()
    {
        var executor = await CreateAsync(LastDays, o => o.CursorSigningKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var first = (await executor.ExecuteAsync("{ pages(first: 1) { pageInfo { endCursor } } }")).ToJson();

        using var document = System.Text.Json.JsonDocument.Parse(first);
        var cursor = document.RootElement.GetProperty("data").GetProperty("pages").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        var second = (await executor.ExecuteAsync($$"""{ pages(first: 1, after: "{{cursor}}", fullScan: true) { nodes { id } } }""")).ToJson();

        Assert.Contains(AthenaErrorCodes.InvalidCursor, second, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_consent_of_the_parent_does_not_reach_the_default_of_a_relation()
    {
        await RunAsync(
            "{ plain(fullScan: true) { tags { name } } }",
            s =>
            {
                s.AddAthenaDefaultFilter<Tag>(_ => t => t.Day >= s_from);
            });

        Assert.Contains(_runner.Statements, sql => sql.Contains("FROM \"tags\"", StringComparison.Ordinal) && sql.Contains(Default, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_consent_of_the_relation_itself_leaves_its_default_out()
    {
        await RunAsync(
            "{ plain(fullScan: true) { tags(fullScan: true) { name } } }",
            s => s.AddAthenaDefaultFilter<Tag>(_ => t => t.Day >= s_from));

        Assert.Contains(_runner.Statements, sql => sql.Contains("FROM \"tags\"", StringComparison.Ordinal) && !sql.Contains("\"day\"", StringComparison.Ordinal));
    }
}

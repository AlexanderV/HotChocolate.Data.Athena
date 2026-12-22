using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-20: one field over the rows of several tables of one entity, UNION ALL.
public class UnionTests
{
    private const string Both =
        """(SELECT "id", "station", "value" FROM "readings_2023" UNION ALL SELECT "id", "station", "value" FROM "readings_2024")""";

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
            ? new AthenaResultSet(["_col0"], [["3"]])
            : new AthenaResultSet(["id", "station", "value"], [["r-1", "north", "1.5"], ["r-2", "south", "2.5"]])
    };

    [Fact]
    public async Task The_columns_of_every_table_are_one_source_and_the_client_works_on_top_of_it()
    {
        var json = await ExecuteAsync("""{ readings(where: { station: { eq: "north" } }, order: [{ value: DESC }], take: 10) { id station value } }""");

        Assert.Equal(
            $"""SELECT "id", "station", "value" FROM {Both} WHERE "station" = 'north' ORDER BY "value" DESC LIMIT 10""",
            _runner.Sql);
        Assert.Contains("\"r-1\"", json);
    }

    [Fact]
    public async Task Only_the_selected_columns_come_out_and_every_branch_names_all_the_columns_of_the_entity()
    {
        await ExecuteAsync("{ readings { id } }");

        Assert.Equal($"""SELECT "id" FROM {Both} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_count_counts_the_rows_of_all_the_tables()
    {
        var json = await ExecuteAsync("{ readingPages(skip: 0, take: 1) { totalCount items { id } } }");

        Assert.Contains("\"totalCount\": 3", json);
        Assert.Equal($"SELECT count(*) FROM {Both}", _runner.Statements.Single(sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Pages_with_a_cursor_go_on_over_the_union()
    {
        var executor = await CreateExecutorAsync(o => o.CursorSigningKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var first = (await executor.ExecuteAsync("{ readingConnection(first: 1) { nodes { id } pageInfo { endCursor } } }")).ToJson();

        using var document = System.Text.Json.JsonDocument.Parse(first);
        var cursor = document.RootElement.GetProperty("data").GetProperty("readingConnection").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        var second = (await executor.ExecuteAsync($$"""{ readingConnection(first: 1, after: "{{cursor}}") { nodes { id } } }""")).ToJson();

        Assert.DoesNotContain("errors", second, StringComparison.Ordinal);
        Assert.Equal($"""SELECT "id" FROM {Both} WHERE ("id" > 'r-1') ORDER BY "id" ASC LIMIT 2""", _runner.Statements[^1]);
    }

    [Fact]
    public async Task An_argument_of_the_client_can_narrow_the_tables_the_server_names()
    {
        await ExecuteAsync("{ readings(years: [2024]) { id } }");

        // One table is the table.
        Assert.Equal("""SELECT "id" FROM "readings_2024" LIMIT 100""", _runner.Sql);

        await ExecuteAsync("{ readings(years: [2022, 2023, 2024]) { id } }");

        Assert.Contains("""FROM "readings_2022" UNION ALL SELECT "id", "station", "value" FROM "readings_2023" UNION ALL""", _runner.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_partitions_of_the_entity_are_checked_over_the_union()
    {
        var json = await ExecuteAsync("{ dated { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json, StringComparison.Ordinal);
        Assert.Empty(_runner.Statements);

        await ExecuteAsync("""{ dated(where: { day: { eq: "2024-01-15" } }) { id } }""");

        Assert.Equal(
            """SELECT "id" FROM (SELECT "id", "day" FROM "dated_a" UNION ALL SELECT "id", "day" FROM "dated_b") WHERE "day" = '2024-01-15' LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_row_filters_of_the_entity_apply_over_the_union()
    {
        await ExecuteAsync(
            "{ readings { id } }",
            configureServices: services => services.AddAthenaRowFilter<Reading>((filter, _) => filter.Where(r => r.Station, "north")));

        Assert.Equal($"""SELECT "id" FROM {Both} WHERE "station" = 'north' LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_column_the_user_may_not_read_is_left_out_of_the_answer_and_a_masked_one_is_masked_over_the_union()
    {
        var forbidden = await ExecuteAsync("{ readings { id station } }", configureServices: s => s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Reading.Station))), expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, forbidden, StringComparison.Ordinal);
        Assert.Empty(_runner.Statements);

        await ExecuteAsync("{ readings { id station } }", configureServices: s => s.AddSingleton<IAthenaColumnMasker, StationMasker>());

        Assert.Equal($"""SELECT "id", lower(to_hex(sha256(to_utf8("station")))) AS "station" FROM {Both} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_table_that_is_named_twice_or_not_at_all_is_refused_as_is_a_computed_column()
    {
        var executor = await CreateExecutorAsync();

        foreach (var (field, reason) in new[]
        {
            ("twice", "named twice"),
            ("none", "at least one table"),
            ("computed", "is computed, not a column of the tables"),
            ("unnested", "unnests an array")
        })
        {
            var result = (await executor.ExecuteAsync($"{{ {field} {{ id }} }}")).ExpectOperationResult();

            Assert.Contains(reason, result.Errors![0].Exception!.Message, StringComparison.Ordinal);
        }

        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Time_travel_and_sampling_need_a_table()
    {
        var executor = await CreateExecutorAsync();
        var result = (await executor.ExecuteAsync("{ travelling { id } }")).ExpectOperationResult();

        Assert.Contains("the rows come from a query of the server", result.Errors![0].Exception!.Message, StringComparison.Ordinal);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_statement_is_checked_like_any_other_and_the_tables_of_the_union_are_the_tables_of_the_query()
    {
        // Only the tables of the query may be read: here they are the tables of the union.
        await ExecuteAsync("{ readings { id } }", o => o.SqlSources.RestrictTables = true);

        Assert.Equal($"""SELECT "id" FROM {Both} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_factory_makes_the_same_query_without_a_resolver()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .BuildServiceProvider();

        var rows = await services.GetRequiredService<IAthenaQueryFactory>()
            .Union<Reading>(["readings_2023", "readings_2024"])
            .Where(r => r.Value > 1)
            .ToListAsync();

        Assert.Equal(2, rows.Count);
        Assert.Contains($"""FROM {Both} WHERE "value" > 1""", _runner.Sql, StringComparison.Ordinal);
    }

    // ---- support

    private Task<IRequestExecutor> CreateExecutorAsync(Action<AthenaOptions>? configure = null, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        return TestGateway.BuildAsync(services
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddAthenaSorting());
    }

    private async Task<string> ExecuteAsync(
        string query,
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null,
        bool expectErrors = false)
    {
        var json = (await (await CreateExecutorAsync(configure, configureServices)).ExecuteAsync(query)).ToJson();

        if (!expectErrors)
        {
            Assert.False(json.Contains("\"errors\"", StringComparison.Ordinal), json);
        }

        return json;
    }

    private sealed class Forbid(string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo info, AthenaColumnUsage used) => info.Name != property;
    }

    private sealed class StationMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, System.Reflection.PropertyInfo property)
            => property.Name == nameof(Reading.Station) ? AthenaColumnMask.Sha256() : null;
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Reading> GetReadings(IResolverContext context, int? take, List<int>? years)
            => context.AthenaUnion<Reading>([.. (years ?? [2023, 2024]).Select(year => (AthenaTable)$"readings_{year}")]).Take(take);

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Reading>> GetReadingPages(IResolverContext context, CancellationToken ct)
            => context.AthenaUnion<Reading>("readings_2023", "readings_2024").ToCollectionSegmentAsync(context, ct);

        [UsePaging]
        public Task<Connection<Reading>> GetReadingConnection(IResolverContext context, CancellationToken ct)
            => context.AthenaUnion<Reading>("readings_2023", "readings_2024").ToConnectionAsync(context, ct);

        [UseFiltering]
        public IExecutable<Dated> GetDated(IResolverContext context) => context.AthenaUnion<Dated>("dated_a", "dated_b");

        public IExecutable<Reading> GetTwice(IResolverContext context) => context.AthenaUnion<Reading>("readings_2023", "READINGS_2023");

        public IExecutable<Reading> GetTravelling(IResolverContext context)
            => context.AthenaUnion<Reading>("readings_2023", "readings_2024").AsOf(DateTimeOffset.UtcNow);

        public IExecutable<Reading> GetNone(IResolverContext context) => context.AthenaUnion<Reading>([]);

        public IExecutable<Shouting> GetComputed(IResolverContext context) => context.AthenaUnion<Shouting>("a", "b");

        public IExecutable<Tagged> GetUnnested(IResolverContext context) => context.AthenaUnion<Tagged>("a", "b");
    }

    public class Reading
    {
        public string Id { get; set; } = string.Empty;

        public string? Station { get; set; }

        public decimal Value { get; set; }
    }

    public class Dated
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Required = true)]
        public string? Day { get; set; }
    }

    public class Tagged
    {
        public string Id { get; set; } = string.Empty;

        public List<string> Tags { get; set; } = [];

        [AthenaUnnest("tags")]
        public string? Tag { get; set; }
    }

    public class Shouting
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("upper(id)")]
        public string? Upper { get; set; }
    }
}

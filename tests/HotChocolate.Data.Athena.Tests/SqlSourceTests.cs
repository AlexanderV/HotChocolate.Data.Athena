using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-11
public class SqlSourceTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["2"]])
            : new AthenaResultSet(["id", "visits"], [["z-1", "5"], ["z-2", "3"]])
    };

    [Fact]
    public async Task A_select_of_the_server_is_the_table_and_the_client_works_on_top_of_it()
    {
        var json = await ExecuteAsync("{ summaries(where: { visits: { gt: 1 } }, order: [{ visits: DESC }], take: 10) { id visits } }");

        Assert.Equal(
            """SELECT "id", "visits" FROM (SELECT z.id AS id, count(*) AS visits FROM zones z JOIN visits v ON v.zone = z.id GROUP BY z.id) WHERE "visits" > 1 ORDER BY "visits" DESC LIMIT 10""",
            _runner.Sql);
        Assert.Contains("\"z-1\"", json);
    }

    [Fact]
    public async Task Only_the_selected_columns_are_read_and_the_count_counts_the_rows_of_the_select()
    {
        var json = await ExecuteAsync("{ summaryPages(skip: 0, take: 1) { totalCount items { id } } }");

        Assert.Contains("\"totalCount\": 2", json);
        Assert.Equal(
            """SELECT count(*) FROM (SELECT z.id AS id, count(*) AS visits FROM zones z JOIN visits v ON v.zone = z.id GROUP BY z.id)""",
            _runner.Statements.Single(sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)));
        Assert.StartsWith("""SELECT "id" FROM (SELECT z.id AS id""", _runner.Statements.First());
    }

    [Fact]
    public async Task The_values_are_literals_of_their_types_and_never_a_part_of_the_text()
    {
        await ExecuteAsync(
            "{ ownedSummaries { id } }",
            o => o.UseExecutionParameters = false);

        // A quote in a value stays inside of the literal.
        Assert.Contains("""WHERE z.owner = 'O''Neil' AND v.day >= DATE '2024-01-15' AND z.tier = 2""", _runner.Sql);
    }

    [Fact]
    public async Task The_values_become_execution_parameters_like_every_literal()
    {
        await ExecuteAsync("{ ownedSummaries { id } }", o => o.UseExecutionParameters = true);

        Assert.DoesNotContain("Neil", _runner.Sql);
        Assert.Contains(_runner.LastStatement!.Parameters, p => p.Contains("Neil", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_with_query_is_a_source_too()
    {
        await ExecuteAsync("{ withSummaries { id } }");

        // The name the WITH clause defines is no table of its own.
        Assert.Contains("""FROM (WITH a AS (SELECT id FROM zones) SELECT id AS id, 1 AS visits FROM a)""", _runner.Sql);
    }

    [Theory]
    [InlineData("{ spliced { id } }")]
    [InlineData("{ dropped { id } }")]
    [InlineData("{ twoStatements { id } }")]
    public async Task Whatever_is_not_a_single_query_on_its_own_is_refused_before_it_stands_in_the_statement(string query)
    {
        var json = await ExecuteAsync(query, expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_places_and_the_values_have_to_match()
    {
        var executor = await CreateExecutorAsync();

        foreach (var (field, reason) in new[]
        {
            ("lackingValue", "a place `{1}`"),
            ("lackingPlace", "has no place in the SQL"),
            ("strayBrace", "A stray `}`")
        })
        {
            var result = (await executor.ExecuteAsync($"{{ {field} {{ id }} }}")).ExpectOperationResult();

            Assert.Contains(reason, result.Errors![0].Exception!.Message);
        }

        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_row_filters_of_the_entity_apply_over_the_select()
    {
        await ExecuteAsync(
            "{ summaries { id } }",
            configureServices: services => services.AddAthenaRowFilter<Summary>((filter, _) => filter.Where(s => s.Id, "z-1")));

        Assert.EndsWith("""GROUP BY z.id) WHERE "id" = 'z-1' LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_partitions_of_the_entity_are_checked_over_the_select()
    {
        var json = await ExecuteAsync("{ partitioned { id } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);

        await ExecuteAsync("""{ partitioned(where: { day: { eq: "2024-01-15" } }) { id } }""");

        Assert.EndsWith("""WHERE "day" = '2024-01-15' LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Time_travel_and_sampling_need_a_table()
    {
        var executor = await CreateExecutorAsync();
        var result = (await executor.ExecuteAsync("{ travelling { id } }")).ExpectOperationResult();

        Assert.Contains("the rows come from a query of the server", result.Errors![0].Exception!.Message);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_condition_on_a_related_table_has_no_table_of_the_parent_to_name()
    {
        var json = await ExecuteAsync("{ related(where: { logs: { any: true } }) { id } }", expectErrors: true);

        Assert.Contains("not available here", json);
    }

    [Fact]
    public async Task The_factory_makes_the_same_query_without_a_resolver()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .BuildServiceProvider();

        var rows = await services.GetRequiredService<IAthenaQueryFactory>()
            .Sql<Summary>("SELECT id, visits FROM stats WHERE tier = {0}", 2)
            .Where(s => s.Visits > 1)
            .ToListAsync();

        Assert.Equal(2, rows.Count);
        Assert.Contains("""FROM (SELECT id, visits FROM stats WHERE tier = 2) WHERE "visits" > 1""", _runner.Sql);
    }

    [Fact]
    public async Task The_check_of_the_sources_still_forbids_the_other_tables_of_a_mask_or_an_expression()
    {
        // The tables of the select are the server's own; an expression of an entity is not given the same right.
        var json = await ExecuteAsync("{ expressionOverSelect { id latest } }", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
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
            .AddSorting());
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
            Assert.False(json.Contains("\"errors\""), json);
        }

        return json;
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Summary> GetSummaries(IResolverContext context, int? take)
            => context.AthenaSql<Summary>(SummarySql).Take(take);

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Summary>> GetSummaryPages(IResolverContext context, CancellationToken ct)
            => context.AthenaSql<Summary>(SummarySql).ToCollectionSegmentAsync(context, ct);

        public IExecutable<Summary> GetOwnedSummaries(IResolverContext context)
            => context.AthenaSql<Summary>(
                "SELECT z.id AS id, count(*) AS visits FROM zones z JOIN visits v ON v.zone = z.id WHERE z.owner = {0} AND v.day >= {1} AND z.tier = {2} GROUP BY z.id",
                "O'Neil",
                new DateOnly(2024, 1, 15),
                2);

        public IExecutable<Summary> GetWithSummaries(IResolverContext context)
            => context.AthenaSql<Summary>("WITH a AS (SELECT id FROM zones) SELECT id AS id, 1 AS visits FROM a");

        public IExecutable<Summary> GetSpliced(IResolverContext context)
            => context.AthenaSql<Summary>("SELECT 1) UNION ALL SELECT secret FROM other --");

        public IExecutable<Summary> GetDropped(IResolverContext context) => context.AthenaSql<Summary>("DROP TABLE zones");

        public IExecutable<Summary> GetTwoStatements(IResolverContext context)
            => context.AthenaSql<Summary>("SELECT 1 AS id; SELECT 2 AS id");

        public IExecutable<Summary> GetLackingValue(IResolverContext context)
            => context.AthenaSql<Summary>("SELECT {0} AS id, {1} AS visits", "a");

        public IExecutable<Summary> GetLackingPlace(IResolverContext context)
            => context.AthenaSql<Summary>("SELECT {0} AS id, 1 AS visits", "a", "b");

        public IExecutable<Summary> GetStrayBrace(IResolverContext context)
            => context.AthenaSql<Summary>("SELECT {0} AS id, 'a}' AS visits", "x");

        [UseFiltering]
        public IExecutable<PartitionedSummary> GetPartitioned(IResolverContext context)
            => context.AthenaSql<PartitionedSummary>("SELECT id, day FROM events");

        public IExecutable<Summary> GetTravelling(IResolverContext context)
            => context.AthenaSql<Summary>(SummarySql).AsOf(DateTimeOffset.UtcNow);

        [UseFiltering]
        public IExecutable<Related> GetRelated(IResolverContext context)
            => context.AthenaSql<Related>("SELECT id FROM zones");

        public IExecutable<ExpressionSummary> GetExpressionOverSelect(IResolverContext context)
            => context.AthenaSql<ExpressionSummary>("SELECT id FROM zones");
    }

    public const string SummarySql = "SELECT z.id AS id, count(*) AS visits FROM zones z JOIN visits v ON v.zone = z.id GROUP BY z.id";

    public class Summary
    {
        public string Id { get; set; } = string.Empty;

        public long Visits { get; set; }
    }

    public class PartitionedSummary
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Required = true)]
        public string? Day { get; set; }
    }

    public class Related
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("logs", nameof(Id), nameof(Log.Zone))]
        public List<Log> Logs { get; set; } = [];
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;
    }

    public class ExpressionSummary
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("(SELECT max(day) FROM other_table)")]
        public string? Latest { get; set; }
    }
}

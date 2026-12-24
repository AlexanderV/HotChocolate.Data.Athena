using System.Reflection;
using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// SEC-11
public class SqlSourceCheckTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["1"]])
            : new AthenaResultSet(["id"], [["i-1"]])
    };

    // ---- tables

    [Fact]
    public async Task A_subquery_to_another_table_is_refused()
    {
        var json = await ExecuteAsync("{ items { id foreign } }");

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
        Assert.Contains("it reads the table `other_db.species`", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_rest_of_the_entity_can_still_be_read()
    {
        var json = await ExecuteAsync("{ items { id upper } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id", upper("id") AS "upper" FROM "zoo_db"."items" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_subquery_to_the_table_of_the_query_is_allowed()
    {
        var json = await ExecuteAsync("{ items { id total } }");

        Assert.DoesNotContain("errors", json);
        Assert.Contains("""(SELECT count(*) FROM "zoo_db"."items") AS "total" """.TrimEnd(), _runner.Sql);
    }

    [Theory]
    [InlineData("other_db.species")]
    [InlineData("\"other_db\".\"species\"")]
    [InlineData("OTHER_DB.Species")]
    public async Task The_server_can_allow_another_table(string name)
    {
        var json = await ExecuteAsync("{ items { id foreign } }", o => o.SqlSources.AllowedTables.Add(name));

        Assert.DoesNotContain("errors", json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task A_table_of_the_same_name_in_another_database_is_another_table()
    {
        var json = await ExecuteAsync("{ items { id foreign } }", o => o.SqlSources.AllowedTables.Add("species"));

        Assert.Contains("it reads the table `other_db.species`", json);
    }

    [Fact]
    public async Task The_check_of_tables_can_be_switched_off()
    {
        var json = await ExecuteAsync("{ items { id foreign } }", o => o.SqlSources.RestrictTables = false);

        Assert.DoesNotContain("errors", json);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task Counts_and_distinct_pages_read_their_own_table_only()
    {
        var json = await ExecuteAsync("{ pages(take: 1) { items { id } totalCount } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal(2, _runner.Statements.Count);
    }

    [Fact]
    public async Task A_filter_cannot_bring_another_table_along()
    {
        var json = await ExecuteAsync("""{ items(where: { foreign: { eq: "x" } }) { id } }""");

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_mask_cannot_bring_another_table_along()
    {
        var json = await ExecuteAsync(
            "{ items { id } }",
            configureServices: services => services.AddAthenaColumnMask<Item, string>(
                i => i.Id,
                AthenaColumnMask.Sql("(SELECT max(secret) FROM vault.keys WHERE k = {0})")));

        Assert.Contains("it reads the table `vault.keys`", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_table_function_is_not_a_table_of_the_query()
    {
        var json = await ExecuteAsync("{ items { id generated } }");

        Assert.Contains("it reads from the table function `sequence`", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public void The_printed_statement_is_checked_too()
    {
        var query = new AthenaPrestoExecutable<Item>(
            _runner,
            new AthenaOptions(),
            Sql.AthenaQueryDefinition.Create("zoo_db.items", Metadata.AthenaEntityMap.For<Item>()));

        var exception = Assert.ThrowsAny<GraphQLException>(query.Print);

        Assert.Equal(AthenaErrorCodes.InvalidSql, exception.Errors[0].Code);
    }

    // ---- functions

    [Fact]
    public async Task Any_function_is_allowed_by_default()
    {
        Assert.DoesNotContain("errors", await ExecuteAsync("{ items { id upper who } }"));
    }

    [Fact]
    public async Task A_function_can_be_forbidden()
    {
        var json = await ExecuteAsync("{ items { id upper } }", o => o.SqlSources.DeniedFunctions.Add("UPPER"));

        Assert.Contains(AthenaErrorCodes.InvalidSql, json);
        Assert.Contains("it calls the function `upper`, which DeniedFunctions forbids", json);
        Assert.Empty(_runner.Statements);

        // A special form counts by its keyword.
        json = await ExecuteAsync("{ items { id who } }", o => o.SqlSources.DeniedFunctions.Add("current_user"));

        Assert.Contains("it calls the function `current_user`", json);
    }

    [Fact]
    public async Task With_a_list_of_functions_nothing_else_may_be_called()
    {
        var json = await ExecuteAsync("{ items { id upper } }", o => o.SqlSources.AllowedFunctions = []);

        Assert.Contains("it calls the function `upper`, which is not one of AllowedFunctions", json);
        Assert.Empty(_runner.Statements);

        json = await ExecuteAsync("{ items { id upper } }", o => o.SqlSources.AllowedFunctions = ["Upper"]);

        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task What_the_library_writes_itself_is_always_allowed()
    {
        var json = await ExecuteAsync(
            """
            {
              items(where: { id: { contains: "x" }, tags: { some: { eq: "a" } }, ratio: { isNan: false } }, order: [{ id: ASC }]) { id tags day }
              itemsAggregate(groupBy: [ID]) { keys { id } count max { ratio } }
            }
            """,
            o => o.SqlSources.AllowedFunctions = [],
            services => services.AddAthenaColumnMask<Item, DateOnly?>(i => i.Day, AthenaColumnMask.Null));

        Assert.DoesNotContain("errors", json);
        Assert.Equal(2, _runner.Statements.Count);
    }

    // ---- reading the sources of a statement

    [Fact]
    public void The_sources_of_a_statement_can_be_read()
    {
        var sources = AthenaSqlSources.Read(
            """
            WITH recent AS (SELECT * FROM "Zoo_DB"."Logs" WHERE day > current_date)
            SELECT upper(r.species), CAST(count(*) AS varchar), (SELECT max(x) FROM lookup)
            FROM recent r JOIN awsdatacatalog.other."my.table" o ON o.id = r.id
            WHERE regexp_like(r.species, 'a') AND EXTRACT(year FROM r.day) = 2024
            GROUP BY 1
            """);

        Assert.Equal(["awsdatacatalog.other.my.table", "lookup", "zoo_db.logs"], sources.Tables.Order(StringComparer.Ordinal));
        Assert.Equal(
            ["cast", "count", "current_date", "extract", "max", "regexp_like", "upper"],
            sources.Functions.Order(StringComparer.Ordinal));
        Assert.Empty(sources.TableFunctions);
    }

    [Fact]
    public void The_settings_are_read_from_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Athena:SqlSources:RestrictTables"] = "false",
                ["Athena:SqlSources:AllowedTables:0"] = "zoo_db.species",
                ["Athena:SqlSources:AllowedFunctions:0"] = "upper",
                ["Athena:SqlSources:DeniedFunctions:0"] = "current_user"
            })
            .Build();

        using var services = new ServiceCollection()
            .Configure<AthenaOptions>(configuration.GetSection("Athena"))
            .BuildServiceProvider();

        var sources = services.GetRequiredService<IOptions<AthenaOptions>>().Value.SqlSources;

        Assert.False(sources.RestrictTables);
        Assert.Equal(["zoo_db.species"], sources.AllowedTables);
        Assert.Equal(["upper"], sources.AllowedFunctions);
        Assert.Equal(["current_user"], sources.DeniedFunctions);
    }

    private async Task<string> ExecuteAsync(
        string query,
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway(o =>
            {
                // The reason of a refusal is hidden from the client by default (SEC-14).
                o.IncludeErrorDetails = true;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Item> GetItems(IResolverContext context) => context.AthenaQuery<Item>("zoo_db.items");

        [UseOffsetPaging(IncludeTotalCount = true)]
        public Task<CollectionSegment<Item>> GetPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Item>("zoo_db.items").Distinct().ToCollectionSegmentAsync(context, ct);

        [UseAthenaAggregation<Item>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetItemsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Item>("zoo_db.items").ExecuteAsync(ct);
    }

    public class Item
    {
        public string Id { get; set; } = "";

        public List<string>? Tags { get; set; }

        public double? Ratio { get; set; }

        public DateOnly? Day { get; set; }

        [AthenaExpression("upper(\"id\")")]
        public string? Upper { get; set; }

        [AthenaExpression("current_user")]
        public string? Who { get; set; }

        [AthenaExpression("(SELECT count(*) FROM \"zoo_db\".\"items\")")]
        public long? Total { get; set; }

        [AthenaExpression("(SELECT max(\"name\") FROM \"other_db\".\"species\")")]
        public string? Foreign { get; set; }

        [AthenaExpression("(SELECT max(x) FROM TABLE(sequence(1, 3)) t(x))")]
        public long? Generated { get; set; }
    }
}

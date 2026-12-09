using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// HC-03: descriptor.UseAthena(...), AddAthenaDefaults() and the schema-first directive @athenaTable
public class AthenaDefaultsTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["3"]])
            : new AthenaResultSet(["id", "size"], [["a", "1"], ["b", "2"], ["c", "3"]])
    };

    // ---- descriptor.UseAthena<T>(): a field you resolve yourself

    [Fact]
    public async Task A_field_gets_the_arguments_the_filter_and_the_order()
    {
        var executor = await CreateAsync(
            b => b.AddQueryType(d => d
                .Name(OperationTypeNames.Query)
                .Field("logs")
                .Type<NonNullType<ListType<NonNullType<ObjectType<Log>>>>>()
                .UseAthena<Log>()
                .Resolve(async c => await c.AthenaQuery<Log>("db.logs").ToListAsync(c.RequestAborted))));

        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "logs"));

        var json = await ExecuteAsync(executor, "{ logs(where: { size: { gt: 1 } }, order: [{ size: DESC }], take: 2) { id } }");

        Assert.Contains("\"id\": \"a\"", json);
        Assert.Equal("SELECT \"id\" FROM \"db\".\"logs\" WHERE \"size\" > 1 ORDER BY \"size\" DESC LIMIT 2", _runner.Sql);
    }

    [Fact]
    public async Task The_options_choose_the_arguments()
    {
        var executor = await CreateAsync(
            b => b.AddQueryType(d => d
                .Name(OperationTypeNames.Query)
                .Field("logs")
                .Type<NonNullType<ListType<NonNullType<ObjectType<Log>>>>>()
                .UseAthena<Log>(o =>
                {
                    o.Arguments = AthenaArguments.Take;
                    o.Sorting = false;
                })
                .Resolve(async c => await c.AthenaQuery<Log>("db.logs").ToListAsync(c.RequestAborted))));

        Assert.Equal(["take", "where"], Arguments(executor, "logs"));
    }

    [Fact]
    public async Task A_field_with_a_table_needs_no_resolver()
    {
        var executor = await CreateAsync(
            b => b.AddQueryType(d => d.Name(OperationTypeNames.Query).Field("logs").UseAthena<Log>("db.logs")));

        Assert.Equal("[Log!]!", executor.Schema.QueryType.Fields["logs"].Type.ToString());
        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "logs"));

        var json = await ExecuteAsync(executor, "{ logs(where: { id: { eq: \"a\" } }) { id size } }");

        Assert.Contains("\"id\": \"a\"", json);
        Assert.Equal("SELECT \"id\", \"size\" FROM \"db\".\"logs\" WHERE \"id\" = 'a' LIMIT 100", _runner.Sql);
    }

    [Fact]
    public async Task A_field_with_a_table_can_be_a_page()
    {
        var executor = await CreateAsync(
            b => b.AddQueryType(d => d
                .Name(OperationTypeNames.Query)
                .Field("logsPage")
                .UseAthena<Log>("db.logs", o => o.Kind = AthenaFieldKind.Page)));

        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "logsPage"));

        var json = await ExecuteAsync(executor, "{ logsPage(take: 2) { items { id } totalCount pageInfo { hasNextPage } } }");

        Assert.Contains("\"totalCount\": 3", json);
        Assert.Contains("\"hasNextPage\": true", json);
    }

    [Fact]
    public async Task A_field_with_a_table_can_be_a_connection()
    {
        var executor = await CreateAsync(
            b => b.AddQueryType(d => d
                .Name(OperationTypeNames.Query)
                .Field("logsConnection")
                .UseAthena<Log>("db.logs", o =>
                {
                    o.Kind = AthenaFieldKind.Connection;
                    o.BackwardPaging = false;
                })));

        Assert.Equal(["after", "distinct", "first", "order", "where"], Arguments(executor, "logsConnection"));

        var json = await ExecuteAsync(executor, "{ logsConnection(first: 2) { nodes { id } } }");

        Assert.Contains("\"id\": \"a\"", json);
    }

    [Fact]
    public async Task A_page_you_resolve_yourself_gets_the_pair_of_the_paging_and_the_rest()
    {
        var executor = await CreateAsync(
            b => b.AddQueryType(d => d
                .Name(OperationTypeNames.Query)
                .Field("logsPage")
                .UseAthena<Log>(o => o.Kind = AthenaFieldKind.Page)
                .Resolve(async c => await c.AthenaQuery<Log>("db.logs").ToCollectionSegmentAsync(c, c.RequestAborted))));

        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "logsPage"));

        var json = await ExecuteAsync(executor, "{ logsPage(skip: 1, take: 1) { items { id } } }");

        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task The_fields_of_AddAthenaEntity_are_made_the_same_way()
    {
        var executor = await CreateAsync(b => b
            .AddQueryType(d => d.Name(OperationTypeNames.Query))
            .AddAthenaEntity<Log>("logs", "db.logs"));

        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "logs"));
    }

    // ---- AddAthenaDefaults(): fields that return an executable of an entity

    [Fact]
    public async Task A_field_that_returns_an_executable_of_an_entity_gets_the_defaults()
    {
        var executor = await CreateAsync(b => b.AddQueryType<TableQuery>().AddAthenaDefaults());

        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "tableLogs"));

        var json = await ExecuteAsync(executor, "{ tableLogs(where: { size: { gte: 2 } }, order: [{ size: ASC }], take: 5) { id } }");

        Assert.Contains("\"id\": \"b\"", json);
        Assert.Equal("SELECT \"id\" FROM \"db\".\"logs\" WHERE \"size\" >= 2 ORDER BY \"size\" ASC LIMIT 5", _runner.Sql);
    }

    [Fact]
    public async Task A_field_of_a_type_that_is_not_the_root_gets_the_defaults_too()
    {
        var executor = await CreateAsync(b => b.AddQueryType<TeamQuery>().AddAthenaDefaults());

        var team = executor.Schema.Types.GetType<ObjectType>("Team");

        Assert.Equal(["distinct", "order", "skip", "take", "where"], team.Fields["logs"].Arguments.Select(a => a.Name).Order());
    }

    [Fact]
    public async Task A_task_of_an_executable_counts_too()
    {
        var executor = await CreateAsync(b => b.AddQueryType<TableQuery>().AddAthenaDefaults());

        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "asyncLogs"));
        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "valueLogs"));
    }

    [Fact]
    public async Task A_field_without_an_entity_of_Athena_is_left_alone()
    {
        var executor = await CreateAsync(b => b.AddQueryType<PlainQuery>().AddAthenaDefaults());

        Assert.Empty(Arguments(executor, "foreign"));
        Assert.Empty(Arguments(executor, "sizes"));
    }

    [Fact]
    public async Task An_entity_can_be_declared_in_the_call()
    {
        var executor = await CreateAsync(b => b.AddQueryType<PlainQuery>().AddAthenaDefaults(o => o.Entity<Plain>()));

        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "foreign"));
        Assert.Empty(Arguments(executor, "sizes"));
    }

    [Fact]
    public async Task A_field_that_was_shaped_by_hand_is_left_alone()
    {
        var executor = await CreateAsync(b => b.AddQueryType<ShapedQuery>().AddAthenaDefaults());

        // The filter is the only thing the author asked for.
        Assert.Equal(["where"], Arguments(executor, "onlyFiltered"));
        Assert.Equal(["take"], Arguments(executor, "onlyTake"));
    }

    [Fact]
    public async Task A_field_of_UseAthena_is_left_as_it_was_made()
    {
        var executor = await CreateAsync(b => b
            .AddQueryType(d => d
                .Name(OperationTypeNames.Query)
                .Field("logs")
                .Type<NonNullType<ListType<NonNullType<ObjectType<Log>>>>>()
                .UseAthena<Log>(o =>
                {
                    o.Arguments = AthenaArguments.None;
                    o.Filtering = false;
                    o.Sorting = false;
                })
                .Resolve(async c => await c.AthenaQuery<Log>("db.logs").ToListAsync(c.RequestAborted)))
            .AddAthenaDefaults(o => o.Entity<Log>()));

        Assert.Empty(Arguments(executor, "logs"));
    }

    [Fact]
    public async Task A_field_with_other_arguments_still_gets_the_defaults()
    {
        var executor = await CreateAsync(b => b.AddQueryType<ArgumentsQuery>().AddAthenaDefaults());

        Assert.Equal(["distinct", "order", "region", "skip", "take", "where"], Arguments(executor, "regional"));

        await ExecuteAsync(executor, "{ regional(region: \"eu\", take: 1) { id } }");

        Assert.Equal("SELECT \"id\" FROM \"db\".\"logs\" WHERE \"id\" = 'eu' LIMIT 1", _runner.Sql);
    }

    [Fact]
    public async Task A_field_that_returns_a_page_is_left_alone()
    {
        var executor = await CreateAsync(b => b.AddQueryType<PagedQuery>().AddAthenaDefaults());

        Assert.DoesNotContain("skip", Arguments(executor, "logsConnection"));
        Assert.Contains("first", Arguments(executor, "logsConnection"));
    }

    [Fact]
    public async Task The_server_chooses_what_the_defaults_add()
    {
        var executor = await CreateAsync(b => b.AddQueryType<TableQuery>().AddAthenaDefaults(o =>
        {
            o.Arguments = AthenaArguments.Take;
            o.Sorting = false;
        }));

        Assert.Equal(["take", "where"], Arguments(executor, "tableLogs"));
    }

    [Fact]
    public async Task The_defaults_of_one_schema_do_not_reach_another()
    {
        var plain = await CreateAsync(b => b.AddQueryType<TableQuery>());
        var shaped = await CreateAsync(b => b.AddQueryType<TableQuery>().AddAthenaDefaults());

        Assert.Empty(Arguments(plain, "tableLogs"));
        Assert.NotEmpty(Arguments(shaped, "tableLogs"));
    }

    // ---- the partition contract of the where (GQL-12)

    [Fact]
    public async Task UseAthena_can_require_the_partition_columns()
    {
        var executor = await CreateAsync(
            b => b.AddQueryType(d => d
                .Name(OperationTypeNames.Query)
                .Field("clicks")
                .Type<NonNullType<ListType<NonNullType<ObjectType<Click>>>>>()
                .UseAthena<Click>(o => o.RequiredFiltering = true)
                .Resolve(async c => await c.AthenaQuery<Click>("db.clicks").ToListAsync(c.RequestAborted))),
            athenaFiltering: true);

        Assert.Equal("ClickRequiredFilterInput!", executor.Schema.QueryType.Fields["clicks"].Arguments["where"].Type.ToString());
    }

    [Fact]
    public async Task The_defaults_can_require_the_partition_columns()
    {
        var executor = await CreateAsync(
            b => b.AddQueryType<ClickQuery>().AddAthenaDefaults(o => o.RequiredFiltering = true),
            athenaFiltering: true);

        Assert.Equal("ClickRequiredFilterInput!", executor.Schema.QueryType.Fields["clicks"].Arguments["where"].Type.ToString());

        var without = await ExecuteAsync(executor, "{ clicks { id } }");
        var with = await ExecuteAsync(executor, "{ clicks(where: { day: { gte: \"2024-01-01\", lte: \"2024-01-02\" } }) { id } }");

        Assert.Contains("errors", without);
        Assert.False(with.Contains("errors"), with);
    }

    // ---- schema-first: the directive @athenaTable

    private const string Sdl = """
        type Query {
          logs: [Log!]! @athenaTable(name: "db.logs")
        }

        type Log {
          id: String!
          size: Int!
        }
        """;

    [Fact]
    public async Task A_field_of_the_document_with_a_table_is_resolved_by_the_library()
    {
        var executor = await CreateAsync(b => b.AddDocumentFromString(Sdl).AddAthenaDefaults(o => o.Entity<Log>("Log")));

        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "logs"));

        var json = await ExecuteAsync(executor, "{ logs(where: { size: { gt: 0 } }, order: [{ size: DESC }], take: 2) { id size } }");

        Assert.Contains("\"id\": \"a\"", json);
        Assert.Equal("SELECT \"id\", \"size\" FROM \"db\".\"logs\" WHERE \"size\" > 0 ORDER BY \"size\" DESC LIMIT 2", _runner.Sql);
    }

    [Fact]
    public async Task The_table_of_the_directive_is_not_in_the_printed_schema()
    {
        var executor = await CreateAsync(b => b.AddDocumentFromString(Sdl).AddAthenaDefaults(o => o.Entity<Log>("Log")));

        var sdl = executor.Schema.ToString();

        Assert.DoesNotContain("db.logs", sdl);
        Assert.DoesNotContain("athenaTable", sdl);
    }

    [Fact]
    public async Task The_settings_of_the_field_reach_a_field_of_the_document()
    {
        var executor = await CreateAsync(b =>
        {
            b.Services.ConfigureAthenaField("Query.logs", settings => settings.DefaultLimit = 7);
            b.AddDocumentFromString(Sdl).AddAthenaDefaults(o => o.Entity<Log>("Log"));
        });

        await ExecuteAsync(executor, "{ logs { id } }");

        Assert.Equal("SELECT \"id\" FROM \"db\".\"logs\" LIMIT 7", _runner.Sql);
    }

    [Fact]
    public async Task The_directive_is_not_in_the_introspection_either()
    {
        var executor = await CreateAsync(b => b
            .AddDocumentFromString(Sdl)
            .AddAthenaDefaults(o => o.Entity<Log>("Log")));

        var request = OperationRequestBuilder.New().SetDocument("{ __schema { directives { name } } }").AllowIntrospection().Build();
        var json = (await executor.ExecuteAsync(request)).ToJson();

        Assert.False(json.Contains("errors"), json);
        Assert.Contains("\"skip\"", json);
        Assert.DoesNotContain("athenaTable", json);
    }

    [Fact]
    public async Task A_type_of_the_document_without_an_entity_is_an_error_that_says_so()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => CreateAsync(b => b.AddDocumentFromString(Sdl).AddAthenaDefaults()));

        Assert.Contains("Log", ex.Message);
        Assert.Contains("Entity<", ex.Message);
    }

    [Fact]
    public async Task A_field_of_the_document_that_is_not_a_list_is_an_error_that_says_so()
    {
        const string sdl = """
            type Query {
              log: Log @athenaTable(name: "db.logs")
            }

            type Log {
              id: String!
            }
            """;

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => CreateAsync(b => b.AddDocumentFromString(sdl).AddAthenaDefaults(o => o.Entity<Log>("Log"))));

        Assert.Contains("list", ex.Message);
    }

    [Fact]
    public async Task The_defaults_of_the_server_reach_the_fields_of_the_document()
    {
        var executor = await CreateAsync(
            b => b.AddDocumentFromString(Sdl).AddAthenaDefaults(o =>
            {
                o.Entity<Log>("Log");
                o.Arguments = AthenaArguments.Take;
                o.Filtering = false;
            }));

        Assert.Equal(["order", "take"], Arguments(executor, "logs"));
    }

    // ---- helpers

    private async Task<IRequestExecutor> CreateAsync(Action<IRequestExecutorBuilder> configure, bool athenaFiltering = false)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false);

        // The partition contract of the filter is part of the filtering of the library.
        if (athenaFiltering)
        {
            builder.AddAthenaFiltering();
        }
        else
        {
            builder.AddFiltering();
        }

        configure(builder);

        return await TestGateway.BuildAsync(builder);
    }

    private static string[] Arguments(IRequestExecutor executor, string field)
        => executor.Schema.QueryType.Fields[field].Arguments.Select(a => a.Name).Order().ToArray();

    private static async Task<string> ExecuteAsync(IRequestExecutor executor, string query)
        => (await executor.ExecuteAsync(query)).ToJson();

    [AthenaTable("db.logs")]
    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public int Size { get; set; }
    }

    [AthenaTable("db.clicks")]
    public class Click
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Required = true, BoundedRange = true)]
        public DateOnly Day { get; set; }
    }

    public class Plain
    {
        public string Id { get; set; } = string.Empty;
    }

    public class TableQuery
    {
        public IExecutable<Log> GetTableLogs(IResolverContext context) => context.AthenaQuery<Log>("db.logs");

        public ValueTask<IExecutable<Log>> GetValueLogs(IResolverContext context)
            => ValueTask.FromResult<IExecutable<Log>>(context.AthenaQuery<Log>("db.logs"));

        public Task<IExecutable<Log>> GetAsyncLogs(IResolverContext context)
            => Task.FromResult<IExecutable<Log>>(context.AthenaQuery<Log>("db.logs"));
    }

    public class TeamQuery
    {
        public Team GetTeam() => new();
    }

    public class Team
    {
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("db.logs");
    }

    public class ClickQuery
    {
        public IExecutable<Click> GetClicks(IResolverContext context) => context.AthenaQuery<Click>("db.clicks");
    }

    public class PlainQuery
    {
        public IExecutable<Plain> GetForeign(IResolverContext context) => context.AthenaQuery<Plain>("db.plain");

        public IExecutable<string> GetSizes() => throw new NotSupportedException();
    }

    public class ShapedQuery
    {
        [UseFiltering]
        public IExecutable<Log> GetOnlyFiltered(IResolverContext context) => context.AthenaQuery<Log>("db.logs");

        [UseAthenaArguments(AthenaArguments.Take)]
        public IExecutable<Log> GetOnlyTake(IResolverContext context) => context.AthenaQuery<Log>("db.logs");
    }

    public class ArgumentsQuery
    {
        public IExecutable<Log> GetRegional(IResolverContext context, string? region)
            => context.AthenaQuery<Log>("db.logs").Where(l => l.Id == region);
    }

    public class PagedQuery
    {
        [UsePaging]
        public Task<Connection<Log>> GetLogsConnection(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Log>("db.logs").ToConnectionAsync(context, l => l.Id, cancellationToken);
    }
}

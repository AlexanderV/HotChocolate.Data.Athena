using System.Collections.Immutable;
using System.Reflection;
using GreenDonut;
using GreenDonut.Data;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// HC-05: QueryContext<T>, PagingArguments and Page<T> of GreenDonut.Data on the executable of Athena
public class GreenDonutTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["7"]])
            : sql.Contains("\"parted\"")
                ? new AthenaResultSet(["id", "day"], [["a", "2024-01-01"]])
                : sql.Contains("\"shapes\"")
                    ? new AthenaResultSet(["id", "kind"], [["a", "circle"]])
                    : new AthenaResultSet(["id", "size", "name", "email"], [["a", "3", "x", "a@x"], ["b", "2", "y", "b@x"], ["c", "1", "z", "c@x"]])
    };

    // ---- the selector

    [Fact]
    public async Task The_selector_narrows_the_columns()
    {
        var rows = await Query().With(Context(select: l => new Log { Id = l.Id, Size = l.Size })).ToListAsync();

        Assert.Equal("SELECT \"id\", \"size\" FROM \"db\".\"logs\" LIMIT 100", _runner.Sql);
        Assert.Equal(["a", "b", "c"], rows.Select(r => r.Id));
    }

    [Fact]
    public async Task What_the_loader_needs_for_itself_is_added_after_the_selector()
    {
        await Query().With(Context(select: l => new Log { Id = l.Id })).Include(l => l.Name).ToListAsync();

        Assert.Equal("SELECT \"id\", \"name\" FROM \"db\".\"logs\" LIMIT 100", _runner.Sql);
    }

    [Fact]
    public async Task A_selector_that_names_no_property_and_an_empty_context_leave_the_columns()
    {
        await Query().With(Context(select: l => l)).ToListAsync();
        Assert.Equal("SELECT \"id\", \"size\", \"name\", \"email\" FROM \"db\".\"logs\" LIMIT 100", _runner.Sql);

        await Query().With(QueryContext<Log>.Empty).ToListAsync();
        Assert.Equal("SELECT \"id\", \"size\", \"name\", \"email\" FROM \"db\".\"logs\" LIMIT 100", _runner.Sql);

        await Query().With(null).ToListAsync();
        Assert.Equal("SELECT \"id\", \"size\", \"name\", \"email\" FROM \"db\".\"logs\" LIMIT 100", _runner.Sql);
    }

    [Fact]
    public async Task A_selector_without_columns_leaves_one()
    {
        await Query().With(Context(select: _ => new Log())).ToListAsync();

        Assert.Equal("SELECT \"id\" FROM \"db\".\"logs\" LIMIT 100", _runner.Sql);
    }

    [Fact]
    public async Task A_column_the_user_may_not_read_is_not_added_by_the_selector()
    {
        var query = Query(s => s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Select, nameof(Log.Email))));

        await query.With(Context(select: l => new Log { Id = l.Id, Email = l.Email })).ToListAsync();

        Assert.Equal("SELECT \"id\" FROM \"db\".\"logs\" LIMIT 100", _runner.Sql);
    }

    [Fact]
    public async Task A_masked_column_stays_masked_when_the_selector_names_it()
    {
        var query = Query(s => s.AddAthenaColumnMask<Log, string?>(l => l.Email, AthenaColumnMask.KeepFirst(1)));

        await query.With(Context(select: l => new Log { Email = l.Email })).ToListAsync();

        Assert.Equal("SELECT regexp_replace(\"email\", '(?<=.{1}).', '*') AS \"email\" FROM \"db\".\"logs\" LIMIT 100", _runner.Sql);
    }

    [Fact]
    public async Task The_discriminator_of_a_hierarchy_is_read_whatever_the_selector_says()
    {
        await Query<Shape>("db.shapes").With(new QueryContext<Shape>(s => new Circle { Id = s.Id }, null, null)).ToListAsync();

        // The rows of the base are those of its subtypes, so the type of a row is known by what it says.
        Assert.Equal("SELECT \"id\", \"kind\" FROM \"db\".\"shapes\" WHERE \"kind\" = 'circle' LIMIT 100", _runner.Sql);
    }

    // ---- the predicate

    [Fact]
    public async Task The_predicate_is_the_where_of_the_query()
    {
        await Query().With(Context(where: l => l.Size > 1 && l.Name != "x")).ToListAsync();

        Assert.Equal(
            "SELECT \"id\", \"size\", \"name\", \"email\" FROM \"db\".\"logs\" WHERE \"size\" > 1 AND \"name\" <> 'x' LIMIT 100",
            _runner.Sql);
    }

    [Fact]
    public async Task The_predicate_goes_with_the_conditions_the_server_set()
    {
        await Query().Where(l => l.Name == "y").With(Context(where: l => l.Size > 1)).ToListAsync();

        Assert.Equal(
            "SELECT \"id\", \"size\", \"name\", \"email\" FROM \"db\".\"logs\" WHERE \"name\" = 'y' AND \"size\" > 1 LIMIT 100",
            _runner.Sql);
    }

    [Fact]
    public void A_column_the_user_may_not_filter_by_stops_the_query()
    {
        var query = Query(s => s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Filter, nameof(Log.Email))));

        var error = Assert.ThrowsAny<GraphQLException>(() => query.With(Context(where: l => l.Email == "a@x")));

        Assert.Equal(AthenaErrorCodes.ColumnForbidden, error.Errors[0].Code);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_masked_column_is_compared_as_the_user_sees_it()
    {
        var query = Query(s => s.AddAthenaColumnMask<Log, string?>(l => l.Email, AthenaColumnMask.KeepFirst(1)));

        await query.With(Context(where: l => l.Email == "a***")).ToListAsync();

        Assert.Contains("WHERE (regexp_replace(\"email\", '(?<=.{1}).', '*')) = 'a***'", _runner.Sql);
        Assert.DoesNotContain("\"email\" = ", _runner.Sql);

        // What the server writes compares the real value, as it always did.
        await query.Where(l => l.Email == "a@x").ToListAsync();

        Assert.Contains("WHERE \"email\" = 'a@x'", _runner.Sql);
    }

    [Fact]
    public async Task The_predicate_counts_for_the_partition_check_like_any_condition()
    {
        // The condition restricts nothing the partition check asks for.
        var refused = await Assert.ThrowsAnyAsync<GraphQLException>(async () => await Query<Parted>("db.parted", options: o => o.RequirePartitionFilter = true)
            .With(new QueryContext<Parted>(null, p => p.Id != "x", null))
            .ToListAsync());

        Assert.Equal(AthenaErrorCodes.PartitionFilterRequired, refused.Errors[0].Code);

        // The condition on the partition column does.
        await Query<Parted>("db.parted", options: o => o.RequirePartitionFilter = true)
            .With(new QueryContext<Parted>(null, p => p.Day == "2024-01-01", null))
            .ToListAsync();

        Assert.Contains("WHERE \"day\" = '2024-01-01'", _runner.Sql);
    }

    [Fact]
    public async Task The_default_condition_of_the_server_gives_way_to_a_column_the_predicate_names()
    {
        await Query().With(Context(where: l => l.Size > 1)).WhereByDefault(l => l.Size > 100).ToListAsync();
        Assert.Equal(
            "SELECT \"id\", \"size\", \"name\", \"email\" FROM \"db\".\"logs\" WHERE \"size\" > 1 LIMIT 100",
            _runner.Sql);

        await Query().With(Context(where: l => l.Name == "x")).WhereByDefault(l => l.Size > 100).ToListAsync();
        Assert.Contains("\"size\" > 100", _runner.Sql);
    }

    // ---- the limits of a filter

    [Fact]
    public void A_predicate_with_too_many_conditions_is_refused()
    {
        var query = Query(options: o => o.FilterLimits.MaxPredicates = 2);

        Assert.Equal(
            AthenaErrorCodes.FilterTooComplex,
            Assert.ThrowsAny<GraphQLException>(() => query.With(Context(where: l => l.Size > 1 && l.Size < 9 && l.Name == "x"))).Errors[0].Code);

        // Two do.
        query.With(Context(where: l => l.Size > 1 && l.Size < 9));
    }

    [Fact]
    public void A_predicate_nested_too_deep_is_refused()
    {
        var query = Query(options: o => o.FilterLimits.MaxDepth = 1);

        // Fields side by side are no level, as in a `where` of the client, an `or` in them is the first, and an `and` in it the second.
        Assert.Equal(
            AthenaErrorCodes.FilterTooComplex,
            Assert.ThrowsAny<GraphQLException>(() => query.With(Context(where: l => l.Size > 1 && (l.Name == "x" || (l.Name == "y" && l.Size < 9))))).Errors[0].Code);

        query.With(Context(where: l => l.Size > 1 && (l.Name == "x" || l.Name == "y")));
        query.With(Context(where: l => l.Size > 1 && l.Size < 9 && l.Name != "z"));
        query.With(Context(where: l => l.Name == "x" || l.Name == "y" || l.Name == "z"));
    }

    [Fact]
    public void A_list_and_a_pattern_over_the_limits_are_refused()
    {
        var query = Query(options: o =>
        {
            o.FilterLimits.MaxListSize = 2;
            o.FilterLimits.MaxPatternLength = 3;
        });

        string[] names = ["a", "b", "c"];
        var pattern = "abcd";

        Assert.Equal(
            AthenaErrorCodes.FilterTooComplex,
            Assert.ThrowsAny<GraphQLException>(() => query.With(Context(where: l => names.Contains(l.Name!)))).Errors[0].Code);
        Assert.Equal(
            AthenaErrorCodes.FilterTooComplex,
            Assert.ThrowsAny<GraphQLException>(() => query.With(Context(where: l => l.Name!.Contains(pattern)))).Errors[0].Code);

        string[] two = ["a", "b"];
        var short_ = "abc";

        query.With(Context(where: l => two.Contains(l.Name!)));
        query.With(Context(where: l => l.Name!.Contains(short_)));
    }

    [Fact]
    public void A_condition_that_cannot_be_written_in_SQL_has_no_translation()
    {
        var query = Query();

        Assert.Throws<NotSupportedException>(() => query.With(Context(where: l => l.Name!.Length > 1)));
    }

    [Fact]
    public void A_condition_on_a_related_table_has_no_translation()
    {
        var query = Query<Linked>("db.linked");

        Assert.Throws<NotSupportedException>(
            () => query.With(new QueryContext<Linked>(null, l => l.Owners.Any(o => o.Id == "x"), null)));
    }

    // ---- the sorting

    [Fact]
    public async Task The_sorting_is_the_order_of_the_query()
    {
        var sorting = new SortDefinition<Log>().AddDescending(l => l.Size).AddAscending(l => l.Name);

        await Query().With(Context(sort: sorting)).ToListAsync();

        Assert.Equal(
            "SELECT \"id\", \"size\", \"name\", \"email\" FROM \"db\".\"logs\" ORDER BY \"size\" DESC, \"name\" ASC LIMIT 100",
            _runner.Sql);
    }

    [Fact]
    public async Task The_sorting_replaces_the_order_of_the_client_and_yields_to_the_order_of_the_server()
    {
        var sorting = new SortDefinition<Log>().AddDescending(l => l.Size);

        await Query().ThenByDefault(l => l.Id).With(Context(sort: sorting)).ToListAsync();
        Assert.Contains("ORDER BY \"size\" DESC LIMIT", _runner.Sql);

        // A context without sorting changes nothing: the order of the server stays.
        await Query().OrderByDefault(l => l.Id).With(Context(sort: SortDefinition<Log>.Empty)).ToListAsync();
        Assert.Contains("ORDER BY \"id\" ASC LIMIT", _runner.Sql);

        // The order of the server that no client can change comes first.
        await Query().OrderBy(l => l.Name).With(Context(sort: sorting)).ToListAsync();
        Assert.Contains("ORDER BY \"name\" ASC, \"size\" DESC LIMIT", _runner.Sql);
    }

    [Fact]
    public void A_column_the_user_may_not_sort_by_stops_the_query()
    {
        var query = Query(s => s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Sort, nameof(Log.Email))));

        var error = Assert.ThrowsAny<GraphQLException>(() => query.With(Context(sort: new SortDefinition<Log>().AddAscending(l => l.Email))));

        Assert.Equal(AthenaErrorCodes.ColumnForbidden, error.Errors[0].Code);
    }

    [Fact]
    public async Task A_masked_column_is_sorted_by_its_mask()
    {
        var query = Query(s => s.AddAthenaColumnMask<Log, string?>(l => l.Email, AthenaColumnMask.KeepFirst(1)));

        await query.With(Context(sort: new SortDefinition<Log>().AddAscending(l => l.Email))).ToListAsync();

        // The order is by what the user sees of the column: its select item is the mask.
        Assert.Contains("regexp_replace(\"email\", '(?<=.{1}).', '*') AS \"email\"", _runner.Sql);
        Assert.Contains("ORDER BY \"email\" ASC", _runner.Sql);
    }

    // ---- the page

    [Fact]
    public async Task A_page_has_the_rows_the_cursors_and_whether_there_are_more()
    {
        var page = await Query().ToPageAsync(new PagingArguments(first: 2));

        Assert.Equal(["a", "b"], page.Items.Select(i => i.Id));
        Assert.True(page.HasNextPage);
        Assert.False(page.HasPreviousPage);
        Assert.Null(page.TotalCount);
        Assert.Equal(
            "SELECT \"id\", \"size\", \"name\", \"email\" FROM \"db\".\"logs\" ORDER BY \"id\" ASC LIMIT 3",
            _runner.Sql);
        Assert.NotEqual(page.CreateCursor(page.First!.Value), page.CreateCursor(page.Last!.Value));
    }

    [Fact]
    public async Task The_next_page_follows_the_cursor_of_the_last_row()
    {
        var first = await Query().ToPageAsync(new PagingArguments(first: 2));
        var cursor = first.CreateCursor(first.Last!.Value);

        var second = await Query().ToPageAsync(new PagingArguments(first: 2, after: cursor));

        Assert.True(second.HasPreviousPage);
        Assert.Contains("WHERE (\"id\" > 'b')", _runner.Sql);
    }

    [Fact]
    public async Task A_page_backwards_is_read_from_its_end()
    {
        var page = await Query().ToPageAsync(new PagingArguments(last: 2, before: null, includeTotalCount: false));

        Assert.Contains("ORDER BY \"id\" DESC LIMIT 3", _runner.Sql);
        // The page is read from its end and turned round: the rows are in the order of the key again.
        Assert.Equal(["b", "a"], page.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task The_total_count_is_read_when_the_arguments_ask_for_it()
    {
        var page = await Query().ToPageAsync(new PagingArguments(first: 2, includeTotalCount: true));

        Assert.Equal(7, page.TotalCount);
        Assert.Contains(_runner.Statements, sql => sql.StartsWith("SELECT count(*)"));
    }

    [Fact]
    public async Task The_page_follows_the_context_the_query_got()
    {
        var context = Context(
            select: l => new Log { Id = l.Id },
            where: l => l.Size > 1,
            sort: new SortDefinition<Log>().AddDescending(l => l.Size));

        await Query().With(context).ToPageAsync(new PagingArguments(first: 2));

        // The key and the column of the order are read for the cursors.
        Assert.Equal(
            "SELECT \"id\", \"size\" FROM \"db\".\"logs\" WHERE \"size\" > 1 ORDER BY \"size\" DESC, \"id\" ASC LIMIT 3",
            _runner.Sql);
    }

    [Fact]
    public async Task Relative_cursors_are_not_supported()
    {
        var error = await Assert.ThrowsAsync<NotSupportedException>(
            async () => await Query().ToPageAsync(new PagingArguments(first: 2) { EnableRelativeCursors = true }));

        Assert.Contains("Relative cursors", error.Message);
        Assert.Empty(_runner.Statements);
    }

    // ---- Hot Chocolate

    [Fact]
    public async Task A_field_reads_its_page_with_what_Hot_Chocolate_knows_of_it()
    {
        var executor = await CreateAsync(b => b.AddQueryType<PagedQuery>());

        var json = (await executor.ExecuteAsync(
            "{ logs(first: 2, where: { size: { gt: 1 } }, order: [{ size: DESC }]) { nodes { id } pageInfo { hasNextPage endCursor } } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Contains("\"hasNextPage\": true", json);
        Assert.Equal(
            "SELECT \"id\", \"size\" FROM \"db\".\"logs\" WHERE \"size\" > 1 ORDER BY \"size\" DESC, \"id\" ASC LIMIT 3",
            _runner.Sql);

        // The cursor the client got goes back as `after`.
        var cursor = System.Text.Json.JsonDocument.Parse(json).RootElement
            .GetProperty("data").GetProperty("logs").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        await executor.ExecuteAsync(
            $"{{ logs(first: 2, after: \"{cursor}\", where: {{ size: {{ gt: 1 }} }}, order: [{{ size: DESC }}]) {{ nodes {{ id }} }} }}");

        Assert.Contains("ORDER BY \"size\" DESC, \"id\" ASC LIMIT 3", _runner.Sql);
        Assert.Contains("\"size\" < 2", _runner.Sql);
    }

    [Fact]
    public async Task A_DataLoader_reads_its_rows_the_way_the_field_wants_them()
    {
        var executor = await CreateAsync(b => b.AddQueryType<LoaderQuery>().AddDataLoader<LogLoader>());

        var json = (await executor.ExecuteAsync("{ log(id: \"a\") { id size } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Contains("\"id\": \"a\"", json);
        // Only the columns the field selects are read, and the key the loader looks the rows up by is among them.
        Assert.Equal("SELECT \"id\", \"size\" FROM \"db\".\"logs\" WHERE \"id\" IN ('a') LIMIT 100", _runner.Sql);
    }

    // ---- helpers

    private AthenaPrestoExecutable<Log> Query(
        Action<IServiceCollection>? services = null,
        Action<AthenaOptions>? options = null,
        string table = "db.logs")
        => Query<Log>(table, services, options);

    private AthenaPrestoExecutable<T> Query<T>(
        string table,
        Action<IServiceCollection>? services = null,
        Action<AthenaOptions>? options = null)
        where T : class
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);

        services?.Invoke(collection);

        collection.AddAthenaGateway(o =>
        {
            o.RequirePartitionFilter = false;
            options?.Invoke(o);
        });

        var provider = collection.BuildServiceProvider();

        return provider.CreateScope().ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Query<T>(table);
    }

    private static QueryContext<Log> Context(
        System.Linq.Expressions.Expression<Func<Log, Log>>? select = null,
        System.Linq.Expressions.Expression<Func<Log, bool>>? where = null,
        SortDefinition<Log>? sort = null)
        => new(select, where, sort);

    private async Task<IRequestExecutor> CreateAsync(Action<IRequestExecutorBuilder> configure)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .AddAthenaFiltering()
            .AddSorting()
            .AddPagingArguments()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .ModifyRequestOptions(o => o.IncludeExceptionDetails = true);

        configure(builder);

        return await TestGateway.BuildAsync(builder);
    }

    private sealed class Forbid(AthenaColumnUsage usage, string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo info, AthenaColumnUsage used) => !(used == usage && info.Name == property);
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;

        public int Size { get; set; }

        public string? Name { get; set; }

        public string? Email { get; set; }
    }

    public class Linked
    {
        public string Id { get; set; } = string.Empty;

        public string? OwnerId { get; set; }

        [AthenaRelation("db.owners", nameof(OwnerId), nameof(Owner.Id))]
        public List<Owner> Owners { get; set; } = [];
    }

    public class Owner
    {
        public string Id { get; set; } = string.Empty;
    }

    public class Parted
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string Day { get; set; } = string.Empty;
    }

    [AthenaSubtype(typeof(Circle), "circle")]
    public abstract class Shape
    {
        public string Id { get; set; } = string.Empty;

        [AthenaDiscriminator]
        public string? Kind { get; set; }
    }

    public class Circle : Shape;

    public class PagedQuery
    {
        [UsePaging]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<Log>> GetLogs(
            QueryContext<Log> query,
            PagingArguments paging,
            IAthenaQueryFactory factory,
            CancellationToken cancellationToken)
            => factory.Query<Log>("db.logs").With(query).ToPageAsync(paging, cancellationToken).ToConnectionAsync();
    }

    public class LoaderQuery
    {
        public Task<Log?> GetLog(string id, QueryContext<Log> query, LogLoader loader, CancellationToken cancellationToken)
            => loader.With(query).LoadAsync(id, cancellationToken);
    }

    public class LogLoader(IAthenaQueryFactory factory, IBatchScheduler scheduler, DataLoaderOptions options)
        : DataLoaderBase<string, Log>(scheduler, options)
    {
        protected override async ValueTask FetchAsync(
            IReadOnlyList<string> keys,
            Memory<Result<Log>> results,
            DataLoaderFetchContext<Log> context,
            CancellationToken cancellationToken)
        {
            var rows = await factory.Query<Log>("db.logs")
                .WhereIn(l => l.Id, keys)
                .With(context.GetQueryContext())
                .Include(l => l.Id)
                .ToListAsync(cancellationToken);

            var byId = rows.ToDictionary(l => l.Id);

            for (var i = 0; i < keys.Count; i++)
            {
                results.Span[i] = byId.TryGetValue(keys[i], out var row) ? row : null!;
            }
        }
    }
}

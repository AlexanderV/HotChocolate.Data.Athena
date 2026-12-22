using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using GreenDonut.Data;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// MIX-05: pages that follow a key of several columns.
public class CompositeKeyPagingTests
{
    private static readonly byte[] s_signing = "0123456789abcdef0123456789abcdef"u8.ToArray();

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
            ? new AthenaResultSet(["_col0"], [["9"]])
            : sql.Contains("\"zones\"", StringComparison.Ordinal)
                ? new AthenaResultSet(["id"], [["z-1"]])
                : new AthenaResultSet(
                    ["tenant", "number", "name", "zone", "athena_rn"],
                    [["t1", "n-1", "a", "z-1", "1"], ["t1", "n-2", "b", "z-1", "2"], ["t2", "n-1", "c", "z-1", "3"]])
    };

    // ---- the key of the entity

    [Fact]
    public async Task The_columns_with_the_key_attribute_are_the_key_of_the_pages_in_the_order_of_the_attribute()
    {
        var json = await ExecuteAsync("{ lines(first: 2) { edges { cursor node { name } } pageInfo { hasNextPage endCursor } } }");

        Assert.Equal("""SELECT "name", "tenant", "number" FROM "lines" ORDER BY "tenant" ASC, "number" ASC LIMIT 3""", _runner.Sql);

        // Both columns of the key are in the cursor, in the order of the pages.
        var cursor = Decode(Edges(json, "lines")[1].GetProperty("cursor").GetString()!);
        Assert.Equal("""["t1","n-2"]""", cursor);
        Assert.Contains("\"hasNextPage\": true", json);
    }

    [Fact]
    public async Task The_page_after_a_cursor_starts_behind_the_whole_key()
    {
        await ExecuteAsync($$"""{ lines(first: 2, after: "{{Encode("""["t1","n-2"]""")}}") { nodes { name } } }""");

        Assert.Equal(
            """SELECT "name", "tenant", "number" FROM "lines" WHERE ("tenant" > 't1' OR ("tenant" = 't1' AND "number" > 'n-2')) ORDER BY "tenant" ASC, "number" ASC LIMIT 3""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_page_backwards_reads_the_key_from_its_end()
    {
        await ExecuteAsync($$"""{ lines(last: 2, before: "{{Encode("""["t2","n-1"]""")}}") { nodes { name } } }""");

        Assert.Equal(
            """SELECT "name", "tenant", "number" FROM "lines" WHERE ("tenant" < 't2' OR ("tenant" = 't2' AND "number" < 'n-1')) ORDER BY "tenant" DESC, "number" DESC LIMIT 3""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_order_of_the_client_comes_before_the_key_and_a_column_of_the_key_in_it_is_not_repeated()
    {
        var json = await ExecuteAsync("{ sortedLines(first: 2, order: [{ number: DESC }]) { edges { cursor node { name } } } }");

        Assert.Equal("""SELECT "name", "number", "tenant" FROM "lines" ORDER BY "number" DESC, "tenant" ASC LIMIT 3""", _runner.Sql);

        // The sorted column and the key columns that are not in the order, once each.
        Assert.Equal("""["n-2","t1"]""", Decode(Edges(json, "sortedLines")[1].GetProperty("cursor").GetString()!));

        await ExecuteAsync($$"""{ sortedLines(first: 2, order: [{ number: DESC }], after: "{{Encode("""["n-2","t1"]""")}}") { nodes { name } } }""");

        Assert.Equal("""SELECT "name", "number", "tenant" FROM "lines" WHERE ("number" < 'n-2' OR ("number" = 'n-2' AND "tenant" > 't1')) ORDER BY "number" DESC, "tenant" ASC LIMIT 3""", _runner.Sql);
    }

    [Fact]
    public async Task A_cursor_with_a_value_less_or_more_than_the_key_has_is_refused()
    {
        foreach (var cursor in new[] { """["t1"]""", """["t1","n-1","x"]""" })
        {
            var json = await TestGateway.ExecuteAsync<Query>($$"""{ lines(first: 2, after: "{{Encode(cursor)}}") { nodes { name } } }""", _runner);

            Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        }

        Assert.Empty(_runner.Statements);
    }

    // ---- the key a resolver names

    [Fact]
    public async Task The_resolver_names_the_columns_of_the_key_in_the_order_of_its_pages()
    {
        var json = await ExecuteAsync("{ linesByNumber(first: 2) { edges { cursor node { name } } } }");

        // Not the key of the entity: the one the resolver chose, in the order it named the columns.
        Assert.Equal("""SELECT "name", "number", "tenant" FROM "lines" ORDER BY "number" ASC, "tenant" ASC LIMIT 3""", _runner.Sql);
        Assert.Equal("""["n-2","t1"]""", Decode(Edges(json, "linesByNumber")[1].GetProperty("cursor").GetString()!));
    }

    [Fact]
    public async Task A_key_may_be_named_with_an_array_and_with_a_single_column()
    {
        await ExecuteAsync("{ linesByArray(first: 1) { nodes { name } } }");

        Assert.Equal("""SELECT "name", "number", "tenant" FROM "lines" ORDER BY "number" ASC, "tenant" ASC LIMIT 2""", _runner.Sql);

        _runner.Statements.Clear();
        await ExecuteAsync("{ linesByName(first: 1) { nodes { name } } }");

        Assert.Equal("""SELECT "name" FROM "lines" ORDER BY "name" ASC LIMIT 2""", _runner.Sql);
    }

    [Fact]
    public void The_columns_of_a_key_expression_are_those_of_its_properties()
    {
        var map = AthenaEntityMap.For<Line>();

        Assert.Equal(["Tenant", "Number"], map.GetColumns((Expression<Func<Line, object>>)(l => new { l.Tenant, l.Number })).Select(c => c.Property.Name));
        Assert.Equal(["Number", "Tenant"], map.GetColumns((Expression<Func<Line, object>>)(l => new object[] { l.Number, l.Tenant })).Select(c => c.Property.Name));
        Assert.Equal(["Name"], map.GetColumns((Expression<Func<Line, string?>>)(l => l.Name)).Select(c => c.Property.Name));
        Assert.Equal(["Tenant", "Number"], map.GetColumns((Expression<Func<Line, object>>)(l => new ValueTuple<string, string>(l.Tenant, l.Number))).Select(c => c.Property.Name));
    }

    [Fact]
    public void A_key_expression_that_names_nothing_or_names_a_column_twice_is_refused()
    {
        var map = AthenaEntityMap.For<Line>();

        var twice = Assert.Throws<ArgumentException>(() => { map.GetColumns((Expression<Func<Line, object>>)(l => new { l.Tenant, again = l.Tenant })); });
        var none = Assert.Throws<ArgumentException>(() => { map.GetColumns((Expression<Func<Line, object>>)(l => new { })); });
        var computed = Assert.Throws<ArgumentException>(() => { map.GetColumns((Expression<Func<Line, object>>)(l => new { l.Tenant, both = l.Tenant + l.Number })); });

        Assert.Contains("selects `tenant` twice", twice.Message);
        Assert.Contains("selects no property", none.Message);
        Assert.Contains("does not select a mapped property", computed.Message);
    }

    // ---- what is built on the key

    [Fact]
    public async Task A_signed_cursor_is_bound_to_all_the_columns_of_the_key()
    {
        var json = await ExecuteAsync("{ lines(first: 1) { edges { cursor } } }", o => o.CursorSigningKey = s_signing);
        var cursor = Edges(json, "lines")[0].GetProperty("cursor").GetString()!;

        // The same cursor of the same field is valid ...
        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ lines(first: 1, after: "{{cursor}}") { nodes { name } } }""", o => o.CursorSigningKey = s_signing);
        Assert.Single(_runner.Statements);

        // ... and not for a field that follows the same columns in another order.
        _runner.Statements.Clear();
        var refused = await TestGateway.ExecuteAsync<Query>(
            $$"""{ linesByNumber(first: 1, after: "{{cursor}}") { nodes { name } } }""", _runner, o => o.CursorSigningKey = s_signing);

        Assert.Contains(AthenaErrorCodes.InvalidCursor, refused);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_masked_column_of_the_key_refuses_the_pages()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddScoped<IAthenaColumnMasker>(_ => new MaskNumber()));

        var json = (await executor.ExecuteAsync("{ lines(first: 1) { nodes { name } } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Contains("`Number`, the key they are ordered by, is masked", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Pages_without_the_resolver_context_and_pages_of_a_data_loader_follow_the_key()
    {
        var factory = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner).AddAthenaGateway().BuildServiceProvider()
            .GetRequiredService<IAthenaQueryFactory>();

        await factory.Query<Line>("lines").ToConnectionAsync(first: 1, after: null);
        Assert.Equal("""SELECT "tenant", "number", "name", "zone" FROM "lines" ORDER BY "tenant" ASC, "number" ASC LIMIT 2""", _runner.Sql);

        // The columns the caller names are the key, in the order it names them.
        _runner.Statements.Clear();
        await factory.Query<Line>("lines").ToConnectionAsync(l => new { l.Number, l.Tenant }, first: 1, after: null);
        Assert.Equal("""SELECT "tenant", "number", "name", "zone" FROM "lines" ORDER BY "number" ASC, "tenant" ASC LIMIT 2""", _runner.Sql);

        _runner.Statements.Clear();
        var page = await factory.Query<Line>("lines").ToPageAsync(new PagingArguments(first: 1));

        Assert.Equal("""SELECT "tenant", "number", "name", "zone" FROM "lines" ORDER BY "tenant" ASC, "number" ASC LIMIT 2""", _runner.Sql);
        Assert.True(page.HasNextPage);
    }

    [Fact]
    public async Task Offset_pages_and_the_rows_of_a_relation_are_ordered_by_the_whole_key_too()
    {
        await ExecuteAsync("{ offsetLines(take: 2) { items { name } } }");

        Assert.Equal("""SELECT "name" FROM "lines" ORDER BY "tenant" ASC, "number" ASC LIMIT 3""", _runner.Sql);

        _runner.Statements.Clear();
        await ExecuteAsync("{ zones { id lines(take: 1) { name } } }");

        Assert.Contains(
            """row_number() OVER (PARTITION BY "zone" ORDER BY "tenant" ASC, "number" ASC)""",
            _runner.Statements.Last(sql => sql.Contains("\"lines\"", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_connection_of_the_rows_of_a_parent_has_both_columns_in_its_cursors()
    {
        var json = await ExecuteAsync("{ zones { id lineConnection(first: 2) { edges { cursor node { name } } } } }");

        var statement = _runner.Statements.Last(sql => sql.Contains("\"lines\"", StringComparison.Ordinal));

        Assert.Contains("""row_number() OVER (PARTITION BY "zone" ORDER BY "tenant" ASC, "number" ASC)""", statement);

        using var document = System.Text.Json.JsonDocument.Parse(json);
        var edges = document.RootElement.GetProperty("data").GetProperty("zones")[0].GetProperty("lineConnection").GetProperty("edges");

        Assert.Equal("""["t1","n-1"]""", Decode(edges[0].GetProperty("cursor").GetString()!));

        // The page after it continues behind both columns, for every parent.
        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ zones { id lineConnection(first: 2, after: "{{Encode("""["t1","n-2"]""")}}") { nodes { name } } } }""");

        Assert.Contains(
            """("tenant" > 't1' OR ("tenant" = 't1' AND "number" > 'n-2'))""",
            _runner.Statements.Last(sql => sql.Contains("\"lines\"", StringComparison.Ordinal)));
    }

    // ---- the key in the declaration of the entity

    [Fact]
    public void The_key_attribute_on_several_properties_is_a_composite_key_ordered_by_its_place()
    {
        Assert.Equal(["Tenant", "Number"], AthenaEntityMap.For<Line>().Keys.Select(c => c.Property.Name));
        Assert.Equal(["Second", "First", "Third"], AthenaEntityMap.For<Placed>().Keys.Select(c => c.Property.Name));

        // A composite key is not the single column the field by key reads.
        Assert.Null(AthenaEntityMap.For<Line>().Key);
        Assert.Equal("Id", AthenaEntityMap.For<Plain>().Key!.Property.Name);
    }

    [Fact]
    public async Task A_composite_key_has_no_field_by_key_and_the_entity_still_has_its_pages()
    {
        // Not asked for by name: the field by key is left out.
        var executor = await CreateEntityAsync(null);

        Assert.Equal(
            ["lines", "linesAggregate", "linesConnection", "linesPage"],
            executor.Schema.QueryType.Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order());

        var json = (await executor.ExecuteAsync("{ linesConnection(first: 1) { nodes { name } } }")).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "name", "tenant", "number" FROM "lines" ORDER BY "tenant" ASC, "number" ASC LIMIT 2""", _runner.Sql);

        // Asked for by name: refused, and the message says why.
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => CreateEntityAsync(AthenaEntityFields.ByKey));

        Assert.Contains("`Line` has a composite key (Tenant, Number)", exception.ToString());
        Assert.Contains("The pages follow the key all the same", exception.ToString());
    }

    [Fact]
    public async Task An_entity_without_any_key_has_neither_the_connection_nor_the_field_by_key_unless_they_are_asked_for()
    {
        Task<IRequestExecutor> Create(AthenaEntityFields? fields)
            => TestGateway.BuildAsync(new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner)
                .AddAthenaGateway(o => o.RequirePartitionFilter = false)
                .AddGraphQLServer()
                .AddQueryType(d => d.Name(OperationTypeNames.Query))
                .AddAthenaEntity<Keyless>("things", "things", o =>
                {
                    o.SingularName = "thing";

                    if (fields is { } chosen)
                    {
                        o.Fields = chosen;
                    }
                })
                .AddAthenaFiltering()
                .AddAthenaSorting());

        var executor = await Create(null);

        Assert.Equal(
            ["things", "thingsAggregate", "thingsPage"],
            executor.Schema.QueryType.Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order());

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => Create(AthenaEntityFields.Connection));

        Assert.Contains("`Keyless` has no key for Connection: mark a property with [AthenaKey] or name it `Id`.", exception.ToString());
    }

    [Fact]
    public async Task A_row_is_read_by_one_column_of_a_composite_key_only_when_the_server_names_it()
    {
        var json = await ExecuteAsync("{ lineByNumber { name } }");

        Assert.Contains("\"name\": \"a\"", json);
        Assert.Contains("""WHERE "number" = 'n-1'""", _runner.Sql);

        // Without a column the key is one column: a composite key has none.
        _runner.Statements.Clear();
        var refused = await TestGateway.ExecuteAsync<Query>("{ composite { name } }", _runner);

        Assert.Contains("`Line` has a composite key (Tenant, Number)", refused);
        Assert.Empty(_runner.Statements);
    }

    // ---- the plumbing

    private static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    private static string Decode(string cursor) => Encoding.UTF8.GetString(Convert.FromBase64String(cursor));

    private static System.Text.Json.JsonElement[] Edges(string json, string field)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);

        return [.. document.RootElement.GetProperty("data").GetProperty(field).GetProperty("edges").EnumerateArray().Select(e => e.Clone())];
    }

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner, configure);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    private Task<IRequestExecutor> CreateEntityAsync(AthenaEntityFields? fields)
        => TestGateway.BuildAsync(new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .AddQueryType(d => d.Name(OperationTypeNames.Query))
            .AddAthenaEntity<Line>("lines", "lines", o =>
            {
                o.SingularName = "line";

                if (fields is { } chosen)
                {
                    o.Fields = chosen;
                }
            })
            .AddAthenaFiltering()
            .AddAthenaSorting());

    public class Query
    {
        [UsePaging(IncludeTotalCount = true)]
        public Task<Connection<Line>> GetLines(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Line>("lines").ToConnectionAsync(context, ct);

        [UsePaging]
        [UseSorting]
        public Task<Connection<Line>> GetSortedLines(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Line>("lines").ToConnectionAsync(context, ct);

        [UsePaging]
        public Task<Connection<Line>> GetLinesByNumber(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Line>("lines").ToConnectionAsync(context, l => new { l.Number, l.Tenant }, ct);

        [UsePaging]
        public Task<Connection<Line>> GetLinesByArray(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Line>("lines").ToConnectionAsync(context, l => new object[] { l.Number, l.Tenant }, ct);

        [UsePaging]
        public Task<Connection<Line>> GetLinesByName(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Line>("lines").ToConnectionAsync(context, l => l.Name, ct);

        [UseOffsetPaging]
        public Task<CollectionSegment<Line>> GetOffsetLines(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Line>("lines").ToCollectionSegmentAsync(context, ct);

        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");

        public ValueTask<Line?> GetLineByNumber(IResolverContext context, CancellationToken ct)
            => context.AthenaByKeyAsync<Line, string>("lines", l => l.Number, "n-1", cancellationToken: ct);

        public async Task<Line?> GetComposite(IResolverContext context, CancellationToken ct)
        {
            try
            {
                return await context.AthenaByKeyAsync<Line>("lines", "n-1", cancellationToken: ct);
            }
            catch (InvalidOperationException ex)
            {
                // The message of an exception does not reach the client.
                throw new GraphQLException(ex.Message);
            }
        }
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        [AthenaRelation("lines", nameof(Id), nameof(Line.Zone), AllowFullScan = true)]
        [UseAthenaArguments(AthenaArguments.Paging)]
        public List<Line> Lines { get; set; } = [];

        [AthenaRelation("lines", nameof(Id), nameof(Line.Zone), AllowFullScan = true)]
        [UsePaging]
        public Connection<Line> LineConnection { get; set; } = null!;
    }

    public class Line
    {
        [AthenaKey]
        public string Tenant { get; set; } = string.Empty;

        [AthenaKey]
        public string Number { get; set; } = string.Empty;

        public string? Name { get; set; }

        public string? Zone { get; set; }
    }

    public class Placed
    {
        [AthenaKey(Order = 2)]
        public string First { get; set; } = string.Empty;

        [AthenaKey(Order = 1)]
        public string Second { get; set; } = string.Empty;

        [AthenaKey(Order = 2)]
        public string Third { get; set; } = string.Empty;
    }

    public class Keyless
    {
        public string? Name { get; set; }
    }

    public class Plain
    {
        public string Id { get; set; } = string.Empty;
    }

    private sealed class MaskNumber : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => entityType == typeof(Line) && property.Name == nameof(Line.Number) ? AthenaColumnMask.Sha256() : null;
    }
}

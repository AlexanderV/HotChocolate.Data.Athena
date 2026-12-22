using System.Reflection;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// MIX-11: the filter and the order of the base type of a hierarchy over one table (GQL-10) name the columns of its subtypes.
public class HierarchyColumnTests
{
    private const string AllKinds = "\"kind\" IN ('visit', 'sale', 'refund')";

    [InterfaceType("Event")]
    [AthenaSubtype(typeof(Visit), "visit")]
    [AthenaSubtype(typeof(Sale), "sale", "refund")]
    public abstract class Event
    {
        public int Id { get; set; }

        [AthenaDiscriminator]
        public string? Kind { get; set; }

        public string? Owner { get; set; }
    }

    public class Visit : Event
    {
        public string? Url { get; set; }

        public int Score { get; set; }

        // The same column in both subtypes: one field.
        public string? Note { get; set; }

        // The same name, another type: left out.
        public int? Clash { get; set; }

        // Not plain values: asked through the field of the subtype.
        [UseAthenaArrayArguments]
        public List<string>? Tags { get; set; }

        // What the server hid from the schema, and a name of its own.
        [GraphQLIgnore]
        public string? Secret { get; set; }

        [GraphQLName("link")]
        public string? Href { get; set; }
    }

    public class Sale : Event
    {
        public decimal Amount { get; set; }

        public string? Currency { get; set; }

        public string? Note { get; set; }

        public string? Clash { get; set; }
    }

    [InterfaceType("Record")]
    [AthenaSubtype(typeof(Entry), "entry")]
    public abstract class Record
    {
        public int Id { get; set; }

        [AthenaDiscriminator]
        public string? Kind { get; set; }
    }

    public class Entry : Record
    {
        // A partition of a subtype guards the read of the base type as well.
        [AthenaPartition]
        public string? Day { get; set; }

        public string? Text { get; set; }
    }

    [UnionType("Item")]
    [AthenaSubtype(typeof(Book), "book")]
    [AthenaSubtype(typeof(Disc), "disc")]
    public abstract class Item
    {
        public int Id { get; set; }

        [AthenaDiscriminator]
        public string? Kind { get; set; }
    }

    public class Book : Item
    {
        public int Pages { get; set; }
    }

    public class Disc : Item
    {
        public int Minutes { get; set; }
    }

    // ---- the schema

    [Fact]
    public async Task The_columns_of_the_subtypes_are_fields_of_the_filter_and_of_the_order_of_the_base_type()
    {
        var schema = await SchemaAsync();
        var filter = Block(schema, "input EventFilterInput");
        var order = Block(schema, "input EventSortInput");

        foreach (var name in new[] { "url:", "score:", "note:", "amount:", "currency:", "id:", "kind:", "owner:" })
        {
            Assert.Contains(name, filter, StringComparison.Ordinal);
        }

        foreach (var name in new[] { "url:", "score:", "note:", "amount:", "currency:", "id:" })
        {
            Assert.Contains(name, order, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_column_two_subtypes_both_declare_is_one_field_and_one_whose_type_differs_is_left_out()
    {
        var schema = await SchemaAsync();
        var filter = Block(schema, "input EventFilterInput");

        Assert.Equal(1, Count(filter, "  note:"));
        Assert.DoesNotContain("clash:", filter, StringComparison.Ordinal);
        Assert.DoesNotContain("clash:", Block(schema, "input EventSortInput"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_the_server_hid_from_the_schema_stays_hidden_and_a_name_of_its_own_is_kept()
    {
        var filter = Block(await SchemaAsync(), "input EventFilterInput");

        Assert.DoesNotContain("secret:", filter, StringComparison.Ordinal);
        Assert.Contains("link:", filter, StringComparison.Ordinal);
        Assert.DoesNotContain("href:", filter, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_is_no_plain_value_of_a_subtype_is_not_a_field_of_the_base_type()
    {
        var filter = Block(await SchemaAsync(), "input EventFilterInput");

        Assert.DoesNotContain("tags:", filter, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_partition_column_of_a_subtype_is_a_field_of_the_base_type_so_that_its_read_can_name_the_partition()
    {
        Assert.Contains("day:", Block(await SchemaAsync(), "input RecordFilterInput"), StringComparison.Ordinal);

        var refused = Rows(["id", "kind"], ["1", "entry"]);
        var json = await RunAsync(refused, "{ records { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json, StringComparison.Ordinal);
        Assert.Empty(refused.Statements);

        var runner = Rows(["id", "kind"], ["1", "entry"]);
        json = await RunAsync(runner, "{ records(where: { day: { eq: \"2024-01-01\" } }) { id } }");

        Assert.DoesNotContain("errors", json, StringComparison.Ordinal);
        Assert.Equal("SELECT \"id\", \"kind\" FROM \"records\" WHERE \"kind\" = 'entry' AND \"day\" = '2024-01-01' LIMIT 100", Assert.Single(runner.Statements));
    }

    [Fact]
    public async Task The_subtype_itself_keeps_its_own_fields_and_the_union_has_them_too()
    {
        var schema = await SchemaAsync();

        Assert.Contains("url:", Block(schema, "input VisitFilterInput"), StringComparison.Ordinal);
        Assert.Contains("pages:", Block(schema, "input ItemFilterInput"), StringComparison.Ordinal);
        Assert.Contains("minutes:", Block(schema, "input ItemFilterInput"), StringComparison.Ordinal);
    }

    // ---- the statement

    [Fact]
    public async Task A_condition_on_a_column_of_a_subtype_is_a_condition_on_the_column()
    {
        var runner = Events();

        await RunAsync(runner, "{ events(where: { url: { contains: \"a\" } }) { id } }");

        Assert.Equal($"SELECT \"id\", \"kind\" FROM \"events\" WHERE {AllKinds} AND \"url\" LIKE '%a%' ESCAPE '\\' LIMIT 100", Assert.Single(runner.Statements));
    }

    [Fact]
    public async Task Conditions_on_columns_of_several_subtypes_combine_as_any_other()
    {
        var runner = Events();

        await RunAsync(runner, "{ events(where: { or: [{ url: { contains: \"a\" } }, { amount: { gt: 5 } }], owner: { eq: \"ann\" } }) { id } }");

        Assert.Contains("(\"url\" LIKE '%a%' ESCAPE '\\' OR \"amount\" > 5)", Assert.Single(runner.Statements), StringComparison.Ordinal);
        Assert.Contains("\"owner\" = 'ann'", runner.Statements[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_field_with_a_name_of_its_own_is_the_column_of_the_property()
    {
        var runner = Events();

        await RunAsync(runner, "{ events(where: { link: { eq: \"x\" } }, order: [{ link: ASC }]) { id } }");

        Assert.EndsWith("AND \"href\" = 'x' ORDER BY \"href\" ASC LIMIT 100", Assert.Single(runner.Statements), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_rows_are_ordered_by_a_column_of_a_subtype()
    {
        var runner = Events();

        await RunAsync(runner, "{ events(order: [{ amount: DESC }, { id: ASC }]) { id } }");

        Assert.EndsWith("ORDER BY \"amount\" DESC, \"id\" ASC LIMIT 100", Assert.Single(runner.Statements), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_condition_on_a_column_of_a_subtype_applies_to_the_union_too()
    {
        var runner = Rows(["id", "kind"], ["1", "book"]);

        await RunAsync(runner, "{ items(where: { pages: { gte: 100 } }) { __typename } }");

        Assert.Contains("\"pages\" >= 100", Assert.Single(runner.Statements), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_column_of_a_subtype_that_the_client_may_not_use_is_refused()
    {
        var runner = Events();

        var json = await RunAsync(runner, "{ events(where: { url: { contains: \"a\" } }) { id } }", services: s => s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Visit.Url))));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json, StringComparison.Ordinal);
        Assert.Empty(runner.Statements);
    }

    [Fact]
    public async Task A_column_of_a_subtype_that_is_masked_is_compared_by_its_mask()
    {
        var runner = Events();

        await RunAsync(runner, "{ events(where: { url: { eq: \"x\" } }) { id } }", services: s => s.AddSingleton<IAthenaColumnMasker, UrlMasker>());

        Assert.Contains("(lower(to_hex(sha256(to_utf8(\"url\"))))) = 'x'", Assert.Single(runner.Statements), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_column_of_a_subtype_that_the_client_may_not_sort_by_is_refused()
    {
        var runner = Events();

        var json = await RunAsync(runner, "{ events(order: [{ url: ASC }]) { id } }", services: s => s.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Visit.Url))));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json, StringComparison.Ordinal);
        Assert.Empty(runner.Statements);
    }

    [Fact]
    public async Task The_where_of_an_aggregation_of_the_base_type_takes_the_columns_of_the_subtypes_too()
    {
        var runner = Rows(["k_owner", "count"], ["ann", "2"]);

        var json = await RunAsync(runner, "{ eventStats(groupBy: [OWNER], where: { url: { contains: \"a\" } }) { keys { owner } count } }");

        Assert.DoesNotContain("errors", json, StringComparison.Ordinal);
        Assert.Contains("\"url\" LIKE '%a%'", Assert.Single(runner.Statements), StringComparison.Ordinal);

        // The groups stay those of the columns of the base type.
        var grouped = await RunAsync(Rows(["k_owner", "count"], ["ann", "2"]), "{ eventStats(groupBy: [URL]) { count } }");

        Assert.Contains("errors", grouped, StringComparison.Ordinal);
    }

    // ---- the pages

    [Fact]
    public async Task The_pages_follow_the_order_by_a_column_of_a_subtype_and_the_rows_that_have_no_value_there()
    {
        // The rows that are not sales have no amount: a cursor holds NULL for them.
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"amount\" >", StringComparison.Ordinal)
                ? new AthenaResultSet(["id", "kind", "amount"], [["4", "sale", "30"]])
                : new AthenaResultSet(["id", "kind", "amount", "url"], [["1", "visit", null, "/a"], ["2", "sale", "10", null], ["3", "sale", "20", null]])
        };

        var executor = await CreateAsync(runner, configure: o => o.CursorSigningKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var json = (await executor.ExecuteAsync("{ eventPages(first: 2, order: [{ amount: ASC }]) { nodes { id } pageInfo { hasNextPage endCursor } } }")).ToJson();

        using var first = JsonDocument.Parse(json);
        var page = first.RootElement.GetProperty("data").GetProperty("eventPages");

        Assert.Equal([1, 2], page.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetInt32()));
        Assert.Contains("ORDER BY \"amount\" ASC", runner.Statements[0], StringComparison.Ordinal);

        var after = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();

        json = (await executor.ExecuteAsync($$"""{ eventPages(first: 2, after: "{{after}}", order: [{ amount: ASC }]) { nodes { id } } }""")).ToJson();

        Assert.DoesNotContain("errors", json, StringComparison.Ordinal);
        Assert.Contains("((\"amount\" > 10 OR \"amount\" IS NULL) OR (\"amount\" = 10 AND \"id\" > 2))", runner.Statements[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cursor_of_a_row_that_has_no_such_column_holds_null_and_the_page_goes_on_among_the_rows_without_a_value()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("IS NULL AND", StringComparison.Ordinal)
                ? new AthenaResultSet(["id", "kind", "amount"], [["5", "visit", null]])
                : new AthenaResultSet(["id", "kind", "amount"], [["1", "visit", null], ["2", "visit", null]])
        };

        var executor = await CreateAsync(runner, configure: o => o.CursorSigningKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var json = (await executor.ExecuteAsync("{ eventPages(first: 1, order: [{ amount: ASC }]) { pageInfo { endCursor } } }")).ToJson();

        using var first = JsonDocument.Parse(json);
        var after = first.RootElement.GetProperty("data").GetProperty("eventPages").GetProperty("pageInfo").GetProperty("endCursor").GetString();

        json = (await executor.ExecuteAsync($$"""{ eventPages(first: 1, after: "{{after}}", order: [{ amount: ASC }]) { nodes { id } } }""")).ToJson();

        Assert.DoesNotContain("errors", json, StringComparison.Ordinal);
        Assert.Contains("(\"amount\" IS NULL AND \"id\" > 1)", runner.Statements[1], StringComparison.Ordinal);
    }

    // ---- the plumbing

    private static int Count(string text, string part)
    {
        var count = 0;

        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string Block(string sdl, string header)
    {
        var start = sdl.IndexOf(header + " {", StringComparison.Ordinal);

        Assert.True(start >= 0, $"The schema has no `{header}`:{Environment.NewLine}{sdl}");

        return sdl[start..sdl.IndexOf("\n}", start, StringComparison.Ordinal)];
    }

    private static FakeRunner Rows(string[] columns, params string?[][] rows) => new() { ResultSet = new AthenaResultSet(columns, rows) };

    private static FakeRunner Events() => Rows(["id", "kind"], ["1", "visit"], ["2", "sale"]);

    private static async Task<string> SchemaAsync() => (await CreateAsync(new FakeRunner())).Schema.ToString().ReplaceLineEndings("\n");

    private static async Task<string> RunAsync(FakeRunner runner, string query, Action<IServiceCollection>? services = null)
        => (await (await CreateAsync(runner, services)).ExecuteAsync(query)).ToJson();

    private static Task<IRequestExecutor> CreateAsync(
        FakeRunner runner,
        Action<IServiceCollection>? services = null,
        Action<AthenaOptions>? configure = null)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(runner).AddAthenaGateway(configure);
        services?.Invoke(collection);

        var builder = collection
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddAthenaSorting();

        return TestGateway.BuildAsync(builder
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddType<Visit>()
            .AddType<Sale>()
            .AddType<Entry>()
            .AddType<Book>()
            .AddType<Disc>());
    }

    private sealed class Forbid(string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo info, AthenaColumnUsage used) => info.Name != property;
    }

    private sealed class UrlMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => property.Name == nameof(Visit.Url) ? AthenaColumnMask.Sha256() : null;
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [UsePaging(IncludeTotalCount = true)]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<Event>> GetEventPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, cancellationToken);

        [UseAthenaAggregation<Event>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEventStats(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Event>("events").ExecuteAsync(cancellationToken);

        [UseFiltering]
        [UseSorting]
        public IExecutable<Visit> GetVisits(IResolverContext context) => context.AthenaQuery<Visit>("events");

        [UseFiltering]
        public IExecutable<Record> GetRecords(IResolverContext context) => context.AthenaQuery<Record>("records");

        [UseFiltering]
        public IExecutable<Item> GetItems(IResolverContext context) => context.AthenaQuery<Item>("items");
    }
}

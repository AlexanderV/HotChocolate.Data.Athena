using System.Reflection;
using System.Text.Json;
using GreenDonut.Data;
using HotChocolate.Data;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// MIX-01: order by the fields of a column that holds a row.
public class NestedSortTests
{
    private readonly FakeRunner _runner = new();

    // ---- the sort type

    [Fact]
    public async Task The_sort_offers_the_fields_of_a_row_that_the_engine_orders()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();

        Assert.Contains("origin: StopSortInput", Block(sdl, "input ParcelSortInput"));
        Assert.Contains("spot: SpotSortInput", Block(sdl, "input ParcelSortInput"));

        var stop = Block(sdl, "input StopSortInput");

        foreach (var field in new[] { "city:", "zip:", "geo: GeoSortInput" })
        {
            Assert.Contains(field, stop);
        }

        Assert.Contains("lat:", Block(sdl, "input GeoSortInput"));
        Assert.Contains("lon:", Block(sdl, "input GeoSortInput"));
        Assert.Contains("x:", Block(sdl, "input SpotSortInput"));
    }

    [Fact]
    public async Task The_sort_has_no_field_of_a_row_that_the_engine_does_not_order()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();
        var sort = Block(sdl, "input ParcelSortInput");

        // A row of which no field can be ordered is not offered at all, nor are arrays of rows and the types of the framework.
        foreach (var field in new[] { "wrapped:", "stops:", "link:", "clock:", "labels:" })
        {
            Assert.DoesNotContain(field, sort);
        }

        Assert.DoesNotContain("extra:", Block(sdl, "input StopSortInput"));
        Assert.DoesNotContain("label:", Block(sdl, "input StopSortInput"));
        Assert.DoesNotContain("input WrapperSortInput", sdl);
        Assert.DoesNotContain("input UriSortInput", sdl);
    }

    [Fact]
    public async Task A_row_that_contains_itself_is_ordered_by_its_other_fields()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();

        Assert.Contains("cycle: LoopSortInput", Block(sdl, "input ParcelSortInput"));
        Assert.Contains("rank:", Block(sdl, "input LoopSortInput"));
    }

    [Fact]
    public async Task Without_the_cleanup_the_schema_is_what_Hot_Chocolate_made_of_the_entity()
    {
        var sdl = (await CreateExecutorAsync(removeUntranslatable: false)).Schema.ToString();

        Assert.Contains("extra:", Block(sdl, "input StopSortInput"));
        Assert.Contains("wrapped:", Block(sdl, "input ParcelSortInput"));
    }

    // ---- the order

    [Fact]
    public async Task A_field_of_a_row_is_a_sort_key()
    {
        await ExecuteAsync("""{ parcels(order: [{ origin: { city: ASC } }]) { id } }""");

        Assert.Equal("""SELECT "id" FROM "parcels" ORDER BY ("origin"."city") ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_direction_and_the_place_of_NULL_are_those_of_the_column()
    {
        await ExecuteAsync("""{ parcels(order: [{ origin: { city: DESC_NULLS_FIRST } }]) { id } }""");
        Assert.Equal("""SELECT "id" FROM "parcels" ORDER BY ("origin"."city") DESC NULLS FIRST LIMIT 100""", _runner.Sql);

        // A row may be null, and so is every field of it: the place of NULL is asked for even when the field is not nullable.
        await ExecuteAsync("""{ parcels(order: [{ origin: { zip: ASC_NULLS_FIRST } }]) { id } }""");
        Assert.Equal("""SELECT "id" FROM "parcels" ORDER BY ("origin"."zip_code") ASC NULLS FIRST LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_row_in_a_row_is_dereferenced_twice()
    {
        await ExecuteAsync("""{ parcels(order: [{ origin: { geo: { lat: DESC } } }]) { id } }""");

        Assert.Equal("""SELECT "id" FROM "parcels" ORDER BY ("origin"."geo"."lat") DESC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_fields_of_one_row_and_of_several_rows_are_sorted_in_the_order_they_were_written()
    {
        await ExecuteAsync(
            """
            { parcels(order: [
                { target: { city: DESC }, level: ASC },
                { origin: { zip: DESC, city: ASC } },
                { id: DESC }]) { id } }
            """);

        Assert.Equal(
            """SELECT "id" FROM "parcels" ORDER BY ("target"."city") DESC, "level" ASC, ("origin"."zip_code") DESC, ("origin"."city") ASC, "id" DESC LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_field_is_named_as_the_row_names_it()
    {
        // [AthenaColumn("zip_code")] on the field of the row.
        await ExecuteAsync("""{ parcels(order: [{ origin: { zip: ASC } }]) { id } }""");
        Assert.Contains("""("origin"."zip_code") ASC""", _runner.Sql);

        // A row whose fields have no names is read by position.
        await ExecuteAsync("""{ parcels(order: [{ spot: { y: DESC } }]) { id } }""");
        Assert.Contains("""("spot"[2]) DESC""", _runner.Sql);
    }

    [Fact]
    public async Task A_row_that_is_selected_is_not_the_name_the_key_is_sorted_by()
    {
        // The row is selected as JSON under its own name, which in ORDER BY means that select item: the key is selected as an item
        // of its own and sorted by its name.
        await ExecuteAsync("""{ parcels(order: [{ origin: { city: ASC } }]) { id origin { city zip } } }""");

        Assert.Contains("""("origin"."city") AS "athena_s1" FROM "parcels" ORDER BY "athena_s1" ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_computed_column_that_reads_the_selected_row_is_sorted_by_a_key_of_its_own()
    {
        await ExecuteAsync("""{ parcels(order: [{ originCity: ASC }]) { id origin { city } } }""");

        Assert.Contains("""("origin"."city") AS "athena_s1" FROM "parcels" ORDER BY "athena_s1" ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_filter_and_the_order_name_the_same_fields()
    {
        await ExecuteAsync("""{ parcels(where: { origin: { city: { eq: "Kyiv" } } }, order: [{ origin: { city: ASC } }]) { id } }""");

        Assert.Equal(
            """SELECT "id" FROM "parcels" WHERE "origin"."city" = 'Kyiv' ORDER BY ("origin"."city") ASC LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_page_is_cut_after_the_order()
    {
        await ExecuteAsync("""{ parcelPage(skip: 5, take: 3, order: [{ origin: { city: ASC } }]) { items { id } } }""");

        Assert.Equal("""SELECT "id" FROM "parcels" ORDER BY ("origin"."city") ASC OFFSET 5 LIMIT 4""", _runner.Sql);
    }

    // ---- rights and masks

    [Fact]
    public async Task The_column_that_holds_the_row_needs_the_right_to_be_sorted_by()
    {
        var json = await ExecuteAsync(
            """{ parcels(order: [{ origin: { city: ASC } }]) { id } }""",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Sort, nameof(Parcel.Origin))));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_column_the_user_may_sort_by_is_not_denied_by_the_right_of_another()
    {
        await ExecuteAsync(
            """{ parcels(order: [{ origin: { city: ASC } }]) { id } }""",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Sort, nameof(Parcel.Target))));

        Assert.Contains("""ORDER BY ("origin"."city") ASC""", _runner.Sql);
    }

    [Fact]
    public async Task A_masked_row_is_sorted_by_the_fields_of_its_mask()
    {
        await ExecuteAsync(
            """{ parcels(order: [{ origin: { city: ASC } }]) { id } }""",
            services => services.AddScoped<IAthenaColumnMasker>(_ => new OriginMasker()));

        // The mask is a NULL of the type of the row: every field of it is NULL, and nothing of the real rows decides the order.
        Assert.Contains("""ORDER BY ((IF(false, "origin"))."city") ASC""", _runner.Sql);
        Assert.DoesNotContain("ORDER BY (\"origin\".", _runner.Sql);
    }

    // ---- what is refused

    [Fact]
    public async Task A_field_that_is_not_ordered_by_the_engine_is_refused_when_the_schema_has_it()
    {
        var json = await ExecuteAsync("""{ parcels(order: [{ origin: { extra: ASC } }]) { id } }""", removeUntranslatable: false);

        Assert.Contains("origin.extra", json);
        Assert.Contains("does not order json", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_field_that_is_no_column_is_refused_when_the_schema_has_it()
    {
        var json = await ExecuteAsync("""{ parcels(order: [{ origin: { label: ASC } }]) { id } }""", removeUntranslatable: false);

        Assert.Contains("origin.label", json);
        Assert.Contains("not mapped to an Athena column", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_field_that_is_an_expression_is_refused_when_the_schema_has_it()
    {
        var json = await ExecuteAsync("""{ parcels(order: [{ origin: { shout: ASC } }]) { id } }""", removeUntranslatable: false);

        Assert.Contains("origin.shout", json);
        Assert.Contains("computed by an expression", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_field_with_a_converter_is_refused_when_the_schema_has_it()
    {
        var json = await ExecuteAsync("""{ parcels(order: [{ clock: { age: ASC } }]) { id } }""", removeUntranslatable: false);

        Assert.Contains("clock.age", json);
        Assert.Contains("converter", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_row_in_a_row_that_has_no_field_to_order_is_refused_when_the_schema_has_it()
    {
        var json = await ExecuteAsync("""{ parcels(order: [{ wrapped: { doc: ASC } }]) { id } }""", removeUntranslatable: false);

        Assert.Contains("wrapped.doc", json);
        Assert.Contains("does not order json", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Pages_with_a_cursor_are_not_ordered_by_a_field_of_a_row_yet()
    {
        var json = await ExecuteAsync("""{ parcelConnection(first: 2, order: [{ origin: { city: ASC } }]) { nodes { id } } }""");

        Assert.Contains(AthenaErrorCodes.InvalidCursor, json);
        Assert.Contains("origin.city", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Distinct_rows_are_not_sorted_by_a_field_of_a_row()
    {
        var sorting = new SortDefinition<Parcel>().AddAscending(p => p.Origin!.City);
        var query = Executable().Distinct().With(new QueryContext<Parcel>(p => new Parcel { Id = p.Id, Origin = p.Origin }, null, sorting));

        var error = await Assert.ThrowsAsync<GraphQLException>(async () => await query.ToListAsync());

        Assert.Equal(AthenaErrorCodes.InvalidDistinct, error.Errors[0].Code);
        Assert.Contains("origin.city", error.Message);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_groups_of_an_aggregation_are_not_ordered_by_a_field_of_a_row()
    {
        var json = await ExecuteAsync("""{ tally(order: [{ origin: { city: ASC } }]) { level } }""");

        Assert.Contains("Sorting by the nested object", json);
        Assert.Empty(_runner.Statements);
    }

    // ---- the order of a DataLoader

    [Fact]
    public async Task The_sorting_of_a_query_context_reaches_the_fields_of_a_row()
    {
        var query = Executable();

        await query.With(new QueryContext<Parcel>(null, null, new SortDefinition<Parcel>().AddDescending(p => p.Origin!.Geo!.Lat).AddAscending(p => p.Id))).ToListAsync();

        // The row is selected as JSON under its own name: the key is a select item of its own.
        Assert.Contains("""("origin"."geo"."lat") AS "athena_s1" FROM "parcels" ORDER BY "athena_s1" DESC, "id" ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_same_field_of_two_rows_is_two_keys_after_the_order_of_the_server()
    {
        var sorting = new SortDefinition<Parcel>().AddAscending(p => p.Origin!.City).AddDescending(p => p.Target!.City);

        await Executable().OrderBy(p => p.Id).With(new QueryContext<Parcel>(null, null, sorting)).ToListAsync();

        // The row is selected as JSON: the keys are select items, one for each row.
        Assert.Contains("""("origin"."city") AS "athena_s1", ("target"."city") AS "athena_s2" FROM "parcels" ORDER BY "id" ASC, "athena_s1" ASC, "athena_s2" DESC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_sorting_of_a_query_context_reads_a_masked_row_as_the_user_sees_it()
    {
        var query = Executable(services => services.AddScoped<IAthenaColumnMasker>(_ => new OriginMasker()));

        await query.With(new QueryContext<Parcel>(null, null, new SortDefinition<Parcel>().AddAscending(p => p.Origin!.City))).ToListAsync();

        Assert.Contains("""((IF(false, "origin"))."city")""", _runner.Sql);
    }

    [Fact]
    public void The_sorting_of_a_query_context_obeys_the_rights_of_the_row()
    {
        var query = Executable(services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(AthenaColumnUsage.Sort, nameof(Parcel.Origin))));

        var error = Assert.Throws<GraphQLException>(
            () => query.With(new QueryContext<Parcel>(null, null, new SortDefinition<Parcel>().AddAscending(p => p.Origin!.City))));

        Assert.Equal(AthenaErrorCodes.ColumnForbidden, error.Errors[0].Code);
    }

    [Fact]
    public void The_sorting_of_a_query_context_by_something_that_is_not_a_column_is_still_refused()
    {
        var query = Executable();

        var error = Assert.Throws<GraphQLException>(
            () => query.With(new QueryContext<Parcel>(null, null, new SortDefinition<Parcel>().AddAscending(p => p.Origin!.City!.Length))));

        Assert.Contains("not a row", error.Message);
    }

    // ---- support

    private AthenaPrestoExecutable<Parcel> Executable(Action<IServiceCollection>? services = null)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);

        services?.Invoke(collection);
        collection.AddAthenaGateway(o => o.RequirePartitionFilter = false);

        return collection.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Query<Parcel>("parcels");
    }

    private async Task<string> ExecuteAsync(string query, Action<IServiceCollection>? services = null, bool removeUntranslatable = true)
        => (await (await CreateExecutorAsync(services, removeUntranslatable)).ExecuteAsync(query)).ToJson();

    private Task<IRequestExecutor> CreateExecutorAsync(Action<IServiceCollection>? services = null, bool removeUntranslatable = true)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);

        services?.Invoke(collection);

        return TestGateway.BuildAsync(collection
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering(removeUntranslatable: removeUntranslatable)
            .AddAthenaSorting(removeUntranslatable: removeUntranslatable));
    }

    // The text of a type of the SDL, from its header to the closing brace.
    private static string Block(string sdl, string header)
    {
        var start = sdl.IndexOf(header + " {", StringComparison.Ordinal);

        Assert.True(start >= 0, $"The schema has no `{header}`:{Environment.NewLine}{sdl}");

        var end = sdl.IndexOf("\n}", start, StringComparison.Ordinal);

        return sdl[start..end];
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Parcel> GetParcels(IResolverContext context) => context.AthenaQuery<Parcel>("parcels");

        [UseOffsetPaging]
        [UseSorting]
        public Task<CollectionSegment<Parcel>> GetParcelPage(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Parcel>("parcels").ToCollectionSegmentAsync(context, cancellationToken);

        [UsePaging]
        [UseSorting]
        public Task<Connection<Parcel>> GetParcelConnection(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Parcel>("parcels").ToConnectionAsync(context, p => p.Id, cancellationToken);

        [UseSorting]
        public IExecutable<Tally> GetTally(IResolverContext context)
            => context.AthenaAggregate<Parcel, Tally>("parcels", b => b.Key(t => t.Level, p => p.Level));
    }

    public class Parcel
    {
        public string Id { get; set; } = string.Empty;

        public int Level { get; set; }

        public Stop? Origin { get; set; }

        public Stop? Target { get; set; }

        public Spot? Spot { get; set; }

        // A row of which no field can be ordered.
        public Wrapper? Wrapped { get; set; }

        public List<Stop>? Stops { get; set; }

        public Uri? Link { get; set; }

        public Loop? Cycle { get; set; }

        // A row whose only field has a converter, which does not work on the field of a row.
        public Clocked? Clock { get; set; }

        // A row whose only field is an array.
        public Tagged? Labels { get; set; }

        // A computed column that reads the row.
        [AthenaExpression("\"origin\".\"city\"")]
        public string? OriginCity { get; set; }
    }

    public class Stop
    {
        public string? City { get; set; }

        [AthenaColumn("zip_code")]
        public int Zip { get; set; }

        public Geo? Geo { get; set; }

        public JsonElement? Extra { get; set; }

        // Not a column: no setter.
        public string Label => City ?? string.Empty;

        // Computed from the columns of the table: no field of the row.
        [AthenaExpression("upper(1)")]
        public string? Shout { get; set; }
    }

    public class Geo
    {
        public double Lat { get; set; }

        public double? Lon { get; set; }
    }

    [AthenaRow(Positional = true)]
    public class Spot
    {
        public double X { get; set; }

        public double Y { get; set; }
    }

    public class Wrapper
    {
        public JsonElement? Doc { get; set; }
    }

    // The row that contains itself comes first, the field that is ordered after it.
    public class Loop
    {
        public Loop? Next { get; set; }

        public int Rank { get; set; }
    }

    public class Tagged
    {
        public List<string>? Tags { get; set; }
    }

    public class Clocked
    {
        [AthenaConverter(typeof(SecondsConverter))]
        public TimeSpan Age { get; set; }
    }

    public sealed class SecondsConverter : AthenaValueConverter<TimeSpan, long>
    {
        public override TimeSpan FromStored(long stored) => TimeSpan.FromSeconds(stored);

        public override long ToStored(TimeSpan model) => (long)model.TotalSeconds;
    }

    public class Tally
    {
        public int Level { get; set; }

        public Stop? Origin { get; set; }
    }

    private sealed class Forbid(AthenaColumnUsage usage, string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo info, AthenaColumnUsage used) => !(used == usage && info.Name == property);
    }

    private sealed class OriginMasker : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
            => entityType == typeof(Parcel) && property.Name == nameof(Parcel.Origin) ? AthenaColumnMask.Null : null;
    }
}

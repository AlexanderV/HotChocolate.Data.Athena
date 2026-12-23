using System.Text.Json;
using HotChocolate.Data;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// HC-07: what the library cannot turn into SQL is not in `where` and `order`.
public class SchemaCleanupTests
{
    private readonly FakeRunner _runner = new();

    // ---- the filter

    [Fact]
    public async Task The_filter_has_what_the_library_translates()
    {
        var filter = Block(await SdlAsync(), "input DeviceFilterInput");

        foreach (var field in new[]
        {
            "id:", "name:", "level:", "day:", "seen:", "tags:", "labels: StringMapFilterInput", "address: AddressFilterInput",
            "addresses:", "age: DurationOperationFilterInput", "matrix:", "documents:",
            "elapsed: DurationOperationFilterInput"      // TimeSpan: an interval day to second (TYPE-12), once it had no filter
        })
        {
            Assert.Contains(field, filter);
        }
    }

    [Fact]
    public async Task The_filter_has_no_property_the_library_cannot_translate()
    {
        var filter = Block(await SdlAsync(), "input DeviceFilterInput");

        foreach (var field in new[]
        {
            "raw:",         // JsonElement: the filter of Hot Chocolate offers `valueKind`, which is no column
            "payload:",     // byte[]: varbinary has no elements to ask
            "byNumber:",    // a map with keys that are numbers
            "byName:",      // a map of rows
            "prices:",      // a map of values that have no filter of the library
            "link:",        // Uri: a type of the framework that is no row
            "note:",        // [AthenaIgnore]: not a column
            "title:"        // no setter: not a column
        })
        {
            Assert.DoesNotContain(field, filter);
        }
    }

    [Fact]
    public async Task What_is_not_in_the_filter_is_still_in_the_response()
    {
        var device = Block(await SdlAsync(), "type Device");

        foreach (var field in new[] { "raw:", "payload:", "byNumber:", "link:", "elapsed:", "title:" })
        {
            Assert.Contains(field, device);
        }
    }

    [Fact]
    public async Task A_row_loses_what_the_library_cannot_translate_too()
    {
        var sdl = await SdlAsync();
        var filter = Block(sdl, "input AddressFilterInput");

        Assert.Contains("city:", filter);
        Assert.Contains("zip:", filter);
        Assert.DoesNotContain("extra:", filter);
        Assert.Contains("extra:", Block(sdl, "type Address"));
    }

    [Fact]
    public async Task An_array_of_arrays_or_of_what_is_no_row_is_asked_for_its_size_only()
    {
        var sdl = await SdlAsync();

        foreach (var type in new[] { "input ListListIntOperationFilterInput", "input ListFilterInputTypeOfJsonElementFilterInput" })
        {
            var block = Block(sdl, type);

            Assert.Contains("any:", block);

            foreach (var operation in new[] { "some:", "all:", "none:" })
            {
                Assert.DoesNotContain(operation, block);
            }
        }

        var strings = Block(sdl, "input ListStringOperationFilterInput");

        foreach (var operation in new[] { "some:", "all:", "none:", "any:" })
        {
            Assert.Contains(operation, strings);
        }
    }

    [Fact]
    public async Task A_map_has_its_filter_where_the_library_has_one_for_the_values()
    {
        var plain = Block(await SdlAsync(), "input DeviceFilterInput");

        Assert.Contains("labels: StringMapFilterInput", plain);
        Assert.Contains("counters: Int64MapFilterInput", plain);
        Assert.DoesNotContain("ids:", plain);

        // BindAthenaMap<Guid>() gives the maps of guids a filter.
        var bound = Block(await SdlAsync(configure: c => c.BindAthenaMap<Guid>()), "input DeviceFilterInput");

        Assert.Contains("ids: GuidMapFilterInput", bound);
    }

    [Fact]
    public async Task A_row_with_nothing_to_filter_by_is_left_out_whole()
    {
        var sdl = await SdlAsync();

        Assert.DoesNotContain("wrapped:", Block(sdl, "input DeviceFilterInput"));
        Assert.DoesNotContain("input WrapperFilterInput", sdl);
        Assert.Contains("wrapped:", Block(sdl, "type Device"));
    }

    [Fact]
    public async Task A_column_with_a_converter_is_filtered_by_what_it_holds()
    {
        var sdl = await SdlAsync();

        Assert.Contains("age: DurationOperationFilterInput", Block(sdl, "input DeviceFilterInput"));
        Assert.Contains("age:", Block(sdl, "input DeviceSortInput"));
    }

    // ---- the sort

    [Fact]
    public async Task The_sort_has_the_columns_the_engine_orders()
    {
        var sort = Block(await SdlAsync(), "input DeviceSortInput");

        foreach (var field in new[] { "id:", "name:", "level:", "day:", "seen:", "age:" })
        {
            Assert.Contains(field, sort);
        }
    }

    [Fact]
    public async Task The_sort_has_neither_json_nor_what_is_no_column_nor_a_row_without_a_field_to_order()
    {
        var sort = Block(await SdlAsync(), "input DeviceSortInput");

        foreach (var field in new[] { "raw:", "link:", "note:", "title:", "wrapped:" })
        {
            Assert.DoesNotContain(field, sort);
        }
    }

    [Fact]
    public async Task A_row_is_ordered_by_its_fields_that_the_engine_orders()
    {
        var sdl = await SdlAsync();

        Assert.Contains("address: AddressSortInput", Block(sdl, "input DeviceSortInput"));

        var address = Block(sdl, "input AddressSortInput");

        Assert.Contains("city:", address);
        Assert.Contains("zip:", address);
        Assert.DoesNotContain("extra:", address);
    }

    [Fact]
    public async Task The_sort_types_of_what_is_no_row_are_gone_with_their_fields()
    {
        var sdl = await SdlAsync();

        Assert.DoesNotContain("input WrapperSortInput", sdl);
        Assert.DoesNotContain("input UriSortInput", sdl);
    }

    // ---- a date has no time of day

    [Fact]
    public async Task A_date_has_no_hour_in_its_filter_and_a_span_of_days_for_inLast()
    {
        var sdl = await SdlAsync();
        var date = Block(sdl, "input LocalDateOperationFilterInput");

        Assert.Contains("year:", date);
        Assert.Contains("sameDayAs:", date);
        Assert.Contains("inLast: RelativeDateSpanInput", date);
        Assert.Contains("inNext: RelativeDateSpanInput", date);
        Assert.DoesNotContain("hour:", date);
        Assert.DoesNotContain("sameHourAs:", date);

        var span = Block(sdl, "input RelativeDateSpanInput");

        Assert.Contains("years:", span);
        Assert.Contains("months:", span);
        Assert.Contains("days:", span);
        Assert.DoesNotContain("hours:", span);
        Assert.DoesNotContain("minutes:", span);
        Assert.DoesNotContain("seconds:", span);
    }

    [Fact]
    public async Task A_moment_keeps_its_hour_and_its_time_of_day()
    {
        var sdl = await SdlAsync();
        var moment = Block(sdl, "input DateTimeOperationFilterInput");

        Assert.Contains("hour:", moment);
        Assert.Contains("sameHourAs:", moment);
        Assert.Contains("inLast: RelativeTimeSpanInput", moment);
        Assert.Contains("hours:", Block(sdl, "input RelativeTimeSpanInput"));
    }

    // ---- what the client asks for

    [Theory]
    [InlineData("""{ devices(where: { raw: { valueKind: { eq: STRING } } }) { id } }""")]
    [InlineData("""{ devices(where: { payload: { some: { eq: 1 } } }) { id } }""")]
    [InlineData("""{ devices(where: { byNumber: { some: { key: { eq: 1 } } } }) { id } }""")]
    [InlineData("""{ devices(where: { matrix: { some: { some: { eq: 1 } } } }) { id } }""")]
    [InlineData("""{ devices(where: { day: { hour: [1] } }) { id } }""")]
    [InlineData("""{ devices(where: { day: { sameHourAs: "2024-03-15" } }) { id } }""")]
    [InlineData("""{ devices(where: { day: { inLast: { hours: 3 } } }) { id } }""")]
    [InlineData("""{ devices(order: [{ raw: ASC }]) { id } }""")]
    [InlineData("""{ devices(order: [{ address: { extra: ASC } }]) { id } }""")]
    [InlineData("""{ devices(order: [{ wrapped: { doc: ASC } }]) { id } }""")]
    public async Task A_query_for_what_the_schema_does_not_have_fails_validation_before_anything_is_sent(string query)
    {
        var json = await ExecuteAsync(query);

        Assert.True(json.Contains("\"errors\""), json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task What_stays_is_translated_as_before()
    {
        var json = await ExecuteAsync(
            """
            { devices(
                where: { address: { city: { eq: "Kyiv" } }, tags: { some: { eq: "a" } }, labels: { hasKey: "k" }, day: { inLast: { days: 3 } } }
                order: [{ level: DESC }]) { id } }
            """);

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            """SELECT "id" FROM "devices" WHERE "address"."city" = 'Kyiv' AND any_match("tags", x -> x = 'a') AND contains(map_keys("labels"), 'k') AND ("day" >= current_date - INTERVAL '3' DAY AND "day" <= current_date) ORDER BY "level" DESC LIMIT 100""",
            _runner.Sql);
    }

    // ---- the switch

    [Fact]
    public async Task Without_the_cleanup_the_schema_is_what_Hot_Chocolate_made_of_the_entity()
    {
        var sdl = await SdlAsync(removeUntranslatable: false);
        var filter = Block(sdl, "input DeviceFilterInput");

        foreach (var field in new[] { "raw:", "payload:", "byNumber:", "byName:", "link:", "note:" })
        {
            Assert.Contains(field, filter);
        }

        Assert.Contains("hour:", Block(sdl, "input LocalDateOperationFilterInput"));
        Assert.Contains("address:", Block(sdl, "input DeviceSortInput"));
        Assert.Contains("raw:", Block(sdl, "input DeviceSortInput"));
        Assert.Contains("inLast: RelativeTimeSpanInput", Block(sdl, "input LocalDateOperationFilterInput"));
    }

    [Theory]
    [InlineData("""{ devices(where: { raw: { valueKind: { eq: STRING } } }) { id } }""", "not mapped to an Athena column")]
    [InlineData("""{ devices(where: { payload: { some: { eq: 1 } } }) { id } }""", "is not supported for Athena")]
    [InlineData("""{ devices(where: { day: { hour: [1] } }) { id } }""", "A date has no hour")]
    [InlineData("""{ devices(where: { day: { sameHourAs: "2024-03-15" } }) { id } }""", "A date has no hour")]
    [InlineData("""{ devices(where: { day: { inLast: { hours: 3 } } }) { id } }""", "A date has no time of day")]
    [InlineData("""{ devices(where: { day: { inNext: { minutes: 3 } } }) { id } }""", "A date has no time of day")]
    public async Task Without_the_cleanup_the_library_still_refuses_them_when_asked(string query, string message)
    {
        var json = await ExecuteAsync(query, removeUntranslatable: false);

        Assert.Contains(message, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_sort_of_Hot_Chocolate_without_AddAthenaSorting_is_left_as_it_is()
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering()
            .AddSorting());

        var sort = Block(executor.Schema.ToString(), "input DeviceSortInput");

        Assert.Contains("raw:", sort);
        Assert.Contains("address:", sort);
    }

    // ---- support

    private async Task<string> SdlAsync(Action<HotChocolate.Data.Filters.IFilterConventionDescriptor>? configure = null, bool removeUntranslatable = true)
        => (await CreateExecutorAsync(configure, removeUntranslatable)).Schema.ToString();

    private async Task<string> ExecuteAsync(string query, bool removeUntranslatable = true)
        => (await (await CreateExecutorAsync(null, removeUntranslatable)).ExecuteAsync(query)).ToJson();

    private Task<IRequestExecutor> CreateExecutorAsync(Action<HotChocolate.Data.Filters.IFilterConventionDescriptor>? configure, bool removeUntranslatable)
        => TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddAthenaFiltering(configure, removeUntranslatable: removeUntranslatable)
            .AddAthenaSorting(removeUntranslatable: removeUntranslatable));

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
        public IExecutable<Device> GetDevices(IResolverContext context) => context.AthenaQuery<Device>("devices");
    }

    public class Device
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public int Level { get; set; }

        public DateOnly Day { get; set; }

        public DateTime Seen { get; set; }

        public List<string> Tags { get; set; } = [];

        public Dictionary<string, string>? Labels { get; set; }

        public Dictionary<string, long>? Counters { get; set; }

        public Dictionary<string, Guid>? Ids { get; set; }

        public Address? Address { get; set; }

        public List<Address>? Addresses { get; set; }

        // A row whose only field is one the library cannot translate.
        public Wrapper? Wrapped { get; set; }

        public List<List<int>>? Matrix { get; set; }

        public List<JsonElement>? Documents { get; set; }

        // What the library does not translate.
        public JsonElement? Raw { get; set; }

        public byte[]? Payload { get; set; }

        public Dictionary<int, string>? ByNumber { get; set; }

        public Dictionary<string, Address>? ByName { get; set; }

        public Dictionary<string, decimal>? Prices { get; set; }

        public Uri? Link { get; set; }

        public TimeSpan Elapsed { get; set; }

        [AthenaIgnore]
        public string? Note { get; set; }

        public string Title => Name ?? Id;

        // A type the library does not read as a scalar, stored as the seconds it holds: compared as a number.
        [AthenaConverter(typeof(SecondsConverter))]
        public TimeSpan Age { get; set; }
    }

    public class Address
    {
        public string? City { get; set; }

        public int Zip { get; set; }

        public JsonElement? Extra { get; set; }
    }

    public class Wrapper
    {
        public JsonElement? Doc { get; set; }
    }

    public sealed class SecondsConverter : AthenaValueConverter<TimeSpan, long>
    {
        public override TimeSpan FromStored(long stored) => TimeSpan.FromSeconds(stored);

        public override long ToStored(TimeSpan model) => (long)model.TotalSeconds;
    }
}

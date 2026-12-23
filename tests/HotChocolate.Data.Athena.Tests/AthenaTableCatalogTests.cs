using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// HC-10: the definitions of the tables come from the catalog, with the API of Athena, and are kept for a while
public class AthenaTableCatalogTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly ManualTime _time = new();
    private readonly AthenaOptions _options = new() { Database = "sales" };

    [Fact]
    public async Task A_table_is_read_with_its_columns_its_partition_keys_and_the_columns_the_library_does_not_read()
    {
        SetTable(
            "orders",
            [Col("id", "string"), Col("amount", "decimal(10,2)"), Col("span", "interval year to month"), Col("tags", "array<string>")],
            [Col("day", "string")]);

        var definition = await Catalog().GetTableAsync(new AthenaTable("orders"));

        Assert.Equal(new AthenaTable("orders", "sales"), definition.Table);
        Assert.Equal(["id", "amount", "tags", "day"], definition.Columns.Select(c => c.Name));
        Assert.Equal([false, false, false, true], definition.Columns.Select(c => c.IsPartition));
        Assert.Equal(AthenaTypeKind.Decimal, definition.Columns[1].Type.Kind);
        Assert.Equal(["span"], definition.Unsupported);
    }

    // TYPE-12: the interval of days to milliseconds is a column the library reads, the interval of months stays out
    [Fact]
    public async Task A_column_of_intervals_of_days_is_read_and_one_of_months_is_left_out()
    {
        SetTable(
            "jobs",
            [Col("id", "string"), Col("span", "interval day to second"), Col("age", "interval year to month")],
            [Col("day", "string")]);

        var definition = await Catalog().GetTableAsync(new AthenaTable("jobs"));

        Assert.Equal(["id", "span", "day"], definition.Columns.Select(c => c.Name));
        Assert.Equal(AthenaTypeKind.IntervalDayToSecond, definition.Columns[1].Type.Kind);
        Assert.Equal(["age"], definition.Unsupported);
    }

    [Fact]
    public async Task The_request_names_the_catalog_the_database_the_table_and_the_workgroup()
    {
        _options.WorkGroup = "wg";
        SetTable("orders", [Col("id", "string")], []);

        await Catalog().GetTableAsync(new AthenaTable("orders"));
        await Catalog().GetTableAsync(new AthenaTable("events", "marketing", "other"));

        await _athena.Received(1).GetTableMetadataAsync(
            Arg.Is<GetTableMetadataRequest>(r => r.CatalogName == "AwsDataCatalog" && r.DatabaseName == "sales" && r.TableName == "orders" && r.WorkGroup == "wg"),
            Arg.Any<CancellationToken>());
        await _athena.Received(1).GetTableMetadataAsync(
            Arg.Is<GetTableMetadataRequest>(r => r.CatalogName == "other" && r.DatabaseName == "marketing" && r.TableName == "events"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_catalog_of_the_options_is_the_one_asked_for_a_table_without_one()
    {
        _options.Catalog = "s3tables";
        SetTable("orders", [Col("id", "string")], []);

        await Catalog().GetTableAsync(new AthenaTable("orders"));

        await _athena.Received(1).GetTableMetadataAsync(Arg.Is<GetTableMetadataRequest>(r => r.CatalogName == "s3tables"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_table_without_a_database_needs_the_database_of_the_options()
    {
        _options.Database = null;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Catalog().GetTableAsync(new AthenaTable("orders")));

        Assert.Contains("`orders`", ex.Message);
        Assert.Contains(nameof(AthenaOptions.Database), ex.Message);
        await _athena.DidNotReceive().GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_definition_is_kept_for_the_time_of_the_options_and_read_again_after_it()
    {
        _options.CatalogCacheTime = TimeSpan.FromMinutes(5);
        SetTable("orders", [Col("id", "string")], []);
        var catalog = Catalog();

        var first = await catalog.GetTableAsync(new AthenaTable("orders"));
        _time.Advance(TimeSpan.FromMinutes(4));
        var second = await catalog.GetTableAsync(new AthenaTable("orders", "sales"));

        Assert.Same(first, second);
        await _athena.Received(1).GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>());

        _time.Advance(TimeSpan.FromMinutes(2));
        SetTable("orders", [Col("id", "string"), Col("qty", "int")], []);
        var third = await catalog.GetTableAsync(new AthenaTable("orders"));

        Assert.Equal(["id", "qty"], third.Columns.Select(c => c.Name));
        await _athena.Received(2).GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Zero_time_reads_the_catalog_every_time()
    {
        _options.CatalogCacheTime = TimeSpan.Zero;
        SetTable("orders", [Col("id", "string")], []);
        var catalog = Catalog();

        await catalog.GetTableAsync(new AthenaTable("orders"));
        await catalog.GetTableAsync(new AthenaTable("orders"));

        await _athena.Received(2).GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Calls_at_the_same_time_read_the_table_once()
    {
        SetTable("orders", [Col("id", "string")], []);
        var catalog = Catalog();

        var definitions = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => catalog.GetTableAsync(new AthenaTable("orders"))));

        Assert.All(definitions, d => Assert.Same(definitions[0], d));
        await _athena.Received(1).GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Invalidate_makes_the_next_call_read_the_catalog()
    {
        SetTable("orders", [Col("id", "string")], []);
        var catalog = Catalog();

        await catalog.GetTableAsync(new AthenaTable("orders"));
        catalog.Invalidate();
        await catalog.GetTableAsync(new AthenaTable("orders"));

        await _athena.Received(2).GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failure_is_not_kept_and_says_which_table_it_was()
    {
        _athena.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<GetTableMetadataResponse>(_ => throw new MetadataException("Table not found"));
        var catalog = Catalog();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.GetTableAsync(new AthenaTable("orders")));

        Assert.Contains("`sales.orders`", ex.Message);
        Assert.Contains("Table not found", ex.Message);
        Assert.IsType<MetadataException>(ex.InnerException);

        SetTable("orders", [Col("id", "string")], []);

        Assert.Single((await catalog.GetTableAsync(new AthenaTable("orders"))).Columns);
    }

    [Fact]
    public async Task A_table_with_no_column_the_library_reads_is_an_error()
    {
        SetTable("odd", [Col("span", "interval year to month")], []);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Catalog().GetTableAsync(new AthenaTable("odd")));

        Assert.Contains("`sales.odd`", ex.Message);
    }

    [Fact]
    public async Task The_tables_of_a_database_are_read_page_by_page_and_those_without_a_readable_column_are_left_out()
    {
        _athena.ListTableMetadataAsync(Arg.Any<ListTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new ListTableMetadataResponse
                {
                    NextToken = "page-2",
                    TableMetadataList = [Table("orders", [Col("id", "string")], []), Table("odd", [Col("span", "interval year to month")], [])]
                },
                new ListTableMetadataResponse
                {
                    TableMetadataList = [Table("events", [Col("id", "bigint")], [Col("day", "string")])]
                });

        var tables = await Catalog().ListTablesAsync();

        Assert.Equal([new AthenaTable("orders", "sales"), new AthenaTable("events", "sales")], tables.Select(t => t.Table));
        Assert.True(tables[1].Columns[1].IsPartition);
        await _athena.Received(1).ListTableMetadataAsync(Arg.Is<ListTableMetadataRequest>(r => r.NextToken == null && r.DatabaseName == "sales" && r.MaxResults == 50), Arg.Any<CancellationToken>());
        await _athena.Received(1).ListTableMetadataAsync(Arg.Is<ListTableMetadataRequest>(r => r.NextToken == "page-2"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_list_of_tables_is_read_every_time_and_not_kept()
    {
        _athena.ListTableMetadataAsync(Arg.Any<ListTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListTableMetadataResponse { TableMetadataList = [Table("t", [Col("id", "string")], [])] });
        var catalog = Catalog();

        await catalog.ListTablesAsync();
        await catalog.ListTablesAsync();

        await _athena.Received(2).ListTableMetadataAsync(Arg.Any<ListTableMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_tables_of_another_database_and_catalog_are_asked_by_name()
    {
        _athena.ListTableMetadataAsync(Arg.Any<ListTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListTableMetadataResponse { TableMetadataList = [Table("t", [Col("id", "string")], [])] });

        var tables = await Catalog().ListTablesAsync("marketing", "other");

        Assert.Equal(new AthenaTable("t", "marketing", "other"), tables[0].Table);
        await _athena.Received(1).ListTableMetadataAsync(
            Arg.Is<ListTableMetadataRequest>(r => r.DatabaseName == "marketing" && r.CatalogName == "other"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_tables_of_nothing_need_a_database()
    {
        _options.Database = null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Catalog().ListTablesAsync());
    }

    [Fact]
    public async Task The_databases_are_read_page_by_page()
    {
        _athena.ListDatabasesAsync(Arg.Any<ListDatabasesRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new ListDatabasesResponse { NextToken = "n", DatabaseList = [new Database { Name = "sales" }, new Database { Name = "marketing" }] },
                new ListDatabasesResponse { DatabaseList = [new Database { Name = "logs" }] });

        Assert.Equal(["sales", "marketing", "logs"], await Catalog().ListDatabasesAsync());
    }

    [Fact]
    public async Task A_failure_of_the_listing_says_what_was_read()
    {
        _athena.ListDatabasesAsync(Arg.Any<ListDatabasesRequest>(), Arg.Any<CancellationToken>())
            .Returns<ListDatabasesResponse>(_ => throw new InvalidRequestException("no access"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Catalog().ListDatabasesAsync());

        Assert.Contains("databases", ex.Message);
        Assert.Contains("no access", ex.Message);
    }

    [Fact]
    public async Task The_time_the_definitions_are_kept_cannot_be_negative()
    {
        var services = new ServiceCollection()
            .AddSingleton(Substitute.For<IAthenaQueryRunner>())
            .AddSingleton(_athena)
            .AddAthenaGateway(o => o.CatalogCacheTime = TimeSpan.FromSeconds(-1))
            .BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<AthenaOptions>>().Value);

        Assert.Contains(nameof(AthenaOptions.CatalogCacheTime), ex.Message);
        await Task.CompletedTask;
    }

    [Fact]
    public void The_catalog_of_the_gateway_is_one_for_the_application()
    {
        var services = new ServiceCollection()
            .AddSingleton(Substitute.For<IAthenaQueryRunner>())
            .AddSingleton(_athena)
            .AddAthenaGateway()
            .BuildServiceProvider();

        Assert.Same(services.GetRequiredService<IAthenaTableCatalog>(), services.CreateScope().ServiceProvider.GetRequiredService<IAthenaTableCatalog>());
    }

    private AthenaTableCatalog Catalog() => new(_athena, Options.Create(_options), _time);

    private static Column Col(string name, string type) => new() { Name = name, Type = type };

    private static TableMetadata Table(string name, List<Column> columns, List<Column> partitions)
        => new() { Name = name, Columns = columns, PartitionKeys = partitions };

    private void SetTable(string name, List<Column> columns, List<Column> partitions)
        => _athena.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetTableMetadataResponse { TableMetadata = Table(name, columns, partitions) });

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

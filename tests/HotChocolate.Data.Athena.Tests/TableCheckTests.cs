using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace HotChocolate.Data.Athena.Tests;

// API-07
public class TableCheckTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly AthenaOptions _options = new() { Database = "zoo", WorkGroup = "reports" };

    [Fact]
    public async Task An_entity_that_fits_its_table_has_no_findings()
    {
        Returns(Table());

        Assert.Empty(await CheckAsync<Event>("events"));
        await _athena.Received(1).GetTableMetadataAsync(
            Arg.Is<GetTableMetadataRequest>(r =>
                r.CatalogName == "AwsDataCatalog" && r.DatabaseName == "zoo" && r.TableName == "events" && r.WorkGroup == "reports"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_catalog_and_the_database_of_the_table_are_used()
    {
        _options.Catalog = "other";
        Returns(Table());

        await CheckAsync<Event>(new AthenaTable("events", "lake", "s3tablescatalog/bucket"));
        await CheckAsync<Event>("events");

        await _athena.Received(1).GetTableMetadataAsync(
            Arg.Is<GetTableMetadataRequest>(r => r.CatalogName == "s3tablescatalog/bucket" && r.DatabaseName == "lake"),
            Arg.Any<CancellationToken>());
        await _athena.Received(1).GetTableMetadataAsync(
            Arg.Is<GetTableMetadataRequest>(r => r.CatalogName == "other" && r.DatabaseName == "zoo"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_table_without_a_database_is_found()
    {
        _options.Database = null;

        Assert.Contains("has no database", Assert.Single(await CheckAsync<Event>("events")));
        await _athena.DidNotReceive().GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_table_that_cannot_be_read_is_found()
    {
        _athena.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new MetadataException("Table events not found"));

        Assert.Equal(
            ["The table `zoo.events` of `Event` could not be read: Table events not found"],
            await CheckAsync<Event>("events"));
    }

    [Fact]
    public async Task A_missing_column_is_found()
    {
        Returns(Table(t => t.Columns.RemoveAll(c => c.Name == "user_name")));

        Assert.Equal(
            ["The table `zoo.events` has no column `user_name` that `Event.UserName` is mapped to."],
            await CheckAsync<Event>("events"));
    }

    [Theory]
    [InlineData("id", "bigint", "the column is an integer value, the property expects text or json or uuid.")]
    [InlineData("count", "bigint", "values beyond 32 bits do not fit.")]
    [InlineData("count", "string", "the column is a text value, the property expects integer.")]
    [InlineData("ratio", "double", "the values lose precision.")]
    [InlineData("price", "decimal(38,9)", "System.Decimal holds 28 digits, use AthenaDecimal.")]
    [InlineData("price", "double", "the column is a floating value, the property expects decimal or integer.")]
    [InlineData("at", "date", "the column is a date value, the property expects timestamp.")]
    [InlineData("tags", "string", "the column is a text value, the property expects complex or json.")]
    [InlineData("payload", "string", "the column is a text value, the property expects binary.")]
    [InlineData("kind", "int", "the column is an integer value, the property expects text.")]
    [InlineData("level", "varchar(10)", "the column is a text value, the property expects integer.")]
    [InlineData("active", "tinyint", "the column is an integer value, the property expects boolean.")]
    [InlineData("day", "timestamp", "the column is a timestamp value, the property expects date.")]
    public async Task A_type_that_does_not_fit_is_found(string column, string type, string reason)
    {
        Returns(Table(t => t.Columns.Concat(t.PartitionKeys).Single(c => c.Name == column).Type = type));

        var finding = Assert.Single(await CheckAsync<Event>("events"));

        Assert.EndsWith(reason, finding);
        Assert.Contains($"the column `{column}` of `zoo.events` ({type})", finding);
    }

    [Theory]
    [InlineData("id", "varchar(36)")]
    [InlineData("id", "char(36)")]
    [InlineData("count", "smallint")]
    [InlineData("count", "INTEGER")]
    [InlineData("ratio", "real")]
    [InlineData("price", "decimal(28,4)")]
    [InlineData("price", "bigint")]
    [InlineData("at", "timestamp with time zone")]
    [InlineData("at", "timestamp(6)")]
    [InlineData("tags", "array<string>")]
    [InlineData("tags", "json")]
    [InlineData("payload", "varbinary")]
    [InlineData("big", "decimal(38,9)")]
    [InlineData("uid", "uuid")]
    [InlineData("uid", "string")]
    // A type the checker does not know is left alone.
    [InlineData("count", "hyperloglog")]
    public async Task Types_that_fit_are_accepted(string column, string type)
    {
        Returns(Table(t => t.Columns.Single(c => c.Name == column).Type = type));

        Assert.Empty(await CheckAsync<Event>("events"));
    }

    // TYPE-05: the column holds what the converter stores, not the type of the property.
    [Theory]
    [InlineData("bigint", true)]
    [InlineData("timestamp", false)]
    public async Task A_converted_property_is_compared_by_the_type_the_column_holds(string type, bool fits)
    {
        Returns(new TableMetadata
        {
            Name = "ticks",
            Columns = [new Column { Name = "id", Type = "string" }, new Column { Name = "at", Type = type }]
        });

        var findings = await CheckAsync<Tick>("ticks");

        Assert.Equal(fits, findings.Count == 0);

        if (!fits)
        {
            Assert.Contains("(Int64)", Assert.Single(findings));
        }
    }

    [Fact]
    public async Task Types_are_not_compared_when_turned_off()
    {
        _options.TableCheck.CheckTypes = false;
        Returns(Table(t => t.Columns.Single(c => c.Name == "count").Type = "string"));

        Assert.Empty(await CheckAsync<Event>("events"));
    }

    [Fact]
    public async Task A_partition_key_without_the_attribute_is_found()
    {
        Returns(Table(t => t.PartitionKeys.Add(new Column { Name = "kind", Type = "string" })));

        Assert.Equal(
            ["`kind` is a partition key of `zoo.events`, but `Event.Kind` has no [AthenaPartition]: a filter by it does not count as a partition filter."],
            await CheckAsync<Event>("events"));
    }

    [Fact]
    public async Task A_partition_attribute_on_a_plain_column_is_found()
    {
        Returns(Table(t =>
        {
            t.Columns.Add(t.PartitionKeys[0]);
            t.PartitionKeys = [new Column { Name = "region", Type = "string" }];
        }));

        var findings = await CheckAsync<Event>("events");

        Assert.Equal(2, findings.Count);
        Assert.Contains("is partitioned by `region`, but `Event` maps none of these columns", findings[0]);
        Assert.Contains("`Event.Day` has [AthenaPartition], but `day` is not a partition key of `zoo.events`", findings[1]);
    }

    [Fact]
    public async Task The_partitions_of_an_Iceberg_table_are_not_expected_among_the_partition_keys()
    {
        Returns(Table(t =>
        {
            t.Columns.Add(t.PartitionKeys[0]);
            t.PartitionKeys = [];
            t.Parameters = new Dictionary<string, string> { ["table_type"] = "ICEBERG" };
        }));

        Assert.Empty(await CheckAsync<Event>("events", timeTravel: true));
    }

    [Fact]
    public async Task Time_travel_over_a_table_that_is_not_Iceberg_is_found()
    {
        Returns(Table());

        Assert.Equal(
            ["The table `zoo.events` of `Event` is not an Iceberg table: `asOf` and `asOfVersion` do not work for it."],
            await CheckAsync<Event>("events", timeTravel: true));
    }

    // COST-09
    [Fact]
    public async Task A_partition_transform_needs_an_Iceberg_table()
    {
        TableMetadata Hidden(bool iceberg) => new()
        {
            Name = "clicks",
            Columns = [new Column { Name = "id", Type = "string" }, new Column { Name = "ts", Type = "timestamp" }],
            Parameters = new Dictionary<string, string> { ["table_type"] = iceberg ? "ICEBERG" : "EXTERNAL_TABLE" }
        };

        Returns(Hidden(iceberg: true));
        Assert.Empty(await CheckAsync<Click>("clicks"));

        Returns(Hidden(iceberg: false));
        Assert.Contains(
            "`Click.Ts` declares the partition transform Day, but `zoo.clicks` is not an Iceberg table: only Iceberg tables have hidden partitions.",
            await CheckAsync<Click>("clicks"));
    }

    // ---- at startup

    [Theory]
    [InlineData(AthenaStartupCheckMode.Off, 0)]
    [InlineData(AthenaStartupCheckMode.Warn, 2)]
    public async Task The_registered_tables_are_checked_at_startup(AthenaStartupCheckMode mode, int calls)
    {
        Returns(Table(t => t.Columns.Clear()));

        await StartAsync(mode);

        await _athena.Received(calls).GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Findings_stop_the_start_in_fail_mode()
    {
        Returns(Table(t => t.Columns.RemoveAll(c => c.Name == "count")));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(AthenaStartupCheckMode.Fail));

        Assert.StartsWith("The Athena table check failed:", exception.Message);
        Assert.Contains("The table `zoo.events` has no column `count`", exception.Message);
        Assert.Contains("The table `zoo.archive` has no column `count`", exception.Message);
    }

    private async Task StartAsync(AthenaStartupCheckMode mode)
    {
        using var services = new ServiceCollection()
            .AddSingleton(_athena)
            .AddAthenaGateway(o =>
            {
                o.Database = "zoo";
                o.TableCheck.Mode = mode;
            })
            .AddAthenaTableCheck<Event>("events")
            .AddAthenaTableCheck<Event>("archive")
            .BuildServiceProvider();

        foreach (var service in services.GetServices<IHostedService>())
        {
            await service.StartAsync(CancellationToken.None);
        }
    }

    private Task<IReadOnlyList<string>> CheckAsync<T>(AthenaTable table, bool timeTravel = false)
        => new AthenaTableChecker(_athena, Options.Create(_options), [new AthenaTableRegistration(typeof(T), table, timeTravel)])
            .CheckAsync();

    private void Returns(TableMetadata table)
        => _athena.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetTableMetadataResponse { TableMetadata = table });

    private static TableMetadata Table(Action<TableMetadata>? change = null)
    {
        var table = new TableMetadata
        {
            Name = "events",
            Columns =
            [
                new Column { Name = "id", Type = "string" },
                new Column { Name = "user_name", Type = "string" },
                new Column { Name = "count", Type = "int" },
                new Column { Name = "ratio", Type = "float" },
                new Column { Name = "price", Type = "decimal(10,2)" },
                new Column { Name = "big", Type = "decimal(38,0)" },
                new Column { Name = "at", Type = "timestamp" },
                new Column { Name = "tags", Type = "array<string>" },
                new Column { Name = "payload", Type = "binary" },
                new Column { Name = "kind", Type = "string" },
                new Column { Name = "level", Type = "int" },
                new Column { Name = "active", Type = "boolean" },
                new Column { Name = "uid", Type = "string" },
                new Column { Name = "not_mapped", Type = "string" }
            ],
            PartitionKeys = [new Column { Name = "day", Type = "date" }],
            Parameters = new Dictionary<string, string> { ["EXTERNAL"] = "TRUE" }
        };

        change?.Invoke(table);
        return table;
    }

    public class Tick
    {
        public string Id { get; set; } = string.Empty;

        [AthenaConverter(typeof(AthenaEpochMillisecondsConverter))]
        public DateTimeOffset At { get; set; }
    }

    public class Click
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition(Transform = AthenaPartitionTransform.Day)]
        public DateTime Ts { get; set; }
    }

    public enum Kind
    {
        View,
        Click
    }

    [AthenaEnum(AthenaEnumStorage.Number)]
    public enum Level
    {
        Low,
        High
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn("user_name")]
        public string? UserName { get; set; }

        public int Count { get; set; }

        public float? Ratio { get; set; }

        public decimal Price { get; set; }

        public AthenaDecimal? Big { get; set; }

        public DateTimeOffset At { get; set; }

        public List<string>? Tags { get; set; }

        public byte[]? Payload { get; set; }

        public Kind Kind { get; set; }

        public Level Level { get; set; }

        public bool Active { get; set; }

        public Guid Uid { get; set; }

        [AthenaPartition]
        public DateOnly Day { get; set; }

        // Not a column of the table.
        [AthenaExpression("upper(id)")]
        public string? Upper { get; set; }

        [AthenaIgnore]
        public string? Local { get; set; }
    }
}

using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// COST-12: the partitions of a table as data: the columns, the projection and the values that exist.
public class PartitionMetadataTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly List<GetTableMetadataRequest> _metadataRequests = [];
    private readonly List<StartQueryExecutionRequest> _starts = [];

    public PartitionMetadataTests()
    {
        Table(
            [("year", "string"), ("month", "string")],
            new Dictionary<string, string>());

        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _starts.Add(call.Arg<StartQueryExecutionRequest>());
                return new StartQueryExecutionResponse { QueryExecutionId = "q-1" };
            });
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    StatementType = StatementType.DML,
                    Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED }
                }
            });
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse
            {
                ResultSet = new ResultSet
                {
                    ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [new ColumnInfo { Name = "year" }, new ColumnInfo { Name = "month" }] },
                    Rows = [Row("year", "month"), Row("2024", "02"), Row("2024", "01")]
                }
            });
    }

    // ---- the table

    [Fact]
    public async Task The_partition_columns_come_with_their_types()
    {
        var table = await Runner().GetPartitionTableAsync("shop.sales", null);

        Assert.Equal(["year", "month"], table.Columns.Select(c => c.Name));
        Assert.Equal(["string", "string"], table.Columns.Select(c => c.Type));
        Assert.False(table.ProjectionEnabled);
        Assert.All(table.Columns, c => Assert.Null(c.Projection));
        Assert.False(table.IsIceberg);

        var request = Assert.Single(_metadataRequests);
        Assert.Equal("AwsDataCatalog", request.CatalogName);
        Assert.Equal("shop", request.DatabaseName);
        Assert.Equal("sales", request.TableName);
    }

    [Fact]
    public async Task The_projection_of_every_column_is_read()
    {
        Table(
            [("region", "string"), ("seq", "int"), ("day", "date"), ("device", "string")],
            new Dictionary<string, string>
            {
                ["projection.enabled"] = "true",
                ["storage.location.template"] = "s3://logs/${region}/${seq}/${day}/",
                ["projection.region.type"] = "enum",
                ["projection.region.values"] = "eu, us ,ap",
                ["projection.seq.type"] = "integer",
                ["projection.seq.range"] = "1,100",
                ["projection.seq.interval"] = "1",
                ["projection.seq.digits"] = "3",
                ["projection.day.type"] = "date",
                ["projection.day.range"] = "2020-01-01,NOW",
                ["projection.day.format"] = "yyyy-MM-dd",
                ["projection.day.interval"] = "1",
                ["projection.day.interval.unit"] = "DAYS",
                ["projection.device.type"] = "injected"
            });

        var table = await Runner().GetPartitionTableAsync("shop.logs", null);

        Assert.True(table.ProjectionEnabled);
        Assert.Equal("s3://logs/${region}/${seq}/${day}/", table.LocationTemplate);

        var region = table.Columns[0].Projection!;
        Assert.Equal("enum", region.Type);
        Assert.Equal(["eu", "us", "ap"], region.Values);

        var seq = table.Columns[1].Projection!;
        Assert.Equal("integer", seq.Type);
        Assert.Equal("1,100", seq.Range);
        Assert.Equal("1", seq.Interval);
        Assert.Equal(3, seq.Digits);

        var day = table.Columns[2].Projection!;
        Assert.Equal("date", day.Type);
        Assert.Equal("2020-01-01,NOW", day.Range);
        Assert.Equal("yyyy-MM-dd", day.Format);
        Assert.Equal("DAYS", day.IntervalUnit);

        Assert.Equal("injected", table.Columns[3].Projection!.Type);
    }

    [Fact]
    public async Task Projection_settings_of_a_table_that_does_not_use_it_are_not_taken_for_it()
    {
        Table(
            [("region", "string")],
            new Dictionary<string, string> { ["projection.region.type"] = "enum", ["projection.region.values"] = "eu" });

        var table = await Runner().GetPartitionTableAsync("shop.logs", null);

        Assert.False(table.ProjectionEnabled);
        Assert.Null(table.Columns[0].Projection);
    }

    [Fact]
    public async Task An_Iceberg_table_is_named_as_one()
    {
        Table([("day", "date")], new Dictionary<string, string> { ["table_type"] = "ICEBERG" });

        Assert.True((await Runner().GetPartitionTableAsync("shop.events", null)).IsIceberg);
    }

    [Fact]
    public async Task A_table_Athena_does_not_know_is_an_error_of_the_gateway()
    {
        _athena.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<GetTableMetadataResponse>(_ => throw new MetadataException("Table not found"));

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner().GetPartitionTableAsync("shop.nope", null));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Errors[0].Code);
    }

    [Fact]
    public async Task The_client_of_the_principal_reads_the_table()
    {
        var own = Substitute.For<IAmazonAthena>();
        own.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetTableMetadataResponse { TableMetadata = new TableMetadata { Name = "sales" } });
        var runner = new AthenaQueryRunner(_athena, Options.Create(new AthenaOptions()), NullLogger<AthenaQueryRunner>.Instance, new Factory(own));

        await runner.GetPartitionTableAsync("shop.sales", "tenant-a");

        await own.Received(1).GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>());
        await _athena.DidNotReceive().GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    // ---- the values that exist

    [Fact]
    public async Task The_partitions_are_read_from_the_hidden_table_newest_first()
    {
        var list = await Service().ListAsync("shop.sales");

        Assert.Equal(
            "SELECT \"year\", \"month\" FROM \"shop\".\"sales$partitions\" ORDER BY \"year\" DESC, \"month\" DESC LIMIT 100",
            Assert.Single(_starts).QueryString);
        Assert.Equal(2, list.Count);
        Assert.Equal([("year", "2024"), ("month", "02")], list[0].Values.Select(v => (v.Column, v.Value)));
        Assert.Equal("01", list[1].Values[1].Value);
    }

    [Fact]
    public async Task The_number_of_partitions_is_the_limit_of_the_gateway_unless_asked_for_less()
    {
        var service = Service(new AthenaOptions { DefaultLimit = 5, MaxLimit = 7 });

        await service.ListAsync("shop.sales");
        await service.ListAsync("shop.sales", 3);
        await service.ListAsync("shop.sales", 1000);

        Assert.Equal(["LIMIT 5", "LIMIT 3", "LIMIT 7"], _starts.Select(s => s.QueryString[s.QueryString.IndexOf("LIMIT", StringComparison.Ordinal)..]));
    }

    [Fact]
    public async Task A_page_of_no_rows_is_asked_for_by_nobody()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Service().ListAsync("shop.sales", 0));
    }

    [Fact]
    public async Task A_table_without_partitions_has_no_query_to_run()
    {
        Table([], new Dictionary<string, string>());

        Assert.Empty(await Service().ListAsync("shop.flat"));
        Assert.Empty(_starts);
    }

    [Fact]
    public async Task An_Iceberg_table_has_no_such_list()
    {
        Table([("day", "date")], new Dictionary<string, string> { ["table_type"] = "ICEBERG" });

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => Service().ListAsync("shop.events"));

        Assert.Equal(AthenaErrorCodes.PartitionsUnsupported, exception.Errors[0].Code);
        Assert.Empty(_starts);
    }

    [Fact]
    public async Task The_name_of_a_table_cannot_bring_anything_into_the_statement()
    {
        Table([("day", "string")], new Dictionary<string, string>());

        await Service().ListAsync(new AthenaTable("sales\"; DROP TABLE x; --", "shop"));

        Assert.Contains("\"sales\"\"; DROP TABLE x; --$partitions\"", Assert.Single(_starts).QueryString);
    }

    [Fact]
    public async Task The_service_is_registered_with_the_gateway()
    {
        await using var provider = new ServiceCollection()
            .AddSingleton(_athena)
            .AddAthenaGateway(o => o.PollInterval = TimeSpan.FromMilliseconds(1))
            .BuildServiceProvider();
        using var scope = provider.CreateScope();

        var table = await scope.ServiceProvider.GetRequiredService<IAthenaPartitions>().GetTableAsync("shop.sales");

        Assert.Equal(2, table.Columns.Count);
    }

    // ---- support

    private void Table(IEnumerable<(string Name, string Type)> keys, Dictionary<string, string> parameters)
        => _athena.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _metadataRequests.Add(call.Arg<GetTableMetadataRequest>());

                return new GetTableMetadataResponse
                {
                    TableMetadata = new TableMetadata
                    {
                        Name = "table",
                        PartitionKeys = [.. keys.Select(k => new Column { Name = k.Name, Type = k.Type })],
                        Parameters = parameters
                    }
                };
            });

    private AthenaQueryRunner Runner(AthenaOptions? options = null)
        => new(
            _athena,
            Options.Create(Fast(options ?? new AthenaOptions())),
            NullLogger<AthenaQueryRunner>.Instance);

    private IAthenaPartitions Service(AthenaOptions? options = null)
    {
        var configured = Fast(options ?? new AthenaOptions());
        var runner = new AthenaQueryRunner(_athena, Options.Create(configured), NullLogger<AthenaQueryRunner>.Instance);

        return new AthenaPartitions(runner, Options.Create(configured));
    }

    private static AthenaOptions Fast(AthenaOptions options)
    {
        options.PollInterval = TimeSpan.FromMilliseconds(1);
        options.MaxPollInterval = TimeSpan.FromMilliseconds(2);

        return options;
    }

    private static Row Row(params string[] values) => new() { Data = [.. values.Select(v => new Datum { VarCharValue = v })] };

    private sealed class Factory(IAmazonAthena client) : IAthenaClientFactory
    {
        public IAmazonAthena CreateClient(string principal) => client;
    }
}

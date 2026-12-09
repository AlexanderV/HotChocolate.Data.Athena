using System.Text.RegularExpressions;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// HC-04: the size of a table, from the catalog and from the files of an Iceberg table
public class TableSizeTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly List<GetTableMetadataRequest> _metadataRequests = [];
    private readonly List<StartQueryExecutionRequest> _starts = [];
    private string?[] _sums = ["12345", "7"];

    public TableSizeTests()
    {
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
            .Returns(_ => new GetQueryResultsResponse
            {
                ResultSet = new ResultSet
                {
                    ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [new ColumnInfo { Name = "_col0" }, new ColumnInfo { Name = "_col1" }] },
                    Rows = [Row("_col0", "_col1"), Row(_sums)]
                }
            });
    }

    // ---- the properties of the table

    [Fact]
    public async Task The_size_is_read_from_the_properties_of_the_table()
    {
        Table(new Dictionary<string, string> { ["totalSize"] = "1073741824", ["numRows"] = "42" });

        var size = await Sizes().GetAsync("shop.sales");

        Assert.Equal(1073741824L, size.Bytes);
        Assert.Equal(42L, size.Rows);
        Assert.Equal("catalog", size.Source);
        // The definition of the table scans nothing.
        Assert.Empty(_starts);
    }

    [Fact]
    public async Task The_properties_of_a_crawler_count_too()
    {
        Table(new Dictionary<string, string> { ["sizeKey"] = "5000", ["recordCount"] = "9" });

        var size = await Sizes().GetAsync("shop.sales");

        Assert.Equal(5000L, size.Bytes);
        Assert.Equal(9L, size.Rows);
    }

    [Fact]
    public async Task A_table_without_such_properties_has_no_size()
    {
        Table(new Dictionary<string, string> { ["classification"] = "parquet", ["totalSize"] = "many" });

        var size = await Sizes().GetAsync("shop.sales");

        Assert.Null(size.Bytes);
        Assert.Null(size.Rows);
        Assert.Null(size.Source);
        Assert.Empty(_starts);
    }

    // ---- the files of an Iceberg table

    [Fact]
    public async Task An_Iceberg_table_is_measured_by_its_files()
    {
        Table(new Dictionary<string, string> { ["table_type"] = "ICEBERG", ["totalSize"] = "1" });

        var size = await Sizes().GetAsync("shop.sales");

        Assert.Equal(12345L, size.Bytes);
        Assert.Equal(7L, size.Rows);
        Assert.Equal("iceberg", size.Source);
        Assert.Equal(
            "SELECT sum(\"file_size_in_bytes\"), sum(\"record_count\") FROM \"shop\".\"sales$files\" LIMIT 1",
            Assert.Single(_starts).QueryString);
    }

    [Fact]
    public async Task An_Iceberg_table_without_files_is_empty()
    {
        Table(new Dictionary<string, string> { ["table_type"] = "ICEBERG" });
        _sums = [null, null];

        var size = await Sizes().GetAsync("shop.sales");

        Assert.Equal(0L, size.Bytes);
        Assert.Equal(0L, size.Rows);
    }

    // ---- the weights

    [Fact]
    public async Task The_weights_of_the_cost_analysis_take_the_size_from_the_catalog()
    {
        Table(new Dictionary<string, string> { ["totalSize"] = (20L * 1_073_741_824).ToString() });

        var builder = new ServiceCollection()
            .AddSingleton(_athena)
            .AddAthenaGateway(o =>
            {
                o.Database = "shop";
                o.PollInterval = TimeSpan.FromMilliseconds(1);
                o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
            })
            .AddGraphQLServer()
            .AddFiltering()
            .AddSorting()
            .AddQueryType(d => d.Name(OperationTypeNames.Query))
            .AddAthenaEntity<Sale>("sales", "sales", o => o.Fields = AthenaEntityFields.List)
            .AddAthenaCostWeights(o => o.FromTableSizes());

        var executor = await TestGateway.BuildAsync(builder);

        var sdl = executor.Schema.ToString();

        Assert.Matches(new Regex(@"sales\((?:.|\n)*?\): \[Sale!\]! @cost\(weight: ""20""\)"), sdl);
        Assert.Equal("shop", Assert.Single(_metadataRequests).DatabaseName);
    }

    // ---- support

    private void Table(Dictionary<string, string> parameters)
        => _athena.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _metadataRequests.Add(call.Arg<GetTableMetadataRequest>());

                return new GetTableMetadataResponse
                {
                    TableMetadata = new TableMetadata { Name = "table", Parameters = parameters }
                };
            });

    private AthenaTableSizes Sizes()
    {
        var options = new AthenaOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(1),
            MaxPollInterval = TimeSpan.FromMilliseconds(2)
        };
        var runner = new AthenaQueryRunner(_athena, Options.Create(options), NullLogger<AthenaQueryRunner>.Instance);

        return new AthenaTableSizes(runner, Options.Create(options));
    }

    private static Row Row(params string?[] values) => new() { Data = [.. values.Select(v => new Datum { VarCharValue = v })] };

    public class Sale
    {
        public string Id { get; set; } = string.Empty;
    }
}

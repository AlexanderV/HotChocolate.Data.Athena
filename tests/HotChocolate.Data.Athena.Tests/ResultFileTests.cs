using System.Text;
using Amazon.Athena;
using Amazon.Athena.Model;
using Amazon.S3;
using Amazon.S3.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using GetObjectRequest = Amazon.S3.Model.GetObjectRequest;

namespace HotChocolate.Data.Athena.Tests;

// API-13 and TYPE-10: the CSV file Athena wrote, read from S3 instead of GetQueryResults.
public class ResultFileTests
{
    private const string Location = "s3://results/prefix/q-1.csv";

    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly IAmazonS3 _s3 = Substitute.For<IAmazonS3>();
    private readonly List<GetObjectRequest> _reads = [];

    public ResultFileTests()
    {
        Query(StatementType.DML, Location);
        File("\"id\",\"name\"\n\"1\",\"ann\"\n\"2\",\"bob\"\n");
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse
            {
                ResultSet = new ResultSet
                {
                    ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [new ColumnInfo { Name = "id" }, new ColumnInfo { Name = "name" }] },
                    Rows = [Row("id", "name"), Row("9", "from-api")]
                }
            });
    }

    // ---- the CSV of Athena (TYPE-10)

    [Fact]
    public async Task Quoted_values_hold_commas_quotes_and_line_breaks()
    {
        var records = await ParseAsync("\"a,b\",\"say \"\"hi\"\"\",\"two\nlines\"\n");

        Assert.Equal(["a,b", "say \"hi\"", "two\nlines"], Assert.Single(records));
    }

    [Fact]
    public async Task An_empty_field_without_quotes_is_NULL_and_empty_quotes_are_an_empty_string()
    {
        var records = await ParseAsync("\"a\",,\"\",\"b\"\n,\"\",\n");

        Assert.Equal(["a", null, "", "b"], records[0]);
        Assert.Equal([null, "", null], records[1]);
    }

    [Fact]
    public async Task A_row_of_one_NULL_column_is_an_empty_line()
    {
        var records = await ParseAsync("\"x\"\n\n\"y\"\n");

        Assert.Equal(3, records.Count);
        Assert.Equal([null], records[1]);
    }

    [Fact]
    public async Task Windows_line_breaks_and_a_missing_last_one_are_read()
    {
        var records = await ParseAsync("\"a\",\"b\"\r\n\"c\",\"d\"");

        Assert.Equal(2, records.Count);
        Assert.Equal(["c", "d"], records[1]);
    }

    [Fact]
    public async Task A_file_without_content_has_no_records()
    {
        Assert.Empty(await ParseAsync(string.Empty));
    }

    [Theory]
    [InlineData("\"open")]
    [InlineData("\"a\"b,c")]
    public async Task A_file_that_is_not_CSV_is_refused(string text)
    {
        await Assert.ThrowsAsync<FormatException>(() => ParseAsync(text));
    }

    [Fact]
    public async Task A_value_longer_than_the_buffer_is_read_whole()
    {
        var long_ = new string('z', 40_000);

        Assert.Equal([long_], Assert.Single(await ParseAsync($"\"{long_}\"\n")));
    }

    // ---- the runner

    [Fact]
    public async Task The_rows_are_read_from_the_file_and_the_pages_are_not()
    {
        var result = await RunAsync(new AthenaOptions { ResultReader = AthenaResultReader.S3 });

        Assert.Equal(["id", "name"], result.Columns);
        Assert.Equal(["1", "ann"], result.Rows[0]);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal("q-1", result.Statistics!.QueryExecutionId);
        await _athena.DidNotReceive().GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>());

        var read = Assert.Single(_reads);
        Assert.Equal("results", read.BucketName);
        Assert.Equal("prefix/q-1.csv", read.Key);
    }

    [Fact]
    public async Task The_pages_are_the_default()
    {
        var result = await RunAsync(new AthenaOptions());

        Assert.Equal(["9", "from-api"], Assert.Single(result.Rows));
        Assert.Empty(_reads);
    }

    [Fact]
    public async Task A_statement_may_choose_the_reader_itself()
    {
        var result = await RunAsync(new AthenaOptions(), statement => statement with { ResultReader = AthenaResultReader.S3 });

        Assert.Equal(2, result.Rows.Count);
    }

    [Fact]
    public async Task The_expected_owner_of_the_bucket_travels_with_the_read()
    {
        await RunAsync(new AthenaOptions { ResultReader = AthenaResultReader.S3, ResultExpectedBucketOwner = "123456789012" });

        Assert.Equal("123456789012", Assert.Single(_reads).ExpectedBucketOwner);
    }

    [Fact]
    public async Task A_NULL_and_an_empty_string_stay_apart()
    {
        File("\"a\",\"b\"\n\"x\",\n\"\",\"y\"\n");

        var result = await RunAsync(new AthenaOptions { ResultReader = AthenaResultReader.S3 });

        Assert.Equal(["x", null], result.Rows[0]);
        Assert.Equal(["", "y"], result.Rows[1]);
    }

    [Fact]
    public async Task A_result_without_rows_has_its_columns()
    {
        File("\"id\",\"name\"\n");

        var result = await RunAsync(new AthenaOptions { ResultReader = AthenaResultReader.S3 });

        Assert.Equal(["id", "name"], result.Columns);
        Assert.Empty(result.Rows);
    }

    [Fact]
    public async Task A_statement_that_is_not_a_query_is_read_through_the_pages()
    {
        Query(StatementType.UTILITY, Location);

        var result = await RunAsync(new AthenaOptions { ResultReader = AthenaResultReader.S3 });

        Assert.Empty(_reads);
        Assert.Single(result.Rows);
    }

    [Theory]
    [InlineData("s3://results/prefix/q-1.txt")]
    [InlineData("s3://results")]
    [InlineData(null)]
    public async Task A_location_that_is_not_a_CSV_file_is_read_through_the_pages(string? location)
    {
        Query(StatementType.DML, location);

        var result = await RunAsync(new AthenaOptions { ResultReader = AthenaResultReader.S3 });

        Assert.Empty(_reads);
        Assert.Single(result.Rows);
    }

    [Fact]
    public async Task A_file_the_client_encrypted_is_read_through_the_pages()
    {
        var result = await RunAsync(new AthenaOptions
        {
            ResultReader = AthenaResultReader.S3,
            ResultEncryption = AthenaResultEncryption.CseKms,
            ResultKmsKey = "alias/results"
        });

        Assert.Empty(_reads);
        Assert.Single(result.Rows);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_is_read_through_the_pages()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns<GetObjectResponse>(_ => throw new AmazonS3Exception("Access Denied"));

        var result = await RunAsync(new AthenaOptions { ResultReader = AthenaResultReader.S3 });

        Assert.Equal(["9", "from-api"], Assert.Single(result.Rows));
    }

    [Fact]
    public async Task A_damaged_file_is_read_through_the_pages()
    {
        File("\"id\",\"name\"\n\"open");

        var result = await RunAsync(new AthenaOptions { ResultReader = AthenaResultReader.S3 });

        Assert.Equal(["9", "from-api"], Assert.Single(result.Rows));
    }

    [Fact]
    public async Task A_cancelled_read_is_not_retried_through_the_pages()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns<GetObjectResponse>(_ => throw new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(new AthenaOptions { ResultReader = AthenaResultReader.S3 }));

        await _athena.DidNotReceive().GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_result_over_the_limit_is_refused_and_not_read_through_the_pages()
    {
        File("\"id\",\"name\"\n\"" + new string('x', 400) + "\",\"y\"\n\"z\",\"z\"\n");

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => RunAsync(new AthenaOptions { ResultReader = AthenaResultReader.S3, MaxResultBytes = 500 }));

        Assert.Equal(AthenaErrorCodes.ResultTooLarge, exception.Errors[0].Code);
        await _athena.DidNotReceive().GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_rows_of_a_stored_result_are_still_read_through_the_pages()
    {
        var runner = Runner(new AthenaOptions { ResultReader = AthenaResultReader.S3 });

        var page = await runner.ReadAsync("q-1", null, 10);

        Assert.Equal(["9", "from-api"], Assert.Single(page.Result.Rows));
        Assert.Empty(_reads);
    }

    // ---- principals

    [Fact]
    public async Task The_result_of_a_principal_without_an_S3_client_of_its_own_is_read_through_the_pages()
    {
        var result = await RunAsync(
            new AthenaOptions { ResultReader = AthenaResultReader.S3 },
            statement => statement with { Principal = "tenant-a" },
            athenaFactory: new AthenaFactory(_athena));

        Assert.Empty(_reads);
        Assert.Single(result.Rows);
    }

    [Fact]
    public async Task The_result_of_a_principal_is_read_with_its_own_S3_client()
    {
        var own = Substitute.For<IAmazonS3>();
        var ownReads = new List<GetObjectRequest>();
        own.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ownReads.Add(call.Arg<GetObjectRequest>());
                return Response("\"id\",\"name\"\n\"7\",\"own\"\n");
            });

        var result = await RunAsync(
            new AthenaOptions { ResultReader = AthenaResultReader.S3 },
            statement => statement with { Principal = "tenant-a" },
            athenaFactory: new AthenaFactory(_athena),
            s3Factory: new S3Factory(own));

        Assert.Equal(["7", "own"], Assert.Single(result.Rows));
        Assert.Single(ownReads);
        Assert.Empty(_reads);
    }

    [Fact]
    public async Task A_principal_without_a_client_factory_uses_the_S3_client_of_the_gateway()
    {
        var result = await RunAsync(
            new AthenaOptions { ResultReader = AthenaResultReader.S3 },
            statement => statement with { Principal = "tenant-a" });

        Assert.Equal(2, result.Rows.Count);
        Assert.Single(_reads);
    }

    // ---- the layers and the host

    [Fact]
    public async Task A_field_can_read_from_S3_while_the_rest_reads_the_pages()
    {
        var executor = await CreateAsync(new AthenaOptions());

        var pages = await executor.ExecuteAsync("{ events { id } }");
        Assert.Empty(_reads);

        var file = await executor.ExecuteAsync("{ fromFile { id } }");
        Assert.Single(_reads);
        Assert.Contains("\"1\"", file.ToJson());
        Assert.Contains("\"9\"", pages.ToJson());
    }

    [Fact]
    public async Task The_global_option_applies_to_every_field()
    {
        var executor = await CreateAsync(new AthenaOptions { ResultReader = AthenaResultReader.S3 });

        await executor.ExecuteAsync("{ events { id } }");

        Assert.Single(_reads);
    }

    [Fact]
    public void The_reader_is_the_API_unless_the_host_chooses_otherwise()
    {
        Assert.Equal(AthenaResultReader.Api, new AthenaOptions().ResultReader);
        Assert.Null(new AthenaSettings().ResultReader);
    }

    // ---- support

    private static async Task<List<IReadOnlyList<string?>>> ParseAsync(string text)
    {
        var csv = new AthenaCsvReader(new StringReader(text));
        var records = new List<IReadOnlyList<string?>>();

        while (await csv.ReadRecordAsync() is { } record)
        {
            records.Add(record);
        }

        return records;
    }

    private void Query(StatementType type, string? location)
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    StatementType = type,
                    Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED },
                    ResultConfiguration = new ResultConfiguration { OutputLocation = location }
                }
            });
    }

    private void File(string csv)
        => _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _reads.Add(call.Arg<GetObjectRequest>());
                return Response(csv);
            });

    private static GetObjectResponse Response(string csv)
        => new() { ResponseStream = new MemoryStream(Encoding.UTF8.GetBytes(csv)) };

    private static Row Row(params string[] values) => new() { Data = [.. values.Select(v => new Datum { VarCharValue = v })] };

    private AthenaQueryRunner Runner(AthenaOptions options, IAthenaClientFactory? athenaFactory = null, IAthenaS3ClientFactory? s3Factory = null)
    {
        options.PollInterval = TimeSpan.FromMilliseconds(1);
        options.MaxPollInterval = TimeSpan.FromMilliseconds(2);
        options.MaxRetries = 0;

        return new AthenaQueryRunner(
            _athena,
            Options.Create(options),
            NullLogger<AthenaQueryRunner>.Instance,
            athenaFactory,
            () => _s3,
            s3Factory);
    }

    private Task<AthenaResultSet> RunAsync(
        AthenaOptions options,
        Func<AthenaStatement, AthenaStatement>? change = null,
        IAthenaClientFactory? athenaFactory = null,
        IAthenaS3ClientFactory? s3Factory = null)
    {
        AthenaStatement statement = "SELECT id, name FROM t";

        return Runner(options, athenaFactory, s3Factory).ExecuteAsync(change is null ? statement : change(statement));
    }

    private async Task<IRequestExecutor> CreateAsync(AthenaOptions global)
        => await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton(_athena)
            .AddSingleton(_s3)
            .AddAthenaGateway(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(1);
                o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
                o.MaxRetries = 0;
                o.RequirePartitionFilter = false;
                o.ResultReader = global.ResultReader;
            })
            .AddGraphQLServer()
            .AddQueryType<LayerQuery>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

    private sealed class AthenaFactory(IAmazonAthena client) : IAthenaClientFactory
    {
        public IAmazonAthena CreateClient(string principal) => client;
    }

    private sealed class S3Factory(IAmazonS3 client) : IAthenaS3ClientFactory
    {
        public IAmazonS3 CreateClient(string principal) => client;
    }

    public class LayerQuery
    {
        public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

        [AthenaSettings(ResultReader = AthenaResultReader.S3)]
        public IExecutable<Event> GetFromFile(IResolverContext context) => context.AthenaQuery<Event>("events");
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }
}

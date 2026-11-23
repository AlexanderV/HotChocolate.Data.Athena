using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-17: where and how Athena stores the result of a query.
public class ResultConfigurationTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly List<StartQueryExecutionRequest> _starts = [];

    public ResultConfigurationTests()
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
                QueryExecution = new QueryExecution { Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED } }
            });
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
    }

    [Fact]
    public async Task Nothing_is_sent_by_default()
    {
        await RunAsync(new AthenaOptions());

        Assert.Null(_starts[0].ResultConfiguration);
    }

    [Fact]
    public async Task The_location_alone_is_sent_as_before()
    {
        await RunAsync(new AthenaOptions { OutputLocation = "s3://results/" });

        var configuration = _starts[0].ResultConfiguration;
        Assert.Equal("s3://results/", configuration.OutputLocation);
        Assert.Null(configuration.EncryptionConfiguration);
        Assert.Null(configuration.ExpectedBucketOwner);
        Assert.Null(configuration.AclConfiguration);
    }

    [Theory]
    [InlineData(AthenaResultEncryption.SseS3, "SSE_S3", null)]
    [InlineData(AthenaResultEncryption.SseKms, "SSE_KMS", "alias/results")]
    [InlineData(AthenaResultEncryption.CseKms, "CSE_KMS", "alias/results")]
    public async Task The_encryption_is_sent(AthenaResultEncryption encryption, string expected, string? key)
    {
        await RunAsync(new AthenaOptions { OutputLocation = "s3://results/", ResultEncryption = encryption, ResultKmsKey = key });

        var configuration = _starts[0].ResultConfiguration.EncryptionConfiguration;
        Assert.Equal(expected, configuration.EncryptionOption.Value);
        Assert.Equal(key, configuration.KmsKey);
    }

    [Fact]
    public async Task The_owner_of_the_bucket_and_the_acl_are_sent()
    {
        await RunAsync(new AthenaOptions
        {
            OutputLocation = "s3://results/",
            ResultExpectedBucketOwner = "123456789012",
            ResultBucketOwnerFullControl = true
        });

        var configuration = _starts[0].ResultConfiguration;
        Assert.Equal("123456789012", configuration.ExpectedBucketOwner);
        Assert.Equal("BUCKET_OWNER_FULL_CONTROL", configuration.AclConfiguration.S3AclOption.Value);
    }

    // The workgroup may carry the location itself.
    [Fact]
    public async Task The_settings_are_sent_without_a_location()
    {
        await RunAsync(new AthenaOptions { ResultEncryption = AthenaResultEncryption.SseS3 });

        var configuration = _starts[0].ResultConfiguration;
        Assert.Null(configuration.OutputLocation);
        Assert.Equal("SSE_S3", configuration.EncryptionConfiguration.EncryptionOption.Value);
    }

    [Fact]
    public async Task A_query_started_in_the_background_carries_them_too()
    {
        var options = new AthenaOptions { ResultEncryption = AthenaResultEncryption.SseS3 };

        await new AthenaQueryRunner(_athena, Options.Create(options), NullLogger<AthenaQueryRunner>.Instance).BeginAsync("SELECT 1");

        Assert.Equal("SSE_S3", _starts[0].ResultConfiguration.EncryptionConfiguration.EncryptionOption.Value);
    }

    [Theory]
    [InlineData(AthenaResultEncryption.SseKms, null, "needs ResultKmsKey")]
    [InlineData(AthenaResultEncryption.CseKms, " ", "needs ResultKmsKey")]
    [InlineData(AthenaResultEncryption.SseS3, "alias/x", "does not use a KMS key")]
    [InlineData(AthenaResultEncryption.None, "alias/x", "does not use a KMS key")]
    public void A_key_that_does_not_fit_the_encryption_stops_the_start(AthenaResultEncryption encryption, string? key, string message)
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions { ResultEncryption = encryption, ResultKmsKey = key });

        Assert.True(result.Failed);
        Assert.Contains(message, string.Join(' ', result.Failures!));
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("12345678901a")]
    [InlineData("1234567890123")]
    public void An_owner_that_is_not_an_account_id_stops_the_start(string owner)
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions { ResultExpectedBucketOwner = owner });

        Assert.True(result.Failed);
        Assert.Contains("ResultExpectedBucketOwner", string.Join(' ', result.Failures!));
    }

    [Fact]
    public void A_valid_configuration_passes()
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions
        {
            ResultEncryption = AthenaResultEncryption.SseKms,
            ResultKmsKey = "arn:aws:kms:eu-west-1:123456789012:key/abc",
            ResultExpectedBucketOwner = "123456789012"
        });

        Assert.True(result.Succeeded);
    }

    private Task RunAsync(AthenaOptions options)
    {
        options.PollInterval = TimeSpan.FromMilliseconds(1);
        options.MaxPollInterval = TimeSpan.FromMilliseconds(2);

        return new AthenaQueryRunner(_athena, Options.Create(options), NullLogger<AthenaQueryRunner>.Instance).ExecuteAsync("SELECT 1");
    }
}

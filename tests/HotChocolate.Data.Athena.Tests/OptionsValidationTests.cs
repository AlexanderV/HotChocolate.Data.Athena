using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// DX-01
public class OptionsValidationTests
{
    [Fact]
    public void The_defaults_are_valid()
        => Assert.NotNull(Read(_ => { }));

    [Theory]
    [InlineData("DefaultLimit (500) is bigger than MaxLimit (100)")]
    public void A_default_limit_above_the_max_limit_is_refused(string message)
        => AssertFails(o => { o.DefaultLimit = 500; o.MaxLimit = 100; }, message);

    [Fact]
    public void Silently_corrected_or_misread_values_are_refused()
    {
        AssertFails(o => o.MaxConcurrentQueries = 0, "MaxConcurrentQueries (0) has to be positive");
        AssertFails(o => o.CacheMaxEntries = 0, "CacheMaxEntries (0) has to be positive");
        AssertFails(o => o.ResultReuseMaxAge = TimeSpan.FromSeconds(30), "ResultReuseMaxAge (00:00:30) has to be whole minutes");
        AssertFails(o => o.ResultReuseMaxAge = TimeSpan.FromSeconds(90), "ResultReuseMaxAge (00:01:30) has to be whole minutes");
        AssertFails(o => o.ResultReuseMaxAge = TimeSpan.FromDays(8), "ResultReuseMaxAge (8.00:00:00)");
        AssertFails(o => o.MaxPollInterval = TimeSpan.FromMilliseconds(100), "MaxPollInterval (00:00:00.1000000) is shorter than PollInterval");
    }

    [Fact]
    public void Values_out_of_range_are_refused()
    {
        AssertFails(o => o.MaxLimit = 0, "MaxLimit (0) has to be positive");
        AssertFails(o => o.MaxOffset = -1, "MaxOffset (-1) must not be negative");
        AssertFails(o => o.PollInterval = TimeSpan.Zero, "PollInterval (00:00:00) has to be positive");
        AssertFails(o => o.QueryTimeout = TimeSpan.Zero, "QueryTimeout (00:00:00) has to be positive");
        AssertFails(o => o.TotalTimeout = TimeSpan.Zero, "TotalTimeout (00:00:00) has to be positive");
        AssertFails(o => o.MaxScannedBytesPerRequest = 0, "MaxScannedBytesPerRequest (0) has to be positive");
        AssertFails(o => o.MaxResultBytes = -1, "MaxResultBytes (-1) has to be positive");
        AssertFails(o => o.MaxRetries = -1, "MaxRetries (-1) must not be negative");
        AssertFails(o => o.FilterLimits.MaxDepth = 0, "FilterLimits.MaxDepth (0) has to be positive");
        AssertFails(o => o.PartitionScanEstimates["day"] = -5, "PartitionScanEstimates[\"day\"] (-5) must not be negative");
        AssertFails(o => o.CursorSigningKey = [], "CursorSigningKey is empty");
        AssertFails(o => o.Arguments.MinSample = 200, "Arguments: The argument policy is wrong: MinSample is a percentage");
    }

    [Theory]
    [InlineData("athena-results/out")]
    [InlineData("https://bucket.s3.amazonaws.com/out")]
    public void An_output_location_that_is_not_in_S3_is_refused(string location)
        => AssertFails(o => o.OutputLocation = location, $"OutputLocation (\"{location}\") is not an S3 location");

    [Fact]
    public void Values_that_mean_something_special_pass()
    {
        Assert.NotNull(Read(o =>
        {
            o.OutputLocation = "s3://bucket/results/";
            o.ResultReuseMaxAge = TimeSpan.FromMinutes(5);
            o.TotalTimeout = Timeout.InfiniteTimeSpan;
            o.QueueTimeout = Timeout.InfiniteTimeSpan;
            o.AuditTimeout = TimeSpan.Zero;
            o.MaxOffset = null;
            o.MaxResultBytes = null;
            o.CacheDuration = TimeSpan.Zero;
            o.MaxQueuedQueries = 0;
        }));

        Assert.NotNull(Read(o => o.ResultReuseMaxAge = TimeSpan.Zero));
        Assert.NotNull(Read(o => o.AuditTimeout = Timeout.InfiniteTimeSpan));
    }

    // ---- layers of entities and fields

    [Fact]
    public void A_layer_is_named_in_the_finding()
    {
        AssertFails(o => o.Fields["Query.orders"] = new AthenaSettings { MaxLimit = 0 }, "Fields[\"Query.orders\"].MaxLimit (0) has to be positive");
        AssertFails(o => o.Entities["Order"] = new AthenaSettings { ResultReuseMaxAge = TimeSpan.FromSeconds(30) }, "Entities[\"Order\"].ResultReuseMaxAge (00:00:30)");
        AssertFails(
            o => o.Fields["Query.orders"] = new AthenaSettings { DefaultLimit = 50, MaxLimit = 10 },
            "Fields[\"Query.orders\"].DefaultLimit (50) is bigger than MaxLimit (10)");
    }

    // The pages of the field have 10 rows: DefaultLimit is lowered to the limit of the field when the query runs.
    [Fact]
    public void A_layer_may_lower_the_max_limit_alone()
        => Assert.NotNull(Read(o => o.Fields["Query.orders"] = new AthenaSettings { MaxLimit = 10 }));

    [Fact]
    public void A_layer_lifts_a_limit_with_the_values_for_it()
        => Assert.NotNull(Read(o => o.Fields["Query.orders"] = new AthenaSettings
        {
            MaxOffset = AthenaSettings.Unlimited,
            MaxResultBytes = long.MaxValue,
            TotalTimeout = Timeout.InfiniteTimeSpan,
            ScanEstimate = 0
        }));

    // ---- all at once, at the start

    [Fact]
    public void Every_finding_is_reported_at_once()
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Read(o =>
        {
            o.MaxConcurrentQueries = 0;
            o.OutputLocation = "bucket";
        }));

        Assert.Equal(2, exception.Failures.Count());
    }

    [Fact]
    public async Task A_host_does_not_start_with_options_the_gateway_cannot_use()
    {
        using var host = new HostBuilder()
            .ConfigureServices(services => services.AddAthenaGateway(o => o.MaxConcurrentQueries = 0))
            .Build();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("AthenaOptions.MaxConcurrentQueries (0) has to be positive", exception.Message);
    }

    private static AthenaOptions Read(Action<AthenaOptions> configure)
    {
        using var provider = new ServiceCollection().AddAthenaGateway(configure).BuildServiceProvider();

        return provider.GetRequiredService<IOptions<AthenaOptions>>().Value;
    }

    private static void AssertFails(Action<AthenaOptions> configure, string message)
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Read(configure));

        Assert.Contains("AthenaOptions." + message, exception.Message);
    }
}

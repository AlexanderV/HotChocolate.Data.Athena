using System.Net;
using System.Text;
using Amazon;
using Amazon.Athena;
using Amazon.Athena.Model;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Polly;
using Polly.Retry;

namespace HotChocolate.Data.Athena.Tests;

// API-32: the retries of the AWS SDK next to those of the gateway
public class SdkRetryTests
{
    static SdkRetryTests()
    {
        // The client the gateway creates itself needs a region and credentials to exist; nothing is sent with them.
        if (Environment.GetEnvironmentVariable("AWS_REGION") is null)
        {
            Environment.SetEnvironmentVariable("AWS_REGION", "eu-west-1");
        }

        if (Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID") is null)
        {
            Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "test-key");
            Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "test-secret");
        }
    }

    // ---- the settings

    [Fact]
    public void Nothing_is_set_by_default()
    {
        var sdk = new AthenaOptions().SdkRetries;

        Assert.Null(sdk.Mode);
        Assert.Null(sdk.MaxErrorRetry);
        Assert.Equal(AthenaStartupCheckMode.Warn, sdk.Check);
    }

    [Fact]
    public void The_defaults_and_the_values_that_mean_something_special_are_valid()
    {
        Assert.NotNull(Read(_ => { }));
        Assert.NotNull(Read(o => o.SdkRetries.MaxErrorRetry = 0));
        Assert.NotNull(Read(o =>
        {
            o.SdkRetries.Mode = RequestRetryMode.Adaptive;
            o.SdkRetries.MaxErrorRetry = 10;
            o.SdkRetries.Check = AthenaStartupCheckMode.Fail;
        }));
    }

    [Fact]
    public void Values_the_SDK_cannot_use_are_refused()
    {
        AssertFails(o => o.SdkRetries.MaxErrorRetry = -1, "SdkRetries.MaxErrorRetry (-1) must not be negative");
        AssertFails(o => o.SdkRetries.Mode = (RequestRetryMode)7, "SdkRetries.Mode (7) is not a retry mode of the AWS SDK");
        AssertFails(o => o.SdkRetries.Check = (AthenaStartupCheckMode)9, "SdkRetries.Check (9) is not a check mode");
        AssertFails(o => o.SdkRetries = null!, "SdkRetries must not be null");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, 0)]
    [InlineData(null, 5)]
    [InlineData(RequestRetryMode.Adaptive, null)]
    [InlineData(RequestRetryMode.Adaptive, 0)]
    [InlineData(RequestRetryMode.Standard, 1)]
    public void The_settings_go_into_the_configuration_and_what_is_not_set_stays_as_the_SDK_has_it(RequestRetryMode? mode, int? retries)
    {
        var fresh = new AmazonAthenaConfig();
        var config = new AmazonAthenaConfig();

        new AthenaSdkRetryOptions { Mode = mode, MaxErrorRetry = retries }.ApplyTo(config);

        Assert.Equal(mode ?? fresh.RetryMode, config.RetryMode);
        Assert.Equal(retries ?? fresh.MaxErrorRetry, config.MaxErrorRetry);
    }

    [Fact]
    public void The_retries_replace_the_number_the_mode_implies()
    {
        var config = new AmazonAthenaConfig();

        new AthenaSdkRetryOptions { Mode = RequestRetryMode.Adaptive, MaxErrorRetry = 7 }.ApplyTo(config);

        Assert.Equal(RequestRetryMode.Adaptive, config.RetryMode);
        Assert.Equal(7, config.MaxErrorRetry);
    }

    [Fact]
    public void The_settings_go_into_the_configuration_of_any_client_of_the_SDK()
    {
        var config = new AmazonS3Config();

        new AthenaSdkRetryOptions { MaxErrorRetry = 0 }.ApplyTo(config);

        Assert.Equal(0, config.MaxErrorRetry);
    }

    [Fact]
    public void The_settings_are_read_from_the_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Athena:SdkRetries:Mode"] = "Adaptive",
                ["Athena:SdkRetries:MaxErrorRetry"] = "0",
                ["Athena:SdkRetries:Check"] = "Fail"
            })
            .Build();

        using var provider = new ServiceCollection()
            .AddAthenaGateway()
            .Configure<AthenaOptions>(configuration.GetSection("Athena"))
            .BuildServiceProvider();

        var sdk = provider.GetRequiredService<IOptions<AthenaOptions>>().Value.SdkRetries;

        Assert.Equal(RequestRetryMode.Adaptive, sdk.Mode);
        Assert.Equal(0, sdk.MaxErrorRetry);
        Assert.Equal(AthenaStartupCheckMode.Fail, sdk.Check);
    }

    [Fact]
    public void A_missing_configuration_is_refused()
        => Assert.Throws<ArgumentNullException>(() => new AthenaSdkRetryOptions().ApplyTo(null!));

    // ---- the client of the gateway

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, 0)]
    [InlineData(null, 4)]
    [InlineData(RequestRetryMode.Adaptive, null)]
    [InlineData(RequestRetryMode.Standard, 1)]
    public void The_client_the_gateway_creates_has_the_retries_it_is_told(RequestRetryMode? mode, int? retries)
    {
        using var provider = new ServiceCollection()
            .AddAthenaGateway(o =>
            {
                o.SdkRetries.Mode = mode;
                o.SdkRetries.MaxErrorRetry = retries;
            })
            .BuildServiceProvider();

        var client = provider.GetRequiredService<IAmazonAthena>();
        var fresh = new AmazonAthenaConfig();

        Assert.Equal(mode ?? fresh.RetryMode, client.Config.RetryMode);
        Assert.Equal(retries ?? fresh.MaxErrorRetry, client.Config.MaxErrorRetry);
    }

    [Fact]
    public void A_client_the_application_registered_is_left_as_it_is()
    {
        var own = Substitute.For<IAmazonAthena>();

        using var provider = new ServiceCollection()
            .AddSingleton(own)
            .AddAthenaGateway(o => o.SdkRetries.MaxErrorRetry = 0)
            .BuildServiceProvider();

        Assert.Same(own, provider.GetRequiredService<IAmazonAthena>());
    }

    // ---- the requests that go to Athena (the real SDK over a fake HTTP connection)

    [Fact]
    public async Task With_the_SDK_retries_off_every_request_to_Athena_is_an_attempt_the_gateway_sees()
    {
        var http = new FakeAthena();
        var events = new ThrottleRecorder();
        using var client = Aws(http, sdk => sdk.MaxErrorRetry = 0);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner(client, events, maxRetries: 2).ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.Throttled, exception.Errors[0].Code);
        Assert.Equal(3, http.Requests);
        Assert.Equal([false, false, true], events.Throttled.Select(e => e.GaveUp));
    }

    [Fact]
    public async Task With_the_SDK_retries_on_the_gateway_sees_fewer_attempts_than_there_are_requests()
    {
        var http = new FakeAthena();
        var events = new ThrottleRecorder();
        using var client = Aws(http, sdk => sdk.MaxErrorRetry = 1);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner(client, events, maxRetries: 1).ExecuteAsync("SELECT 1"));

        // Two attempts of the gateway, each of them two requests of the SDK.
        Assert.Equal(4, http.Requests);
        Assert.Equal(2, events.Throttled.Count);
    }

    [Fact]
    public async Task Left_alone_the_SDK_makes_the_retries_it_has_on_its_own_inside_one_attempt_of_the_gateway()
    {
        var http = new FakeAthena();
        var events = new ThrottleRecorder();
        using var client = Aws(http, _ => { });

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner(client, events, maxRetries: 0).ExecuteAsync("SELECT 1"));

        Assert.Equal(client.Config.MaxErrorRetry + 1, http.Requests);
        Assert.Single(events.Throttled);
    }

    [Fact]
    public async Task A_call_policy_retries_alone_when_the_SDK_does_not()
    {
        var http = new FakeAthena();
        var events = new ThrottleRecorder();
        using var client = Aws(http, sdk => sdk.MaxErrorRetry = 0);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner(client, events, policy: Policy(2)).ExecuteAsync("SELECT 1"));

        Assert.Equal(3, http.Requests);
        Assert.Equal(3, events.Throttled.Count(e => !e.GaveUp));
    }

    [Fact]
    public async Task A_call_policy_on_top_of_the_SDK_retries_multiplies_the_requests()
    {
        var http = new FakeAthena();
        var events = new ThrottleRecorder();
        using var client = Aws(http, sdk => sdk.MaxErrorRetry = 1);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner(client, events, policy: Policy(1)).ExecuteAsync("SELECT 1"));

        // Two attempts of the policy, two requests each.
        Assert.Equal(4, http.Requests);
        Assert.Equal(2, events.Throttled.Count(e => !e.GaveUp));
    }

    [Fact]
    public async Task With_the_SDK_retries_off_a_server_error_is_retried_by_the_policy_only()
    {
        var http = new FakeAthena { Status = HttpStatusCode.ServiceUnavailable, ErrorType = "InternalServerException" };
        using var client = Aws(http, sdk => sdk.MaxErrorRetry = 0);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner(client, new ThrottleRecorder(), policy: Policy(2)).ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Errors[0].Code);
        Assert.Equal(3, http.Requests);
    }

    [Fact]
    public async Task With_the_SDK_retries_off_the_gateway_does_not_retry_a_server_error_at_all()
    {
        var http = new FakeAthena { Status = HttpStatusCode.ServiceUnavailable, ErrorType = "InternalServerException" };
        using var client = Aws(http, sdk => sdk.MaxErrorRetry = 0);

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(() => Runner(client, new ThrottleRecorder(), maxRetries: 3).ExecuteAsync("SELECT 1"));

        Assert.Equal(AthenaErrorCodes.RequestFailed, exception.Errors[0].Code);
        Assert.Equal(1, http.Requests);
    }

    // ---- what the check says

    [Fact]
    public void A_policy_on_top_of_the_SDK_retries_is_a_finding()
    {
        var result = Check(policy: true, sdkRetries: 2);

        var finding = Assert.Single(result.Findings);

        Assert.Contains("A call policy (IAthenaCallPolicy) is registered", finding);
        Assert.Contains("default Athena client still retries on its own (Standard mode, 2 retries)", finding);
        Assert.Contains("one attempt of the policy may be 3 requests", finding);
        Assert.Contains("SdkRetries.MaxErrorRetry", finding);
        Assert.Null(result.Note);
    }

    [Fact]
    public void A_policy_is_no_finding_when_the_SDK_does_not_retry()
        => Assert.Empty(Check(policy: true, sdkRetries: 0).Findings);

    [Fact]
    public void The_SDK_retries_next_to_the_retries_of_the_gateway_are_a_note_not_a_finding()
    {
        var result = Check(policy: false, sdkRetries: 2, maxRetries: 3);

        Assert.Empty(result.Findings);
        Assert.NotNull(result.Note);
        Assert.Contains("retries a call 2 times (Standard mode)", result.Note);
        Assert.Contains("the gateway retries a throttled call 3 times on top", result.Note);
        Assert.Contains("up to 12 requests to Athena, of which the gateway sees 4", result.Note);
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(2, 0)]
    public void Without_retries_on_one_of_the_two_sides_there_is_nothing_to_say(int sdkRetries, int maxRetries)
    {
        var result = Check(policy: false, sdkRetries: sdkRetries, maxRetries: maxRetries);

        Assert.Empty(result.Findings);
        Assert.Null(result.Note);
    }

    [Fact]
    public void A_client_without_a_readable_configuration_is_not_looked_at()
    {
        var result = AthenaSdkRetryCheck.Evaluate("default", null, new AthenaOptions { SdkRetries = { MaxErrorRetry = 0 } }, hasPolicy: true);

        Assert.Empty(result.Findings);
        Assert.Null(result.Note);
    }

    [Fact]
    public void A_client_that_does_not_follow_the_settings_is_a_finding()
    {
        var options = new AthenaOptions { SdkRetries = { MaxErrorRetry = 0 }, MaxRetries = 0 };

        var finding = Assert.Single(AthenaSdkRetryCheck.Evaluate("default", Config(RequestRetryMode.Standard, 2), options, hasPolicy: false).Findings);

        Assert.Contains("SdkRetries ask for 0 retries, but the default Athena client has Standard mode with 2 retries", finding);
        Assert.Contains("SdkRetries.ApplyTo(config)", finding);
    }

    [Fact]
    public void A_client_with_another_mode_than_the_settings_is_a_finding()
    {
        var options = new AthenaOptions { SdkRetries = { Mode = RequestRetryMode.Adaptive } };

        var finding = Assert.Single(AthenaSdkRetryCheck.Evaluate("default", Config(RequestRetryMode.Standard, 0), options, hasPolicy: false).Findings);

        Assert.Contains("SdkRetries ask for Adaptive mode, but the default Athena client has Standard mode with 0 retries", finding);
    }

    [Fact]
    public void The_settings_the_client_has_are_no_finding()
    {
        var options = new AthenaOptions { SdkRetries = { Mode = RequestRetryMode.Standard, MaxErrorRetry = 0 } };

        Assert.Empty(AthenaSdkRetryCheck.Evaluate("default", Config(RequestRetryMode.Standard, 0), options, hasPolicy: true).Findings);
    }

    [Fact]
    public void The_settings_that_ask_for_both_are_told_together()
    {
        var options = new AthenaOptions { SdkRetries = { Mode = RequestRetryMode.Adaptive, MaxErrorRetry = 1 } };

        var finding = Assert.Single(AthenaSdkRetryCheck.Evaluate("principal", Config(RequestRetryMode.Standard, 2), options, hasPolicy: false).Findings);

        Assert.Contains("Adaptive mode and 1 retries, but the principal Athena client has Standard mode with 2 retries", finding);
    }

    // ---- at startup

    [Fact]
    public async Task A_policy_on_top_of_the_SDK_retries_is_logged_as_a_warning_at_startup()
    {
        await StartAsync(_ => { }, Config(RequestRetryMode.Standard, 2), policy: true);

        var entry = Assert.Single(_logs.Entries, e => e.Level == LogLevel.Warning);

        Assert.Contains("A call policy (IAthenaCallPolicy) is registered", entry.Message);
        Assert.Contains(_logs.Entries, e => e.Category.EndsWith(nameof(AthenaStartupCheck), StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_default_retries_of_the_SDK_next_to_the_retries_of_the_gateway_are_logged_as_information()
    {
        await StartAsync(_ => { }, Config(RequestRetryMode.Standard, 2), policy: false);

        var entry = Assert.Single(_logs.Entries, e => e.Message.Contains("Athena SDK retries"));

        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("up to 12 requests to Athena", entry.Message);
    }

    [Fact]
    public async Task Nothing_is_logged_when_the_SDK_does_not_retry()
    {
        await StartAsync(o => o.SdkRetries.MaxErrorRetry = 0, Config(RequestRetryMode.Standard, 0), policy: true);

        Assert.DoesNotContain(_logs.Entries, e => e.Message.Contains("Athena SDK retries"));
    }

    [Fact]
    public async Task The_start_stops_in_fail_mode_when_there_is_a_finding()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => StartAsync(o => o.SdkRetries.Check = AthenaStartupCheckMode.Fail, Config(RequestRetryMode.Standard, 2), policy: true));

        Assert.Contains("The Athena SDK retries check failed:", exception.Message);
        Assert.Contains("A call policy (IAthenaCallPolicy) is registered", exception.Message);
        Assert.DoesNotContain(_logs.Entries, e => e.Message.Contains("Athena SDK retries"));
    }

    [Fact]
    public async Task A_note_does_not_stop_the_start_in_fail_mode()
    {
        await StartAsync(o => o.SdkRetries.Check = AthenaStartupCheckMode.Fail, Config(RequestRetryMode.Standard, 2), policy: false);

        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("Athena SDK retries"));
    }

    [Fact]
    public async Task Nothing_is_looked_at_when_the_check_is_off()
    {
        await StartAsync(o => o.SdkRetries.Check = AthenaStartupCheckMode.Off, Config(RequestRetryMode.Standard, 2), policy: true);

        Assert.DoesNotContain(_logs.Entries, e => e.Message.Contains("Athena SDK retries"));
    }

    [Fact]
    public async Task A_client_of_the_application_that_does_not_follow_the_settings_is_logged_at_startup()
    {
        await StartAsync(o => o.SdkRetries.MaxErrorRetry = 0, Config(RequestRetryMode.Standard, 2), policy: false);

        var entry = Assert.Single(_logs.Entries, e => e.Level == LogLevel.Warning);

        Assert.Contains("SdkRetries ask for 0 retries, but the default Athena client has Standard mode with 2 retries", entry.Message);
    }

    // ---- the clients of the principals

    [Fact]
    public void The_first_client_of_a_principal_is_looked_at_once()
    {
        var logs = new ListLogger();
        var created = new List<string>();
        var reporter = new AthenaSdkRetryReporter(
            new Factory(principal =>
            {
                created.Add(principal);

                return ClientWith(RequestRetryMode.Standard, 2);
            }),
            new AthenaOptions(),
            hasPolicy: true,
            logs);

        var first = reporter.CreateClient("acme");
        reporter.CreateClient("globex");

        Assert.Equal(["acme", "globex"], created);
        Assert.NotNull(first);

        var entry = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);

        Assert.Contains("the principal Athena client still retries on its own (Standard mode, 2 retries)", entry.Message);
    }

    [Fact]
    public void The_clients_of_principals_are_not_looked_at_when_the_check_is_off()
    {
        var logs = new ListLogger();
        var reporter = new AthenaSdkRetryReporter(
            new Factory(_ => ClientWith(RequestRetryMode.Standard, 2)),
            new AthenaOptions { SdkRetries = { Check = AthenaStartupCheckMode.Off } },
            hasPolicy: true,
            logs);

        reporter.CreateClient("acme");

        Assert.Empty(logs.Entries);
    }

    [Fact]
    public async Task The_runner_looks_at_the_client_of_a_principal_when_it_is_created()
    {
        var logs = new ListLogger();
        var options = new AthenaOptions { PollInterval = TimeSpan.FromMilliseconds(1), MaxPollInterval = TimeSpan.FromMilliseconds(2) };

        using var runner = new AthenaQueryRunner(
            Substitute.For<IAmazonAthena>(),
            Options.Create(options),
            logs,
            clientFactory: new Factory(_ => Started(ClientWith(RequestRetryMode.Standard, 2))),
            callPolicy: Policy(1));

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { Principal = "acme" });
        await runner.ExecuteAsync(new AthenaStatement("SELECT 2", []) { Principal = "acme" });

        Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("principal Athena client"));
    }

    // ---- helpers

    private readonly ListLoggerProvider _logs = new();
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();

    private static AthenaSdkRetryCheck.Result Check(bool policy, int sdkRetries, int maxRetries = 3)
        => AthenaSdkRetryCheck.Evaluate("default", Config(RequestRetryMode.Standard, sdkRetries), new AthenaOptions { MaxRetries = maxRetries }, policy);

    private static IClientConfig Config(RequestRetryMode mode, int retries)
    {
        var config = Substitute.For<IClientConfig>();

        config.RetryMode.Returns(mode);
        config.MaxErrorRetry.Returns(retries);

        return config;
    }

    private static IAmazonAthena ClientWith(RequestRetryMode mode, int retries)
    {
        var client = Substitute.For<IAmazonAthena>();
        var config = Config(mode, retries);

        client.Config.Returns(config);

        return client;
    }

    private static IAmazonAthena Started(IAmazonAthena athena)
    {
        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED },
                    Statistics = new QueryExecutionStatistics(),
                    StatementType = StatementType.DML
                }
            });
        athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());

        return athena;
    }

    private async Task StartAsync(Action<AthenaOptions> configure, IClientConfig config, bool policy)
    {
        _athena.Config.Returns(config);

        var services = new ServiceCollection()
            .AddLogging(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace))
            .AddSingleton(_athena)
            .AddAthenaGateway(configure);

        if (policy)
        {
            services.AddSingleton(Substitute.For<IAthenaCallPolicy>());
        }

        using var provider = services.BuildServiceProvider();

        foreach (var service in provider.GetServices<IHostedService>())
        {
            await service.StartAsync(CancellationToken.None);
        }
    }

    private static AmazonAthenaClient Aws(FakeAthena http, Action<AthenaSdkRetryOptions> configure)
    {
        var sdk = new AthenaSdkRetryOptions();

        configure(sdk);

        var config = new AmazonAthenaConfig { RegionEndpoint = RegionEndpoint.EUWest1, HttpClientFactory = http };

        sdk.ApplyTo(config);

        return new AmazonAthenaClient(new BasicAWSCredentials("key", "secret"), config);
    }

    private static AthenaQueryRunner Runner(IAmazonAthena client, ThrottleRecorder events, int maxRetries = 0, IAthenaCallPolicy? policy = null)
        => new(
            client,
            Options.Create(new AthenaOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(1),
                MaxPollInterval = TimeSpan.FromMilliseconds(2),
                RetryDelay = TimeSpan.FromMilliseconds(1),
                MaxRetries = maxRetries
            }),
            listeners: [events],
            callPolicy: policy);

    // A Polly pipeline that retries what AthenaTransientErrors says is transient, without pauses.
    private static IAthenaCallPolicy Policy(int retries)
        => new ServiceCollection()
            .AddAthenaResilience(p => p.AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = retries,
                Delay = TimeSpan.Zero,
                ShouldHandle = new PredicateBuilder().Handle<AmazonAthenaException>(AthenaTransientErrors.IsTransient)
            }))
            .BuildServiceProvider()
            .GetRequiredService<IAthenaCallPolicy>();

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

    private sealed class Factory(Func<string, IAmazonAthena> create) : IAthenaClientFactory
    {
        public IAmazonAthena CreateClient(string principal) => create(principal);
    }

    // The connection of the SDK to Athena: every request is counted and answered with an error, nothing leaves the process.
    private sealed class FakeAthena : HttpClientFactory
    {
        private int _requests;

        public HttpStatusCode Status { get; init; } = HttpStatusCode.BadRequest;

        public string ErrorType { get; init; } = "TooManyRequestsException";

        public int Requests => Volatile.Read(ref _requests);

        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(new Handler(this), disposeHandler: true);

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;

        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => true;

        private sealed class Handler(FakeAthena owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref owner._requests);

                var response = new HttpResponseMessage(owner.Status)
                {
                    Content = new StringContent(
                        $"{{\"__type\":\"{owner.ErrorType}\",\"message\":\"Rate exceeded\"}}",
                        Encoding.UTF8,
                        "application/x-amz-json-1.1")
                };

                response.Headers.TryAddWithoutValidation("x-amzn-ErrorType", owner.ErrorType);

                return Task.FromResult(response);
            }
        }
    }

    private sealed class ThrottleRecorder : AthenaDiagnosticEventListener
    {
        private readonly List<AthenaApiThrottledEvent> _all = [];

        public IReadOnlyList<AthenaApiThrottledEvent> Throttled
        {
            get
            {
                lock (_all)
                {
                    return [.. _all.Where(e => e.Source == AthenaThrottleSource.Athena)];
                }
            }
        }

        public override void ApiThrottled(AthenaApiThrottledEvent e)
        {
            lock (_all)
            {
                _all.Add(e);
            }
        }
    }

    private sealed class ListLogger : ILogger<AthenaQueryRunner>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, string Category, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(ListLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Entries)
                {
                    owner.Entries.Add((logLevel, category, formatter(state, exception)));
                }
            }
        }
    }
}

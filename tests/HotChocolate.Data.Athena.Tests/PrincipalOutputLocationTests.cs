using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// TEN-03: the results of different tenants lie under different prefixes of S3.
public class PrincipalOutputLocationTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly List<StartQueryExecutionRequest> _starts = [];

    public PrincipalOutputLocationTests()
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _starts.Add(call.Arg<StartQueryExecutionRequest>());
                return new StartQueryExecutionResponse { QueryExecutionId = $"q-{_starts.Count}" };
            });
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution { Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED } }
            });
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse());
    }

    // ---- the runner

    [Fact]
    public async Task The_location_of_a_statement_replaces_the_global_one()
    {
        await RunAsync(new AthenaStatement("SELECT 1", []) { OutputLocation = "s3://results/acme/" }, new AthenaOptions { OutputLocation = "s3://results/" });

        Assert.Equal("s3://results/acme/", _starts[0].ResultConfiguration.OutputLocation);
    }

    [Fact]
    public async Task A_statement_without_a_location_keeps_the_global_one()
    {
        await RunAsync("SELECT 1", new AthenaOptions { OutputLocation = "s3://results/" });

        Assert.Equal("s3://results/", _starts[0].ResultConfiguration.OutputLocation);
    }

    [Fact]
    public async Task The_other_settings_of_the_result_go_with_the_location_of_the_statement()
    {
        await RunAsync(
            new AthenaStatement("SELECT 1", []) { OutputLocation = "s3://results/acme/" },
            new AthenaOptions { ResultEncryption = AthenaResultEncryption.SseS3, ResultExpectedBucketOwner = "123456789012" });

        var configuration = _starts[0].ResultConfiguration;
        Assert.Equal("s3://results/acme/", configuration.OutputLocation);
        Assert.Equal("SSE_S3", configuration.EncryptionConfiguration.EncryptionOption.Value);
        Assert.Equal("123456789012", configuration.ExpectedBucketOwner);
    }

    [Fact]
    public async Task The_location_makes_a_query_of_its_own_for_the_idempotency_token()
    {
        await RunAsync(new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k", OutputLocation = "s3://r/a/" });
        await RunAsync(new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k", OutputLocation = "s3://r/b/" });
        await RunAsync(new AthenaStatement("SELECT 1", []) { IdempotencyKey = "k", OutputLocation = "s3://r/a/" });

        Assert.NotEqual(_starts[0].ClientRequestToken, _starts[1].ClientRequestToken);
        Assert.Equal(_starts[0].ClientRequestToken, _starts[2].ClientRequestToken);
    }

    [Fact]
    public async Task Statements_of_different_locations_do_not_share_a_run_or_a_cached_result()
    {
        var inner = new FakeRunner();
        var runner = new CachingAthenaQueryRunner(inner, Options.Create(new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) }));

        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { OutputLocation = "s3://r/a/" });
        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { OutputLocation = "s3://r/b/" });
        await runner.ExecuteAsync(new AthenaStatement("SELECT 1", []) { OutputLocation = "s3://r/a/" });

        Assert.Equal(2, inner.Statements.Count);
    }

    // ---- the expansion

    [Theory]
    [InlineData("s3://r/{principal}/", "acme", "s3://r/acme/")]
    [InlineData("s3://r/tenants/{principal}/results/", "acme", "s3://r/tenants/acme/results/")]
    [InlineData("s3://r/{principal}/", "acme corp", "s3://r/acme%20corp/")]
    [InlineData("s3://r/{principal}/", "a/b", "s3://r/a%2Fb/")]
    [InlineData("s3://r/{principal}/", "..", "s3://r/%2E%2E/")]
    [InlineData("s3://r/{principal}/", ".", "s3://r/%2E/")]
    [InlineData("s3://r/{principal}/", "../other", "s3://r/..%2Fother/")]
    [InlineData("s3://r/{principal}/", "user@example.com", "s3://r/user%40example.com/")]
    [InlineData("s3://r/{principal}/", "тенант", "s3://r/%D1%82%D0%B5%D0%BD%D0%B0%D0%BD%D1%82/")]
    [InlineData("s3://r/{principal}/", "{principal}", "s3://r/%7Bprincipal%7D/")]
    public void The_principal_is_written_into_the_template_as_one_safe_segment(string template, string principal, string expected)
        => Assert.Equal(expected, AthenaOutputLocation.Expand(template, principal));

    [Fact]
    public void Two_principals_never_make_the_same_location()
    {
        string[] principals = ["a/b", "a%2Fb", "a b", "a%20b", "..", "%2E%2E", "A", "a"];

        var locations = principals.Select(p => AthenaOutputLocation.Expand("s3://r/{principal}/", p)).ToArray();

        Assert.Equal(locations.Length, locations.Distinct().Count());
    }

    // ---- the executable

    [Fact]
    public async Task A_tenant_has_a_prefix_of_its_own()
    {
        var (executor, runner, tenant) = await ExecutorAsync(o => o.PrincipalOutputLocation = "s3://results/{principal}/");

        tenant.Value = "acme";
        await executor.ExecuteAsync("{ events { id } }");
        Assert.Equal("s3://results/acme/", runner.LastStatement!.OutputLocation);

        tenant.Value = "globex";
        await executor.ExecuteAsync("{ events { id } }");
        Assert.Equal("s3://results/globex/", runner.LastStatement!.OutputLocation);
    }

    [Fact]
    public async Task A_request_without_a_principal_uses_the_global_location()
    {
        var (executor, runner, _) = await ExecutorAsync(o =>
        {
            o.OutputLocation = "s3://results/shared/";
            o.PrincipalOutputLocation = "s3://results/{principal}/";
        });

        await executor.ExecuteAsync("{ events { id } }");

        Assert.Equal("s3://results/shared/", runner.LastStatement!.OutputLocation);
    }

    [Fact]
    public async Task Without_a_template_the_location_is_the_global_one_for_everybody()
    {
        var (executor, runner, tenant) = await ExecutorAsync(o => o.OutputLocation = "s3://results/");
        tenant.Value = "acme";

        await executor.ExecuteAsync("{ events { id } }");

        Assert.Equal("s3://results/", runner.LastStatement!.OutputLocation);
    }

    [Fact]
    public async Task Athena_does_not_reuse_a_result_that_lies_under_the_prefix_of_another_tenant()
    {
        var (executor, runner, tenant) = await ExecutorAsync(o =>
        {
            o.PrincipalOutputLocation = "s3://results/{principal}/";
            o.ResultReuseMaxAge = TimeSpan.FromMinutes(10);
        });

        tenant.Value = "acme";
        await executor.ExecuteAsync("{ events { id } }");

        Assert.Equal(TimeSpan.Zero, runner.LastStatement!.ResultReuseMaxAge);

        // Nobody in particular: the result lies in the shared place and may be reused.
        tenant.Value = null;
        await executor.ExecuteAsync("{ events { id } }");

        Assert.Equal(TimeSpan.FromMinutes(10), runner.LastStatement!.ResultReuseMaxAge);
    }

    [Fact]
    public async Task A_field_may_have_a_location_of_its_own()
    {
        var (executor, runner, tenant) = await ExecutorAsync(o =>
        {
            o.PrincipalOutputLocation = "s3://results/{principal}/";
            o.Fields["Query.reports"] = new AthenaSettings { PrincipalOutputLocation = "s3://reports/{principal}/" };
        });
        tenant.Value = "acme";

        await executor.ExecuteAsync("{ reports { id } }");

        Assert.Equal("s3://reports/acme/", runner.LastStatement!.OutputLocation);
    }

    [Fact]
    public async Task An_operation_the_server_knows_may_have_a_location_of_its_own()
    {
        const string document = "{ events { id } }";
        var hash = await HashOfAsync(document);

        var (executor, runner, _) = await ExecutorAsync(o => o.Operations[hash] = new AthenaOperationSettings
        {
            Query = { OutputLocation = "s3://operations/monthly/" }
        });

        await executor.ExecuteAsync(document);

        Assert.Equal("s3://operations/monthly/", runner.LastStatement!.OutputLocation);
    }

    [Fact]
    public async Task The_attribute_sets_a_location_for_a_field()
    {
        var (executor, runner, tenant) = await ExecutorAsync(o => o.PrincipalOutputLocation = "s3://results/{principal}/");
        tenant.Value = "acme";

        await executor.ExecuteAsync("{ archive { id } }");

        Assert.Equal("s3://archive/acme/", runner.LastStatement!.OutputLocation);
    }

    // ---- the options

    [Theory]
    [InlineData("results/{principal}/", "PrincipalOutputLocation")]
    [InlineData("s3://results/", "{principal}")]
    [InlineData("s3://results/{tenant}/", "{principal}")]
    [InlineData("s3://{principal}/", "bucket")]
    [InlineData("s3://results/{principal}/{principal}/", "once")]
    public void A_template_that_does_not_fit_stops_the_start(string template, string message)
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions { PrincipalOutputLocation = template });

        Assert.True(result.Failed);
        Assert.Contains(message, string.Join(' ', result.Failures!));
    }

    [Fact]
    public void A_location_in_a_layer_is_checked_like_the_global_one()
    {
        var options = new AthenaOptions();
        options.Entities["Event"] = new AthenaSettings { OutputLocation = "results/" };
        options.Fields["Query.events"] = new AthenaSettings { PrincipalOutputLocation = "s3://results/" };

        var result = new AthenaOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("Entities[\"Event\"].OutputLocation", string.Join(' ', result.Failures!));
        Assert.Contains("Fields[\"Query.events\"].PrincipalOutputLocation", string.Join(' ', result.Failures!));
    }

    [Fact]
    public void A_valid_template_passes()
        => Assert.True(new AthenaOptionsValidator().Validate(null, new AthenaOptions { PrincipalOutputLocation = "s3://results/{principal}/" }).Succeeded);

    [Fact]
    public void There_is_no_template_unless_the_server_sets_one()
        => Assert.Null(new AthenaOptions().PrincipalOutputLocation);

    // ---- support

    private Task RunAsync(AthenaStatement statement, AthenaOptions? options = null)
    {
        options ??= new AthenaOptions();
        options.PollInterval = TimeSpan.FromMilliseconds(1);
        options.MaxPollInterval = TimeSpan.FromMilliseconds(2);

        return new AthenaQueryRunner(_athena, Options.Create(options), NullLogger<AthenaQueryRunner>.Instance).ExecuteAsync(statement);
    }

    private sealed class Tenant
    {
        public string? Value { get; set; }
    }

    private static async Task<(IRequestExecutor Executor, FakeRunner Runner, Tenant Tenant)> ExecutorAsync(Action<AthenaOptions> configure)
    {
        var runner = new FakeRunner();
        var tenant = new Tenant();
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddSingleton(tenant)
            .AddAthenaPrincipal(sp => sp.GetRequiredService<Tenant>().Value)
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>());

        return (executor, runner, tenant);
    }

    private static readonly AsyncLocal<System.Runtime.CompilerServices.StrongBox<string?>?> s_hash = new();

    private static async Task<string> HashOfAsync(string document)
    {
        var box = new System.Runtime.CompilerServices.StrongBox<string?>();
        s_hash.Value = box;
        var (executor, _, _) = await ExecutorAsync(_ => { });

        await executor.ExecuteAsync(document);

        return box.Value ?? string.Empty;
    }

    public class Query
    {
        public async Task<IEnumerable<Event>> GetEvents(IResolverContext context, CancellationToken ct)
        {
            if (s_hash.Value is { } box)
            {
                box.Value = context.Operation.Hash;
            }

            return await context.AthenaQuery<Event>("events").ToListAsync(ct);
        }

        public async Task<IEnumerable<Event>> GetReports(IResolverContext context, CancellationToken ct)
            => await context.AthenaQuery<Event>("events").ToListAsync(ct);

        [AthenaSettings(PrincipalOutputLocation = "s3://archive/{principal}/")]
        public async Task<IEnumerable<Event>> GetArchive(IResolverContext context, CancellationToken ct)
            => await context.AthenaQuery<Event>("events").ToListAsync(ct);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }
}

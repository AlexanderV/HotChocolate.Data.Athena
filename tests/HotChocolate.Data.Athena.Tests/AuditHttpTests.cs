using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HotChocolate.Data.Athena.Tests;

// OBS-02, OBS-13: the user and the operation of a real HTTP request, through Kestrel and the pipeline of Hot Chocolate.
public class AuditHttpTests
{
    [Fact]
    public async Task The_user_and_the_operation_of_an_http_request_are_in_the_entry()
    {
        var recorder = new AuditTests.Recorder();
        var requests = new System.Collections.Concurrent.ConcurrentBag<System.Diagnostics.Activity>();

        // ASP.NET Core starts the Activity of a request only when somebody listens, as OpenTelemetry does.
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = requests.Add
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        var builder = WebApplication.CreateBuilder();

        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IAthenaQueryRunner>(new FakeRunner
        {
            Handler = _ => new AthenaResultSet(
                ["id"],
                [["e-1"]],
                new AthenaQueryStatistics("q-http", 4096, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, ReusedPreviousResult: false))
        });
        builder.Services.AddAthenaAudit(recorder.WriteAsync);
        builder.Services.AddAthenaGateway(o => o.RequirePartitionFilter = false);
        builder.Services
            .AddGraphQLServer()
            .AddQueryType<AuditTests.Query>()
            .AddFiltering()
            .AddSorting();

        await using var app = builder.Build();

        // The identity comes from a header here; in an application it comes from authentication.
        app.Use(async (context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, context.Request.Headers["X-User"].ToString())], "test"));
            await next();
        });
        app.MapGraphQL();

        await app.StartAsync();

        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
            {
                Content = JsonContent.Create(new { query = "query Overview { events { id } }" })
            };
            request.Headers.Add("X-User", "alice");

            using var response = await http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            Assert.True(response.IsSuccessStatusCode, body);
            Assert.DoesNotContain("\"errors\"", body);

            var entry = recorder.Single();

            Assert.Equal("alice", entry.User?.Identity?.Name);
            Assert.Equal("Overview", entry.Operation);
            Assert.Equal("query", entry.OperationType);
            Assert.Equal("Query.events", entry.Field);
            Assert.Equal("q-http", entry.QueryExecutionId);

            // The entry names the trace of the request.
            Assert.NotNull(entry.TraceId);
            Assert.Contains(requests, activity => activity.TraceId.ToString() == entry.TraceId);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // ASP.NET Core disposes the services of a request after the response has gone out: the entry of a refusal,
    // which a slow sink of the request is still writing then, is finished before the sink is disposed.
    [Fact]
    public async Task A_refusal_of_an_http_request_is_recorded_by_a_sink_of_the_request()
    {
        var written = new TaskCompletionSource<(AthenaAuditEntry Entry, bool Disposed)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();

        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IAthenaQueryRunner>(new FakeRunner());
        builder.Services.AddSingleton(written);
        builder.Services.AddAthenaAudit<SlowSink>();
        builder.Services.AddSingleton<IAthenaColumnAuthorizer>(new NoKind());
        builder.Services.AddAthenaGateway(o => o.RequirePartitionFilter = false);
        builder.Services
            .AddGraphQLServer()
            .AddQueryType<AuditTests.Query>()
            .AddFiltering()
            .AddSorting();

        await using var app = builder.Build();

        app.Use(async (context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "test"));
            await next();
        });
        app.MapGraphQL();

        await app.StartAsync();

        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient { BaseAddress = new Uri(address) };

            using var response = await http.PostAsync("/graphql", JsonContent.Create(new { query = "query Overview { events { kind } }" }));
            var body = await response.Content.ReadAsStringAsync();

            Assert.Contains(AthenaErrorCodes.ColumnForbidden, body);

            var (entry, disposed) = await written.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(disposed);
            Assert.Equal(AthenaAuditOutcome.Refused, entry.Outcome);
            Assert.Equal(AthenaErrorCodes.ColumnForbidden, entry.ErrorCode);
            Assert.Equal("alice", entry.User?.Identity?.Name);
            Assert.Equal("Overview", entry.Operation);
            Assert.Equal("Query.events", entry.Field);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private sealed class NoKind : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(AuditTests.Event.Kind);
    }

    private sealed class SlowSink(TaskCompletionSource<(AthenaAuditEntry, bool)> written) : IAthenaAuditSink, IDisposable
    {
        private bool _disposed;

        public async ValueTask WriteAsync(AthenaAuditEntry entry, CancellationToken cancellationToken)
        {
            await Task.Delay(200, cancellationToken);
            written.TrySetResult((entry, _disposed));
        }

        public void Dispose() => _disposed = true;
    }
}

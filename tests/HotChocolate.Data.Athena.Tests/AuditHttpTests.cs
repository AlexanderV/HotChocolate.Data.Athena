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

// OBS-02: the user and the operation of a real HTTP request, through Kestrel and the pipeline of Hot Chocolate.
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
}

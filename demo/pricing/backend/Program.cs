using Amazon.Athena;
using Demo.Api.Bootstrap;
using Demo.Api.Domain;
using Demo.Api.Domain.Model;
using Demo.Api.Http;
using Demo.Api.Security;
using Demo.Api.Trino;
using HotChocolate.Data.Athena;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

// Where Trino is: the second container of the compose file, or the one published on the host when the API runs from the IDE.
var trinoUrl = builder.Configuration["Trino:Url"] ?? "http://localhost:8181";

builder.Services.AddSingleton(sp => new TrinoAthenaEngine(
    new HttpClient { BaseAddress = new Uri(trinoUrl), Timeout = Timeout.InfiniteTimeSpan },
    catalog: "hive",
    schema: "demo",
    sp.GetRequiredService<ILogger<TrinoAthenaEngine>>()));

// The gateway talks to Athena through IAmazonAthena. Here the client is Trino behind the same interface, so everything
// the library does between GraphQL and the AWS call (queue, retries, cache, budgets, statistics) is the real code.
builder.Services.AddSingleton<IAmazonAthena>(sp => TrinoAthenaClient.Create(sp.GetRequiredService<TrinoAthenaEngine>()));

builder.Services.AddSingleton<DemoBootstrapState>();
builder.Services.AddHostedService<DemoBootstrap>();

builder.Services.AddAthenaGateway(o =>
{
    o.Database = "demo";
    o.Catalog = "hive";
    o.WorkGroup = "primary";
    o.OutputLocation = "s3://demo-athena-results/";

    // Limits of a query.
    o.DefaultLimit = 100;
    o.MaxLimit = 1000;
    o.MaxScannedBytesPerRequest = 1L * 1024 * 1024 * 1024;
    o.MaxQueriesPerRequest = 20;
    o.QueryTimeout = TimeSpan.FromSeconds(100);

    // Price: what Athena bills per terabyte scanned (the demo shows the estimate in the statistics).
    o.PricePerTerabyte = 5m;

    // The result cache of the gateway: a repeated query is answered from memory; `@athena(maxAge: 0)` skips it.
    o.CacheDuration = TimeSpan.FromMinutes(10);

    // Cursors are signed, so a client cannot invent one.
    o.CursorSigningKey = System.Text.Encoding.UTF8.GetBytes("demo-cursor-signing-key-0123456789abcdef");

    // The audience is developers: errors keep the text of the engine.
    o.IncludeErrorDetails = true;

    o.SlowQueries.SlowThreshold = TimeSpan.FromSeconds(8);
    o.WorkGroupCheck.Mode = AthenaStartupCheckMode.Warn;
});

builder.Services.AddDemoPolicies();
builder.Services.AddAthenaAuditLog();

builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

builder.Services
    .AddHealthChecks()
    .AddAthenaLiveness()
    .AddAthenaReadiness()
    .AddCheck<DemoBootstrapHealthCheck>("data", tags: [AthenaHealthTags.Ready]);

builder.Services
    .AddGraphQLServer()
    .AddQueryType<Query>()
    .AddAthenaFiltering()
    .AddAthenaSorting()
    .AddHttpRequestInterceptor<DemoRequestInterceptor>()
    .AddAthenaEntity<Product>("products", configure: o => o.SingularName = "product")
    .AddAthenaEntity<Term>("terms", configure: o => o.SingularName = "term")
    .AddAthenaStatistics(request => request.ClientAsked)
    .AddAthenaDirective(o =>
    {
        o.Explain = true;
        o.DryRun = true;
        o.Statistics = true;
    })
    .ModifyPagingOptions(o =>
    {
        o.MaxPageSize = 1000;
        o.DefaultPageSize = 50;
        o.IncludeTotalCount = true;
    })
    // A variable that carries a filter is priced by the static analysis as the worst filter its type allows (the whole input type),
    // so a request with `where: $where` costs thousands: the ceiling of 1000 is raised for the demo. The ceiling of the type cost
    // (MaxTypeCost, 1000) stays: the catalog shows that a report page whose `take` is a variable is rejected with HC0047.
    .ModifyCostOptions(o => o.MaxFieldCost = 10_000)
    .ModifyRequestOptions(o =>
    {
        o.ExecutionTimeout = TimeSpan.FromMinutes(3);
        o.IncludeExceptionDetails = false;
    });

var app = builder.Build();

// GraphQL over the HTTP QUERY method as well as POST. The method decides the route, so the middleware comes before routing.
app.UseMiddleware<QueryMethodMiddleware>(new PathString("/graphql"));
app.UseRouting();
app.UseCors();
app.MapGraphQL();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = check => check.Tags.Contains(AthenaHealthTags.Live) });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(AthenaHealthTags.Ready) });

app.MapGet("/demo/status", (DemoBootstrapState state) => new
{
    phase = state.Phase,
    error = state.Error,
    steps = state.Steps,
    pricesRows = state.PricesRows,
    productsRows = state.ProductsRows,
    offersRows = state.OffersRows
});

app.Run();

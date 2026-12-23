using Athena.Gateway;
using HotChocolate.Data.Athena;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

// The AWS credentials and the region come from the default chain (environment, profile, IAM role).
// The section is read and checked: a key that is not an option (Athena:MaxRetrys) stops the start and the message names it (DX-06).
builder.Services.AddAthenaGateway(builder.Configuration.GetSection("Athena"));
// Liveness calls no one; readiness asks Athena (a SELECT 1 in every workgroup of the gateway), and keeps the answer for 30 seconds.
builder.Services.AddHealthChecks().AddAthenaLiveness().AddAthenaReadiness();

builder.Services
    .AddGraphQLServer()
    .AddQueryType<Query>()
    .AddAthenaFiltering()
    .AddSorting()
    .AddAthenaStatistics()
    .ModifyRequestOptions(o => o.IncludeExceptionDetails = builder.Environment.IsDevelopment());

var app = builder.Build();

app.MapGraphQL();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = check => check.Tags.Contains(AthenaHealthTags.Live) });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(AthenaHealthTags.Ready) });

app.Run();

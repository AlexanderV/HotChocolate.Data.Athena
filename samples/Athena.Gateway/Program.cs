using Athena.Gateway;

var builder = WebApplication.CreateBuilder(args);

// The AWS credentials and the region come from the default chain (environment, profile, IAM role).
builder.Services.AddAthenaGateway(options => builder.Configuration.GetSection("Athena").Bind(options));
builder.Services.AddHealthChecks().AddAthena();

builder.Services
    .AddGraphQLServer()
    .AddQueryType<Query>()
    .AddAthenaFiltering()
    .AddSorting()
    .AddAthenaStatistics()
    .ModifyRequestOptions(o => o.IncludeExceptionDetails = builder.Environment.IsDevelopment());

var app = builder.Build();

app.MapGraphQL();
app.MapHealthChecks("/health");

app.Run();

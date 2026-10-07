using System.Security.Claims;
using HotChocolate.Execution;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

public class AuthorizationTests
{
    private readonly FakeRunner _runner = new();

    [Fact]
    public async Task Rows_are_restricted_to_the_tenant_of_the_user()
    {
        var json = await ExecuteAsync(
            """{ events(where: { or: [{ tenant: { eq: "other" } }, { kind: { eq: "click" } }] }) { id } }""",
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant", "acme")], "test")));

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            """SELECT "id" FROM "events" WHERE ("tenant" = 'other' OR "kind" = 'click') AND "tenant" = 'acme' LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_user_without_tenant_does_not_reach_athena()
    {
        var json = await ExecuteAsync("{ events { id } }", new ClaimsPrincipal(new ClaimsIdentity()));

        Assert.Contains("AUTH_NOT_AUTHORIZED", json);
        Assert.Empty(_runner.Statements);
    }

    private async Task<string> ExecuteAsync(string query, ClaimsPrincipal user)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);

        var request = OperationRequestBuilder.New()
            .SetDocument(query)
            .SetGlobalState("user", user)
            .Build();

        return (await executor.ExecuteAsync(request)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Event> GetEvents(IResolverContext context, [GlobalState("user")] ClaimsPrincipal user)
        {
            var tenant = user.FindFirst("tenant")?.Value
                ?? throw new GraphQLException(ErrorBuilder.New()
                    .SetMessage("The current user is not assigned to a tenant.")
                    .SetCode("AUTH_NOT_AUTHORIZED")
                    .Build());

            return context.AthenaQuery<Event>("events").Where(e => e.Tenant, tenant);
        }
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Tenant { get; set; }

        public string? Kind { get; set; }
    }
}

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// GQL-14
[Collection(TrinoCollection.Name)]
public class ExplainTrinoTests(TrinoFixture trino)
{
    private async Task<JsonElement> RunAsync(string query, bool parameters = false)
    {
        var json = await trino.ExecuteRawAsync(
            query,
            o => o.UseExecutionParameters = parameters,
            services => services.AddAthenaExplain(_ => AthenaExplainAccess.Plan),
            schema => schema.AddAthenaDirective(o =>
            {
                o.Explain = true;
                o.DryRun = true;
            }));

        return JsonDocument.Parse(json).RootElement.Clone();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_plan_of_the_engine_comes_with_the_response(bool parameters)
    {
        var response = await RunAsync("query @athena(explain: true) { gadgets(where: { id: { eq: \"g-1\" } }) { id } }", parameters);

        Assert.False(response.TryGetProperty("errors", out var errors), errors.ToString());

        var statement = Assert.Single(response.GetProperty("extensions").GetProperty("athena").GetProperty("explain").EnumerateArray());

        Assert.False(statement.TryGetProperty("planError", out var failed), failed.ToString());
        Assert.Contains("Fragment", statement.GetProperty("plan").GetString());
        Assert.True(statement.GetProperty("executed").GetBoolean());
    }

    [Fact]
    public async Task A_dry_run_sends_the_plan_only()
    {
        trino.Runner.Statements.Clear();

        var response = await RunAsync("query @athena(dryRun: true, explain: true) { gadgets { id } }");

        Assert.Equal(0, response.GetProperty("data").GetProperty("gadgets").GetArrayLength());
        Assert.StartsWith("EXPLAIN SELECT", Assert.Single(trino.Runner.Statements));
    }
}

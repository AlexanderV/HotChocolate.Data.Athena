using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// OBS-02: the statement and the rows of an entry come from a real engine. Trino has no QueryExecutionId and no
// scanned bytes to give, so these are not what is checked here.
[Collection(TrinoCollection.Name)]
public class AuditTrinoTests(TrinoFixture trino)
{
    private const string Orders = """query Orders { orders(where: { customer: { eq: "acme" } }, order: [{ id: ASC }]) { id customer } }""";

    [Fact]
    public async Task The_entry_has_the_rows_the_engine_returned_and_the_statement_without_its_values()
    {
        var entries = await RunAsync(Orders);

        var entry = Assert.Single(entries);

        Assert.Equal(AthenaAuditOutcome.Succeeded, entry.Outcome);
        Assert.Equal("Query.orders", entry.Field);
        Assert.Equal("Orders", entry.Operation);
        Assert.Equal("\"memory\".\"default\".\"orders\"", entry.Table);
        Assert.Equal(2, entry.Rows);
        Assert.Equal(["id", "customer"], entry.Columns);

        Assert.Contains("FROM \"memory\".\"default\".\"orders\"", entry.Sql);
        Assert.Contains("\"customer\" = ?", entry.Sql);
        Assert.DoesNotContain("acme", entry.Sql);
        Assert.Empty(entry.Parameters);
    }

    [Fact]
    public async Task The_full_statement_is_the_one_the_engine_ran()
    {
        var entries = await RunAsync(Orders, o => o.AuditDetail = AthenaAuditDetail.Full);

        var entry = Assert.Single(entries);

        Assert.Contains("\"customer\" = 'acme'", entry.Sql);
        Assert.Equal(entry.Sql, trino.Runner.Statements[^1]);
    }

    [Fact]
    public async Task With_execution_parameters_the_values_are_kept_apart_from_the_statement()
    {
        var entries = await RunAsync(
            Orders,
            o =>
            {
                o.AuditDetail = AthenaAuditDetail.Full;
                o.UseExecutionParameters = true;
            });

        var entry = Assert.Single(entries);

        Assert.DoesNotContain("acme", entry.Sql);
        Assert.Equal(["'acme'"], entry.Parameters);
        Assert.Equal(2, entry.Rows);
    }

    [Fact]
    public async Task A_query_with_no_rows_has_an_entry_with_zero_rows()
    {
        var entries = await RunAsync("""{ orders(where: { customer: { eq: "nobody" } }) { id } }""");

        var entry = Assert.Single(entries);

        Assert.Equal(0, entry.Rows);
        Assert.Equal(AthenaAuditOutcome.Succeeded, entry.Outcome);
    }

    private async Task<List<AthenaAuditEntry>> RunAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var entries = new List<AthenaAuditEntry>();

        await trino.ExecuteAsync(
            query,
            configure,
            services => services.AddAthenaAudit((entry, _) =>
            {
                lock (entries)
                {
                    entries.Add(entry);
                }

                return ValueTask.CompletedTask;
            }));

        return entries;
    }
}

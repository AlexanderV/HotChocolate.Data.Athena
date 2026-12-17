using System.Text.Json;
using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// HC-11: a schema made of the tables the engine has, without a class for any of them, and replaced when a table appears.
// The catalog here is what the engine says (SHOW TABLES, SHOW COLUMNS) for the tables the test names.
[Collection(TrinoCollection.Name)]
public class DynamicSchemaTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_tables_of_the_engine_are_fields_that_filter_order_page_and_aggregate()
    {
        await using var app = await App.StartAsync(trino, o => o.Include("crates", "places"));

        var data = await app.ExecuteAsync(
            """
            {
              crates(where: { qty: { lt: 9 } }, order: { id: ASC }) { id qty total tags counts attrs { key value } address { city zip } payload }
              places(where: { code: { eq: "ab" } }, order: { id: DESC }) { id code codes origin { country city } }
              cratesPage(take: 2, order: { id: ASC }) { items { id } totalCount }
              cratesConnection(first: 2) { nodes { id } pageInfo { hasNextPage } }
              cratesAggregate { count }
            }
            """);

        var crates = data.GetProperty("crates").EnumerateArray().ToArray();
        Assert.Equal(["c-1", "c-3"], crates.Select(c => c.GetProperty("id").GetString()));
        Assert.Equal(3, crates[0].GetProperty("qty").GetInt32());
        Assert.Equal(42, crates[0].GetProperty("total").GetInt64());
        Assert.Equal(["a", "b"], crates[0].GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("hits", crates[0].GetProperty("attrs")[0].GetProperty("key").GetString());
        Assert.Equal(7, crates[0].GetProperty("attrs")[0].GetProperty("value").GetInt64());
        Assert.Equal("Kyiv", crates[0].GetProperty("address").GetProperty("city").GetString());
        Assert.Equal(1, crates[0].GetProperty("payload").GetProperty("a").GetInt32());
        Assert.Equal(JsonValueKind.Null, crates[1].GetProperty("address").ValueKind);

        var places = data.GetProperty("places").EnumerateArray().ToArray();
        Assert.Equal(["p-3", "p-1"], places.Select(p => p.GetProperty("id").GetString()));
        Assert.Equal("UA", places[1].GetProperty("origin").GetProperty("country").GetString());

        Assert.Equal(["c-1", "c-2"], data.GetProperty("cratesPage").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()));
        Assert.Equal(3, data.GetProperty("cratesPage").GetProperty("totalCount").GetInt32());
        Assert.Equal(2, data.GetProperty("cratesConnection").GetProperty("nodes").GetArrayLength());
        Assert.True(data.GetProperty("cratesConnection").GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.Equal(3, data.GetProperty("cratesAggregate")[0].GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task A_table_that_was_created_is_a_field_after_the_refresh()
    {
        await using var app = await App.StartAsync(trino, o => o.Include("late_*"));

        Assert.DoesNotContain("lateThings", await app.FieldsAsync());
        Assert.False(await app.Refresher.RefreshAsync());

        await trino.Runner.ExecuteAsync("CREATE TABLE memory.default.late_things AS SELECT 'x-1' AS id, 5 AS qty");

        try
        {
            Assert.True(await app.Refresher.RefreshAsync());

            var data = await app.ExecuteWhenAsync("{ lateThings { id qty } }");

            Assert.Equal("x-1", data.GetProperty("lateThings")[0].GetProperty("id").GetString());
            Assert.Equal(5, data.GetProperty("lateThings")[0].GetProperty("qty").GetInt32());
        }
        finally
        {
            await trino.Runner.ExecuteAsync("DROP TABLE IF EXISTS memory.default.late_things");
        }
    }

    // ---- support

    private sealed class App : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly TrinoFixture _trino;

        private App(ServiceProvider provider, TrinoFixture trino)
        {
            _provider = provider;
            _trino = trino;
        }

        public IAthenaSchemaRefresher Refresher => _provider.GetRequiredService<IEnumerable<IAthenaSchemaRefresher>>().Single();

        public static async Task<App> StartAsync(TrinoFixture trino, Action<AthenaDynamicSchemaOptions> configure)
        {
            var services = new ServiceCollection()
                .AddSingleton<IAthenaQueryRunner>(trino.Runner)
                .AddSingleton<IAthenaTableCatalog>(new EngineCatalog(trino.Runner))
                .AddAthenaGateway(o =>
                {
                    o.Catalog = "memory";
                    o.Database = "default";
                    o.RequirePartitionFilter = false;
                });

            services
                .AddGraphQLServer()
                .AddQueryType<Query>()
                .AddAthenaFiltering()
                .AddAthenaSorting()
                .AddAthenaDynamicSchema(configure);

            var app = new App(services.BuildServiceProvider(), trino);
            await app.ExecutorAsync();

            return app;
        }

        public async Task<IReadOnlyList<string>> FieldsAsync() => (await ExecutorAsync()).Schema.QueryType.Fields.Select(f => f.Name).ToArray();

        public async Task<JsonElement> ExecuteAsync(string query)
        {
            var json = (await (await ExecutorAsync()).ExecuteAsync(query)).ToJson();
            var document = JsonDocument.Parse(json);

            Assert.False(document.RootElement.TryGetProperty("errors", out _), json);

            return document.RootElement.GetProperty("data");
        }

        // The schema is replaced when Hot Chocolate has seen the change.
        public async Task<JsonElement> ExecuteWhenAsync(string query)
        {
            for (var i = 0; i < 400; i++)
            {
                var json = (await (await ExecutorAsync()).ExecuteAsync(query)).ToJson();
                var document = JsonDocument.Parse(json);

                if (!document.RootElement.TryGetProperty("errors", out _))
                {
                    return document.RootElement.GetProperty("data");
                }

                await Task.Delay(25);
            }

            throw new TimeoutException("The schema was not replaced in 10 seconds.");
        }

        private async Task<IRequestExecutor> ExecutorAsync()
            => await _provider.GetRequiredService<IRequestExecutorProvider>().GetExecutorAsync();

        public ValueTask DisposeAsync()
        {
            _ = _trino;

            return _provider.DisposeAsync();
        }
    }

    public class Query
    {
        public string Hello => "hi";
    }

    // The tables of memory.default as the engine prints them.
    private sealed class EngineCatalog(TrinoQueryRunner runner) : IAthenaTableCatalog
    {
        public async Task<IReadOnlyList<AthenaTableDefinition>> ListTablesAsync(string? database = null, string? catalog = null, CancellationToken cancellationToken = default)
        {
            var names = (await runner.ExecuteAsync(new AthenaStatement($"SHOW TABLES FROM {catalog}.{database}", []), cancellationToken)).Rows.Select(r => r[0]!).Order().ToArray();
            var tables = new List<AthenaTableDefinition>();

            // Only the tables the tests read: the others of the engine have columns that are not the subject here.
            foreach (var name in names.Where(n => n is "crates" or "places" || n.StartsWith("late_")))
            {
                var columns = await runner.ExecuteAsync(new AthenaStatement($"SHOW COLUMNS FROM {catalog}.{database}.{name}", []), cancellationToken);

                tables.Add(new AthenaTableDefinition(
                    new AthenaTable(name, database, catalog),
                    columns.Rows.Select(row => new AthenaColumnDefinition(row[0]!, AthenaDataType.Parse(row[1]!)))));
            }

            return tables;
        }

        public Task<AthenaTableDefinition> GetTableAsync(AthenaTable table, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListDatabasesAsync(string? catalog = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Invalidate()
        {
        }
    }
}

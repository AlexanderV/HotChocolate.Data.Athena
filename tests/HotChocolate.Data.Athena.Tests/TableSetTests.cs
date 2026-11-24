using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// TEN-05: the table of a query comes from a list the server declared, never from what a client wrote.
public class TableSetTests
{
    private sealed class Tenant
    {
        public string? Value { get; set; }
    }

    private sealed class Run(IRequestExecutor executor, FakeRunner runner, Tenant tenant)
    {
        public FakeRunner Runner => runner;

        public string Sdl => executor.Schema.ToString();

        public Tenant Tenant => tenant;

        public async Task<string> ExecuteAsync(string query) => (await executor.ExecuteAsync(query)).ToJson();
    }

    private static async Task<Run> StartAsync(Action<AthenaTableSetBuilder> configure, string? tenantName = "acme", string set = "orders")
        => await StartAsync<Query>(configure, tenantName, set);

    private static async Task<Run> StartAsync<TQuery>(Action<AthenaTableSetBuilder> configure, string? tenantName = "acme", string set = "orders")
        where TQuery : class
    {
        var runner = new FakeRunner();
        var tenant = new Tenant { Value = tenantName };
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddSingleton(tenant)
            .AddAthenaPrincipal(sp => sp.GetRequiredService<Tenant>().Value)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .AddQueryType<TQuery>()
            .AddAthenaTableSet(set, configure);

        return new Run(await TestGateway.BuildAsync(builder), runner, tenant);
    }

    private static void Regions(AthenaTableSetBuilder set)
        => set.Table("EU", "sales_eu.orders").Table("US", "sales_us.orders").Table("ASIA", "sales_asia.orders");

    // ---- the client chooses from the list

    [Fact]
    public async Task The_client_chooses_a_data_set_from_the_list()
    {
        var run = await StartAsync(Regions);

        var json = await run.ExecuteAsync("{ orders(dataset: US) { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Contains("\"sales_us\".\"orders\"", run.Runner.Sql);
    }

    [Fact]
    public async Task The_schema_offers_exactly_the_values_of_the_list()
    {
        var run = await StartAsync(Regions);

        var sdl = run.Sdl;

        Assert.Contains("enum OrdersDataset", sdl);
        Assert.Contains("dataset: OrdersDataset", sdl);
        foreach (var key in new[] { "EU", "US", "ASIA" })
        {
            Assert.Contains(key, sdl);
        }

        Assert.DoesNotContain("sales_eu", sdl);
    }

    [Fact]
    public async Task A_value_outside_the_list_never_reaches_the_query()
    {
        var run = await StartAsync(Regions);

        var json = await run.ExecuteAsync("{ orders(dataset: MOON) { id } }");

        Assert.Contains("errors", json);
        Assert.Empty(run.Runner.Statements);
    }

    [Fact]
    public async Task A_string_in_place_of_the_value_is_refused_by_the_schema()
    {
        var run = await StartAsync(Regions);

        var json = await run.ExecuteAsync("""{ orders(dataset: "sales_eu.orders; DROP TABLE x") { id } }""");

        Assert.Contains("errors", json);
        Assert.Empty(run.Runner.Statements);
    }

    // ---- the principal chooses

    [Fact]
    public async Task Without_an_argument_the_table_is_the_one_of_the_principal()
    {
        var run = await StartAsync(set => set.Table("acme", "tenants.acme_orders").Table("globex", "tenants.globex_orders"));

        await run.ExecuteAsync("{ orders { id } }");
        Assert.Contains("\"tenants\".\"acme_orders\"", run.Runner.Sql);

        run.Tenant.Value = "globex";
        await run.ExecuteAsync("{ orders { id } }");
        Assert.Contains("\"tenants\".\"globex_orders\"", run.Runner.Sql);
    }

    [Fact]
    public async Task The_server_may_map_a_principal_to_a_key()
    {
        var run = await StartAsync(
            set => Regions(set.ForPrincipal(principal => principal.EndsWith("-eu", StringComparison.Ordinal) ? "EU" : "US")),
            tenantName: "globex-eu");

        await run.ExecuteAsync("{ orders { id } }");

        Assert.Contains("\"sales_eu\".\"orders\"", run.Runner.Sql);
    }

    [Fact]
    public async Task A_principal_that_has_no_table_gets_the_default_one()
    {
        var run = await StartAsync(set => Regions(set.Default("US")), tenantName: "stranger");

        await run.ExecuteAsync("{ orders { id } }");

        Assert.Contains("\"sales_us\".\"orders\"", run.Runner.Sql);
    }

    [Fact]
    public async Task A_request_without_a_principal_gets_the_default_one()
    {
        var run = await StartAsync(set => Regions(set.Default("EU")), tenantName: null);

        await run.ExecuteAsync("{ orders { id } }");

        Assert.Contains("\"sales_eu\".\"orders\"", run.Runner.Sql);
    }

    [Fact]
    public async Task Without_a_table_for_the_principal_and_without_a_default_the_query_is_refused()
    {
        var run = await StartAsync(Regions, tenantName: "stranger");

        var json = await run.ExecuteAsync("{ orders { id } }");

        Assert.Contains(AthenaErrorCodes.DatasetNotAvailable, json);
        Assert.Empty(run.Runner.Statements);
    }

    // ---- who may use which

    [Fact]
    public async Task A_data_set_may_be_closed_to_some_principals()
    {
        var run = await StartAsync(set => set
            .Table("EU", "sales_eu.orders")
            .Table("US", "sales_us.orders", access => access.Principal == "acme"));

        Assert.DoesNotContain("errors", await run.ExecuteAsync("{ orders(dataset: US) { id } }"));

        run.Tenant.Value = "globex";
        var json = await run.ExecuteAsync("{ orders(dataset: US) { id } }");

        Assert.Contains(AthenaErrorCodes.DatasetNotAvailable, json);
        Assert.DoesNotContain("sales_us", json);
    }

    [Fact]
    public async Task A_closed_data_set_looks_like_a_principal_that_has_no_table()
    {
        var run = await StartAsync(set => set.Table("US", "sales_us.orders", _ => false), tenantName: "globex");

        var closed = FirstError(await run.ExecuteAsync("{ orders(dataset: US) { id } }"));
        var none = FirstError(await run.ExecuteAsync("{ orders { id } }"));

        Assert.Equal(AthenaErrorCodes.DatasetNotAvailable, closed.Code);
        Assert.Equal("The data set is not available.", closed.Message);
        Assert.Equal(none, closed);
    }

    private static (string? Code, string? Message) FirstError(string json)
    {
        var error = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("errors")[0];

        return (error.GetProperty("extensions").GetProperty("code").GetString(), error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task The_answer_does_not_name_the_tables_of_the_list()
    {
        var run = await StartAsync(set => set.Table("EU", "sales_eu.orders").Table("US", "sales_us.orders", _ => false));

        var json = await run.ExecuteAsync("{ orders(dataset: US) { id } }");

        Assert.DoesNotContain("sales_", json);
        Assert.DoesNotContain("EU", json);
    }

    // ---- other callers

    [Fact]
    public async Task A_data_loader_or_a_service_selects_the_table_the_same_way()
    {
        var run = await StartAsync(set => set.Table("acme", "tenants.acme_orders"));

        await run.ExecuteAsync("{ ordersFromService { id } }");

        Assert.Contains("\"tenants\".\"acme_orders\"", run.Runner.Sql);
    }

    [Fact]
    public async Task A_name_the_server_never_declared_is_an_error_of_the_code()
    {
        var run = await StartAsync(Regions);

        var json = await run.ExecuteAsync("{ ordersFromUnknownSet { id } }");

        Assert.Contains("errors", json);
        Assert.Empty(run.Runner.Statements);
    }

    // ---- the declaration

    [Fact]
    public void A_key_has_to_be_a_name_of_a_value_of_GraphQL()
    {
        foreach (var key in new[] { "", "1US", "U S", "US-1", "ünicode" })
        {
            var ex = Assert.Throws<ArgumentException>(() => new AthenaTableSetBuilder().Table(key, "a.b"));
            Assert.Contains("key", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void A_key_is_declared_once()
        => Assert.Throws<ArgumentException>(() => new AthenaTableSetBuilder().Table("EU", "a.b").Table("EU", "a.c"));

    [Fact]
    public void The_default_is_one_of_the_keys()
    {
        var builder = new AthenaTableSetBuilder().Table("EU", "a.b").Default("US");

        Assert.Throws<InvalidOperationException>(() => builder.Build("orders"));
    }

    [Fact]
    public void A_set_has_a_table()
        => Assert.Throws<InvalidOperationException>(() => new AthenaTableSetBuilder().Build("orders"));

    [Fact]
    public void A_set_has_a_name_that_makes_a_name_of_a_type()
    {
        var builder = new AthenaTableSetBuilder().Table("EU", "a.b");

        Assert.Throws<ArgumentException>(() => builder.Build("my orders"));
    }

    [Fact]
    public void A_name_of_a_set_is_declared_once()
    {
        var services = new ServiceCollection()
            .AddAthenaTableSet("orders", set => set.Table("EU", "a.b"))
            .AddAthenaTableSet("orders", set => set.Table("US", "a.c"));

        using var provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => provider.CreateScope().ServiceProvider.GetRequiredService<IAthenaTables>());
    }

    [Fact]
    public async Task The_type_of_the_values_is_named_after_the_set()
    {
        var run = await StartAsync<SalesQuery>(Regions, set: "sales_orders");

        Assert.Contains("enum SalesOrdersDataset", run.Sdl);
    }

    // ---- support

    public class Query
    {
        [AthenaDataset("orders")]
        public async Task<IEnumerable<Order>> GetOrders(IResolverContext context, CancellationToken ct)
            => await context.AthenaQuery<Order>(context.AthenaDataset("orders")).ToListAsync(ct);

        public async Task<IEnumerable<Order>> GetOrdersFromService(IAthenaTables tables, IAthenaQueryFactory factory, CancellationToken ct)
            => await factory.Query<Order>(tables.Select("orders")).ToListAsync(ct);

        public async Task<IEnumerable<Order>> GetOrdersFromUnknownSet(IAthenaTables tables, IAthenaQueryFactory factory, CancellationToken ct)
            => await factory.Query<Order>(tables.Select("nothing")).ToListAsync(ct);
    }

    public class SalesQuery
    {
        [AthenaDataset("sales_orders")]
        public async Task<IEnumerable<Order>> GetOrders(IResolverContext context, CancellationToken ct)
            => await context.AthenaQuery<Order>(context.AthenaDataset("sales_orders")).ToListAsync(ct);
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;
    }
}

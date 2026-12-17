using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HotChocolate.Data.Athena.Tests;

// HC-11: the schema is made of the tables of the catalog, without a class for each, and is replaced when the tables change
public class DynamicSchemaTests
{
    private readonly FakeCatalog _catalog = new();

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["2"]])
            : new AthenaResultSet(["id", "qty", "tags"], [["o-1", "7", """["a"]"""], ["o-2", "9", "[]"]])
    };

    public DynamicSchemaTests()
    {
        _catalog.Tables.Add(Orders());
        _catalog.Tables.Add(Table("customers", ("id", "string"), ("name", "string")));
        _catalog.Tables.Add(Table("audit_log", ("id", "string"), ("who", "string")));
    }

    [Fact]
    public async Task A_table_that_is_named_becomes_a_field_with_a_type_of_its_columns()
    {
        var executor = await BuildAsync(o => o.Include("orders"));

        var type = executor.Schema.Types.GetType<ObjectType>("Orders");

        Assert.Equal(["id", "qty", "tags", "orderTotal", "address"], type.Fields.Select(f => f.Name).Where(n => n is not "__typename"));
        Assert.Equal("Int", type.Fields["qty"].Type.NamedType().Name);
        Assert.Equal("Long", type.Fields["orderTotal"].Type.NamedType().Name);
        Assert.Equal("OrdersAddress", type.Fields["address"].Type.NamedType().Name);
        Assert.Equal(["orders", "ordersAggregate", "ordersConnection", "ordersPage"], QueryFields(executor).Where(n => n.StartsWith("orders")).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("customers", QueryFields(executor));
    }

    [Fact]
    public async Task A_query_reads_the_table_with_the_filter_the_order_and_the_paging_of_every_entity()
    {
        var executor = await BuildAsync(o => o.Include("orders"));

        var json = (await executor.ExecuteAsync("""{ orders(where: { qty: { gt: 5 } }, order: { qty: DESC }, take: 2) { id qty tags } }""")).ToJson();

        Assert.DoesNotContain("\"errors\"", json);
        Assert.Contains("\"id\": \"o-1\"", json);
        Assert.Contains("\"qty\": 9", json);
        Assert.Equal("""SELECT "id", "qty", CAST("tags" AS JSON) AS "tags" FROM "sales"."orders" WHERE "qty" > 5 ORDER BY "qty" DESC LIMIT 2""", _runner.Sql);
    }

    [Fact]
    public async Task The_page_the_connection_and_the_aggregate_are_there_too()
    {
        var executor = await BuildAsync(o => o.Include("orders"));

        var page = (await executor.ExecuteAsync("{ ordersPage(take: 2) { items { id } totalCount } }")).ToJson();
        var connection = (await executor.ExecuteAsync("{ ordersConnection(first: 1) { nodes { id } pageInfo { hasNextPage } } }")).ToJson();
        var aggregate = (await executor.ExecuteAsync("{ ordersAggregate { count } }")).ToJson();

        Assert.DoesNotContain("\"errors\"", page);
        Assert.Contains("\"totalCount\": 2", page);
        Assert.DoesNotContain("\"errors\"", connection);
        Assert.Contains("\"id\": \"o-1\"", connection);
        Assert.DoesNotContain("\"errors\"", aggregate);
    }

    [Fact]
    public async Task Only_the_tables_that_are_named_are_in_the_schema_and_a_pattern_names_many()
    {
        var one = await BuildAsync(o => o.Include("orders"));
        var many = await BuildAsync(o => o.Include("*s", "audit_*"));
        var all = await BuildAsync(o => o.IncludeAll());
        var excluded = await BuildAsync(o => o.IncludeAll().Exclude("audit_*", "customers"));
        var upper = await BuildAsync(o => o.Include("ORDERS"));
        var named = await BuildAsync(o =>
        {
            o.Table("orders");
            o.Table("customers");
            o.Exclude("orders");
        });

        Assert.Equal(["orders"], Lists(one));
        Assert.Equal(["auditLog", "customers", "orders"], Lists(many));
        Assert.Equal(["auditLog", "customers", "orders"], Lists(all));
        Assert.Equal(["orders"], Lists(excluded));
        Assert.Equal(["orders"], Lists(upper));
        Assert.Equal(["customers"], Lists(named));
    }

    [Fact]
    public async Task A_table_that_is_named_one_by_one_is_taken_and_set_apart_from_the_others()
    {
        var executor = await BuildAsync(o => o
            .Include("orders")
            .Table("customers", t =>
            {
                t.TypeName = "Client";
                t.FieldName = "clients";
                t.SingularName = "client";
            }));

        Assert.Equal(["clients", "orders"], Lists(executor));
        Assert.NotNull(executor.Schema.Types.GetType<ObjectType>("Client"));
        Assert.Contains("client", QueryFields(executor));
        Assert.Equal("id", executor.Schema.QueryType.Fields["client"].Arguments.Single().Name);
    }

    [Fact]
    public async Task A_key_other_than_id_is_named_and_makes_the_connection()
    {
        _catalog.Tables.Add(Table("events", ("code", "string"), ("kind", "string")));

        var without = await BuildAsync(o => o.Include("events"));
        var with = await BuildAsync(o => o.Table("events", t => t.Key = "code"));

        Assert.DoesNotContain("eventsConnection", QueryFields(without));
        Assert.Contains("eventsConnection", QueryFields(with));
    }

    [Fact]
    public async Task The_names_are_made_by_functions_when_they_are_given()
    {
        var executor = await BuildAsync(o => o.Include("orders").TypeName = table => "Sales" + table.Name.ToUpperInvariant());

        Assert.NotNull(executor.Schema.Types.GetType<ObjectType>("SalesORDERS"));
        Assert.Contains("salesORDERS", QueryFields(executor));

        var fields = await BuildAsync(o =>
        {
            o.Include("orders");
            o.FieldName = table => "all_" + table.Name;
        });

        Assert.Contains("all_orders", QueryFields(fields));
        Assert.NotNull(fields.Schema.Types.GetType<ObjectType>("Orders"));
    }

    [Fact]
    public async Task What_every_table_has_is_chosen_for_all_of_them_and_a_table_may_choose_again()
    {
        var executor = await BuildAsync(o =>
        {
            o.Include("orders", "customers");
            o.Entity = e => e.Fields = AthenaEntityFields.List | AthenaEntityFields.Page;
            o.Table("customers", t => t.Entity = e => e.Fields = AthenaEntityFields.List);
        });

        Assert.Equal(["customers", "orders", "ordersPage"], QueryFields(executor).Where(n => n is "customers" or "orders" or "ordersPage" or "ordersConnection" or "customersPage").Order());
    }

    [Fact]
    public async Task Settings_of_an_entity_go_by_the_name_of_the_type_and_are_not_part_of_the_options_of_the_schema()
    {
        var executor = await BuildAsync(
            o => o.Include("orders"),
            athena => athena.Entities["Orders"] = new AthenaSettings { DefaultLimit = 5 });

        await executor.ExecuteAsync("{ orders { id } }");

        Assert.EndsWith("LIMIT 5", _runner.Sql);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => BuildAsync(o =>
        {
            o.Include("orders");
            o.Entity = e => e.Settings = s => s.DefaultLimit = 5;
        }));

        Assert.Contains("AthenaOptions.Entities[\"Orders\"]", Flatten(ex));
    }

    [Fact]
    public async Task Two_tables_with_one_name_in_the_schema_are_an_error_that_says_which()
    {
        _catalog.Tables.Add(Table("order_items", ("id", "string")));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => BuildAsync(o => o.Include("orders", "order_items").TypeName = _ => "Same"));

        Assert.Contains("`order_items` and `orders`", Flatten(ex));
        Assert.Contains("type `Same`", Flatten(ex));
    }

    [Fact]
    public async Task Two_tables_with_one_field_name_are_an_error_that_says_which()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => BuildAsync(o =>
        {
            o.Include("orders", "customers");
            o.FieldName = _ => "all";
        }));

        Assert.Contains("`customers` and `orders`", Flatten(ex));
        Assert.Contains("field `all`", Flatten(ex));
    }

    [Fact]
    public async Task The_name_of_the_field_by_key_is_taken_too_and_a_clash_is_an_error()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => BuildAsync(o =>
        {
            o.Include("orders", "customers");
            o.Table("customers", t => t.FieldName = "people");
            o.Table("orders", t => t.SingularName = "people");
        }));

        Assert.Contains("`customers` and `orders`", Flatten(ex));
        Assert.Contains("field `people`", Flatten(ex));
    }

    [Fact]
    public async Task A_field_that_needs_a_key_the_table_has_not_is_an_error_when_it_is_asked_for_and_is_left_out_when_it_is_not()
    {
        _catalog.Tables.Add(Table("events", ("code", "string")));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => BuildAsync(o =>
        {
            o.Include("events");
            o.Entity = e => e.Fields = AthenaEntityFields.List | AthenaEntityFields.Connection;
        }));

        Assert.Contains("`Events` has no key", Flatten(ex));

        var left = await BuildAsync(o => o.Include("events"));

        Assert.Equal(["events", "eventsAggregate", "eventsPage"], QueryFields(left).Where(n => n.StartsWith("events")).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Rights_on_columns_apply_to_the_fields_of_a_table_and_the_schema_still_has_the_column()
    {
        var executor = await BuildAsync(o => o.Include("orders"), services: s => s.AddSingleton<IAthenaColumnAuthorizer>(new DenyQty()));

        Assert.Contains("qty", executor.Schema.Types.GetType<ObjectType>("Orders").Fields.Select(f => f.Name));

        var denied = (await executor.ExecuteAsync("{ orders { id qty } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, denied);
        Assert.Empty(_runner.Statements);

        var allowed = (await executor.ExecuteAsync("{ orders { id } }")).ToJson();

        Assert.DoesNotContain("\"errors\"", allowed);
        Assert.Single(_runner.Statements);
    }

    [Fact]
    public async Task A_catalog_that_cannot_be_read_when_the_schema_is_built_stops_the_build()
    {
        _catalog.Failure = new InvalidOperationException("catalog is down");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => BuildAsync(o => o.Include("orders")));

        Assert.Contains("catalog is down", Flatten(ex));
    }

    [Fact]
    public async Task The_database_and_the_catalog_are_those_of_the_schema_and_else_those_of_the_gateway()
    {
        _catalog.Tables.Add(new AthenaTableDefinition(new AthenaTable("old_orders", "archive"), [new AthenaColumnDefinition("id", AthenaDataType.Parse("string"))]));

        var own = await BuildAsync(o =>
        {
            o.Include("*orders");
            o.Database = "archive";
            o.Catalog = "lake";
        }, athena => athena.Catalog = "main");

        Assert.Equal(["oldOrders"], Lists(own));
        Assert.Equal(("archive", "lake"), (_catalog.LastDatabase, _catalog.LastCatalog));

        var gateway = await BuildAsync(o => o.Include("*orders"), athena => athena.Catalog = "main");

        Assert.Equal(["orders"], Lists(gateway));
        Assert.Equal(("sales", "main"), (_catalog.LastDatabase, _catalog.LastCatalog));
    }

    [Fact]
    public async Task A_name_that_is_not_a_name_in_graphql_is_an_error_that_says_which()
    {
        _catalog.Tables.Add(Table("weird", ("id", "string"), ("ціна", "int")));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => BuildAsync(o => o.Include("weird")));

        Assert.Contains("`ціна`", Flatten(ex));
        Assert.Contains("`weird`", Flatten(ex));

        var named = await Assert.ThrowsAnyAsync<Exception>(() => BuildAsync(o => o.Include("orders").Table("orders", t => t.FieldName = "my orders")));

        Assert.Contains("`my orders`", Flatten(named));
    }

    [Fact]
    public void A_schema_without_tables_is_refused_when_it_is_added()
    {
        var builder = new ServiceCollection().AddGraphQLServer();

        var ex = Assert.Throws<ArgumentException>(() => builder.AddAthenaDynamicSchema(_ => { }));

        Assert.Contains("Name the tables", ex.Message);
    }

    [Fact]
    public async Task A_schema_without_a_database_says_so()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => BuildAsync(o => o.Include("orders"), database: null));

        Assert.Contains("database", Flatten(ex));
    }

    [Fact]
    public async Task A_table_that_is_not_in_the_database_is_not_a_field_and_the_schema_is_still_built()
    {
        var executor = await BuildAsync(o => o.Include("orders").Table("nothing"));

        Assert.Equal(["orders"], Lists(executor));
    }

    [Fact]
    public async Task The_query_type_has_to_be_named_query_for_the_fields_to_be_there()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddSingleton<IAthenaTableCatalog>(_catalog)
            .AddAthenaGateway(o => o.Database = "sales");

        var builder = services
            .AddGraphQLServer()
            .AddQueryType<RootQuery>()
            .AddFiltering()
            .AddSorting()
            .AddAthenaDynamicSchema(o => o.Include("orders"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () => await TestGateway.BuildAsync(builder));

        Assert.Contains("did not add orders", Flatten(ex));
        Assert.Contains("which is named `Root`", Flatten(ex));
    }

    // ---- the schema follows the catalog

    [Fact]
    public async Task A_refresh_without_a_change_changes_nothing()
    {
        var (provider, module) = Provide(o => o.Include("orders"));
        var first = await Executor(provider);

        Assert.False(await module.RefreshAsync());
        await Task.Delay(200);
        Assert.Same(first, await Executor(provider));
    }

    [Fact]
    public async Task A_column_that_was_added_is_a_field_after_the_refresh_and_the_old_schema_still_serves_what_began_on_it()
    {
        var (provider, module) = Provide(o => o.Include("orders"));
        var before = await Executor(provider);

        _catalog.Tables[0] = Table("orders", ("id", "string"), ("qty", "int"), ("tags", "array<string>"), ("order_total", "bigint"), ("address", "struct<city:string,zip:int>"), ("note", "string"));

        Assert.True(await module.RefreshAsync());

        var after = await ExecutorWhereAsync(provider, e => e.Schema.Types.GetType<ObjectType>("Orders").Fields.Any(f => f.Name == "note"));

        Assert.NotSame(before, after);
        Assert.DoesNotContain("note", before.Schema.Types.GetType<ObjectType>("Orders").Fields.Select(f => f.Name));
        Assert.DoesNotContain("\"errors\"", (await before.ExecuteAsync("{ orders { id } }")).ToJson());
        Assert.DoesNotContain("\"errors\"", (await after.ExecuteAsync("{ orders { id note } }")).ToJson());
        Assert.Contains("\"note\"", _runner.Sql);
    }

    [Fact]
    public async Task A_table_that_appeared_or_went_is_a_field_that_appears_or_goes()
    {
        var (provider, module) = Provide(o => o.Include("orders", "customers", "events"));

        Assert.Equal(["customers", "orders"], Lists(await Executor(provider)));

        _catalog.Tables.Add(Table("events", ("id", "string")));
        Assert.True(await module.RefreshAsync());
        Assert.Equal(["customers", "events", "orders"], Lists(await ExecutorWhereAsync(provider, e => Lists(e).Contains("events"))));

        _catalog.Tables.RemoveAll(t => t.Table.Name == "customers");
        Assert.True(await module.RefreshAsync());
        Assert.Equal(["events", "orders"], Lists(await ExecutorWhereAsync(provider, e => !Lists(e).Contains("customers"))));
    }

    [Fact]
    public async Task A_change_of_a_table_that_is_not_named_is_not_a_change()
    {
        var (provider, module) = Provide(o => o.Include("orders"));
        var first = await Executor(provider);

        _catalog.Tables[2] = Table("audit_log", ("id", "string"), ("who", "string"), ("when", "string"));
        _catalog.Tables.Add(Table("other", ("id", "string")));

        Assert.False(await module.RefreshAsync());
        await Task.Delay(200);
        Assert.Same(first, await Executor(provider));
    }

    [Fact]
    public async Task The_settings_of_the_entity_stay_with_a_table_that_changed_because_its_type_keeps_its_name()
    {
        var (provider, module) = Provide(o => o.Include("orders"), athena => athena.Entities["Orders"] = new AthenaSettings { DefaultLimit = 3 });
        await (await Executor(provider)).ExecuteAsync("{ orders { id } }");

        _catalog.Tables[0] = Table("orders", ("id", "string"), ("qty", "int"), ("tags", "array<string>"), ("note", "string"));
        await module.RefreshAsync();
        var after = await ExecutorWhereAsync(provider, e => e.Schema.Types.GetType<ObjectType>("Orders").Fields.Any(f => f.Name == "note"));
        await after.ExecuteAsync("{ orders { id } }");

        Assert.EndsWith("LIMIT 3", _runner.Sql);
    }

    [Fact]
    public async Task A_catalog_that_cannot_be_read_leaves_the_schema_as_it_is()
    {
        var (provider, module) = Provide(o => o.Include("orders"));
        var first = await Executor(provider);

        _catalog.Failure = new InvalidOperationException("catalog is down");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => module.RefreshAsync());

        Assert.Contains("catalog is down", ex.Message);
        await Task.Delay(200);
        Assert.Same(first, await Executor(provider));

        _catalog.Failure = null;
        Assert.False(await module.RefreshAsync());
    }

    [Fact]
    public async Task A_column_that_is_no_name_in_graphql_fails_the_refresh_and_the_schema_stays()
    {
        var (provider, module) = Provide(o => o.Include("orders"));
        var first = await Executor(provider);

        _catalog.Tables[0] = Table("orders", ("id", "string"), ("ціна", "int"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => module.RefreshAsync());

        Assert.Contains("`ціна`", ex.Message);
        await Task.Delay(200);
        Assert.Same(first, await Executor(provider));
    }

    [Fact]
    public async Task The_refresher_is_in_the_services_for_the_one_who_wants_to_ask()
    {
        var (provider, module) = Provide(o => o.Include("orders"));

        Assert.Same(module, provider.GetRequiredService<IEnumerable<IAthenaSchemaRefresher>>().Single());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task With_an_interval_the_catalog_is_read_by_the_service_and_the_schema_follows_it()
    {
        var (provider, _) = Provide(o =>
        {
            o.Include("orders");
            o.RefreshInterval = TimeSpan.FromMilliseconds(50);
        });
        var first = await Executor(provider);
        var services = provider.GetServices<IHostedService>().ToArray();

        foreach (var service in services)
        {
            await service.StartAsync(CancellationToken.None);
        }

        try
        {
            _catalog.Tables[0] = Table("orders", ("id", "string"), ("qty", "int"), ("tags", "array<string>"), ("note", "string"));

            var second = await ExecutorWhereAsync(provider, e => e.Schema.Types.GetType<ObjectType>("Orders").Fields.Any(f => f.Name == "note"));

            Assert.NotSame(first, second);

            // A catalog that fails does not stop the service.
            _catalog.Failure = new InvalidOperationException("down");
            await Task.Delay(150);
            _catalog.Failure = null;
            _catalog.Tables[0] = Table("orders", ("id", "string"), ("qty", "int"), ("tags", "array<string>"), ("note", "string"), ("more", "string"));

            await ExecutorWhereAsync(provider, e => e.Schema.Types.GetType<ObjectType>("Orders").Fields.Any(f => f.Name == "more"));
        }
        finally
        {
            foreach (var service in services)
            {
                await service.StopAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task Without_an_interval_the_service_reads_nothing()
    {
        var (provider, _) = Provide(o => o.Include("orders"));
        var first = await Executor(provider);
        var services = provider.GetServices<IHostedService>().ToArray();

        foreach (var service in services)
        {
            await service.StartAsync(CancellationToken.None);
        }

        _catalog.Tables[0] = Table("orders", ("id", "string"), ("note", "string"));
        await Task.Delay(200);

        foreach (var service in services)
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.Same(first, await Executor(provider));
    }

    // ---- support

    private static AthenaTableDefinition Table(string name, params (string Column, string Type)[] columns)
        => new(new AthenaTable(name, "sales"), columns.Select(c => new AthenaColumnDefinition(c.Column, AthenaDataType.Parse(c.Type))));

    private static AthenaTableDefinition Orders()
        => Table("orders", ("id", "string"), ("qty", "int"), ("tags", "array<string>"), ("order_total", "bigint"), ("address", "struct<city:string,zip:int>"));

    private static string Flatten(Exception ex) => string.Join(" | ", Chain(ex).Select(e => e.Message));

    private static IEnumerable<Exception> Chain(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            yield return ex;

            if (ex is SchemaException schema)
            {
                foreach (var error in schema.Errors)
                {
                    yield return new Exception(error.Message, error.Exception);
                }
            }
        }
    }

    private static IEnumerable<string> QueryFields(IRequestExecutor executor)
        => executor.Schema.QueryType.Fields.Select(f => f.Name).Where(n => !n.StartsWith("__"));

    // The list fields: `orders`, not `ordersPage`.
    private static string[] Lists(IRequestExecutor executor)
        => QueryFields(executor)
            .Where(n => n is not "hello" && !n.EndsWith("Page") && !n.EndsWith("Connection") && !n.EndsWith("Aggregate") && n != "client")
            .Order(StringComparer.Ordinal)
            .ToArray();

    private async Task<IRequestExecutor> BuildAsync(
        Action<AthenaDynamicSchemaOptions> configure,
        Action<AthenaOptions>? athena = null,
        string? database = "sales",
        Action<IServiceCollection>? services = null)
    {
        var collection = new ServiceCollection();
        services?.Invoke(collection);

        var builder = collection
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddSingleton<IAthenaTableCatalog>(_catalog)
            .AddAthenaGateway(o =>
            {
                o.Database = database;
                athena?.Invoke(o);
            })
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .AddAthenaDynamicSchema(configure);

        return await TestGateway.BuildAsync(builder);
    }

    private (ServiceProvider Provider, AthenaSchemaModule Module) Provide(Action<AthenaDynamicSchemaOptions> configure, Action<AthenaOptions>? athena = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddSingleton<IAthenaTableCatalog>(_catalog)
            .AddAthenaGateway(o =>
            {
                o.Database = "sales";
                athena?.Invoke(o);
            });

        services
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .AddAthenaDynamicSchema(configure);

        var provider = services.BuildServiceProvider();

        return (provider, (AthenaSchemaModule)provider.GetRequiredService<IEnumerable<IAthenaSchemaRefresher>>().Single());
    }

    private static async Task<IRequestExecutor> Executor(ServiceProvider provider)
        => await provider.GetRequiredService<IRequestExecutorProvider>().GetExecutorAsync();

    // Hot Chocolate builds the new schema when it sees the module change, not at once.
    private static async Task<IRequestExecutor> ExecutorWhereAsync(ServiceProvider provider, Func<IRequestExecutor, bool> condition)
    {
        for (var i = 0; i < 400; i++)
        {
            var executor = await Executor(provider);

            if (condition(executor))
            {
                return executor;
            }

            await Task.Delay(25);
        }

        throw new Xunit.Sdk.XunitException("The schema was not replaced in 10 seconds.");
    }

    private sealed class DenyQty : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo member, AthenaColumnUsage usage) => member.Name != "Qty";
    }

    public class Query
    {
        public string Hello => "hi";
    }

    [GraphQLName("Root")]
    public class RootQuery
    {
        public string Hello => "hi";
    }

    private sealed class FakeCatalog : IAthenaTableCatalog
    {
        public List<AthenaTableDefinition> Tables { get; } = [];

        public Exception? Failure { get; set; }

        public string? LastDatabase { get; private set; }

        public string? LastCatalog { get; private set; }

        public Task<IReadOnlyList<AthenaTableDefinition>> ListTablesAsync(string? database = null, string? catalog = null, CancellationToken cancellationToken = default)
        {
            LastDatabase = database;
            LastCatalog = catalog;

            return Failure is { } failure
                ? Task.FromException<IReadOnlyList<AthenaTableDefinition>>(failure)
                : Task.FromResult<IReadOnlyList<AthenaTableDefinition>>([.. Tables.Where(t => t.Table.Database == database)]);
        }

        public Task<AthenaTableDefinition> GetTableAsync(AthenaTable table, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListDatabasesAsync(string? catalog = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Invalidate()
        {
        }
    }
}

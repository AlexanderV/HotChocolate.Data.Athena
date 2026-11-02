using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// HC-02
public class EntityRegistrationTests
{
    private readonly FakeRunner _runner;
    private AthenaResultSet? _rows;

    public EntityRegistrationTests()
    {
        _runner = new FakeRunner
        {
            Handler = sql => sql.StartsWith("SELECT count(*)")
                ? new AthenaResultSet(["_col0"], [["57"]])
                : _rows ?? new AthenaResultSet(["id", "region", "amount"], [["o-1", "eu", "10"], ["o-2", "us", "20"], ["o-3", "eu", "30"]])
        };
    }

    // ---- the fields that are generated

    [Fact]
    public async Task All_the_fields_of_an_entity_are_generated()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order"));

        var fields = executor.Schema.QueryType.Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order().ToArray();

        Assert.Equal(["order", "orders", "ordersAggregate", "ordersConnection", "ordersPage"], fields);
        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "orders"));
        Assert.Equal(["distinct", "order", "skip", "take", "where"], Arguments(executor, "ordersPage"));
        Assert.Equal(["after", "before", "distinct", "first", "last", "order", "where"], Arguments(executor, "ordersConnection"));
        Assert.Equal(["id"], Arguments(executor, "order"));
        Assert.Contains("groupBy", Arguments(executor, "ordersAggregate"));
    }

    [Fact]
    public async Task The_field_by_key_exists_only_with_a_singular_name()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders"));

        Assert.Equal(
            ["orders", "ordersAggregate", "ordersConnection", "ordersPage"],
            executor.Schema.QueryType.Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order());
    }

    [Fact]
    public async Task The_field_by_key_takes_the_type_of_the_key()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Counter>("counters", "sales.counters", o =>
        {
            o.SingularName = "counter";
            o.Fields = AthenaEntityFields.ByKey;
        }));

        Assert.Equal("Int!", executor.Schema.QueryType.Fields["counter"].Arguments["id"].Type.ToString());
    }

    [Fact]
    public async Task The_key_of_the_field_by_key_is_not_null()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o =>
        {
            o.SingularName = "order";
            o.Fields = AthenaEntityFields.ByKey;
        }));

        Assert.Equal("String!", executor.Schema.QueryType.Fields["order"].Arguments["id"].Type.ToString());
    }

    [Fact]
    public async Task The_fields_to_generate_are_chosen_by_the_server()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o =>
        {
            o.SingularName = "order";
            o.Fields = AthenaEntityFields.List | AthenaEntityFields.ByKey;
        }));

        Assert.Equal(
            ["order", "orders"],
            executor.Schema.QueryType.Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order());
    }

    [Fact]
    public async Task The_arguments_of_the_list_are_chosen_by_the_server()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o =>
        {
            o.Arguments = AthenaArguments.Take | AthenaArguments.TimeTravel;
        }));

        Assert.Equal(["asOf", "asOfVersion", "order", "take", "where"], Arguments(executor, "orders"));
        // The pages have their own skip and take; the other arguments of the list are theirs too.
        Assert.Equal(["asOf", "asOfVersion", "order", "skip", "take", "where"], Arguments(executor, "ordersPage"));
        Assert.Equal(["after", "asOf", "asOfVersion", "before", "first", "last", "order", "where"], Arguments(executor, "ordersConnection"));
    }

    [Fact]
    public async Task Filtering_sorting_and_backward_paging_can_be_left_out()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o =>
        {
            o.Filtering = false;
            o.Sorting = false;
            o.BackwardPaging = false;
        }));

        Assert.Equal(["distinct", "skip", "take"], Arguments(executor, "orders"));
        Assert.Equal(["distinct", "skip", "take"], Arguments(executor, "ordersPage"));
        Assert.Equal(["after", "distinct", "first"], Arguments(executor, "ordersConnection"));
    }

    [Fact]
    public async Task Two_entities_share_one_query_type()
    {
        var executor = await CreateAsync(b => b
            .AddAthenaEntity<Order>("orders", "sales.orders", o => o.Fields = AthenaEntityFields.List)
            .AddAthenaEntity<Note>("notes", "sales.notes", o => o.Fields = AthenaEntityFields.List));

        Assert.Equal(
            ["notes", "orders"],
            executor.Schema.QueryType.Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order());
    }

    [Fact]
    public async Task The_generated_fields_sit_beside_the_fields_of_the_developer()
    {
        var executor = await CreateAsync(
            b => b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.Fields = AthenaEntityFields.List),
            query: d => d.Field("hello").Resolve("world"));

        Assert.Contains("world", (await executor.ExecuteAsync("{ hello }")).ToJson());
        Assert.NotNull(executor.Schema.QueryType.Fields["orders"]);
    }

    [Fact]
    public async Task The_aggregate_takes_the_settings_of_the_server()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o =>
        {
            o.Aggregation = a =>
            {
                a.Functions = AthenaAggregateFunctions.Count;
                a.GroupByFields = [nameof(Order.Region)];
            };
        }));

        var schema = executor.Schema.ToString().ReplaceLineEndings("\n");

        Assert.Contains("enum OrderKeyField", schema);
        Assert.DoesNotContain("SUM", schema);
    }

    [Fact]
    public async Task The_total_count_can_be_left_out()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.TotalCount = false));

        var schema = executor.Schema.ToString();

        Assert.DoesNotContain("totalCount", schema);
    }

    [Fact]
    public async Task The_description_goes_to_the_generated_fields()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.Description = "Sales orders."));

        Assert.Equal("Sales orders.", executor.Schema.QueryType.Fields["orders"].Description);
        Assert.Equal("Sales orders.", executor.Schema.QueryType.Fields["ordersConnection"].Description);
    }

    [Fact]
    public async Task An_object_type_of_the_developer_for_the_entity_is_kept()
    {
        var executor = await CreateAsync(b => b
            .AddType<NoteType>()
            .AddAthenaEntity<Note>("notes", "sales.notes", o => o.Fields = AthenaEntityFields.List | AthenaEntityFields.Page));

        var schema = executor.Schema.ToString();

        Assert.Contains("type Note", schema);
        Assert.Contains("body: String", schema);
    }

    // ---- what the fields do

    [Fact]
    public async Task The_list_reads_the_table_with_filter_order_and_take()
    {
        var json = await ExecuteAsync(
            """{ orders(where: { region: { eq: "eu" } }, order: [{ amount: DESC }], take: 5) { id amount } }""");

        Assert.Equal(
            """SELECT "id", "amount" FROM "sales"."orders" WHERE "region" = 'eu' ORDER BY "amount" DESC LIMIT 5""",
            _runner.Sql);
        Assert.Contains("\"o-1\"", json);
        Assert.Contains("\"amount\": 10", json);
    }

    [Fact]
    public async Task The_list_without_arguments_takes_the_default_limit()
    {
        await ExecuteAsync("{ orders { id } }");

        Assert.Equal("""SELECT "id" FROM "sales"."orders" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_list_takes_distinct()
    {
        await ExecuteAsync("{ orders(distinct: true) { region } }");

        Assert.Equal("""SELECT DISTINCT "region" FROM "sales"."orders" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_page_has_items_page_info_and_total_count()
    {
        var json = await ExecuteAsync(
            "{ ordersPage(skip: 20, take: 2) { items { id } pageInfo { hasNextPage hasPreviousPage } totalCount } }");

        Assert.Equal(
            ["""SELECT "id" FROM "sales"."orders" ORDER BY "id" ASC OFFSET 20 LIMIT 3""", "SELECT count(*) FROM \"sales\".\"orders\""],
            _runner.Statements.Order());
        Assert.Contains("\"hasNextPage\": true", json);
        Assert.Contains("\"hasPreviousPage\": true", json);
        Assert.Contains("\"totalCount\": 57", json);
    }

    [Fact]
    public async Task The_connection_pages_by_the_key_of_the_entity()
    {
        var json = await ExecuteAsync(
            "{ ordersConnection(first: 2) { nodes { id } pageInfo { hasNextPage } totalCount } }");

        Assert.Contains("""SELECT "id" FROM "sales"."orders" ORDER BY "id" ASC LIMIT 3""", _runner.Statements);
        Assert.Contains("\"hasNextPage\": true", json);
        Assert.Contains("\"totalCount\": 57", json);
    }

    [Fact]
    public async Task The_aggregate_groups_the_table()
    {
        await ExecuteAsync("{ ordersAggregate(groupBy: [REGION]) { keys { region } count } }");

        Assert.Equal(
            """SELECT "region" AS "k_region", count(*) AS "count" FROM "sales"."orders" GROUP BY "region" LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task The_field_by_key_reads_one_row()
    {
        var json = await ExecuteAsync("""{ order(id: "o-1") { id region } }""", singular: true);

        Assert.Equal("""SELECT "id", "region" FROM "sales"."orders" WHERE "id" = 'o-1' LIMIT 1""", _runner.Sql);
        Assert.Contains("\"id\": \"o-1\"", json);
        Assert.Contains("\"region\": \"eu\"", json);
    }

    [Fact]
    public async Task The_field_by_key_returns_null_when_there_is_no_row()
    {
        _rows = new AthenaResultSet(["id", "region"], []);

        var json = await ExecuteAsync("""{ order(id: "missing") { id } }""", singular: true);

        Assert.Contains("\"order\": null", json);
    }

    [Fact]
    public async Task The_field_by_key_takes_an_integer_key()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Counter>("counters", "sales.counters", o =>
        {
            o.SingularName = "counter";
            o.Fields = AthenaEntityFields.ByKey;
        }));
        _rows = new AthenaResultSet(["id"], [["7"]]);

        var json = (await executor.ExecuteAsync("{ counter(id: 7) { id } }")).ToJson();

        Assert.Equal("""SELECT "id" FROM "sales"."counters" WHERE "id" = 7 LIMIT 1""", _runner.Sql);
        Assert.Contains("\"id\": 7", json);
    }

    // ---- the table

    [Fact]
    public async Task The_table_comes_from_the_attribute_of_the_entity()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<TaggedOrder>("taggedOrders", configure: o => o.Fields = AthenaEntityFields.List));

        await executor.ExecuteAsync("{ taggedOrders { id } }");

        Assert.Equal("""SELECT "id" FROM "reports"."tagged_orders" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_table_of_the_call_wins_over_the_attribute()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<TaggedOrder>("taggedOrders", "other.copy", o => o.Fields = AthenaEntityFields.List));

        await executor.ExecuteAsync("{ taggedOrders { id } }");

        Assert.Equal("""SELECT "id" FROM "other"."copy" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public void An_entity_without_a_table_is_refused()
    {
        var exception = Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddGraphQLServer().AddAthenaEntity<Order>("orders"));

        Assert.Contains("`Order` has no table", exception.Message);
        Assert.Contains("[AthenaTable(", exception.Message);
    }

    [Fact]
    public void A_field_by_key_without_a_singular_name_is_refused()
    {
        var exception = Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddGraphQLServer().AddAthenaEntity<Order>("orders", "sales.orders", o => o.Fields = AthenaEntityFields.ByKey));

        Assert.Contains("SingularName", exception.Message);
    }

    [Fact]
    public void No_field_at_all_is_refused()
    {
        var exception = Assert.Throws<ArgumentException>(
            () => new ServiceCollection().AddGraphQLServer().AddAthenaEntity<Order>("orders", "sales.orders", o => o.Fields = AthenaEntityFields.None));

        Assert.Contains("no field", exception.Message);
    }

    [Theory]
    [InlineData(AthenaEntityFields.Connection)]
    [InlineData(AthenaEntityFields.ByKey)]
    public void An_entity_without_a_key_cannot_have_fields_that_need_it(AthenaEntityFields fields)
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddGraphQLServer().AddAthenaEntity<Keyless>("things", "sales.things", o =>
            {
                o.SingularName = "thing";
                o.Fields = fields;
            }));

        Assert.Contains("`Keyless` has no key", exception.Message);
        Assert.Contains("[AthenaKey]", exception.Message);
    }

    [Fact]
    public async Task An_entity_without_a_key_has_the_other_fields()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Keyless>("things", "sales.things", o => o.SingularName = "thing"));

        // The default asks for all fields; the ones that need a key are left out for an entity without one.
        Assert.Equal(
            ["things", "thingsAggregate", "thingsPage"],
            executor.Schema.QueryType.Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order());
    }

    // ---- the rest of the library works on the generated fields

    [Fact]
    public async Task The_settings_of_the_entity_apply_to_every_generated_field()
    {
        await ExecuteAsync(
            "{ orders(take: 500) { id } ordersPage(take: 40) { items { id } } }",
            configure: o => o.Settings = s => s.MaxLimit = 7);

        Assert.Contains("""SELECT "id" FROM "sales"."orders" LIMIT 7""", _runner.Statements);
        Assert.Contains("""SELECT "id" FROM "sales"."orders" ORDER BY "id" ASC LIMIT 8""", _runner.Statements);
    }

    [Fact]
    public async Task The_row_filter_of_the_entity_applies_to_every_generated_field()
    {
        var executor = await CreateAsync(
            b => b
                .AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order")
                .Services.AddAthenaRowFilter<Order>((filter, _) => filter.Where(e => e.Region, "eu")));

        await executor.ExecuteAsync("{ orders { id } }");
        await executor.ExecuteAsync("{ ordersConnection(first: 1) { nodes { id } } }");
        await executor.ExecuteAsync("""{ order(id: "o-1") { id } }""");
        await executor.ExecuteAsync("{ ordersAggregate { count } }");

        Assert.Equal(4, _runner.Statements.Count(sql => sql.Contains("\"region\" = 'eu'")));
    }

    [Fact]
    public async Task The_column_authorizer_applies_to_the_generated_fields()
    {
        var executor = await CreateAsync(b =>
        {
            b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order");
            b.Services.AddScoped<IAthenaColumnAuthorizer, NoAmount>();
        });

        var list = (await executor.ExecuteAsync("{ orders { id amount } }")).ToJson();
        var byKey = (await executor.ExecuteAsync("""{ order(id: "o-1") { id amount } }""")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, list);
        Assert.Contains(AthenaErrorCodes.ColumnForbidden, byKey);
    }

    [Fact]
    public async Task The_field_by_key_does_not_filter_by_a_column_the_user_may_not_filter_by()
    {
        var executor = await CreateAsync(b =>
        {
            b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order");
            b.Services.AddScoped<IAthenaColumnAuthorizer, NoIdFilter>();
        });

        var json = (await executor.ExecuteAsync("""{ order(id: "o-1") { region } }""")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_partition_check_applies_to_the_generated_fields()
    {
        var executor = await CreateAsync(
            b => b.AddAthenaEntity<Logged>("logs", "sales.logs", o => o.SingularName = "log"),
            partitionFilter: true);

        var list = (await executor.ExecuteAsync("{ logs { id } }")).ToJson();
        var byKey = (await executor.ExecuteAsync("""{ log(id: "l-1") { id } }""")).ToJson();
        var filtered = (await executor.ExecuteAsync("""{ logs(where: { day: { eq: "2024-01-15" } }) { id } }""")).ToJson();

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, list);
        // A key is not a partition: the lookup needs the day as well, and the field has no argument for it.
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, byKey);
        Assert.DoesNotContain("\"errors\"", filtered);
    }

    [Fact]
    public async Task The_field_by_key_of_a_partitioned_table_can_be_let_through_with_the_settings_of_the_field()
    {
        var executor = await CreateAsync(
            b =>
            {
                b.AddAthenaEntity<Logged>("logs", "sales.logs", o => o.SingularName = "log");
                b.Services.ConfigureAthenaField("Query.log", s => s.RequirePartitionFilter = false);
            },
            partitionFilter: true);

        var byKey = (await executor.ExecuteAsync("""{ log(id: "l-1") { id } }""")).ToJson();
        var list = (await executor.ExecuteAsync("{ logs { id } }")).ToJson();

        Assert.DoesNotContain("\"errors\"", byKey);
        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, list);
    }

    [Fact]
    public async Task The_entity_is_registered_for_the_table_check()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders"));

        var registrations = Services(executor).GetServices<AthenaTableRegistration>().ToArray();

        var registration = Assert.Single(registrations);
        Assert.Equal(typeof(Order), registration.EntityType);
        Assert.Equal(new AthenaTable("orders", "sales"), registration.Table);
        Assert.False(registration.TimeTravel);
    }

    [Fact]
    public async Task A_pair_registered_twice_is_read_once_by_the_table_check()
    {
        var athena = Substitute.For<Amazon.Athena.IAmazonAthena>();
        athena.GetTableMetadataAsync(Arg.Any<Amazon.Athena.Model.GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Amazon.Athena.Model.GetTableMetadataResponse
            {
                TableMetadata = new Amazon.Athena.Model.TableMetadata
                {
                    Columns = [new Amazon.Athena.Model.Column { Name = "id", Type = "varchar" }, new Amazon.Athena.Model.Column { Name = "region", Type = "varchar" }, new Amazon.Athena.Model.Column { Name = "amount", Type = "integer" }]
                }
            });
        var executor = await CreateAsync(b =>
        {
            b.AddAthenaEntity<Order>("orders", "sales.orders");
            b.Services.AddAthenaTableCheck<Order>("sales.orders");
        });
        var registrations = Services(executor).GetServices<AthenaTableRegistration>().ToArray();

        var findings = await new AthenaTableChecker(athena, Microsoft.Extensions.Options.Options.Create(new AthenaOptions { Database = "sales" }), registrations).CheckAsync();

        Assert.Equal(2, registrations.Length);
        Assert.Empty(findings);
        await athena.Received(1).GetTableMetadataAsync(Arg.Any<Amazon.Athena.Model.GetTableMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Time_travel_arguments_make_the_table_an_Iceberg_table_in_the_check()
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o => o.Arguments = AthenaArguments.Paging | AthenaArguments.AsOf));

        Assert.True(Assert.Single(Services(executor).GetServices<AthenaTableRegistration>()).TimeTravel);
    }

    [Fact]
    public async Task A_query_type_with_another_name_is_reported_instead_of_ignoring_the_fields()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.BuildAsync(
            new ServiceCollection()
                .AddSingleton<IAthenaQueryRunner>(_runner)
                .AddAthenaGateway()
                .AddGraphQLServer()
                .AddQueryType<OtherRoot>()
                .AddFiltering()
                .AddSorting()
                .AddAthenaEntity<Order>("orders", "sales.orders")));

        Assert.Contains("AddAthenaEntity<Order>(\"orders\")", exception.Message);
        Assert.Contains("OtherRoot", exception.Message);
        Assert.Contains("OperationTypeNames.Query", exception.Message);
    }

    // ---- support

    private async Task<string> ExecuteAsync(string query, bool singular = false, Action<AthenaEntityOptions>? configure = null)
    {
        var executor = await CreateAsync(b => b.AddAthenaEntity<Order>("orders", "sales.orders", o =>
        {
            if (singular)
            {
                o.SingularName = "order";
            }

            configure?.Invoke(o);
        }));

        var json = (await executor.ExecuteAsync(query)).ToJson();

        Assert.DoesNotContain("\"errors\"", json);
        return json;
    }

    private async Task<IRequestExecutor> CreateAsync(
        Action<IRequestExecutorBuilder> configure,
        Action<IObjectTypeDescriptor>? query = null,
        bool partitionFilter = false)
    {
        var builder = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = partitionFilter)
            .AddGraphQLServer()
            .AddQueryType(d =>
            {
                d.Name(OperationTypeNames.Query);
                query?.Invoke(d);
            })
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false);

        configure(builder);

        return await TestGateway.BuildAsync(builder);
    }

    private static string[] Arguments(IRequestExecutor executor, string field)
        => executor.Schema.QueryType.Fields[field].Arguments.Select(a => a.Name).Order().ToArray();

    private static IServiceProvider Services(IRequestExecutor executor)
        => executor.Schema.Services.GetRequiredService<IRootServiceProviderAccessor>().ServiceProvider;

    private sealed class NoAmount : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(Order.Amount);
    }

    private sealed class NoIdFilter : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo property, AthenaColumnUsage usage)
            => !(property.Name == nameof(Order.Id) && usage == AthenaColumnUsage.Filter);
    }

    public class Order
    {
        public string Id { get; set; } = string.Empty;

        public string? Region { get; set; }

        public int Amount { get; set; }
    }

    public class Note
    {
        public string Id { get; set; } = string.Empty;

        public string? Text { get; set; }
    }

    public class NoteType : ObjectType<Note>
    {
        protected override void Configure(IObjectTypeDescriptor<Note> descriptor)
        {
            descriptor.Field(n => n.Text).Name("body");
        }
    }

    public class Counter
    {
        public int Id { get; set; }
    }

    public class Logged
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string Day { get; set; } = string.Empty;
    }

    public class Keyless
    {
        public string Name { get; set; } = string.Empty;
    }

    [AthenaTable("reports.tagged_orders")]
    public class TaggedOrder
    {
        public string Id { get; set; } = string.Empty;
    }

    public class OtherRoot
    {
        public string Hello => "world";
    }
}

using System.Reflection;
using System.Text.Json;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Amazon.Athena;
using KeyNotFoundException = System.Collections.Generic.KeyNotFoundException;

namespace HotChocolate.Data.Athena.Tests;

// HC-10: a row of a table without a class: the class is made from the definition of the table, the values are read by the name of the column
public class DynamicRowTests
{
    private static readonly AthenaTable s_orders = new("orders", "sales");

    // ---- the class of the rows

    [Fact]
    public void A_class_has_a_property_per_column_of_the_type_the_column_is_read_as()
    {
        var type = AthenaRowTypes.For(Orders());

        Assert.True(typeof(AthenaRow).IsAssignableFrom(type));
        Assert.Equal(typeof(string), Property(type, "Id"));
        Assert.Equal(typeof(decimal?), Property(type, "Amount"));
        Assert.Equal(typeof(int?), Property(type, "Qty"));
        Assert.Equal(typeof(long?), Property(type, "Total"));
        Assert.Equal(typeof(short?), Property(type, "Small"));
        Assert.Equal(typeof(float?), Property(type, "Ratio"));
        Assert.Equal(typeof(double?), Property(type, "Score"));
        Assert.Equal(typeof(bool?), Property(type, "Paid"));
        Assert.Equal(typeof(DateTime?), Property(type, "Created"));
        Assert.Equal(typeof(DateTimeOffset?), Property(type, "Seen"));
        Assert.Equal(typeof(DateOnly?), Property(type, "Shipped"));
        Assert.Equal(typeof(TimeOnly?), Property(type, "Opens"));
        Assert.Equal(typeof(Guid?), Property(type, "Ref"));
        Assert.Equal(typeof(byte[]), Property(type, "Raw"));
        Assert.Equal(typeof(JsonElement?), Property(type, "Payload"));
        Assert.Equal(typeof(string), Property(type, "Code"));
        Assert.Equal(typeof(List<string>), Property(type, "Tags"));
        Assert.Equal(typeof(List<long?>), Property(type, "Counts"));
        Assert.Equal(typeof(Dictionary<string, long?>), Property(type, "Attrs"));
    }

    [Fact]
    public void A_decimal_that_a_decimal_cannot_hold_is_an_athena_decimal()
    {
        var type = AthenaRowTypes.For(new AthenaTableDefinition(s_orders, [Column("small", "decimal(28,2)"), Column("big", "decimal(38,10)")]));

        Assert.Equal(typeof(decimal?), Property(type, "Small"));
        Assert.Equal(typeof(AthenaDecimal?), Property(type, "Big"));
    }

    [Fact]
    public void A_row_column_is_a_class_of_its_own_with_the_fields_as_properties()
    {
        var address = Property(AthenaRowTypes.For(Orders()), "Address");

        Assert.Equal(typeof(string), Property(address, "City"));
        Assert.Equal(typeof(int?), Property(address, "Zip"));
        Assert.Equal("OrdersAddress", address.GetCustomAttribute<GraphQLNameAttribute>()!.Name);
        Assert.Equal(["city", "zip"], AthenaEntityMap.For(address).Columns.Select(c => c.Name));

        var lines = Property(AthenaRowTypes.For(Orders()), "Lines");
        var line = lines.GetGenericArguments()[0];

        Assert.Equal(typeof(List<>), lines.GetGenericTypeDefinition());
        Assert.Equal(typeof(string), Property(line, "Sku"));
    }

    [Fact]
    public void A_row_without_names_is_matched_by_the_order_of_its_properties()
    {
        var point = Property(
            AthenaRowTypes.For(new AthenaTableDefinition(s_orders, [Column("point", "row(double, double)")])),
            "Point");

        var map = AthenaEntityMap.For(point);

        Assert.True(map.IsPositional);
        Assert.Equal([typeof(double?), typeof(double?)], map.Columns.Select(c => c.Property.PropertyType));
    }

    [Fact]
    public void The_class_knows_its_table_and_its_name_in_a_schema()
    {
        var type = AthenaRowTypes.For(Orders());

        Assert.Equal(s_orders, AthenaRowTypes.TableOf(type));
        Assert.Equal("Orders", type.GetCustomAttribute<GraphQLNameAttribute>()!.Name);
        Assert.Equal("SalesOrders", AthenaRowTypes.For(Orders(), "SalesOrders").GetCustomAttribute<GraphQLNameAttribute>()!.Name);
        Assert.Throws<InvalidOperationException>(() => AthenaRowTypes.TableOf(typeof(string)));
    }

    [Fact]
    public void The_columns_are_mapped_by_their_names_in_the_catalog()
    {
        var map = AthenaEntityMap.For(AthenaRowTypes.For(Orders()));

        Assert.Equal(Orders().Columns.Select(c => c.Name), map.Columns.Select(c => c.Name));
        Assert.True(map.Columns.Single(c => c.Name == "day").IsPartition);
        Assert.Equal("id", map.Key!.Name);
        Assert.True(map.Columns.Single(c => c.Name == "code").IsFixedLength);
        Assert.All(map.Columns, c => Assert.True(c.IsNullable, c.Name));
    }

    [Fact]
    public void A_column_that_is_a_char_is_fixed_in_length_and_one_that_is_a_uuid_is_a_uuid()
    {
        var type = AthenaRowTypes.For(Orders());

        Assert.True(type.GetProperty("Code")!.GetCustomAttribute<AthenaColumnAttribute>()!.FixedLength);
        Assert.True(type.GetProperty("Ref")!.GetCustomAttribute<AthenaColumnAttribute>()!.Uuid);
        Assert.False(type.GetProperty("Id")!.GetCustomAttribute<AthenaColumnAttribute>()!.FixedLength);
        Assert.True(Property(type, "Chars").IsGenericType);
        Assert.True(type.GetProperty("Chars")!.GetCustomAttribute<AthenaColumnAttribute>()!.FixedLength);
    }

    [Fact]
    public void The_key_of_the_definition_is_the_key_of_the_class()
    {
        var definition = Orders().WithKey("code");

        Assert.Equal("code", AthenaEntityMap.For(AthenaRowTypes.For(definition)).Key!.Name);
        Assert.NotNull(AthenaRowTypes.For(definition).GetProperty("Code")!.GetCustomAttribute<AthenaKeyAttribute>());
        Assert.Equal("Id", AthenaEntityMap.For(AthenaRowTypes.For(new AthenaTableDefinition(s_orders, [Column("id", "int"), Column("a", "int")]))).Key!.Property.Name);
        Assert.Null(AthenaEntityMap.For(AthenaRowTypes.For(new AthenaTableDefinition(s_orders, [Column("a", "int"), Column("b", "int")]))).Key);
    }

    [Fact]
    public void A_table_with_a_dot_or_a_quote_in_its_name_is_the_table_of_its_class_again()
    {
        foreach (var table in new[] { new AthenaTable("tab.le", "my.db"), new AthenaTable("say \"hi\"", "db", "cat.alog") })
        {
            var type = AthenaRowTypes.For(new AthenaTableDefinition(table, [Column("id", "int")]));

            Assert.Equal(table, AthenaRowTypes.TableOf(type));
        }
    }

    [Fact]
    public void The_same_definition_is_the_same_class_and_another_one_is_another()
    {
        var one = AthenaRowTypes.For(Orders());

        Assert.Same(one, AthenaRowTypes.For(Orders()));
        Assert.NotSame(one, AthenaRowTypes.For(Orders(), "Other"));

        var changed = AthenaRowTypes.For(new AthenaTableDefinition(s_orders, [.. Orders().Columns, Column("extra", "int")]));

        Assert.NotSame(one, changed);
        Assert.Equal("Orders", changed.GetCustomAttribute<GraphQLNameAttribute>()!.Name);

        // The settings of the entity are found by the name of its class: a table that changed has to keep it.
        Assert.Equal("Orders", one.Name);
        Assert.Equal("Orders", changed.Name);
        Assert.NotNull(changed.GetProperty("Extra"));
        Assert.Null(one.GetProperty("Extra"));
    }

    [Theory]
    [InlineData("order_id", "OrderId")]
    [InlineData("Order-Id", "OrderId")]
    [InlineData("2fa", "C2fa")]
    [InlineData("___", "Column")]
    [InlineData("ціна", "Ціна")]
    public void The_property_is_named_by_the_words_of_the_column(string column, string property)
    {
        var type = AthenaRowTypes.For(new AthenaTableDefinition(new AthenaTable("names_" + Guid.NewGuid().ToString("N")), [Column(column, "int")]));

        Assert.NotNull(type.GetProperty(property));
        Assert.Equal(column, type.GetProperty(property)!.GetCustomAttribute<AthenaColumnAttribute>()!.Name);
    }

    [Fact]
    public void Two_columns_with_the_same_words_get_two_properties()
    {
        var type = AthenaRowTypes.For(new AthenaTableDefinition(
            new AthenaTable("twice_" + Guid.NewGuid().ToString("N")),
            [Column("order_id", "int"), Column("order-id", "int"), Column("orderid", "int")]));

        Assert.NotNull(type.GetProperty("OrderId"));
        Assert.NotNull(type.GetProperty("OrderId2"));
        Assert.NotNull(type.GetProperty("Orderid"));
        Assert.Equal(["order_id", "order-id", "orderid"], AthenaEntityMap.For(type).Columns.Select(c => c.Name));
    }

    [Fact]
    public void A_column_may_be_named_as_what_a_row_can_do()
    {
        var type = AthenaRowTypes.For(new AthenaTableDefinition(
            new AthenaTable("named_" + Guid.NewGuid().ToString("N")),
            [Column("count", "int"), Column("keys", "int"), Column("values", "int"), Column("table", "int"), Column("item", "int"), Column("get", "int")]));

        var row = (AthenaRow)Activator.CreateInstance(type)!;
        type.GetProperty("Count")!.SetValue(row, 3);
        type.GetProperty("Table")!.SetValue(row, 4);

        Assert.Equal(3, row["count"]);
        Assert.Equal(4, row["table"]);
        Assert.Equal(["count", "keys", "values", "table", "item", "get"], row.GetColumns());
    }

    [Fact]
    public void The_properties_are_in_the_order_of_the_columns()
    {
        var map = AthenaEntityMap.For(AthenaRowTypes.For(Orders()));

        Assert.Equal(Orders().Columns.Select(c => c.Name), map.Columns.Select(c => c.Name));
    }

    // ---- the row

    [Fact]
    public async Task A_row_is_read_by_the_name_of_the_column_as_a_dictionary()
    {
        var rows = await ReadAsync();
        var row = rows[0];

        Assert.Equal("o-1", row["id"]);
        Assert.Equal("o-1", row["ID"]);
        Assert.Equal(12.5m, row["amount"]);
        Assert.Equal(3, row["qty"]);
        Assert.Equal(42L, row["total"]);
        Assert.Equal(new DateTime(2024, 3, 4, 5, 6, 7), row["created"]);
        Assert.Equal(new DateOnly(2024, 3, 4), row["shipped"]);
        Assert.Equal(true, row["paid"]);
        Assert.Equal(Guid.Parse("11111111-2222-3333-4444-555555555555"), row["ref"]);
        Assert.Equal("ab", row["code"]);
        Assert.Equal(["a", "b"], Assert.IsType<List<string>>(row["tags"]));
        Assert.Equal([1L, null, 3L], Assert.IsType<List<long?>>(row["counts"]));
        Assert.Equal(7L, Assert.IsType<Dictionary<string, long?>>(row["attrs"])["hits"]);
    }

    [Fact]
    public async Task A_value_that_is_a_row_of_the_table_is_an_object_with_properties()
    {
        var row = (await ReadAsync())[0];

        var address = row["address"]!;

        Assert.Equal("Kyiv", address.GetType().GetProperty("City")!.GetValue(address));
        Assert.Equal(1001, address.GetType().GetProperty("Zip")!.GetValue(address));
    }

    [Fact]
    public async Task NULL_is_null_and_a_column_the_query_does_not_have_is_an_error()
    {
        var row = (await ReadAsync())[1];

        Assert.Null(row["amount"]);
        Assert.Null(row["paid"]);
        Assert.Null(row["address"]);
        Assert.True(row.Contains("amount"));

        var ex = Assert.Throws<KeyNotFoundException>(() => row["nothing"]);

        Assert.Contains("`nothing`", ex.Message);
        Assert.Contains("orders", ex.Message);
        Assert.False(row.TryGetValue("nothing", out var value));
        Assert.Null(value);
        Assert.False(row.Contains("nothing"));
    }

    [Fact]
    public async Task A_value_is_taken_as_the_type_that_is_wanted()
    {
        var row = (await ReadAsync())[0];

        Assert.Equal(3L, row.Get<long>("qty"));
        Assert.Equal(3, row.Get<int>("qty"));
        Assert.Equal(3, row.Get<int?>("qty"));
        Assert.Equal(3.0, row.Get<double>("qty"));
        Assert.Equal("3", row.Get<string>("qty"));
        Assert.Equal("03/04/2024", row.Get<string>("shipped"));
        Assert.Equal(new DateOnly(2024, 3, 4), row.Get<DateOnly>("shipped"));
        Assert.Equal(["a", "b"], row.Get<List<string>>("tags"));
        Assert.Equal(0, (await ReadAsync())[1].Get<int>("qty"));
        Assert.Null((await ReadAsync())[1].Get<long?>("total"));

        var ex = Assert.Throws<InvalidCastException>(() => row.Get<DateOnly>("qty"));

        Assert.Contains("`qty`", ex.Message);
        Assert.Throws<KeyNotFoundException>(() => row.Get<int>("nothing"));
    }

    [Fact]
    public async Task A_row_is_a_read_only_dictionary_of_the_columns_it_has()
    {
        var row = (await ReadAsync())[0];
        var dictionary = (IReadOnlyDictionary<string, object?>)row;

        Assert.Equal(Orders().Columns.Count, dictionary.Count);
        Assert.Equal(Orders().Columns.Select(c => c.Name), dictionary.Keys);
        Assert.True(dictionary.ContainsKey("Total"));
        Assert.Equal(42L, dictionary["total"]);
        Assert.Equal(42L, dictionary.Values.ElementAt(3));
        Assert.Equal(Orders().Columns.Count, dictionary.Count());
        Assert.Contains(new KeyValuePair<string, object?>("id", "o-1"), dictionary);
        Assert.Equal(row.GetColumns(), row.ToDictionary().Keys);
        Assert.Equal("o-1", row.ToDictionary()["ID"]);
        Assert.Equal(s_orders, row.GetTable());
    }

    [Fact]
    public async Task A_row_has_the_columns_the_query_read_not_those_it_left_out()
    {
        var factory = Factory(new FakeRunner { ResultSet = new AthenaResultSet(["id", "qty"], [["o-1", "3"]]) });

        var row = (await factory.Create(Simple()).Select("id", "qty").ToListAsync())[0];

        Assert.Equal(["id", "qty"], row.GetColumns());
        Assert.False(row.Contains("total"));
        Assert.Throws<KeyNotFoundException>(() => row["total"]);
        Assert.Equal(2, ((IReadOnlyDictionary<string, object?>)row).Count);
    }

    // ---- the query

    [Fact]
    public async Task The_query_reads_the_columns_of_the_table_with_the_limit_of_the_gateway()
    {
        var runner = new FakeRunner();

        await Factory(runner, Simple()).Create(Simple()).ToListAsync();

        Assert.Equal("SELECT \"id\", \"qty\", CAST(\"tags\" AS JSON) AS \"tags\" FROM \"sales\".\"orders\" LIMIT 100", runner.Sql);
    }

    [Fact]
    public async Task A_condition_is_a_column_an_operator_and_a_value_of_the_type_of_the_column()
    {
        var runner = new FakeRunner();
        var query = Factory(runner, Simple()).Create(Simple());

        await query.Where("id", "o-1").ToListAsync();
        Assert.Contains("""WHERE "id" = 'o-1'""", runner.Sql);

        await query.Where("qty", 5L).ToListAsync();
        Assert.Contains("""WHERE "qty" = 5""", runner.Sql);

        await query.Where("qty", null).ToListAsync();
        Assert.Contains("""WHERE "qty" IS NULL""", runner.Sql);

        await query.Where("qty", AthenaRowOperator.Greater, 5).ToListAsync();
        Assert.Contains("""WHERE "qty" > 5""", runner.Sql);

        await query.Where("qty", AthenaRowOperator.GreaterOrEqual, "5").ToListAsync();
        Assert.Contains("""WHERE "qty" >= 5""", runner.Sql);

        await query.Where("qty", AthenaRowOperator.Less, 5).ToListAsync();
        Assert.Contains("""WHERE "qty" < 5""", runner.Sql);

        await query.Where("qty", AthenaRowOperator.LessOrEqual, 5).ToListAsync();
        Assert.Contains("""WHERE "qty" <= 5""", runner.Sql);

        await query.Where("qty", AthenaRowOperator.NotEqual, 5).ToListAsync();
        Assert.Contains("""WHERE "qty" <> 5""", runner.Sql);

        await query.Where("id", AthenaRowOperator.StartsWith, "o-").ToListAsync();
        Assert.Contains("""WHERE "id" LIKE 'o-%'""", runner.Sql);

        await query.Where("id", AthenaRowOperator.EndsWith, "-1").ToListAsync();
        Assert.Contains("""WHERE "id" LIKE '%-1'""", runner.Sql);

        await query.Where("id", AthenaRowOperator.Contains, "-").ToListAsync();
        Assert.Contains("""WHERE "id" LIKE '%-%'""", runner.Sql);
    }

    [Fact]
    public async Task Conditions_add_up_and_a_list_is_in()
    {
        var runner = new FakeRunner();

        await Factory(runner, Simple()).Create(Simple())
            .Where("qty", AthenaRowOperator.Greater, 1)
            .WhereIn("id", ["a", "b", null])
            .ToListAsync();

        Assert.Contains("""WHERE "qty" > 1 AND "id" IN ('a', 'b')""", runner.Sql);
    }

    [Fact]
    public async Task A_value_is_turned_into_the_type_of_its_column()
    {
        var runner = new FakeRunner();
        var definition = new AthenaTableDefinition(
            s_orders,
            [Column("shipped", "date"), Column("created", "timestamp"), Column("ref", "uuid"), Column("total", "bigint"), Column("name", "string")]);
        var query = Factory(runner, definition).Create(definition);

        await query.Where("shipped", "2024-03-04").ToListAsync();
        Assert.Contains("""WHERE "shipped" = DATE '2024-03-04'""", runner.Sql);

        await query.Where("shipped", new DateTime(2024, 3, 4, 10, 0, 0)).ToListAsync();
        Assert.Contains("""WHERE "shipped" = DATE '2024-03-04'""", runner.Sql);

        await query.Where("created", new DateOnly(2024, 3, 4)).ToListAsync();
        Assert.Contains("2024-03-04", runner.Sql);

        await query.Where("ref", "11111111-2222-3333-4444-555555555555").ToListAsync();
        Assert.Contains("UUID '11111111-2222-3333-4444-555555555555'", runner.Sql);

        await query.Where("total", 7).ToListAsync();
        Assert.Contains("""WHERE "total" = 7""", runner.Sql);

        await query.Where("name", 7).ToListAsync();
        Assert.Contains("""WHERE "name" = '7'""", runner.Sql);
    }

    [Fact]
    public async Task The_order_is_by_the_names_of_columns_and_the_first_one_replaces_the_earlier()
    {
        var runner = new FakeRunner();
        var query = Factory(runner, Simple()).Create(Simple());

        await query.OrderBy("qty", descending: true).ThenBy("id").ToListAsync();
        Assert.Contains("""ORDER BY "qty" DESC, "id" ASC""", runner.Sql);

        await query.OrderBy("qty").OrderBy("id", nullsFirst: true).ToListAsync();
        Assert.Contains("""ORDER BY "id" ASC NULLS FIRST""", runner.Sql);
        Assert.DoesNotContain("qty\" ASC", runner.Sql);
    }

    [Fact]
    public async Task Skip_and_take_cut_the_rows_and_select_the_columns()
    {
        var runner = new FakeRunner();
        var query = Factory(runner, Simple()).Create(Simple());

        await query.Select("qty").OrderBy("qty").Skip(10).Take(5).ToListAsync();

        Assert.Equal("""SELECT "qty" FROM "sales"."orders" ORDER BY "qty" ASC OFFSET 10 LIMIT 5""", runner.Sql);
    }

    [Fact]
    public async Task First_and_count_are_one_statement_each()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.StartsWith("SELECT count(*)") ? new AthenaResultSet(["_col0"], [["7"]]) : new AthenaResultSet(["id", "qty"], [["o-1", "3"]])
        };
        var query = Factory(runner, Simple()).Create(Simple());

        var first = await query.OrderBy("id").FirstOrDefaultAsync();

        Assert.Equal("o-1", first!["id"]);
        Assert.Contains("LIMIT 1", runner.Sql);
        Assert.Equal(7, await query.Where("qty", 3).CountAsync());
        Assert.StartsWith("SELECT count(*)", runner.Sql);
        Assert.Contains("""WHERE "qty" = 3""", runner.Sql);
        Assert.Contains("""FROM "sales"."orders" LIMIT 100""", query.Print());
    }

    [Fact]
    public async Task A_query_does_not_change_the_one_it_was_made_from()
    {
        var runner = new FakeRunner();
        var query = Factory(runner, Simple()).Create(Simple());

        var narrowed = query.Where("qty", 1);

        await query.ToListAsync();
        Assert.DoesNotContain("WHERE", runner.Sql);

        await narrowed.ToListAsync();
        Assert.Contains("WHERE", runner.Sql);
    }

    [Fact]
    public async Task A_column_the_table_does_not_have_is_refused_with_its_name()
    {
        var query = Factory(new FakeRunner(), Simple()).Create(Simple());

        var ex = Assert.Throws<ArgumentException>(() => query.Where("nothing", 1));

        Assert.Contains("`nothing`", ex.Message);
        Assert.Throws<ArgumentException>(() => query.OrderBy("nothing"));
        Assert.Throws<ArgumentException>(() => query.Select("qty", "nothing"));
        Assert.Throws<ArgumentException>(() => query.WhereIn("nothing", [1]));
        await Task.CompletedTask;
    }

    [Fact]
    public void A_value_that_does_not_fit_the_column_is_refused_with_the_column()
    {
        var query = Factory(new FakeRunner(), Simple()).Create(Simple());

        var ex = Assert.Throws<ArgumentException>(() => query.Where("qty", "many"));

        Assert.Contains("`qty`", ex.Message);
        Assert.Throws<ArgumentException>(() => query.Where("qty", new object()));
        Assert.Throws<ArgumentException>(() => query.Where("qty", AthenaRowOperator.Greater, null));
        Assert.Throws<ArgumentException>(() => query.Where("qty", AthenaRowOperator.StartsWith, "1"));
        Assert.Throws<ArgumentException>(() => query.Where("id", AthenaRowOperator.StartsWith, 1));
        Assert.Contains("compares the text", Assert.Throws<ArgumentException>(() => query.Where("qty", AthenaRowOperator.Contains, "1")).Message);
    }

    [Fact]
    public async Task A_column_the_user_may_not_read_is_neither_selected_nor_in_the_row()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "tags"], [["o-1", "[]"]]) };

        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddSingleton(Substitute.For<IAmazonAthena>())
            .AddSingleton<IAthenaColumnAuthorizer>(new HideQty())
            .AddAthenaGateway()
            .BuildServiceProvider();

        var query = services.CreateScope().ServiceProvider.GetRequiredService<IAthenaRowQueryFactory>().Create(Simple());
        var row = (await query.ToListAsync())[0];

        Assert.DoesNotContain("\"qty\"", runner.Sql);
        Assert.False(row.Contains("qty"));
        Assert.Equal(["id", "tags"], row.GetColumns());
    }

    [Fact]
    public async Task Select_cannot_bring_back_a_column_the_user_may_not_read()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id"], [["o-1"]]) };

        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddSingleton(Substitute.For<IAmazonAthena>())
            .AddSingleton<IAthenaColumnAuthorizer>(new HideQty())
            .AddAthenaGateway()
            .BuildServiceProvider();

        var query = services.CreateScope().ServiceProvider.GetRequiredService<IAthenaRowQueryFactory>().Create(Simple());

        var row = (await query.Select("qty", "id").ToListAsync())[0];

        Assert.Equal("""SELECT "id" FROM "sales"."orders" LIMIT 100""", runner.Sql);
        Assert.Equal(["id"], row.GetColumns());
    }

    [Fact]
    public async Task The_condition_of_the_server_sees_the_class_and_its_table()
    {
        var runner = new FakeRunner();

        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddSingleton(Substitute.For<IAmazonAthena>())
            .AddSingleton<IAthenaQueryInterceptor>(new OnlyTenant("t-1"))
            .AddAthenaGateway()
            .BuildServiceProvider();

        var definition = new AthenaTableDefinition(s_orders, [Column("id", "string"), Column("tenant", "string")]);

        await services.CreateScope().ServiceProvider.GetRequiredService<IAthenaRowQueryFactory>().Create(definition).ToListAsync();

        Assert.Contains("""WHERE "tenant" = 't-1'""", runner.Sql);
    }

    [Fact]
    public async Task A_partition_column_has_to_be_restricted_as_in_a_class_of_an_entity()
    {
        var runner = new FakeRunner();
        var query = Factory(runner, Orders()).Create(Orders());

        var ex = await Assert.ThrowsAnyAsync<GraphQLException>(async () => await query.ToListAsync());

        Assert.Contains("filter by a partition column: day", ex.Message);
        Assert.Empty(runner.Statements);

        await query.Where("day", "2024-03-04").ToListAsync();

        Assert.Contains("""WHERE "day" = '2024-03-04'""", runner.Sql);
    }

    [Fact]
    public async Task A_column_of_a_complex_type_is_selected_as_json_and_read_into_its_type()
    {
        var runner = new FakeRunner();

        await Factory(runner, Orders()).Create(Orders()).Where("day", "d").ToListAsync();

        Assert.Contains("CAST(\"tags\" AS JSON) AS \"tags\"", runner.Sql);
        Assert.Contains("CAST(\"attrs\" AS JSON) AS \"attrs\"", runner.Sql);
        Assert.Contains("CAST(\"payload\" AS JSON) AS \"payload\"", runner.Sql);
    }

    // ---- the factory

    [Fact]
    public async Task The_factory_reads_the_definition_from_the_catalog_and_keeps_it()
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.GetTableMetadataAsync(Arg.Any<Amazon.Athena.Model.GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Amazon.Athena.Model.GetTableMetadataResponse
            {
                TableMetadata = new Amazon.Athena.Model.TableMetadata
                {
                    Name = "orders",
                    Columns = [new Amazon.Athena.Model.Column { Name = "id", Type = "string" }, new Amazon.Athena.Model.Column { Name = "qty", Type = "int" }]
                }
            });

        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "qty"], [["o-1", "3"]]) };

        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddSingleton(athena)
            .AddAthenaGateway()
            .BuildServiceProvider();

        var factory = services.CreateScope().ServiceProvider.GetRequiredService<IAthenaRowQueryFactory>();

        var rows = await (await factory.CreateAsync(s_orders)).Where("qty", 3).ToListAsync();
        await (await factory.CreateAsync(s_orders)).ToListAsync();

        Assert.Equal(3, rows[0]["qty"]);
        Assert.Equal("""SELECT "id", "qty" FROM "sales"."orders" WHERE "qty" = 3 LIMIT 100""", runner.Statements[0]);
        await athena.Received(1).GetTableMetadataAsync(Arg.Any<Amazon.Athena.Model.GetTableMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void A_definition_is_not_made_of_nothing_or_of_a_column_twice()
    {
        Assert.Throws<ArgumentException>(() => new AthenaTableDefinition(s_orders, []));
        Assert.Throws<ArgumentException>(() => new AthenaTableDefinition(s_orders, [Column("a", "int"), Column("A", "int")]));
        Assert.Throws<ArgumentException>(() => new AthenaTableDefinition(s_orders, [Column(" ", "int")]));
        Assert.Throws<ArgumentException>(() => new AthenaTableDefinition(s_orders, [Column("a", "int")], key: "b"));
        Assert.Equal("a", new AthenaTableDefinition(s_orders, [Column("a", "int")], key: "A").Key);
        Assert.Throws<ArgumentNullException>(() => Factory(new FakeRunner(), Simple()).Create(null!));
    }

    // ---- support

    private static AthenaColumnDefinition Column(string name, string type, bool partition = false)
        => new(name, AthenaDataType.Parse(type), partition);

    private static Type Property(Type type, string name)
        => type.GetProperty(name)?.PropertyType ?? throw new InvalidOperationException($"`{type.Name}` has no property `{name}`.");

    private static AthenaTableDefinition Simple()
        => new(s_orders, [Column("id", "string"), Column("qty", "int"), Column("tags", "array<string>")]);

    private static AthenaTableDefinition Orders()
        => new(
            s_orders,
            [
                Column("id", "string"),
                Column("amount", "decimal(10,2)"),
                Column("qty", "int"),
                Column("total", "bigint"),
                Column("small", "smallint"),
                Column("ratio", "float"),
                Column("score", "double"),
                Column("paid", "boolean"),
                Column("created", "timestamp"),
                Column("seen", "timestamp with time zone"),
                Column("shipped", "date"),
                Column("opens", "time"),
                Column("ref", "uuid"),
                Column("raw", "varbinary"),
                Column("payload", "json"),
                Column("code", "char(3)"),
                Column("tags", "array<string>"),
                Column("counts", "array<bigint>"),
                Column("chars", "array<char(2)>"),
                Column("attrs", "map<string,bigint>"),
                Column("address", "struct<city:string,zip:int>"),
                Column("lines", "array<struct<sku:string,qty:int>>"),
                Column("point", "row(double, double)"),
                Column("day", "string", partition: true)
            ]);

    private static IAthenaRowQueryFactory Factory(FakeRunner runner, AthenaTableDefinition? definition = null)
        => new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddSingleton(Substitute.For<IAmazonAthena>())
            .AddAthenaGateway(o => o.RequirePartitionFilter = true)
            .BuildServiceProvider()
            .CreateScope()
            .ServiceProvider
            .GetRequiredService<IAthenaRowQueryFactory>();

    private static async Task<IReadOnlyList<AthenaRow>> ReadAsync()
    {
        var definition = Orders();
        var columns = definition.Columns.Select(c => c.Name).ToArray();

        var first = columns.Select(name => name switch
        {
            "id" => "o-1",
            "amount" => "12.50",
            "qty" => "3",
            "total" => "42",
            "small" => "2",
            "ratio" => "0.5",
            "score" => "1.25",
            "paid" => "true",
            "created" => "2024-03-04 05:06:07.000",
            "seen" => "2024-03-04 05:06:07.000 UTC",
            "shipped" => "2024-03-04",
            "opens" => "08:30:00.000",
            "ref" => "11111111-2222-3333-4444-555555555555",
            "raw" => "68 65 6c 6c 6f",
            "payload" => """{"a":1}""",
            "code" => "ab",
            "tags" => """["a","b"]""",
            "counts" => "[1,null,3]",
            "chars" => """["x","y"]""",
            "attrs" => """{"hits":7}""",
            "address" => """{"city":"Kyiv","zip":1001}""",
            "lines" => """[{"sku":"s-1","qty":2}]""",
            "point" => """{"field1":1.5,"field2":2.5}""",
            _ => "2024-03-04"
        }).ToArray();

        var second = columns.Select(name => name == "id" ? "o-2" : name == "day" ? "2024-03-04" : null).ToArray();

        var runner = new FakeRunner { ResultSet = new AthenaResultSet(columns, [first, second]) };
        var query = Factory(runner, definition).Create(definition).Where("day", "2024-03-04");

        return await query.ToListAsync();
    }

    private sealed class HideQty : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => property.GetCustomAttribute<AthenaColumnAttribute>()?.Name != "qty";
    }

    // A server that knows the tables by their names: the class of the rows says which table it is.
    private sealed class OnlyTenant(string tenant) : IAthenaQueryInterceptor
    {
        public AthenaQueryDefinition Apply(Type entityType, AthenaQueryDefinition query, IServiceProvider services)
            => typeof(AthenaRow).IsAssignableFrom(entityType) && AthenaRowTypes.TableOf(entityType).Name == "orders"
                ? query.WhereEquals(AthenaEntityMap.For(entityType).FindByColumn("tenant")!, tenant)
                : query;
    }
}

using System.Reflection;
using System.Reflection.Emit;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// TYPE-09
public class ColumnNamingTests
{
    private readonly FakeRunner _runner = new()
    {
        ResultSet = new AthenaResultSet(
            ["id", "user_name", "line_no", "price"],
            [["l-1", "Olena", "7", """{"unit_price":12.5,"currency_code":"UAH"}"""]])
    };

    [Theory]
    [InlineData("UserName", "user_name")]
    [InlineData("Id", "id")]
    [InlineData("X", "x")]
    [InlineData("URL", "url")]
    [InlineData("HTTPStatus", "http_status")]
    [InlineData("OrderID", "order_id")]
    [InlineData("ABTest", "ab_test")]
    [InlineData("Line2Name", "line2_name")]
    [InlineData("Value2", "value2")]
    [InlineData("alreadyLower", "already_lower")]
    [InlineData("snake_case", "snake_case")]
    public void A_name_is_written_in_snake_case(string property, string expected)
        => Assert.Equal(expected, AthenaColumnNames.ToSnakeCase(property));

    [Fact]
    public void Columns_follow_the_policy_of_the_type_unless_a_property_names_its_own()
    {
        var map = AthenaEntityMap.For<OrderLine>();

        Assert.Equal(["id", "user_name", "line_no", "price", "legacyname"], map.Columns.Select(c => c.Name));
        Assert.Equal("price", map.FindByColumn("price")!.Name);
        Assert.NotNull(map.FindByColumn("legacyname"));
    }

    [Fact]
    public void Without_a_policy_the_name_is_the_property_in_lower_case()
        => Assert.Equal(["id", "username"], AthenaEntityMap.For<Plain>().Columns.Select(c => c.Name));

    [Fact]
    public void A_derived_type_follows_the_policy_of_its_base()
        => Assert.Equal(["id", "user_name", "line_no", "price", "legacyname", "extra_note"], AthenaEntityMap.For<DerivedLine>().Columns.Select(c => c.Name));

    [Fact]
    public void A_type_can_choose_another_policy_than_its_base()
        => Assert.Equal(["id", "extranote"], AthenaEntityMap.For<Lowered>().Columns.Select(c => c.Name));

    [Fact]
    public void A_policy_of_the_assembly_applies_to_its_types_and_a_type_may_override_it()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("TYPE09.Dynamic"), AssemblyBuilderAccess.Run);
        var constructor = typeof(AthenaColumnNamingAttribute).GetConstructor([typeof(AthenaColumnNaming)])!;

        assembly.SetCustomAttribute(new CustomAttributeBuilder(constructor, [AthenaColumnNaming.SnakeCase]));

        var module = assembly.DefineDynamicModule("TYPE09.Dynamic");

        Type Define(string name, bool lowercase)
        {
            var type = module.DefineType(name, TypeAttributes.Public | TypeAttributes.Class);

            if (lowercase)
            {
                type.SetCustomAttribute(new CustomAttributeBuilder(constructor, [AthenaColumnNaming.Lowercase]));
            }

            type.DefineDefaultConstructor(MethodAttributes.Public);

            var field = type.DefineField("_userName", typeof(string), FieldAttributes.Private);
            var property = type.DefineProperty("UserName", PropertyAttributes.None, typeof(string), null);
            var getter = type.DefineMethod("get_UserName", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeof(string), Type.EmptyTypes);
            var il = getter.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            var setter = type.DefineMethod("set_UserName", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, null, [typeof(string)]);
            il = setter.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);
            property.SetGetMethod(getter);
            property.SetSetMethod(setter);

            return type.CreateType();
        }

        Assert.Equal("user_name", Assert.Single(AthenaEntityMap.For(Define("FromAssembly", lowercase: false)).Columns).Name);
        Assert.Equal("username", Assert.Single(AthenaEntityMap.For(Define("Overridden", lowercase: true)).Columns).Name);
    }

    [Fact]
    public void A_policy_of_your_own_names_the_columns()
        => Assert.Equal(["c_id", "c_username"], AthenaEntityMap.For<Prefixed>().Columns.Select(c => c.Name));

    [Fact]
    public void A_policy_that_is_none_is_refused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AthenaEntityMap.For<NotAPolicy>());

        Assert.Contains("has to be a class that implements IAthenaColumnNamingPolicy", ex.Message);
    }

    [Fact]
    public void The_physical_name_of_a_column_that_is_cast_follows_the_policy()
        => Assert.Equal("""TRY_CAST("line_no" AS integer) AS "line_no" """.TrimEnd(), AthenaEntityMap.For<Dirty>().FindByColumn("line_no")!.SelectSql);

    [Fact]
    public void The_fields_of_a_row_follow_the_policy_of_their_class()
    {
        var item = AthenaRowMapper.Map<OrderLine>(_runner.ResultSet).Single();

        Assert.Equal("Olena", item.UserName);
        Assert.Equal(7, item.LineNo);
        Assert.Equal(12.5m, item.Price!.UnitPrice);
        Assert.Equal("UAH", item.Price.CurrencyCode);
    }

    [Fact]
    public async Task A_query_selects_filters_and_sorts_by_the_names_of_the_policy()
    {
        var json = await ExecuteAsync("""{ lines(where: { userName: { eq: "Olena" }, lineNo: { gt: 2 } }, order: [{ lineNo: DESC }]) { id userName lineNo price { unitPrice } } }""");

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """
            SELECT "id", "user_name", "line_no", CAST(IF("price" IS NULL, NULL, map_from_entries(ARRAY[ROW('unit_price', CAST("price"."unit_price" AS JSON))])) AS JSON) AS "price" FROM "order_lines" WHERE "user_name" = 'Olena' AND "line_no" > 2 ORDER BY "line_no" DESC LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"userName\": \"Olena\"", json);
    }

    // ---- support

    private async Task<string> ExecuteAsync(string query)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<OrderLine> GetLines(IResolverContext context) => context.AthenaQuery<OrderLine>("order_lines");
    }

    [AthenaColumnNaming(AthenaColumnNaming.SnakeCase)]
    public class OrderLine
    {
        public string Id { get; set; } = string.Empty;

        public string? UserName { get; set; }

        public int LineNo { get; set; }

        [AthenaColumn("price")]
        public Price? Price { get; set; }

        [AthenaColumn("legacyname")]
        public string? LegacyName { get; set; }
    }

    [AthenaColumnNaming(AthenaColumnNaming.SnakeCase)]
    public class Price
    {
        public decimal UnitPrice { get; set; }

        public string? CurrencyCode { get; set; }
    }

    public class DerivedLine : OrderLine
    {
        public string? ExtraNote { get; set; }
    }

    [AthenaColumnNaming(AthenaColumnNaming.Lowercase)]
    public class Lowered : OrderLine
    {
        public new string Id { get; set; } = string.Empty;

        public string? ExtraNote { get; set; }

        [AthenaIgnore]
        public new string? UserName { get; set; }

        [AthenaIgnore]
        public new int LineNo { get; set; }

        [AthenaIgnore]
        public new Price? Price { get; set; }

        [AthenaIgnore]
        public new string? LegacyName { get; set; }
    }

    public class Plain
    {
        public string Id { get; set; } = string.Empty;

        public string? UserName { get; set; }
    }

    [AthenaColumnNaming(typeof(PrefixPolicy))]
    public class Prefixed
    {
        public string Id { get; set; } = string.Empty;

        public string? UserName { get; set; }
    }

    public sealed class PrefixPolicy : IAthenaColumnNamingPolicy
    {
        public string GetName(PropertyInfo property) => "c_" + property.Name.ToLowerInvariant();
    }

    [AthenaColumnNaming(typeof(string))]
    public class NotAPolicy
    {
        public string Id { get; set; } = string.Empty;
    }

    [AthenaColumnNaming(AthenaColumnNaming.SnakeCase)]
    public class Dirty
    {
        [AthenaColumn(TryCast = true)]
        public int? LineNo { get; set; }
    }
}

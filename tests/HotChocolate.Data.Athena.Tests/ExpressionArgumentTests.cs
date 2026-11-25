using System.Text.RegularExpressions;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-14
public partial class ExpressionArgumentTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => Result(sql)
    };

    [GeneratedRegex("^SELECT (?<items>.*?) FROM \"(products|items)\"")]
    private static partial Regex Select();

    // The names the statement selects: the alias of an item, or the item itself.
    private static AthenaResultSet Result(string sql)
    {
        var text = Select().Match(sql).Groups["items"].Value;
        var names = Regex.Matches(text, "AS \"([^\"]+)\"|(?:^|, )\"([^\"]+)\"(?=,|$)")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
            .Where(n => n is "id" or "pricein" or "label" or "price" or "productid" or "name")
            .ToArray();

        return new AthenaResultSet(names, [[.. names.Select(n => n == "id" ? "p-1" : n == "productid" ? "p-1" : n == "label" ? "a!" : "11.00")]]);
    }

    // Backticks stand for the quotes of identifiers.
    private static string Q(string sql) => sql.Replace('`', '"');

    [Fact]
    public async Task The_value_of_an_argument_goes_into_the_expression_as_a_literal()
    {
        var json = await ExecuteAsync("{ products { id priceIn(rate: 1.1) } }");

        Assert.Equal("""SELECT "id", round("price" * 1.1, 2) AS "pricein" FROM "products" LIMIT 100""", _runner.Sql);
        Assert.Contains("\"priceIn\": 11", json);
    }

    [Fact]
    public async Task A_variable_gives_the_value_the_same_way()
    {
        var executor = await CreateExecutorAsync();
        var result = await executor.ExecuteAsync(OperationRequestBuilder.New()
            .SetDocument("query($rate: Decimal!) { products { priceIn(rate: $rate) } }")
            .SetVariableValues(new Dictionary<string, object?> { ["rate"] = 2.5m })
            .Build());

        Assert.DoesNotContain("errors", result.ToJson());
        Assert.Equal("""SELECT round("price" * 2.5, 2) AS "pricein" FROM "products" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_text_is_an_escaped_literal_and_never_a_part_of_the_expression()
    {
        await ExecuteAsync("""{ products { label(suffix: "'); DROP TABLE x; --") } }""");

        Assert.Contains(Q("concat(`name`, '''); DROP TABLE x; --') AS `label`"), _runner.Sql);
    }

    [Fact]
    public async Task An_argument_that_has_a_default_may_be_left_out()
    {
        await ExecuteAsync("{ products { label } }");

        Assert.Contains(Q("concat(`name`, '!') AS `label`"), _runner.Sql);
    }

    [Theory]
    [InlineData("1000", "has to be within [0.01, 100]")]
    [InlineData("0", "has to be within [0.01, 100]")]
    public async Task A_value_outside_of_the_limits_is_refused_before_athena(string rate, string reason)
    {
        var json = await ExecuteAsync($"{{ products {{ priceIn(rate: {rate}) }} }}", expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ArgumentOutOfRange, json);
        Assert.Contains(reason, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_text_longer_than_the_limit_is_refused()
    {
        var json = await ExecuteAsync($"{{ products {{ label(suffix: \"{new string('x', 300)}\") }} }}", expectErrors: true);

        Assert.Contains("at most 256 are allowed", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_required_argument_is_required_by_the_schema()
    {
        var json = await ExecuteAsync("{ products { priceIn } }", expectErrors: true);

        Assert.Contains("rate", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_same_field_with_the_same_arguments_twice_is_one_select_item()
    {
        await ExecuteAsync("{ products { a: priceIn(rate: 2) b: priceIn(rate: 2) } }");

        Assert.Equal("""SELECT round("price" * 2, 2) AS "pricein" FROM "products" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task The_same_field_with_different_arguments_has_no_single_value()
    {
        var json = await ExecuteAsync("{ products { a: priceIn(rate: 2) b: priceIn(rate: 3) } }", expectErrors: true);

        Assert.Contains("is selected with different arguments", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_column_is_neither_filtered_nor_sorted_nor_grouped_by()
    {
        var executor = await CreateExecutorAsync();
        var sdl = executor.Schema.ToString();

        foreach (var type in new[] { "input ProductFilterInput", "input ProductSortInput" })
        {
            var block = sdl[sdl.IndexOf(type, StringComparison.Ordinal)..];
            block = block[..block.IndexOf('}')];

            Assert.DoesNotContain("priceIn", block);
            Assert.DoesNotContain("label", block);
            Assert.Contains("price:", block);
        }

        var aggregate = sdl[sdl.IndexOf("enum ProductField", StringComparison.Ordinal)..];
        aggregate = aggregate[..aggregate.IndexOf('}')];

        Assert.DoesNotContain("PRICEIN", aggregate);
    }

    [Fact]
    public async Task The_column_is_as_protected_as_the_columns_its_expression_reads()
    {
        var json = await ExecuteAsync(
            "{ products { priceIn(rate: 2) } }",
            configureServices: services => services.AddSingleton<IAthenaColumnAuthorizer>(new DenyPrice()),
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_masked_column_it_reads_is_read_masked_with_the_value_filled_in()
    {
        await ExecuteAsync(
            """{ products { label(suffix: "?") } }""",
            configureServices: services => services.AddScoped<IAthenaColumnMasker>(_ => new MaskName()));

        // The name is read masked, and the argument is in its place: the text of the expression is another text than the declared one.
        Assert.Contains(Q("concat((lower(to_hex(sha256(to_utf8(`name`))))), '?') AS `label`"), _runner.Sql);
    }

    [Fact]
    public async Task A_related_row_with_arguments_is_read_by_the_query_of_its_own()
    {
        await ExecuteAsync("{ items { id product { id priceIn(rate: 3) } } }");

        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("JOIN"));
        Assert.Contains(_runner.Statements, sql => sql.Contains(Q("round(`price` * 3, 2) AS `pricein`")));
    }

    [Fact]
    public async Task Without_a_field_the_places_hold_null()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .BuildServiceProvider();

        await services.GetRequiredService<IAthenaQueryFactory>().Query<Product>("products").ToListAsync();

        Assert.Contains(Q("round(`price` * NULL, 2) AS `pricein`"), _runner.Sql);
    }

    // ---- the declaration

    [Fact]
    public void The_places_and_the_arguments_have_to_match()
    {
        Assert.Contains("which no [AthenaArgument] declares", Message(() => Metadata.AthenaEntityMap.For<Undeclared>()));
        Assert.Contains("which its expression does not use", Message(() => Metadata.AthenaEntityMap.For<Unused>()));
        Assert.Contains("make it nullable", Message(() => Metadata.AthenaEntityMap.For<NotNullable>()));
        Assert.Contains("but no [AthenaExpression]", Message(() => Metadata.AthenaEntityMap.For<NoExpression>()));
    }

    [Fact]
    public async Task An_argument_type_the_server_cannot_format_fails_the_schema()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TestGateway.CreateExecutorAsync<BadTypeQuery>(_runner));

        Assert.Contains("has the type Object", ex.Message);
    }

    private static string Message(Action action)
    {
        var ex = Assert.ThrowsAny<Exception>(action);

        return ex.InnerException?.Message ?? ex.Message;
    }

    // ---- support

    private Task<IRequestExecutor> CreateExecutorAsync(Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        return TestGateway.BuildAsync(services
            .AddAthenaGateway()
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());
    }

    private async Task<string> ExecuteAsync(string query, Action<IServiceCollection>? configureServices = null, bool expectErrors = false)
    {
        var json = (await (await CreateExecutorAsync(configureServices)).ExecuteAsync(query)).ToJson();

        if (!expectErrors)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }

        return json;
    }

    private sealed class DenyPrice : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo member, AthenaColumnUsage usage)
            => member.Name != nameof(Product.Price);
    }

    private sealed class MaskName : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, System.Reflection.PropertyInfo info)
            => entityType == typeof(Product) && info.Name == nameof(Product.Name) ? AthenaColumnMask.Sha256() : null;
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Product> GetProducts(IResolverContext context) => context.AthenaQuery<Product>("products");

        public IExecutable<Item> GetItems(IResolverContext context) => context.AthenaQuery<Item>("items");

        [UseAthenaAggregation<Product>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetProductsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Product>("products").ExecuteAsync(ct);
    }

    public class Product
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public decimal Price { get; set; }

        [AthenaExpression("round(\"price\" * {rate}, 2)")]
        [AthenaArgument("rate", typeof(decimal), Min = 0.01, Max = 100)]
        public decimal? PriceIn { get; set; }

        [AthenaExpression("concat(\"name\", {suffix})")]
        [AthenaArgument("suffix", typeof(string), Default = "!")]
        public string? Label { get; set; }
    }

    public class Item
    {
        public string Id { get; set; } = string.Empty;

        public string? ProductId { get; set; }

        [AthenaRelation("products", nameof(ProductId), nameof(Tests.ExpressionArgumentTests.Product.Id), Join = true)]
        public Product? Product { get; set; }
    }

    public class BadTypeQuery
    {
        public IExecutable<BadType> GetBad(IResolverContext context) => context.AthenaQuery<BadType>("bad");
    }

    public class BadType
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("{a}")]
        [AthenaArgument("a", typeof(object))]
        public string? Value { get; set; }
    }

    public class Undeclared
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("{a} + {b}")]
        [AthenaArgument("a", typeof(int))]
        public int? Sum { get; set; }
    }

    public class Unused
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("{a}")]
        [AthenaArgument("a", typeof(int))]
        [AthenaArgument("b", typeof(int))]
        public int? Sum { get; set; }
    }

    public class NotNullable
    {
        public string Id { get; set; } = string.Empty;

        [AthenaExpression("{a}")]
        [AthenaArgument("a", typeof(int))]
        public int Sum { get; set; }
    }

    public class NoExpression
    {
        public string Id { get; set; } = string.Empty;

        [AthenaArgument("a", typeof(int))]
        public int? Sum { get; set; }
    }
}

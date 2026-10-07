using System.Reflection;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SEC-10
public class ColumnMaskTests
{
    private const string Hash = """lower(to_hex(sha256(to_utf8("email"))))""";

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["1"]])
            : new AthenaResultSet(["id", "email"], [["e-1", "5d41"]])
    };

    // ---- the masks

    [Fact]
    public async Task A_masked_column_is_computed_by_the_engine()
    {
        var json = await ExecuteAsync("{ employees { id email } }", Mask(nameof(Employee.Email), AthenaColumnMask.Sha256()));

        Assert.Equal($"""SELECT "id", {Hash} AS "email" FROM "employees" LIMIT 100""", _runner.Sql);
        Assert.Contains("\"email\": \"5d41\"", json);
    }

    [Fact]
    public async Task Every_mask_has_its_expression()
    {
        Assert.Equal(
            """IF(false, "salary") AS "salary" """.TrimEnd(),
            await SelectAsync("salary", nameof(Employee.Salary), AthenaColumnMask.Null));
        Assert.Equal(
            """lower(to_hex(sha256(to_utf8(concat('pe''pper', "email"))))) AS "email" """.TrimEnd(),
            await SelectAsync("email", nameof(Employee.Email), AthenaColumnMask.Sha256("pe'pper")));
        Assert.Equal(
            """regexp_replace("email", '^[^@]+', '***') AS "email" """.TrimEnd(),
            await SelectAsync("email", nameof(Employee.Email), AthenaColumnMask.Replace("^[^@]+", "***")));
        Assert.Equal(
            """regexp_replace("phone", '.(?=.{4})', '*') AS "phone" """.TrimEnd(),
            await SelectAsync("phone", nameof(Employee.Phone), AthenaColumnMask.KeepLast(4)));
        Assert.Equal(
            """regexp_replace("phone", '(?<=.{3}).', '#') AS "phone" """.TrimEnd(),
            await SelectAsync("phone", nameof(Employee.Phone), AthenaColumnMask.KeepFirst(3, '#')));
        Assert.Equal(
            """round("salary", -3) AS "salary" """.TrimEnd(),
            await SelectAsync("salary", nameof(Employee.Salary), AthenaColumnMask.Sql("round({0}, -3)")));
        Assert.Equal(
            """date_trunc('month', "hired") AS "hired" """.TrimEnd(),
            await SelectAsync("hired", nameof(Employee.Hired), AthenaColumnMask.Sql("date_trunc('month', {0})")));
    }

    [Fact]
    public async Task The_padding_of_a_fixed_length_column_is_removed_before_it_is_masked()
    {
        Assert.Equal(
            """regexp_replace(rtrim("badge"), '.(?=.{2})', '*') AS "badge" """.TrimEnd(),
            await SelectAsync("badge", nameof(Employee.Badge), AthenaColumnMask.KeepLast(2)));
    }

    [Fact]
    public async Task A_complex_column_is_masked_as_a_whole()
    {
        Assert.Equal(
            """IF(false, "tags") AS "tags" """.TrimEnd(),
            await SelectAsync("tags", nameof(Employee.Tags), AthenaColumnMask.Null));
    }

    [Fact]
    public async Task A_computed_column_is_masked_too()
    {
        Assert.Equal(
            """lower(to_hex(sha256(to_utf8((lower("email")))))) AS "emaillower" """.TrimEnd(),
            await SelectAsync("emailLower", nameof(Employee.EmailLower), AthenaColumnMask.Sha256()));
    }

    [Fact]
    public async Task Without_a_mask_the_column_is_read_as_it_is()
    {
        await ExecuteAsync("{ employees { id email } }", Mask(nameof(Employee.Phone), AthenaColumnMask.Null));

        Assert.Equal("""SELECT "id", "email" FROM "employees" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public void A_template_without_the_place_of_the_column_is_refused()
    {
        Assert.Contains("{0}", Assert.Throws<ArgumentException>(() => AthenaColumnMask.Sql("round(x)")).Message);
    }

    [Fact]
    public async Task A_text_mask_on_a_number_fails_with_an_explanation()
    {
        var json = await ExecuteAsync("{ employees { salary } }", Mask(nameof(Employee.Salary), AthenaColumnMask.Sha256()));

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Null_needs_a_property_that_accepts_it()
    {
        var json = await ExecuteAsync("{ employees { id } }", Mask(nameof(Employee.Id), AthenaColumnMask.Null));

        Assert.Contains("errors", json);
        Assert.Empty(_runner.Statements);

        // A property that falls back to its default value accepts NULL.
        json = await ExecuteAsync("{ employees { level } }", Mask(nameof(Employee.Level), AthenaColumnMask.Null));

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT IF(false, "level") AS "level" FROM "employees" LIMIT 100""", _runner.Sql);
    }

    // ---- everything the client does with the column

    [Fact]
    public async Task Filters_compare_the_masked_value()
    {
        await ExecuteAsync(
            """{ employees(where: { email: { eq: "5d41" }, phone: { startsWith: "+38" } }) { id } }""",
            Mask(nameof(Employee.Email), AthenaColumnMask.Sha256()));

        Assert.Equal(
            $"""SELECT "id" FROM "employees" WHERE ({Hash}) = '5d41' AND "phone" LIKE '+38%' ESCAPE '\' LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Sorting_uses_the_masked_value()
    {
        await ExecuteAsync("{ employees(order: [{ email: DESC }]) { id } }", Mask(nameof(Employee.Email), AthenaColumnMask.Sha256()));

        Assert.Equal($"""SELECT "id" FROM "employees" ORDER BY ({Hash}) DESC LIMIT 100""", _runner.Sql);
    }

    // In ORDER BY the name of a column means the select item of that name: the mask would be applied twice.
    [Fact]
    public async Task A_masked_column_that_is_selected_is_sorted_by_its_select_item()
    {
        await ExecuteAsync("{ employees(order: [{ email: DESC }]) { id email } }", Mask(nameof(Employee.Email), AthenaColumnMask.Sha256()));

        Assert.Equal($"""SELECT "id", {Hash} AS "email" FROM "employees" ORDER BY "email" DESC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_field_that_needs_the_whole_entity_gets_masked_values()
    {
        await ExecuteAsync("{ employees { label } }", Mask(nameof(Employee.Email), AthenaColumnMask.Sha256()));

        Assert.StartsWith($"""SELECT "id", {Hash} AS "email", "phone", """, _runner.Sql);
    }

    [Fact]
    public async Task Groups_and_aggregates_use_the_masked_value()
    {
        await ExecuteAsync(
            "{ employeesAggregate(groupBy: [EMAIL]) { keys { email } count max { salary } } }",
            services => services
                .AddAthenaColumnMask<Employee, string?>(e => e.Email, AthenaColumnMask.Sha256())
                .AddAthenaColumnMask<Employee, decimal?>(e => e.Salary, AthenaColumnMask.Sql("round({0}, -3)")));

        Assert.Equal(
            $"""SELECT ({Hash}) AS "k_email", count(*) AS "count", max((round("salary", -3))) AS "max_salary" FROM "employees" GROUP BY ({Hash}) LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Pages_sorted_by_a_masked_column_continue_after_its_masked_value()
    {
        var mask = Mask(nameof(Employee.Email), AthenaColumnMask.Sha256());
        var json = await ExecuteAsync("{ pages(first: 1, order: [{ email: ASC }]) { nodes { id email } pageInfo { endCursor } } }", mask);
        var cursor = json.Split("\"endCursor\": \"")[1].Split('"')[0];

        _runner.Statements.Clear();
        await ExecuteAsync($$"""{ pages(first: 1, after: "{{cursor}}", order: [{ email: ASC }]) { nodes { id } } }""", mask);

        Assert.Contains($"({Hash}) > '5d41'", _runner.Sql);
        Assert.DoesNotContain("\"email\" >", _runner.Sql);
    }

    [Fact]
    public async Task A_masked_partition_column_does_not_satisfy_the_partition_check()
    {
        var json = await ExecuteAsync(
            """{ shifts(where: { site: { eq: "5d41" } }) { id } }""",
            services => services.AddAthenaColumnMask<Shift, string?>(s => s.Site, AthenaColumnMask.Sha256()));

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- what the server does itself

    [Fact]
    public async Task Server_predicates_compare_the_real_value()
    {
        await ExecuteAsync("{ own { id email } }", Mask(nameof(Employee.Email), AthenaColumnMask.Sha256()));

        Assert.Equal(
            $"""SELECT "id", {Hash} AS "email" FROM "employees" WHERE "email" = 'me@example.com' LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Factory_queries_read_masked_values()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddAthenaColumnMask<Shift, string?>(s => s.Site, AthenaColumnMask.KeepFirst(1))
            .BuildServiceProvider();

        await services.CreateScope().ServiceProvider.GetRequiredService<IAthenaQueryFactory>()
            .Query<Shift>("shifts")
            .AllowFullScan()
            .ToListAsync();

        Assert.Equal(
            """SELECT "id", regexp_replace("site", '(?<=.{1}).', '*') AS "site", "employeeid" FROM "shifts" LIMIT 100""",
            _runner.Sql);
    }

    // ---- who is masked

    [Theory]
    [InlineData("hr", """SELECT "id", "email" FROM "employees" LIMIT 100""")]
    [InlineData("guest", """SELECT "id", IF(false, "email") AS "email" FROM "employees" LIMIT 100""")]
    public async Task The_mask_depends_on_the_user(string role, string expected)
    {
        await ExecuteAsync(
            "{ employees { id email } }",
            services => services
                .AddSingleton(new CurrentUser(role))
                .AddAthenaColumnMask<Employee, string?>(
                    e => e.Email,
                    AthenaColumnMask.Null,
                    when: sp => sp.GetRequiredService<CurrentUser>().Role != "hr"));

        Assert.Equal(expected, _runner.Sql);
    }

    [Fact]
    public async Task The_first_mask_of_a_column_applies()
    {
        await ExecuteAsync(
            "{ employees { email } }",
            services => services
                .AddAthenaColumnMask<Employee, string?>(e => e.Email, AthenaColumnMask.Null, when: _ => false)
                .AddAthenaColumnMask<Employee, string?>(e => e.Email, AthenaColumnMask.KeepLast(2))
                .AddAthenaColumnMask<Employee, string?>(e => e.Email, AthenaColumnMask.Sha256()));

        Assert.Equal("""SELECT regexp_replace("email", '.(?=.{2})', '*') AS "email" FROM "employees" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_forbidden_column_is_still_refused()
    {
        var json = await ExecuteAsync(
            "{ employees { id email } }",
            services => services
                .AddScoped<IAthenaColumnAuthorizer, NoEmail>()
                .AddAthenaColumnMask<Employee, string?>(e => e.Email, AthenaColumnMask.Null));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    // ---- keys

    [Fact]
    public async Task A_relation_is_not_loaded_by_a_masked_key()
    {
        var parent = await ExecuteAsync("{ employees { shifts { id } } }", Mask(nameof(Employee.Id), AthenaColumnMask.Sha256()));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, parent);
        Assert.Contains("`shifts` cannot be read: `Id`, which it is loaded by, is masked", parent);
        Assert.Empty(_runner.Statements);

        var child = await ExecuteAsync(
            "{ employees { shifts { id } } }",
            services => services.AddAthenaColumnMask<Shift, string?>(s => s.EmployeeId, AthenaColumnMask.Sha256()));

        Assert.Contains("`shifts` cannot be read: `EmployeeId`, which it is loaded by, is masked", child);
        Assert.DoesNotContain(_runner.Statements, sql => sql.Contains("\"shifts\""));
    }

    [Fact]
    public async Task Pages_are_not_read_by_a_masked_key()
    {
        var json = await ExecuteAsync("{ pages(first: 1) { nodes { id } } }", Mask(nameof(Employee.Id), AthenaColumnMask.Sha256()));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Contains("`Id`, the key they are ordered by, is masked", json);
        Assert.Empty(_runner.Statements);
    }

    private async Task<string> SelectAsync(string field, string property, AthenaColumnMask mask)
    {
        _runner.Statements.Clear();

        var json = await ExecuteAsync($"{{ employees {{ {field} }} }}", Mask(property, mask));

        Assert.DoesNotContain("errors", json);

        var sql = Assert.Single(_runner.Statements);
        return sql["SELECT ".Length..sql.IndexOf(" FROM ", StringComparison.Ordinal)];
    }

    private static Action<IServiceCollection> Mask(string property, AthenaColumnMask mask)
        => services => services.AddScoped<IAthenaColumnMasker>(_ => new PropertyMasker(property, mask));

    private async Task<string> ExecuteAsync(string query, Action<IServiceCollection> configureServices)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices(services);

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway()
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    private sealed class PropertyMasker(string property, AthenaColumnMask mask) : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, PropertyInfo info)
            => entityType == typeof(Employee) && info.Name == property ? mask : null;
    }

    private sealed class NoEmail : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(Employee.Email);
    }

    public sealed record CurrentUser(string Role);

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Employee> GetEmployees(IResolverContext context) => context.AthenaQuery<Employee>("employees");

        public IExecutable<Employee> GetOwn(IResolverContext context)
            => context.AthenaQuery<Employee>("employees").Where(e => e.Email == "me@example.com");

        [UsePaging]
        [UseSorting]
        public Task<Connection<Employee>> GetPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Employee>("employees").ToConnectionAsync(context, e => e.Id, ct);

        [UseAthenaAggregation<Employee>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetEmployeesAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Employee>("employees").ExecuteAsync(ct);

        [UseFiltering]
        public IExecutable<Shift> GetShifts(IResolverContext context) => context.AthenaQuery<Shift>("shifts");
    }

    public enum Level
    {
        Junior,
        Senior
    }

    public class Employee
    {
        public string Id { get; set; } = "";

        public string? Email { get; set; }

        public string? Phone { get; set; }

        public decimal? Salary { get; set; }

        public DateOnly? Hired { get; set; }

        [AthenaColumn(NullHandling = AthenaNullHandling.UseDefault)]
        public Level Level { get; set; }

        [AthenaColumn(FixedLength = true)]
        public string? Badge { get; set; }

        public List<string>? Tags { get; set; }

        [AthenaExpression("lower(\"email\")")]
        public string? EmailLower { get; set; }

        public string GetLabel() => $"{Id}: {Email}";

        [AthenaRelation("shifts", nameof(Id), nameof(Shift.EmployeeId), AllowFullScan = true)]
        public List<Shift> Shifts { get; set; } = [];
    }

    public class Shift
    {
        public string Id { get; set; } = "";

        [AthenaPartition]
        public string? Site { get; set; }

        public string? EmployeeId { get; set; }
    }
}

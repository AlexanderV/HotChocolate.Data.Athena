using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SEC-15
public class ComputedColumnAccessTests
{
    private const string Hash = """lower(to_hex(sha256(to_utf8("email"))))""";

    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["1"]])
            : new AthenaResultSet(["id"], [["c-1"]])
    };

    // ---- masks

    [Fact]
    public async Task A_computed_column_reads_the_masked_value_of_a_masked_column()
    {
        await ExecuteAsync("{ customers { emailLower } }", MaskEmail);

        Assert.Equal($"""SELECT lower(({Hash})) AS "emaillower" FROM "customers" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Without_a_mask_the_expression_is_written_as_it_is()
    {
        await ExecuteAsync("{ customers { emailLower contact } }", _ => { });

        Assert.Equal(
            """SELECT lower("email") AS "emaillower", concat("email", ' / ', "phone") AS "contact" FROM "customers" LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Every_read_of_every_masked_column_is_replaced()
    {
        await ExecuteAsync(
            "{ customers { contact twice } }",
            services => services
                .AddAthenaColumnMask<Customer, string?>(c => c.Email, AthenaColumnMask.Null)
                .AddAthenaColumnMask<Customer, string?>(c => c.Phone, AthenaColumnMask.KeepLast(2)));

        Assert.Equal(
            """SELECT concat((IF(false, "email")), ' / ', (regexp_replace("phone", '.(?=.{2})', '*'))) AS "contact", """
            + """concat((IF(false, "email")), 'email', (IF(false, "email"))) AS "twice" FROM "customers" LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Filters_and_sorting_use_the_masked_value()
    {
        await ExecuteAsync(
            """{ customers(where: { emailLower: { eq: "a@b.c" } }, order: [{ emailLower: ASC }]) { id } }""",
            MaskEmail);

        Assert.Equal(
            $"""SELECT "id" FROM "customers" WHERE (lower(({Hash}))) = 'a@b.c' ORDER BY (lower(({Hash}))) ASC LIMIT 100""",
            _runner.Sql);
    }

    // In ORDER BY the name of a selected column means its select item: the mask would be applied twice.
    [Fact]
    public async Task The_sort_key_is_a_select_item_of_its_own_when_a_column_it_reads_is_selected_masked()
    {
        await ExecuteAsync("{ customers(order: [{ emailLower: ASC }, { id: DESC }]) { email } }", MaskEmail);

        Assert.Equal(
            $"""SELECT {Hash} AS "email", (lower(({Hash}))) AS "athena_s1" FROM "customers" ORDER BY "athena_s1" ASC, "id" DESC LIMIT 100""",
            _runner.Sql);
    }

    // BUG-34
    [Fact]
    public async Task The_sort_key_is_a_select_item_of_its_own_when_a_column_it_reads_is_selected_as_an_expression()
    {
        await ExecuteAsync("{ customers(order: [{ tagCount: DESC }]) { id tags } }", _ => { });

        Assert.Equal(
            """SELECT "id", CAST("tags" AS JSON) AS "tags", (cardinality("tags")) AS "athena_s1" FROM "customers" ORDER BY "athena_s1" DESC LIMIT 100""",
            _runner.Sql);

        // Selected itself, the computed column is sorted by its own select item.
        await ExecuteAsync("{ customers(order: [{ tagCount: DESC }]) { tags tagCount } }", _ => { });

        Assert.Equal(
            """SELECT CAST("tags" AS JSON) AS "tags", cardinality("tags") AS "tagcount" FROM "customers" ORDER BY "tagcount" DESC LIMIT 100""",
            _runner.Sql);

        // Nothing hides the column: the expression is sorted by as before.
        await ExecuteAsync("{ customers(order: [{ tagCount: DESC }]) { id } }", _ => { });

        Assert.Equal("""SELECT "id" FROM "customers" ORDER BY (cardinality("tags")) DESC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_selected_computed_column_is_sorted_by_its_select_item()
    {
        await ExecuteAsync("{ customers(order: [{ emailLower: DESC }]) { emailLower } }", MaskEmail);

        Assert.Equal(
            $"""SELECT lower(({Hash})) AS "emaillower" FROM "customers" ORDER BY "emaillower" DESC LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Groups_use_the_masked_value()
    {
        await ExecuteAsync("{ customersAggregate(groupBy: [EMAIL_LOWER]) { keys { emailLower } count } }", MaskEmail);

        Assert.Equal(
            $"""SELECT (lower(({Hash}))) AS "k_emaillower", count(*) AS "count" FROM "customers" GROUP BY (lower(({Hash}))) LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_mask_of_its_own_is_applied_on_top()
    {
        await ExecuteAsync(
            "{ customers { emailLower } }",
            services => services
                .AddAthenaColumnMask<Customer, string?>(c => c.Email, AthenaColumnMask.KeepFirst(1))
                .AddAthenaColumnMask<Customer, string?>(c => c.EmailLower, AthenaColumnMask.Sha256()));

        Assert.Equal(
            """SELECT lower(to_hex(sha256(to_utf8((lower((regexp_replace("email", '(?<=.{1}).', '*'))))))))"""
            + """ AS "emaillower" FROM "customers" LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_complex_computed_column_is_still_read_as_json()
    {
        await ExecuteAsync("{ customers { emailParts } }", MaskEmail);

        Assert.Equal(
            $"""SELECT CAST(split(({Hash}), '@') AS JSON) AS "emailparts" FROM "customers" LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task Pages_are_not_read_by_a_key_computed_from_a_masked_column()
    {
        var json = await ExecuteAsync("{ pages(first: 1) { nodes { id } } }", MaskEmail);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Contains("`EmailLower`, the key they are ordered by, is masked", json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Factory_queries_read_the_masked_value_too()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .AddAthenaColumnMask<Note, string?>(n => n.Text, AthenaColumnMask.Null)
            .BuildServiceProvider();

        await services.CreateScope().ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Query<Note>("notes").ToListAsync();

        Assert.Equal(
            """SELECT "id", IF(false, "text") AS "text", lower((IF(false, "text"))) AS "lower" FROM "notes" LIMIT 100""",
            _runner.Sql);
    }

    // ---- authorization

    [Theory]
    [InlineData("{ customers { emailLower } }")]
    [InlineData("""{ customers(where: { emailLower: { eq: "a" } }) { id } }""")]
    [InlineData("{ customers(order: [{ contact: ASC }]) { id } }")]
    [InlineData("{ customersAggregate(groupBy: [EMAIL_LOWER]) { count } }")]
    [InlineData("{ customersAggregate { max { emailLower } } }")]
    public async Task A_computed_column_is_forbidden_where_a_column_it_reads_is(string query)
    {
        var json = await ExecuteAsync(query, services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Customer.Email))));

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_use_that_is_forbidden_is_the_use_of_the_computed_column()
    {
        Action<IServiceCollection> filterOnly = services => services.AddSingleton<IAthenaColumnAuthorizer>(
            new Forbid(nameof(Customer.Email), AthenaColumnUsage.Filter));

        var selected = await ExecuteAsync("{ customers { emailLower } }", filterOnly);

        Assert.DoesNotContain("errors", selected);

        var filtered = await ExecuteAsync("""{ customers(where: { emailLower: { eq: "a" } }) { id } }""", filterOnly);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, filtered);
        Assert.Contains("`EmailLower`", filtered);
    }

    [Fact]
    public async Task A_column_that_reads_only_allowed_columns_is_allowed()
    {
        var json = await ExecuteAsync(
            "{ customers { phoneDigits } }",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Customer.Email))));

        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task A_field_that_needs_the_whole_entity_leaves_the_computed_column_out()
    {
        await ExecuteAsync(
            "{ customers { label } }",
            services => services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Customer.Email))));

        Assert.DoesNotContain("\"emaillower\"", _runner.Sql);
        Assert.DoesNotContain("\"contact\"", _runner.Sql);
        Assert.Contains("\"phonedigits\"", _runner.Sql);
    }

    // ---- the decision of the server

    [Fact]
    public async Task A_column_that_does_not_inherit_keeps_its_own_rules()
    {
        var json = await ExecuteAsync(
            "{ customers { hasEmail } }",
            services => MaskEmail(services.AddSingleton<IAthenaColumnAuthorizer>(new Forbid(nameof(Customer.Email)))));

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT regexp_like("email", '@') AS "hasemail" FROM "customers" LIMIT 100""", _runner.Sql);
    }

    // ---- what counts as a read

    [Theory]
    [InlineData(nameof(Probe.Literal), "")]
    [InlineData(nameof(Probe.Unquoted), "email")]
    [InlineData(nameof(Probe.Qualified), "email")]
    [InlineData(nameof(Probe.RowField), "address")]
    [InlineData(nameof(Probe.LambdaParameter), "tags")]
    [InlineData(nameof(Probe.LambdaBody), "tags,email")]
    [InlineData(nameof(Probe.FunctionName), "email")]
    [InlineData(nameof(Probe.Keywords), "created,created,created")]
    [InlineData(nameof(Probe.Subquery), "email")]
    [InlineData(nameof(Probe.NotInherited), "email")]
    public void The_columns_an_expression_reads_are_found(string property, string expected)
    {
        var column = AthenaEntityMap.For<Probe>().FindByMember(typeof(Probe).GetProperty(property))!;

        Assert.Equal(expected, string.Join(',', column.Reads.Select(read => read.Column.Name)));
    }

    [Fact]
    public void A_column_that_does_not_inherit_takes_over_nothing_of_what_it_reads()
    {
        var map = AthenaEntityMap.For<Probe>();

        Assert.Empty(map.FindByMember(typeof(Probe).GetProperty(nameof(Probe.NotInherited)))!.ProtectedReads);
        Assert.Single(map.FindByMember(typeof(Probe).GetProperty(nameof(Probe.Unquoted)))!.ProtectedReads);

        // Without inheritance an expression that cannot be read is left to the check of the statement.
        Assert.Empty(AthenaEntityMap.For<Unread>().FindByMember(typeof(Unread).GetProperty(nameof(Unread.Value)))!.Reads);
    }

    [Fact]
    public void A_read_covers_the_whole_reference()
    {
        var column = AthenaEntityMap.For<Probe>().FindByMember(typeof(Probe).GetProperty(nameof(Probe.Qualified)))!;
        var read = Assert.Single(column.Reads);

        Assert.Equal("\"probes\".\"email\"", column.Expression![read.Start..(read.Stop + 1)]);
    }

    [Fact]
    public void An_expression_that_cannot_be_read_is_refused_with_an_explanation()
    {
        var error = Assert.Throws<InvalidOperationException>(() => AthenaEntityMap.For<Broken>());

        Assert.Contains("`Broken.Value`", error.Message);
        Assert.Contains(nameof(AthenaExpressionAttribute.InheritAccess), error.Message);
    }

    private static IServiceCollection MaskEmail(IServiceCollection services)
        => services.AddAthenaColumnMask<Customer, string?>(c => c.Email, AthenaColumnMask.Sha256());

    private Task<string> ExecuteAsync(string query, Func<IServiceCollection, IServiceCollection> configureServices)
        => ExecuteAsync(query, services => { configureServices(services); });

    private async Task<string> ExecuteAsync(string query, Action<IServiceCollection> configureServices)
    {
        _runner.Statements.Clear();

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

    private sealed class Forbid(string property, AthenaColumnUsage? usage = null) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo info, AthenaColumnUsage used)
            => info.Name != property || (usage is not null && usage != used);
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Customer> GetCustomers(IResolverContext context) => context.AthenaQuery<Customer>("customers");

        [UsePaging]
        public Task<Connection<Customer>> GetPages(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Customer>("customers").ToConnectionAsync(context, c => c.EmailLower, ct);

        [UseAthenaAggregation<Customer>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetCustomersAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Customer>("customers").ExecuteAsync(ct);
    }

    public class Customer
    {
        public string Id { get; set; } = "";

        public string? Email { get; set; }

        public string? Phone { get; set; }

        [AthenaExpression("lower(\"email\")")]
        public string? EmailLower { get; set; }

        [AthenaExpression("concat(\"email\", ' / ', \"phone\")")]
        public string? Contact { get; set; }

        [AthenaExpression("concat(\"email\", 'email', EMAIL)")]
        public string? Twice { get; set; }

        [AthenaExpression("regexp_replace(\"phone\", '\\D', '')")]
        public string? PhoneDigits { get; set; }

        public List<string>? Tags { get; set; }

        [AthenaExpression("cardinality(\"tags\")")]
        public long? TagCount { get; set; }

        [AthenaExpression("split(\"email\", '@')")]
        public List<string>? EmailParts { get; set; }

        [AthenaExpression("regexp_like(\"email\", '@')", InheritAccess = false)]
        public bool? HasEmail { get; set; }

        public string GetLabel() => $"{Id}: {Phone}";
    }

    public class Note
    {
        public string Id { get; set; } = "";

        public string? Text { get; set; }

        [AthenaExpression("lower(\"text\")")]
        public string? Lower { get; set; }
    }

    public class Address
    {
        public string? Email { get; set; }
    }

    public class Probe
    {
        public string? Email { get; set; }

        public DateTime? Created { get; set; }

        public int? Day { get; set; }

        public Address? Address { get; set; }

        public List<string>? Tags { get; set; }

        [AthenaExpression("concat('email', ' \"email\" ')")]
        public string? Literal { get; set; }

        [AthenaExpression("upper(Email)")]
        public string? Unquoted { get; set; }

        [AthenaExpression("upper(\"probes\".\"email\")")]
        public string? Qualified { get; set; }

        // The field of a row is not the column of the same name.
        [AthenaExpression("\"address\".email")]
        public string? RowField { get; set; }

        // The parameter of a lambda hides the column of its name.
        [AthenaExpression("cardinality(filter(\"tags\", email -> email <> ''))")]
        public int? LambdaParameter { get; set; }

        [AthenaExpression("cardinality(filter(\"tags\", t -> t = \"email\"))")]
        public int? LambdaBody { get; set; }

        // `tags(...)` is a function, `day` a unit and a type, not the columns.
        [AthenaExpression("tags(\"email\")")]
        public string? FunctionName { get; set; }

        [AthenaExpression("extract(day FROM \"created\") + day(CAST(\"created\" AS date)) + date_diff('day', \"created\", timestamp '2024-01-01 00:00:00')")]
        public long? Keywords { get; set; }

        [AthenaExpression("(SELECT max(\"email\") FROM \"other\")")]
        public string? Subquery { get; set; }

        [AthenaExpression("upper(\"email\")", InheritAccess = false)]
        public string? NotInherited { get; set; }
    }

    public class Unread
    {
        public string? Email { get; set; }

        [AthenaExpression("\"email\", 1", InheritAccess = false)]
        public string? Value { get; set; }
    }

    public class Broken
    {
        public string? Email { get; set; }

        [AthenaExpression("\"email\", 1")]
        public string? Value { get; set; }
    }
}

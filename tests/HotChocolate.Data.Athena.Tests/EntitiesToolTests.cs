using HotChocolate.Data.Athena.Tool;

namespace HotChocolate.Data.Athena.Tests;

// HC-12: athena-entities, the command that writes the classes of the tables of a database
public sealed class EntitiesToolTests : IDisposable
{
    private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "athena-entities-" + Guid.NewGuid().ToString("N"));
    private readonly FakeCatalog _catalog = new();
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    public EntitiesToolTests()
    {
        _catalog.Tables.Add(Table("orders", ("id", "string"), ("qty", "int"), ("span", null)));
        _catalog.Tables.Add(Table("sales_events", ("code", "string"), ("kind", "string")));
        _catalog.Tables.Add(Table("sales_users", ("id", "string")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task Every_table_of_the_database_gets_a_file_with_the_class_the_generator_writes()
    {
        var code = await RunAsync("--database", "sales", "--output", _directory, "--namespace", "My.Entities");

        Assert.Equal(0, code);
        Assert.Equal(["Orders.cs", "SalesEvents.cs", "SalesUsers.cs"], Directory.GetFiles(_directory).Select(f => System.IO.Path.GetFileName(f)).Order(StringComparer.Ordinal));

        var expected = AthenaEntityGenerator.Generate(_catalog.Tables[0], new AthenaEntityGeneratorOptions { Namespace = "My.Entities" });

        Assert.Equal(expected.Source, File.ReadAllText(System.IO.Path.Combine(_directory, "Orders.cs")));
        Assert.Contains("namespace My.Entities;", File.ReadAllText(System.IO.Path.Combine(_directory, "SalesUsers.cs")));
        Assert.Equal(string.Empty, _error.ToString());
        Assert.Contains("sales.orders, 2 columns", _output.ToString());
        Assert.Contains("3 classes written.", _output.ToString());
    }

    [Fact]
    public async Task The_catalog_is_asked_for_the_database_and_what_the_command_line_says()
    {
        AthenaEntitiesRequest? seen = null;

        var code = await AthenaEntitiesCommand.RunAsync(
            ["--database=sales", "--catalog", "lake", "--workgroup", "wg", "--region", "eu-west-1", "--profile", "dev", "--table", "orders", "--output", _directory, "--force"],
            request =>
            {
                seen = request;

                return _catalog;
            },
            _output,
            _error);

        Assert.Equal(0, code);
        Assert.Equal(("sales", "lake", "wg", "eu-west-1", "dev", true), (seen!.Database, seen.Catalog, seen.WorkGroup, seen.Region, seen.Profile, seen.Force));
        Assert.Equal(["orders"], seen.Tables);
        Assert.Equal(("sales", "lake"), (_catalog.LastDatabase, _catalog.LastCatalog));
    }

    [Fact]
    public async Task The_tables_are_chosen_by_name_and_by_pattern_and_the_rest_are_not_written()
    {
        var code = await RunAsync("--database", "sales", "--output", _directory, "--table", "orders", "--table", "SALES_*");

        Assert.Equal(0, code);
        Assert.Equal(3, Directory.GetFiles(_directory).Length);

        var only = System.IO.Path.Combine(_directory, "only");
        Assert.Equal(0, await RunAsync("--database", "sales", "--output", only, "--table", "sales_u*"));
        Assert.Equal(["SalesUsers.cs"], Directory.GetFiles(only).Select(f => System.IO.Path.GetFileName(f)));
        Assert.Contains("1 class written.", _output.ToString());
    }

    [Fact]
    public async Task A_table_that_is_named_and_is_not_there_is_an_error_and_nothing_is_written()
    {
        var code = await RunAsync("--database", "sales", "--output", _directory, "--table", "orders", "--table", "ordres");

        Assert.Equal(1, code);
        Assert.Contains("has no table `ordres`", _error.ToString());
        Assert.Contains("orders, sales_events, sales_users", _error.ToString());
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task A_pattern_that_matches_no_table_is_an_error()
    {
        var code = await RunAsync("--database", "sales", "--output", _directory, "--table", "nothing_*");

        Assert.Equal(1, code);
        Assert.Contains("No table of the database `sales`", _error.ToString());
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task The_key_is_a_column_of_a_table_that_is_written()
    {
        Assert.Equal(0, await RunAsync("--database", "sales", "--output", _directory, "--key", "sales_events=code"));

        var source = File.ReadAllText(System.IO.Path.Combine(_directory, "SalesEvents.cs"));

        Assert.Contains("[AthenaKey]\n    public string? Code", source.Replace("\r\n", "\n"));

        var wrongColumn = await RunAsync("--database", "sales", "--output", _directory + "2", "--key", "orders=nothing");
        var wrongTable = await RunAsync("--database", "sales", "--output", _directory + "2", "--key", "nothing=id");
        var notWritten = await RunAsync("--database", "sales", "--output", _directory + "2", "--table", "orders", "--key", "sales_events=code");

        Assert.Equal([1, 1, 1], [wrongColumn, wrongTable, notWritten]);
        Assert.Contains("`nothing` is not a column of `orders`", _error.ToString());
        Assert.Contains("`nothing` is not among the tables that are written", _error.ToString());
        Assert.Contains("`sales_events` is not among the tables that are written", _error.ToString());
        Assert.False(Directory.Exists(_directory + "2"));
    }

    [Fact]
    public async Task Two_tables_that_need_a_class_of_the_same_name_are_an_error_and_nothing_is_written()
    {
        _catalog.Tables.Clear();
        _catalog.Tables.Add(Table("orders", ("id", "string"), ("address", "struct<city:string>")));
        _catalog.Tables.Add(Table("orders_address", ("id", "string")));

        var code = await RunAsync("--database", "sales", "--output", _directory);

        Assert.Equal(1, code);
        Assert.Contains("The tables `orders` and `orders_address` both need a class `OrdersAddress`", _error.ToString());
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task A_file_that_a_person_wrote_is_not_replaced_unless_it_is_asked_for_and_the_one_the_tool_wrote_is()
    {
        Directory.CreateDirectory(_directory);
        var own = System.IO.Path.Combine(_directory, "Orders.cs");
        await File.WriteAllTextAsync(own, "public class Orders { /* mine */ }");

        var refused = await RunAsync("--database", "sales", "--output", _directory);

        Assert.Equal(1, refused);
        Assert.Contains("was not written by this tool", _error.ToString());
        Assert.Equal("public class Orders { /* mine */ }", await File.ReadAllTextAsync(own));
        Assert.Equal(["Orders.cs"], Directory.GetFiles(_directory).Select(f => System.IO.Path.GetFileName(f)));

        Assert.Equal(0, await RunAsync("--database", "sales", "--output", _directory, "--force"));
        Assert.Contains(AthenaGeneratedEntity.Marker, await File.ReadAllTextAsync(own));

        _catalog.Tables[0] = Table("orders", ("id", "string"), ("note", "string"));

        Assert.Equal(0, await RunAsync("--database", "sales", "--output", _directory));
        Assert.Contains("Note", await File.ReadAllTextAsync(own));
    }

    [Fact]
    public async Task The_columns_the_library_does_not_read_are_reported()
    {
        await RunAsync("--database", "sales", "--output", _directory, "--table", "orders");

        Assert.Contains("left out, the library does not read their types: span", _output.ToString());
        Assert.Contains("Not here, because the library does not read their types: span.", File.ReadAllText(System.IO.Path.Combine(_directory, "Orders.cs")));
    }

    [Fact]
    public async Task The_files_go_to_a_directory_that_is_made_and_by_default_to_the_current_one()
    {
        var nested = System.IO.Path.Combine(_directory, "a", "b");

        Assert.Equal(0, await RunAsync("--database", "sales", "--output", nested, "--table", "orders"));
        Assert.True(File.Exists(System.IO.Path.Combine(nested, "Orders.cs")));

        Assert.Equal(".", AthenaEntitiesCommand.Parse(["--database", "sales"]).Output);
    }

    [Theory]
    [InlineData(new string[0], "`--database` is required")]
    [InlineData(new[] { "--database" }, "`--database` needs a value")]
    [InlineData(new[] { "--database", "--output", "x" }, "`--database` needs a value")]
    [InlineData(new[] { "--database", "a", "--database", "b" }, "`--database` is given twice")]
    [InlineData(new[] { "--database", "a", "--tabel", "x" }, "Unknown argument `--tabel`")]
    [InlineData(new[] { "--database", "a", "orders" }, "Unknown argument `orders`")]
    [InlineData(new[] { "--database", "a", "--key", "orders" }, "`--key orders` is not `table=column`")]
    [InlineData(new[] { "--database", "a", "--key", "=id" }, "`--key =id` is not `table=column`")]
    public async Task Wrong_arguments_are_refused_with_what_is_wrong_and_the_code_two(string[] args, string message)
    {
        var called = false;

        var code = await AthenaEntitiesCommand.RunAsync(
            args,
            _ =>
            {
                called = true;

                return _catalog;
            },
            _output,
            _error);

        Assert.Equal(2, code);
        Assert.Contains(message, _error.ToString());
        Assert.Contains("athena-entities --help", _error.ToString());
        Assert.False(called);
        Assert.Equal(string.Empty, _output.ToString());
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task Help_is_the_usage_and_needs_nothing_else(string flag)
    {
        var code = await AthenaEntitiesCommand.RunAsync([flag], _ => throw new InvalidOperationException("no catalog"), _output, _error);

        Assert.Equal(0, code);
        Assert.Contains(AthenaEntitiesCommand.Usage, _output.ToString());
        Assert.Contains("--database <name>", _output.ToString());
        Assert.Equal(string.Empty, _error.ToString());
    }

    [Fact]
    public async Task A_catalog_that_cannot_be_read_is_an_error_with_the_text_of_the_catalog()
    {
        _catalog.Failure = new InvalidOperationException("The tables of the database `sales`: Access denied");

        var code = await RunAsync("--database", "sales", "--output", _directory);

        Assert.Equal(1, code);
        Assert.Contains("Access denied", _error.ToString());
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task A_database_without_tables_the_library_reads_is_an_error()
    {
        _catalog.Tables.Clear();

        var code = await RunAsync("--database", "sales", "--output", _directory);

        Assert.Equal(1, code);
        Assert.Contains("No table of the database `sales` has columns the library reads", _error.ToString());
    }

    [Fact]
    public void The_catalog_of_the_tool_is_the_one_of_the_library_and_a_profile_that_is_not_there_is_an_error()
    {
        var catalog = AthenaCatalogFactory.Create(new AthenaEntitiesRequest("sales", null, null, "eu-west-1", null, [], ".", null, false, new Dictionary<string, string>()));

        Assert.IsAssignableFrom<IAthenaTableCatalog>(catalog);

        var ex = Assert.Throws<InvalidOperationException>(
            () => AthenaCatalogFactory.Create(new AthenaEntitiesRequest("sales", null, null, null, "no-such-profile-" + Guid.NewGuid().ToString("N"), [], ".", null, false, new Dictionary<string, string>())));

        Assert.Contains("no-such-profile-", ex.Message);
        Assert.Throws<ArgumentNullException>(() => AthenaCatalogFactory.Create(null!));
    }

    // ---- support

    private Task<int> RunAsync(params string[] args) => AthenaEntitiesCommand.RunAsync(args, _ => _catalog, _output, _error);

    // A column with no type is one the library does not read.
    private static AthenaTableDefinition Table(string name, params (string Column, string? Type)[] columns)
        => new(
            new AthenaTable(name, "sales"),
            columns.Where(c => c.Type is not null).Select(c => new AthenaColumnDefinition(c.Column, AthenaDataType.Parse(c.Type!))),
            unsupported: columns.Where(c => c.Type is null).Select(c => c.Column));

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
                : Task.FromResult<IReadOnlyList<AthenaTableDefinition>>([.. Tables]);
        }

        public Task<AthenaTableDefinition> GetTableAsync(AthenaTable table, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListDatabasesAsync(string? catalog = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Invalidate()
        {
        }
    }
}

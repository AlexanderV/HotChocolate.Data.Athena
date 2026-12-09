using System.Text.RegularExpressions;
using HotChocolate.CostAnalysis.Types;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// HC-04: the weights of the cost analysis of Hot Chocolate, on a field and on a table
public class CostWeightTests
{
    private readonly FakeRunner _runner = new()
    {
        ResultSet = new AthenaResultSet(["id"], [["a"]])
    };

    // ---- the weight of a table

    [Fact]
    public async Task Every_field_that_reads_the_table_gets_its_weight()
    {
        var executor = await CreateAsync(b => b
            .AddQueryType(d => d.Name(OperationTypeNames.Query))
            .AddAthenaEntity<Log>("logs", "db.logs", o => o.SingularName = "log")
            .AddAthenaEntity<Note>("notes", "db.notes")
            .AddAthenaCostWeights(o => o.Table("db.logs", 40)));

        foreach (var field in new[] { "logs", "logsPage", "logsConnection", "logsAggregate", "log" })
        {
            Assert.Equal(40, WeightOf(executor, field));
        }

        // Another table keeps what Hot Chocolate gives every resolver.
        Assert.Equal(10, WeightOf(executor, "notes"));
    }

    [Fact]
    public async Task The_table_is_found_by_the_name_written_in_any_case()
    {
        var executor = await CreateAsync(b => b
            .AddQueryType(d => d.Name(OperationTypeNames.Query))
            .AddAthenaEntity<Log>("logs", "DB.Logs", o => o.Fields = AthenaEntityFields.List)
            .AddAthenaCostWeights(o => o.Table("db.logs", 40)));

        Assert.Equal(40, WeightOf(executor, "logs"));
    }

    [Fact]
    public async Task A_part_of_the_table_left_out_is_the_one_of_the_options()
    {
        var executor = await CreateAsync(
            b => b
                .AddQueryType(d => d.Name(OperationTypeNames.Query))
                .AddAthenaEntity<Log>("logs", "sales", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaEntity<Note>("notes", "other.sales", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaCostWeights(o => o.Table("shop.sales", 40)),
            options: o => o.Database = "shop");

        Assert.Equal(40, WeightOf(executor, "logs"));
        // Another database is another table, though the name is the same.
        Assert.Equal(10, WeightOf(executor, "notes"));
    }

    [Fact]
    public async Task A_field_with_a_table_of_UseAthena_gets_the_weight_of_that_table()
    {
        var executor = await CreateAsync(b => b
            .AddQueryType(d => d.Name(OperationTypeNames.Query).Field("things").UseAthena<Log>("db.heavy"))
            .AddAthenaCostWeights(o => o.Table("db.heavy", 300)));

        Assert.Equal(300, WeightOf(executor, "things"));
    }

    [Fact]
    public async Task A_field_you_resolve_yourself_gets_the_weight_of_the_table_of_its_entity()
    {
        var executor = await CreateAsync(b => b
            .AddQueryType<HandQuery>()
            .AddAthenaCostWeights(o => o.Table("db.logs", 40)));

        Assert.Equal(40, WeightOf(executor, "logs"));
        // The table of this one is named in its resolver, and the weight cannot know it.
        Assert.Equal(10, WeightOf(executor, "unmarked"));
    }

    [Fact]
    public async Task A_field_of_a_document_gets_the_weight_of_its_table_in_either_order_of_the_calls()
    {
        const string sdl = """
            type Query {
              logs: [Log!]! @athenaTable(name: "db.logs")
            }

            type Log {
              id: String!
            }
            """;

        var first = await CreateAsync(b => b
            .AddDocumentFromString(sdl)
            .AddAthenaDefaults(o => o.Entity<Log>("Log"))
            .AddAthenaCostWeights(o => o.Table("db.logs", 40)));
        var second = await CreateAsync(b => b
            .AddDocumentFromString(sdl)
            .AddAthenaCostWeights(o => o.Table("db.logs", 40))
            .AddAthenaDefaults(o => o.Entity<Log>("Log")));

        Assert.Equal(40, WeightOf(first, "logs"));
        Assert.Equal(40, WeightOf(second, "logs"));
    }

    // ---- the weight of a field

    [Fact]
    public async Task A_field_is_weighed_by_its_coordinates_and_that_beats_the_table()
    {
        var executor = await CreateAsync(b => b
            .AddQueryType(d => d.Name(OperationTypeNames.Query))
            .AddAthenaEntity<Log>("logs", "db.logs", o => o.Fields = AthenaEntityFields.List | AthenaEntityFields.Page)
            .AddAthenaCostWeights(o => o.Table("db.logs", 40).Field("Query.logs", 99)));

        Assert.Equal(99, WeightOf(executor, "logs"));
        Assert.Equal(40, WeightOf(executor, "logsPage"));
    }

    [Fact]
    public async Task A_weight_of_the_author_stays_unless_the_field_is_named()
    {
        var executor = await CreateAsync(b => b
            .AddQueryType<WeighedQuery>()
            .AddAthenaCostWeights(o => o.Table("db.logs", 40).Field("WeighedQuery.named", 5)));

        Assert.Equal(77, WeightOf(executor, "weighed"));
        Assert.Equal(5, WeightOf(executor, "named"));
        Assert.Equal(40, WeightOf(executor, "plain"));
    }

    [Fact]
    public async Task A_name_that_matches_no_field_is_an_error_that_says_so()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => CreateAsync(b => b
            .AddQueryType(d => d.Name(OperationTypeNames.Query))
            .AddAthenaEntity<Log>("logs", "db.logs", o => o.Fields = AthenaEntityFields.List)
            .AddAthenaCostWeights(o => o.Field("Query.lgs", 5))));

        Assert.Contains("Query.lgs", error.Message);
    }

    // ---- what the weight does

    [Fact]
    public async Task A_heavy_table_is_refused_before_a_query_is_sent_and_a_light_one_is_not()
    {
        var executor = await CreateAsync(
            b => b
                .AddQueryType(d => d.Name(OperationTypeNames.Query))
                .AddAthenaEntity<Log>("logs", "db.logs", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaEntity<Note>("notes", "db.notes", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaCostWeights(o => o.Table("db.logs", 500)),
            enforce: true);

        var light = (await executor.ExecuteAsync("{ notes { id } }")).ToJson();
        var heavy = (await executor.ExecuteAsync("{ logs { id } }")).ToJson();

        Assert.False(light.Contains("errors"), light);
        Assert.Contains("maximum allowed field cost", heavy);
        Assert.Single(_runner.Statements);
    }

    // ---- the weight from the size of the table

    [Fact]
    public async Task The_weight_follows_the_size_of_the_table_but_not_below_the_minimum()
    {
        var sizes = new FakeSizes { ["db.logs"] = 50 * Gigabyte, ["db.notes"] = 2 * Gigabyte };

        var executor = await CreateAsync(
            b => b
                .AddQueryType(d => d.Name(OperationTypeNames.Query))
                .AddAthenaEntity<Log>("logs", "db.logs", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaEntity<Note>("notes", "db.notes", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaCostWeights(o => o.FromTableSizes()),
            sizes);

        Assert.Equal(50, WeightOf(executor, "logs"));
        // One unit of weight is a gigabyte, and a table is never lighter than the 10 of any resolver.
        Assert.Equal(10, WeightOf(executor, "notes"));
    }

    [Fact]
    public async Task The_formula_of_the_weight_is_chosen_by_the_server()
    {
        var sizes = new FakeSizes { ["db.logs"] = 50 * Gigabyte, ["db.notes"] = 2 * Gigabyte, ["db.big"] = 5000 * Gigabyte };

        var executor = await CreateAsync(
            b => b
                .AddQueryType(d => d.Name(OperationTypeNames.Query))
                .AddAthenaEntity<Log>("logs", "db.logs", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaEntity<Note>("notes", "db.notes", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaEntity<Big>("bigs", "db.big", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaCostWeights(o => o.FromTableSizes(s =>
                {
                    s.BytesPerWeight = Gigabyte / 2;
                    s.MinWeight = 1;
                    s.MaxWeight = 200;
                })),
            sizes);

        Assert.Equal(100, WeightOf(executor, "logs"));
        Assert.Equal(4, WeightOf(executor, "notes"));
        Assert.Equal(200, WeightOf(executor, "bigs"));
    }

    [Fact]
    public async Task The_server_can_give_the_weight_in_its_own_way()
    {
        var sizes = new FakeSizes { ["db.logs"] = 50 * Gigabyte, ["db.notes"] = 2 * Gigabyte };

        var executor = await CreateAsync(
            b => b
                .AddQueryType(d => d.Name(OperationTypeNames.Query))
                .AddAthenaEntity<Log>("logs", "db.logs", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaEntity<Note>("notes", "db.notes", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaCostWeights(o => o.FromTableSizes(s => s.Weight = size => size.Bytes > 10 * Gigabyte ? 700 : null)),
            sizes);

        Assert.Equal(700, WeightOf(executor, "logs"));
        // No answer leaves the weight Hot Chocolate gives.
        Assert.Equal(10, WeightOf(executor, "notes"));
    }

    [Fact]
    public async Task A_weight_that_was_given_beats_the_size()
    {
        var sizes = new FakeSizes { ["db.logs"] = 50 * Gigabyte };

        var executor = await CreateAsync(
            b => b
                .AddQueryType(d => d.Name(OperationTypeNames.Query))
                .AddAthenaEntity<Log>("logs", "db.logs", o => o.Fields = AthenaEntityFields.List | AthenaEntityFields.Page)
                .AddAthenaCostWeights(o => o.FromTableSizes().Table("db.logs", 15).Field("Query.logsPage", 25)),
            sizes);

        Assert.Equal(15, WeightOf(executor, "logs"));
        Assert.Equal(25, WeightOf(executor, "logsPage"));
        Assert.Empty(sizes.Asked);
    }

    [Fact]
    public async Task A_table_of_unknown_size_keeps_the_weight_unless_the_server_says_otherwise()
    {
        var sizes = new FakeSizes();

        var plain = await CreateAsync(
            b => b
                .AddQueryType(d => d.Name(OperationTypeNames.Query))
                .AddAthenaEntity<Log>("logs", "db.logs", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaCostWeights(o => o.FromTableSizes()),
            sizes);
        var strict = await CreateAsync(
            b => b
                .AddQueryType(d => d.Name(OperationTypeNames.Query))
                .AddAthenaEntity<Log>("logs", "db.logs", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaCostWeights(o => o.FromTableSizes(s => s.UnknownWeight = 250)),
            sizes);

        Assert.Equal(10, WeightOf(plain, "logs"));
        Assert.Equal(250, WeightOf(strict, "logs"));
    }

    [Fact]
    public async Task A_table_that_cannot_be_read_stops_the_schema_and_is_named()
    {
        var sizes = new FakeSizes { Fail = new InvalidOperationException("no access") };

        var error = await Assert.ThrowsAnyAsync<Exception>(() => CreateAsync(
            b => b
                .AddQueryType(d => d.Name(OperationTypeNames.Query))
                .AddAthenaEntity<Log>("logs", "db.logs", o => o.Fields = AthenaEntityFields.List)
                .AddAthenaCostWeights(o => o.FromTableSizes()),
            sizes));

        Assert.Contains("db.logs", error.Message);
        Assert.Contains("no access", error.ToString());
    }

    [Fact]
    public async Task A_table_is_read_once_however_many_fields_use_it()
    {
        var sizes = new FakeSizes { ["db.logs"] = 50 * Gigabyte };

        await CreateAsync(
            b => b
                .AddQueryType(d => d.Name(OperationTypeNames.Query))
                .AddAthenaEntity<Log>("logs", "db.logs", o => o.SingularName = "log")
                .AddAthenaCostWeights(o => o.FromTableSizes()),
            sizes);

        Assert.Equal(["db.logs"], sizes.Asked);
    }

    // ---- helpers

    private const long Gigabyte = 1_073_741_824;

    private async Task<IRequestExecutor> CreateAsync(
        Action<IRequestExecutorBuilder> configure,
        IAthenaTableSizes? sizes = null,
        bool enforce = false,
        Action<AthenaOptions>? options = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                options?.Invoke(o);
            });

        if (sizes is not null)
        {
            services.AddSingleton(sizes);
        }

        var builder = services
            .AddGraphQLServer()
            .AddFiltering()
            .AddSorting()
            .ModifyCostOptions(o =>
            {
                o.EnforceCostLimits = enforce;
                o.MaxFieldCost = 100;
            });

        configure(builder);

        return await TestGateway.BuildAsync(builder);
    }

    // `@cost(weight: "40")` of the field in the printed schema. The field is a block that ends where the next field (or its
    // description) starts; Hot Chocolate prints the arguments a line each and the directives of a page on lines of their own.
    private static double WeightOf(IRequestExecutor executor, string field)
    {
        var sdl = "\n" + executor.Schema.ToString().Replace("\r", "");
        var found = Regex.Match(sdl, $@"\n  {field}[(:]");

        Assert.True(found.Success, $"No field {field}:\n{sdl}");

        var rest = sdl[(found.Index + 1)..];
        var next = Regex.Match(rest, @"\n(  [^\s)]|\})");
        var block = next.Success ? rest[..next.Index] : rest;
        var weights = Regex.Matches(block, @"@cost\(weight: ""([\d.]+)""\)");

        Assert.True(weights.Count > 0, $"No weight on {field}:\n{block}");

        return double.Parse(weights[^1].Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    [AthenaTable("db.logs")]
    public class Log
    {
        public string Id { get; set; } = string.Empty;
    }

    public class Note
    {
        public string Id { get; set; } = string.Empty;
    }

    public class Big
    {
        public string Id { get; set; } = string.Empty;
    }

    public class HandQuery
    {
        public IExecutable<Log> GetLogs(IResolverContext context) => context.AthenaQuery<Log>("db.logs");

        public IExecutable<Note> GetUnmarked(IResolverContext context) => context.AthenaQuery<Note>("db.notes");
    }

    public class WeighedQuery
    {
        [Cost(77)]
        public IExecutable<Log> GetWeighed(IResolverContext context) => context.AthenaQuery<Log>("db.logs");

        public IExecutable<Log> GetNamed(IResolverContext context) => context.AthenaQuery<Log>("db.logs");

        public IExecutable<Log> GetPlain(IResolverContext context) => context.AthenaQuery<Log>("db.logs");
    }

    // The sizes of the tables, by the name of the table as the fields write it.
    private sealed class FakeSizes : IAthenaTableSizes
    {
        private readonly Dictionary<string, long> _bytes = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Asked { get; } = [];

        public Exception? Fail { get; init; }

        public long this[string table]
        {
            set => _bytes[table] = value;
        }

        public Task<AthenaTableSize> GetAsync(AthenaTable table, CancellationToken cancellationToken = default)
        {
            var name = $"{table.Database}.{table.Name}";

            lock (Asked)
            {
                Asked.Add(name);
            }

            if (Fail is not null)
            {
                throw Fail;
            }

            return Task.FromResult(new AthenaTableSize(table, _bytes.TryGetValue(name, out var bytes) ? bytes : null, null, "test"));
        }
    }
}

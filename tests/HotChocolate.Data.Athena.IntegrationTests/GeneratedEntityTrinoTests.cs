using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// HC-12: the class that is written from what the engine says its table is (SHOW COLUMNS), compiled, reads the rows of the table.
// crates: c-1 has every column, c-2 only id, qty and total, c-3 has empty collections and no row.
[Collection(TrinoCollection.Name)]
public class GeneratedEntityTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_class_written_from_the_table_reads_every_type_of_it_from_the_engine()
    {
        var columns = await trino.Runner.ExecuteAsync(new AthenaStatement("SHOW COLUMNS FROM memory.default.crates", []));
        var definition = new AthenaTableDefinition(
            new AthenaTable("crates", "default", "memory"),
            columns.Rows.Select(row => new AthenaColumnDefinition(row[0]!, AthenaDataType.Parse(row[1]!))));

        var entity = AthenaEntityGenerator.Generate(definition, new AthenaEntityGeneratorOptions { Namespace = "Shop" });
        var crate = Compile(entity.Source).GetType("Shop.Crates")!;

        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(trino.Runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .BuildServiceProvider()
            .CreateScope()
            .ServiceProvider;

        dynamic query = typeof(IAthenaQueryFactory).GetMethod(nameof(IAthenaQueryFactory.Query))!
            .MakeGenericMethod(crate)
            .Invoke(services.GetRequiredService<IAthenaQueryFactory>(), [definition.Table])!;

        var rows = ((System.Collections.IList)await query.ToListAsync(CancellationToken.None)).Cast<object>().OrderBy(r => (string)Get(r, "Id")!).ToArray();

        Assert.Equal(3, rows.Length);

        var first = rows[0];
        Assert.Equal("c-1", Get(first, "Id"));
        Assert.Equal(3, Get(first, "Qty"));
        Assert.Equal((short)2, Get(first, "Small"));
        Assert.Equal((short)-4, Get(first, "Tiny"));
        Assert.Equal(42L, Get(first, "Total"));
        Assert.Equal(0.5f, Get(first, "Ratio"));
        Assert.Equal(1.25, Get(first, "Score"));
        Assert.Equal(12.50m, Get(first, "Amount"));
        Assert.Equal(AthenaDecimal.Parse("1234567890123456789012345678.1234567890"), Get(first, "Big"));
        Assert.Equal(true, Get(first, "Paid"));
        Assert.Equal(new DateTime(2024, 3, 4, 5, 6, 7, 123), Get(first, "Created"));
        Assert.Equal(new DateTimeOffset(2024, 3, 4, 5, 6, 7, 123, TimeSpan.Zero), Get(first, "Seen"));
        Assert.Equal(new DateOnly(2024, 3, 4), Get(first, "Shipped"));
        Assert.Equal(new TimeOnly(8, 30), Get(first, "Opens"));
        Assert.Equal(Guid.Parse("11111111-2222-3333-4444-555555555555"), Get(first, "Ref"));
        Assert.Equal(1, Assert.IsType<JsonElement>(Get(first, "Payload")).GetProperty("a").GetInt32());
        Assert.Equal("ab", Get(first, "Code"));
        Assert.Equal(["a", "b"], Assert.IsType<List<string?>>(Get(first, "Tags")));
        Assert.Equal([1L, null, 3L], Assert.IsType<List<long?>>(Get(first, "Counts")));
        Assert.Equal(7L, Assert.IsType<Dictionary<string, long?>>(Get(first, "Attrs"))["hits"]);

        var address = Get(first, "Address")!;
        Assert.Equal("Shop.CratesAddress", address.GetType().FullName);
        Assert.Equal("Kyiv", Get(address, "City"));
        Assert.Equal(1001, Get(address, "Zip"));

        var lines = Assert.IsAssignableFrom<System.Collections.IList>(Get(first, "Lines"));
        Assert.Equal("s-1", Get(lines[0]!, "Sku"));

        var point = Get(first, "Point")!;
        Assert.Equal(1.5, Get(point, "Field1"));
        Assert.Equal(2.5, Get(point, "Field2"));

        Assert.Null(Get(rows[1], "Small"));
        Assert.Null(Get(rows[1], "Address"));
        Assert.Empty(Assert.IsType<List<string?>>(Get(rows[2], "Tags")));
        Assert.Equal("abc", Get(rows[2], "Code"));
    }

    private static object? Get(object value, string property) => value.GetType().GetProperty(property)!.GetValue(value);

    private static Assembly Compile(string source)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
            .ToArray();

        var compilation = CSharpCompilation.Create(
            "Generated" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        var problems = result.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString()).ToArray();

        Assert.True(result.Success && problems.Length == 0, string.Join("\n", problems) + "\n" + source);

        return Assembly.Load(stream.ToArray());
    }
}

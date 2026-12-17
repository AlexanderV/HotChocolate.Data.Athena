using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// HC-10: rows without a class of their own on a real engine. The definition is what the engine says its table is
// (SHOW COLUMNS), which is also what the parser of the types has to understand.
// crates: c-1 has every column, c-2 only id, qty and total, c-3 has empty collections and no row.
[Collection(TrinoCollection.Name)]
public class DynamicRowTrinoTests(TrinoFixture trino)
{
    private static readonly AthenaTable s_crates = new("crates", "default", "memory");

    [Fact]
    public async Task The_types_the_engine_prints_are_read_and_every_value_has_the_type_of_its_column()
    {
        var query = await QueryAsync();

        var row = (await query.OrderBy("id").ToListAsync())[0];

        Assert.Equal("c-1", row["id"]);
        Assert.Equal(3, row["qty"]);
        Assert.Equal((short)2, row["small"]);
        Assert.Equal((short)-4, row["tiny"]);
        Assert.Equal(42L, row["total"]);
        Assert.Equal(0.5f, row["ratio"]);
        Assert.Equal(1.25, row["score"]);
        Assert.Equal(12.50m, row["amount"]);
        Assert.Equal(AthenaDecimal.Parse("1234567890123456789012345678.1234567890"), row["big"]);
        Assert.Equal(true, row["paid"]);
        Assert.Equal(new DateTime(2024, 3, 4, 5, 6, 7, 123), row["created"]);
        Assert.Equal(new DateTimeOffset(2024, 3, 4, 5, 6, 7, 123, TimeSpan.Zero), row["seen"]);
        Assert.Equal(new DateOnly(2024, 3, 4), row["shipped"]);
        Assert.Equal(new TimeOnly(8, 30), row["opens"]);
        Assert.Equal(Guid.Parse("11111111-2222-3333-4444-555555555555"), row["ref"]);
        Assert.Equal(1, Assert.IsType<JsonElement>(row["payload"]).GetProperty("a").GetInt32());
        Assert.Equal("ab", row["code"]);
        Assert.Equal(["a", "b"], Assert.IsType<List<string>>(row["tags"]));
        Assert.Equal([1L, null, 3L], Assert.IsType<List<long?>>(row["counts"]));
        Assert.Equal(7L, Assert.IsType<Dictionary<string, long?>>(row["attrs"])["hits"]);

        var address = row["address"]!;
        Assert.Equal("Kyiv", address.GetType().GetProperty("City")!.GetValue(address));
        Assert.Equal(1001, address.GetType().GetProperty("Zip")!.GetValue(address));

        var lines = Assert.IsAssignableFrom<System.Collections.IList>(row["lines"]);
        Assert.Equal("s-1", lines[0]!.GetType().GetProperty("Sku")!.GetValue(lines[0]));

        var point = row["point"]!;
        Assert.Equal(1.5, point.GetType().GetProperty("Field1")!.GetValue(point));
        Assert.Equal(2.5, point.GetType().GetProperty("Field2")!.GetValue(point));
    }

    [Fact]
    public async Task NULL_collections_and_rows_come_as_nothing()
    {
        var rows = await (await QueryAsync()).OrderBy("id").ToListAsync();

        Assert.Null(rows[1]["small"]);
        Assert.Null(rows[1]["created"]);
        Assert.Null(rows[1]["address"]);
        Assert.Empty(Assert.IsType<List<string>>(rows[2]["tags"]));
        Assert.Empty(Assert.IsType<Dictionary<string, long?>>(rows[2]["attrs"]));
        Assert.Null(rows[2]["address"]);
        Assert.Equal(["id", "qty", "small"], rows[1].GetColumns().Take(3));
    }

    [Fact]
    public async Task Conditions_order_and_paging_are_one_statement_on_the_engine()
    {
        var query = await QueryAsync();
        trino.Runner.Statements.Clear();

        var ids = async (AthenaRowQuery q) => (await q.ToListAsync()).Select(r => (string)r["id"]!).ToArray();

        Assert.Equal(["c-1", "c-3"], await ids(query.Where("qty", AthenaRowOperator.Less, 9).OrderBy("id")));
        Assert.Equal(["c-2", "c-1", "c-3"], await ids(query.OrderBy("total").Select("id", "total")));
        Assert.Equal(["c-3"], await ids(query.Where("code", "abc")));
        Assert.Equal(["c-1"], await ids(query.Where("ref", "11111111-2222-3333-4444-555555555555")));
        Assert.Equal(["c-1"], await ids(query.Where("shipped", "2024-03-04")));
        Assert.Equal(["c-3"], await ids(query.Where("created", new DateTime(2024, 3, 5))));
        Assert.Equal(["c-1", "c-2"], await ids(query.Where("id", AthenaRowOperator.NotEqual, "c-3").OrderBy("id")));
        Assert.Equal(["c-2"], await ids(query.Where("id", AthenaRowOperator.EndsWith, "2")));
        Assert.Equal(["c-2"], await ids(query.Where("small", null)));
        Assert.Equal(["c-1", "c-3"], await ids(query.WhereIn("total", [42, 100L]).OrderBy("id")));
        Assert.Equal(["c-3", "c-1"], await ids(query.OrderBy("qty", descending: true).Skip(1).Take(2)));
        Assert.Equal(3, await query.CountAsync());
        Assert.Equal(1, await query.Where("paid", true).CountAsync());

        Assert.All(trino.Runner.Statements, s => Assert.Contains("FROM \"memory\".\"default\".\"crates\"", s));
    }

    [Fact]
    public async Task Only_the_columns_that_are_named_are_read()
    {
        var query = await QueryAsync();
        trino.Runner.Statements.Clear();

        var row = (await query.Select("id", "tags").OrderBy("id").ToListAsync())[0];

        Assert.Equal(["id", "tags"], row.GetColumns());
        Assert.Equal("""SELECT "id", CAST("tags" AS JSON) AS "tags" FROM "memory"."default"."crates" ORDER BY "id" ASC LIMIT 100""", trino.Runner.Statements.Last());
    }

    // The definition of the table as the engine says it, written the way the catalog writes it.
    private async Task<AthenaRowQuery> QueryAsync()
    {
        var columns = await trino.Runner.ExecuteAsync(new AthenaStatement("SHOW COLUMNS FROM memory.default.crates", []));
        var definition = new AthenaTableDefinition(
            s_crates,
            columns.Rows.Select(row => new AthenaColumnDefinition(row[0]!, AthenaDataType.Parse(row[1]!))));

        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(trino.Runner)
            .AddSingleton<IAthenaTableCatalog>(new NoCatalog())
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .BuildServiceProvider();

        return services.CreateScope().ServiceProvider.GetRequiredService<IAthenaRowQueryFactory>().Create(definition);
    }

    private sealed class NoCatalog : IAthenaTableCatalog
    {
        public Task<AthenaTableDefinition> GetTableAsync(AthenaTable table, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<AthenaTableDefinition>> ListTablesAsync(string? database = null, string? catalog = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListDatabasesAsync(string? catalog = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Invalidate()
        {
        }
    }
}

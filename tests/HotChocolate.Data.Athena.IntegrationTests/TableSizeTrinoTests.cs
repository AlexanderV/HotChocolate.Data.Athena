using System.Text.RegularExpressions;
using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// HC-04: the size of the table iceberg.lake.events (four rows in its current snapshot) from the files of the table
[Collection(TrinoCollection.Name)]
public class TableSizeTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_size_of_an_Iceberg_table_is_the_sum_over_its_files()
    {
        var provider = Services().BuildServiceProvider();
        var size = await provider.GetRequiredService<IAthenaTableSizes>().GetAsync("iceberg.lake.events");

        Assert.Equal("iceberg", size.Source);
        // The rows of the current snapshot, not of its history: the table has two snapshots, three rows then four.
        Assert.Equal(4L, size.Rows);
        Assert.True(size.Bytes > 0, $"bytes: {size.Bytes}");
        Assert.Contains(trino.Runner.Statements, sql => sql.Contains("\"events$files\"") && sql.Contains("sum(\"file_size_in_bytes\")"));
    }

    [Fact]
    public async Task The_weight_of_a_field_is_the_size_of_its_table_in_the_unit_the_server_chose()
    {
        var provider = Services().BuildServiceProvider();
        var size = await provider.GetRequiredService<IAthenaTableSizes>().GetAsync("iceberg.lake.events");

        var executor = await new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(new IcebergRunner(trino.Runner))
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType(d => d.Name("Query").Field("noop").Resolve(_ => 1))
            .AddAthenaFiltering()
            .AddSorting()
            .AddAthenaEntity<LakeEvent>("events", "iceberg.lake.events", o => o.Fields = AthenaEntityFields.List)
            // One unit of weight is a byte, so the weight is the number the files add up to.
            .AddAthenaCostWeights(o => o.FromTableSizes(s =>
            {
                s.BytesPerWeight = 1;
                s.MinWeight = 1;
            }))
            .BuildRequestExecutorAsync();

        var weight = Regex.Match(executor.Schema.ToString(), @"events(?:\(|:)[^@]*?@cost\(weight: ""(\d+)""\)", RegexOptions.Singleline);

        Assert.True(weight.Success, executor.Schema.ToString());
        Assert.Equal(size.Bytes, long.Parse(weight.Groups[1].Value));
    }

    private IServiceCollection Services()
        => new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(new IcebergRunner(trino.Runner))
            .AddAthenaGateway();

    // The Trino runner has no catalog to read the definition of a table from: this one says the table is Iceberg, as Glue does.
    private sealed class IcebergRunner(TrinoQueryRunner trino) : IAthenaQueryRunner, IAthenaPartitionRunner
    {
        public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
            => trino.ExecuteAsync(statement, cancellationToken);

        public Task<AthenaPartitionTable> GetPartitionTableAsync(AthenaTable table, string? principal, CancellationToken cancellationToken = default)
            => Task.FromResult(new AthenaPartitionTable([], true, false, null));
    }
}

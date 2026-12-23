using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-28: TABLESAMPLE BERNOULLI and TABLESAMPLE SYSTEM, chosen by the client, on the Iceberg table of the time travel tests.
[Collection(TrinoCollection.Name)]
public class SampleMethodTrinoTests(TrinoFixture trino)
{
    [ExtendObjectType(typeof(Query))]
    public class Fields
    {
        [UseAthenaArguments(AthenaArguments.TimeTravel | AthenaArguments.Sampling)]
        [UseSorting]
        public IExecutable<LakeEvent> GetSampledLakeEvents(IResolverContext context)
            => context.AthenaQuery<LakeEvent>("iceberg.lake.events");
    }

    [Theory]
    [InlineData("BERNOULLI")]
    [InlineData("SYSTEM")]
    public async Task The_whole_table_is_a_sample_of_one_hundred_percent_by_either_method(string method)
    {
        var ids = await IdsAsync($"sample: 100, sampleMethod: {method}");

        Assert.Equal("e-1,e-2,e-3,e-4", ids);
        Assert.Contains($"TABLESAMPLE {method} (100)", trino.Runner.Statements[^1]);
    }

    [Theory]
    [InlineData("BERNOULLI")]
    [InlineData("SYSTEM")]
    public async Task A_snapshot_is_sampled_by_either_method(string method)
    {
        Assert.Equal("e-1,e-2,e-3", await IdsAsync($"asOfVersion: {trino.FirstSnapshot}, sample: 100, sampleMethod: {method}"));
        Assert.Equal("e-1,e-2,e-3", await IdsAsync($"sampleMethod: {method}, sample: 100, asOf: \"{trino.FirstSnapshotTime:O}\""));
        Assert.Contains("TABLESAMPLE " + method + " (100)", trino.Runner.Statements[^1]);
    }

    // The three rows of the first snapshot are one file: SYSTEM keeps or skips it whole, BERNOULLI decides for every row.
    [Fact]
    public async Task System_keeps_or_skips_a_whole_file_while_bernoulli_picks_rows()
    {
        await IdsAsync($"asOfVersion: {trino.FirstSnapshot}, sample: 50, sampleMethod: SYSTEM");
        var system = trino.Runner.Statements[^1];

        Assert.Contains("TABLESAMPLE SYSTEM (50)", system);

        for (var i = 0; i < 15; i++)
        {
            var count = (await trino.Runner.ExecuteAsync(new AthenaStatement(system, []))).Rows.Count;

            Assert.True(count is 0 or 3, $"SYSTEM returned {count} of the 3 rows of one file.");
        }

        await IdsAsync($"asOfVersion: {trino.FirstSnapshot}, sample: 50, sampleMethod: BERNOULLI");
        var bernoulli = trino.Runner.Statements[^1];

        Assert.Contains("TABLESAMPLE BERNOULLI (50)", bernoulli);

        // Every run keeps all rows or none with the probability of 1/4: sixty runs without a partial result are not to be expected.
        var partial = false;

        for (var i = 0; i < 60 && !partial; i++)
        {
            partial = (await trino.Runner.ExecuteAsync(new AthenaStatement(bernoulli, []))).Rows.Count is 1 or 2;
        }

        Assert.True(partial);
    }

    private async Task<string> IdsAsync(string arguments)
    {
        var data = await trino.ExecuteAsync(
            $"{{ sampledLakeEvents({arguments}, order: [{{ id: ASC }}]) {{ id }} }}",
            configureSchema: (IRequestExecutorBuilder b) => b.AddTypeExtension<Fields>());

        return string.Join(",", data.GetProperty("sampledLakeEvents").EnumerateArray().Select(e => e.GetProperty("id").GetString()));
    }
}

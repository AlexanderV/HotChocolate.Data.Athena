using GreenDonut;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

public class RelationTests
{
    [Fact]
    public async Task Child_rows_are_loaded_with_one_batched_query()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("\"zones\"")
                ? new AthenaResultSet(["id", "name"], [["A", "Savanna"], ["B", "Jungle"], ["C", "Empty"]])
                : new AthenaResultSet(
                    ["id", "zone", "species"],
                    [["l-1", "A", "lion"], ["l-2", "B", "tiger"], ["l-3", "A", "zebra"]])
        };

        var executor = await TestGateway.CreateExecutorAsync<Query>(
            runner,
            configureSchema: b => b.AddDataLoader<LogsByZoneDataLoader>());

        var json = (await executor.ExecuteAsync("{ zones { name logs { id species } } }")).ToJson();

        Assert.False(json.Contains("\"errors\""), json);
        Assert.Equal(
            [
                """SELECT "id", "name" FROM "zones" LIMIT 100""",
                """SELECT "id", "zone", "species" FROM "logs" WHERE "zone" IN ('A', 'B', 'C') LIMIT 1000"""
            ],
            runner.Statements);
        Assert.Contains("\"zebra\"", json);
        Assert.Contains("\"logs\": []", json);
    }

    [Fact]
    public async Task Factory_queries_respect_the_partition_check()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(new FakeRunner())
            .AddAthenaGateway()
            .BuildServiceProvider();

        var query = services.GetRequiredService<IAthenaQueryFactory>().Query<Partitioned>("t");

        var exception = await Assert.ThrowsAnyAsync<GraphQLException>(async () => await query.ToListAsync());
        Assert.Equal(AthenaErrorCodes.PartitionFilterRequired, exception.Errors[0].Code);

        Assert.Empty(await query.Where(p => p.Day, "2024-01-15").ToListAsync());
    }

    public class Query
    {
        public IExecutable<Zone> GetZones(IResolverContext context) => context.AthenaQuery<Zone>("zones");
    }

    public class Zone
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public async Task<IEnumerable<AnimalLog>> GetLogsAsync(
            LogsByZoneDataLoader loader,
            CancellationToken cancellationToken)
            => await loader.LoadAsync(Id, cancellationToken) ?? [];
    }

    public class AnimalLog
    {
        public string Id { get; set; } = string.Empty;

        public string Zone { get; set; } = string.Empty;

        public string? Species { get; set; }
    }

    public class Partitioned
    {
        public string Id { get; set; } = string.Empty;

        [AthenaPartition]
        public string? Day { get; set; }
    }

    public class LogsByZoneDataLoader(IAthenaQueryFactory athena, IBatchScheduler scheduler, DataLoaderOptions options)
        : GroupedDataLoader<string, AnimalLog>(scheduler, options)
    {
        protected override async Task<ILookup<string, AnimalLog>> LoadGroupedBatchAsync(
            IReadOnlyList<string> keys,
            CancellationToken cancellationToken)
        {
            var logs = await athena.Query<AnimalLog>("logs")
                .WhereIn(l => l.Zone, keys)
                .Take(1000)
                .ToListAsync(cancellationToken);

            return logs.ToLookup(l => l.Zone);
        }
    }
}

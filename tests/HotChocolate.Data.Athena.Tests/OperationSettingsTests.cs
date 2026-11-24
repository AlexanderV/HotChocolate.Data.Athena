using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// COST-18: limits and the workgroup of an operation the server knows by the hash of its document.
public class OperationSettingsTests
{
    private const string Document = "{ logs { id } }";
    private const string TwoQueries = "{ a: logs { id } b: logs(take: 5) { id } }";

    // A resolver runs in a flow of its own: what it writes into the box, the test reads.
    private static readonly AsyncLocal<System.Runtime.CompilerServices.StrongBox<string?>?> s_hash = new();

    [Fact]
    public async Task The_hash_of_a_document_is_known_and_the_same_every_time()
    {
        var first = await HashOfAsync(Document);
        var second = await HashOfAsync(Document);
        var other = await HashOfAsync("{ logs(take: 2) { id } }");

        Assert.False(string.IsNullOrEmpty(first));
        Assert.Equal(first, second);
        Assert.NotEqual(first, other);
    }

    // ---- the settings of the queries

    [Fact]
    public async Task The_settings_of_an_operation_apply_to_its_queries()
    {
        var hash = await HashOfAsync(Document);

        var runner = await RunAsync(Document, o => o.Operations[hash] = new AthenaOperationSettings
        {
            Query = { DefaultLimit = 7, WorkGroup = "reports" }
        });

        Assert.Contains("LIMIT 7", runner.Sql);
        Assert.Equal("reports", runner.LastStatement!.WorkGroup);
    }

    [Fact]
    public async Task Another_operation_is_not_touched()
    {
        var hash = await HashOfAsync(Document);

        var runner = await RunAsync("{ logs(take: 3) { id } }", o => o.Operations[hash] = new AthenaOperationSettings
        {
            Query = { DefaultLimit = 7, WorkGroup = "reports" }
        });

        Assert.Contains("LIMIT 3", runner.Sql);
        Assert.NotEqual("reports", runner.LastStatement!.WorkGroup);
    }

    [Fact]
    public async Task The_operation_has_the_last_word_over_the_entity_and_the_field()
    {
        var hash = await HashOfAsync("{ tight { id } }");

        var runner = await RunAsync("{ tight { id } }", o => o.Operations[hash] = new AthenaOperationSettings
        {
            Query = { DefaultLimit = 9 }
        });

        // The field says 2, the operation says 9.
        Assert.Contains("LIMIT 9", runner.Sql);
    }

    [Fact]
    public async Task Without_operations_the_field_decides_as_before()
    {
        var runner = await RunAsync("{ tight { id } }", _ => { });

        Assert.Contains("LIMIT 2", runner.Sql);
    }

    // ---- the budget of the request

    [Fact]
    public async Task An_operation_has_a_number_of_queries_of_its_own()
    {
        var hash = await HashOfAsync(TwoQueries);

        var json = await ExecuteAsync(TwoQueries, o => o.Operations[hash] = new AthenaOperationSettings { MaxQueriesPerRequest = 1 });

        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, json);
    }

    [Fact]
    public async Task The_number_of_queries_of_an_operation_may_be_above_the_global_one()
    {
        var hash = await HashOfAsync(TwoQueries);

        var json = await ExecuteAsync(TwoQueries, o =>
        {
            o.MaxQueriesPerRequest = 1;
            o.Operations[hash] = new AthenaOperationSettings { MaxQueriesPerRequest = 2 };
        });

        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task Without_an_operation_the_global_number_of_queries_holds()
    {
        var json = await ExecuteAsync(TwoQueries, o => o.MaxQueriesPerRequest = 1);

        Assert.Contains(AthenaErrorCodes.QueryLimitExceeded, json);
    }

    [Fact]
    public async Task An_operation_has_a_scan_budget_of_its_own()
    {
        const string twice = "{ twice { id } }";
        var hash = await HashOfAsync(twice);

        var limited = await ScanAsync(twice, o => o.Operations[hash] = new AthenaOperationSettings { MaxScannedBytesPerRequest = 1000 });
        var free = await ScanAsync(twice, _ => { });

        // The first query scans 5000 bytes, the second one finds the budget used up.
        Assert.Contains(AthenaErrorCodes.ScanBudgetExceeded, limited);
        Assert.DoesNotContain("errors", free);
    }

    [Fact]
    public async Task The_hash_of_the_operation_is_in_the_extensions_for_the_one_who_has_to_name_it()
    {
        var json = await ExecuteWithStatisticsAsync(Document);

        Assert.Contains($"\"operationHash\": \"{await HashOfAsync(Document)}\"", json);
    }

    // ---- the options

    [Fact]
    public void A_budget_below_one_stops_the_start_of_the_host()
    {
        var options = new AthenaOptions { Operations = { ["h"] = new AthenaOperationSettings { MaxQueriesPerRequest = 0 } } };

        var result = new AthenaOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("Operations[\"h\"].MaxQueriesPerRequest", result.FailureMessage);
    }

    [Fact]
    public void A_setting_of_an_operation_is_checked_like_one_of_a_field()
    {
        var options = new AthenaOptions { Operations = { ["h"] = new AthenaOperationSettings { Query = { MaxLimit = 0 } } } };

        var result = new AthenaOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("Operations[\"h\"].Query.MaxLimit", result.FailureMessage);
    }

    [Fact]
    public void There_are_no_operations_unless_the_server_names_them()
    {
        Assert.Empty(new AthenaOptions().Operations);
    }

    // ---- support

    private static async Task<string> HashOfAsync(string document)
    {
        var box = new System.Runtime.CompilerServices.StrongBox<string?>();
        s_hash.Value = box;
        var executor = await TestGateway.CreateExecutorAsync<Query>(new FakeRunner(), o => o.RequirePartitionFilter = false);

        await executor.ExecuteAsync(document);

        return box.Value ?? string.Empty;
    }

    private static async Task<FakeRunner> RunAsync(string document, Action<AthenaOptions> configure)
    {
        var runner = new FakeRunner();
        var executor = await TestGateway.CreateExecutorAsync<Query>(runner, o =>
        {
            o.RequirePartitionFilter = false;
            configure(o);
        });

        await executor.ExecuteAsync(document);

        return runner;
    }

    private static async Task<string> ExecuteAsync(string document, Action<AthenaOptions> configure)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(new FakeRunner(), o =>
        {
            o.RequirePartitionFilter = false;
            configure(o);
        });

        return (await executor.ExecuteAsync(document)).ToJson();
    }

    private static async Task<string> ScanAsync(string document, Action<AthenaOptions> configure)
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(
                ["id"],
                [["a"]],
                new AthenaQueryStatistics("q-1", 5000, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false))
        };
        var executor = await TestGateway.CreateExecutorAsync<Query>(runner, o =>
        {
            o.RequirePartitionFilter = false;
            configure(o);
        });

        return (await executor.ExecuteAsync(document)).ToJson();
    }

    private static async Task<string> ExecuteWithStatisticsAsync(string document)
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            new FakeRunner { ResultSet = new AthenaResultSet(["id"], [["a"]], new AthenaQueryStatistics("q-1", 1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false)) },
            o =>
            {
                o.RequirePartitionFilter = false;
                o.IncludeStatisticsInExtensions = true;
            },
            builder => builder.AddAthenaStatistics());

        return (await executor.ExecuteAsync(document)).ToJson();
    }

    public class Query
    {
        public async Task<IEnumerable<Log>> GetLogs(IResolverContext context, CancellationToken ct, int? take = null)
        {
            if (s_hash.Value is { } box)
            {
                box.Value = context.Operation.Hash;
            }


            var query = context.AthenaQuery<Log>("logs");

            return await (take is { } n ? query.Take(n) : query).ToListAsync(ct);
        }

        // Two queries one after the other: the second finds what the first scanned.
        public async Task<IEnumerable<Log>> GetTwice(IResolverContext context, CancellationToken ct)
        {
            if (s_hash.Value is { } box)
            {
                box.Value = context.Operation.Hash;
            }


            await context.AthenaQuery<Log>("logs").ToListAsync(ct);

            return await context.AthenaQuery<Log>("logs").Take(3).ToListAsync(ct);
        }

        [AthenaSettings(DefaultLimit = 2)]
        public async Task<IEnumerable<Log>> GetTight(IResolverContext context, CancellationToken ct)
        {
            if (s_hash.Value is { } box)
            {
                box.Value = context.Operation.Hash;
            }


            return await context.AthenaQuery<Log>("logs").ToListAsync(ct);
        }
    }

    public class Log
    {
        public string Id { get; set; } = string.Empty;
    }
}

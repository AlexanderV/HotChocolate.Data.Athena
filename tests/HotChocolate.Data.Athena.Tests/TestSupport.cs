using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

internal sealed class FakeRunner : IAthenaQueryRunner
{
    // The functions the entities, masks and operators of the tests bring along.
    private static readonly HashSet<string> s_testFunctions = ["upper", "round", "date_trunc", "soundex", "current_user", "now", "rand", "current_date", "my_udf"];

    public List<string> Statements { get; } = [];

    public string? Sql => Statements.LastOrDefault();

    public AthenaResultSet ResultSet { get; init; } = new([], []);

    /// <summary>Overrides <see cref="ResultSet"/> per statement.</summary>
    public Func<string, AthenaResultSet>? Handler { get; init; }

    public AthenaStatement? LastStatement { get; private set; }

    /// <summary>The execution parameters of the last statement.</summary>
    public IReadOnlyList<string> Parameters { get; private set; } = [];

    public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
    {
        var sql = statement.Sql;

        lock (Statements)
        {
            Statements.Add(sql);
            Parameters = statement.Parameters;
            LastStatement = statement;
        }

        // SEC-11: the list of built-in functions has to cover whatever the library writes into a statement.
        if (AthenaSqlSources.Read(sql.StartsWith("EXPLAIN ", StringComparison.Ordinal) ? sql[8..] : sql).Functions.FirstOrDefault(f => !AthenaSqlSources.BuiltInFunctions.Contains(f) && !s_testFunctions.Contains(f)) is { } unknown)
        {
            throw new InvalidOperationException(
                $"The statement calls `{unknown}`, which is neither in AthenaSqlSources.BuiltInFunctions nor a function of the tests: {sql}");
        }

        return Task.FromResult(Handler?.Invoke(sql) ?? ResultSet);
    }
}

internal static class TestGateway
{
    // The batch of a relation is dispatched once it has stopped growing for this long. The tests build a schema each and run
    // side by side: sibling resolvers can arrive far apart on a busy machine, and a batch split in two fails a test.
    private static readonly TimeSpan s_relationBatchWindow = TimeSpan.FromMilliseconds(500);

    /// <summary>Builds the executor and shows the schema errors when that fails.</summary>
    public static async Task<IRequestExecutor> BuildAsync(IRequestExecutorBuilder builder)
    {
        builder.Services.PostConfigure<AthenaOptions>(o =>
        {
            if (o.RelationBatchWindow == new AthenaOptions().RelationBatchWindow)
            {
                o.RelationBatchWindow = s_relationBatchWindow;
            }
        });

        try
        {
            return await builder.BuildRequestExecutorAsync();
        }
        catch (SchemaException ex)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, ex.Errors.Select(e => e.Message)), ex);
        }
    }

    public static async Task<IRequestExecutor> CreateExecutorAsync<TQuery>(
        IAthenaQueryRunner runner,
        Action<AthenaOptions>? configure = null,
        Action<IRequestExecutorBuilder>? configureSchema = null)
        where TQuery : class
    {
        var builder = new ServiceCollection()
            .AddSingleton(runner)
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<TQuery>()
            .AddFiltering()
            .AddSorting();

        configureSchema?.Invoke(builder);

        return await BuildAsync(builder);
    }

    /// <summary>Executes <paramref name="query"/> and returns the response as JSON.</summary>
    public static async Task<string> ExecuteAsync<TQuery>(
        string query,
        FakeRunner runner,
        Action<AthenaOptions>? configure = null)
        where TQuery : class
    {
        var executor = await CreateExecutorAsync<TQuery>(runner, configure);
        return (await executor.ExecuteAsync(query)).ToJson();
    }
}

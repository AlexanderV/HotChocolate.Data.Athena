namespace HotChocolate.Data.Athena;

/// <summary>What <see cref="IAthenaHistory.ListAsync"/> lists.</summary>
public sealed record AthenaHistoryQuery
{
    /// <summary>The workgroup to list instead of <see cref="AthenaOptions.WorkGroup"/>.</summary>
    public string? WorkGroup { get; init; }

    /// <summary>The entries of a page, 1 to 50; Athena describes at most that many queries in one call.</summary>
    public int MaxResults { get; init; } = 50;

    /// <summary><see cref="AthenaHistoryPage.NextToken"/> of the page before, or <c>null</c> for the newest queries.</summary>
    public string? PageToken { get; init; }

    /// <summary>
    /// Adds the SQL text of each query to its entry. Off by default: the text names tables and columns, holds the
    /// values of the filters, and the workgroup holds the queries of every user of it.
    /// </summary>
    public bool IncludeStatements { get; init; }
}

/// <summary>A query of a workgroup, as Athena remembers it.</summary>
/// <param name="State">Where the query is, how much it scanned and, when it did not succeed, why.</param>
/// <param name="Submitted">When Athena received the query.</param>
/// <param name="Completed">When the query ended; <c>null</c> while it runs.</param>
/// <param name="WorkGroup">The workgroup the query ran in.</param>
/// <param name="Statement">The SQL text, only with <see cref="AthenaHistoryQuery.IncludeStatements"/>.</param>
public sealed record AthenaHistoryEntry(
    AthenaJobState State,
    DateTimeOffset? Submitted,
    DateTimeOffset? Completed,
    string? WorkGroup,
    string? Statement)
{
    /// <summary>The id of the query in Athena.</summary>
    public string QueryExecutionId => State.QueryExecutionId;
}

/// <summary>A page of <see cref="AthenaHistoryEntry"/>, the newest query first.</summary>
/// <param name="Entries">The queries of the page.</param>
/// <param name="NextToken">The token of the next page, <c>null</c> after the last one.</param>
/// <param name="Unavailable">The ids of the queries Athena listed but could not describe.</param>
public sealed record AthenaHistoryPage(
    IReadOnlyList<AthenaHistoryEntry> Entries,
    string? NextToken,
    IReadOnlyList<string> Unavailable);

/// <summary>Where the time of a query went.</summary>
public sealed record AthenaRuntimeTimeline(
    TimeSpan? QueueTime,
    TimeSpan? PlanningTime,
    TimeSpan? EngineExecutionTime,
    TimeSpan? ServicePreProcessingTime,
    TimeSpan? ServiceProcessingTime,
    TimeSpan? TotalExecutionTime);

/// <summary>The rows and bytes a query read and wrote.</summary>
public sealed record AthenaRuntimeRows(long? InputRows, long? InputBytes, long? OutputRows, long? OutputBytes);

/// <summary>A node of the plan of a stage: an operator and what it reads from.</summary>
public sealed record AthenaPlanNode(
    string? Name,
    string? Identifier,
    IReadOnlyList<AthenaPlanNode> Children,
    IReadOnlyList<string> RemoteSources);

/// <summary>One stage of a query and the stages it reads from.</summary>
public sealed record AthenaStage(
    long? StageId,
    string? State,
    long? InputRows,
    long? InputBytes,
    long? OutputRows,
    long? OutputBytes,
    TimeSpan? ExecutionTime,
    AthenaPlanNode? Plan,
    IReadOnlyList<AthenaStage> SubStages);

/// <summary>What Athena measured while it ran a query, stage by stage.</summary>
public sealed record AthenaRuntimeStatistics(
    AthenaRuntimeTimeline? Timeline,
    AthenaRuntimeRows? Rows,
    AthenaStage? OutputStage);

/// <summary>
/// The queries of a workgroup and how they ran. For the people who run the gateway, not for its clients: the
/// history shows every user of the workgroup and, with the SQL text, what they asked. A host that exposes it
/// decides itself who may see it.
/// </summary>
public interface IAthenaHistory
{
    /// <summary>
    /// Lists the recent queries of the workgroup, the newest first, with their state and statistics.
    /// It takes the rights <c>athena:ListQueryExecutions</c> and <c>athena:BatchGetQueryExecution</c>.
    /// </summary>
    Task<AthenaHistoryPage> ListAsync(AthenaHistoryQuery? query = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the statistics of the stages of a finished query (<c>athena:GetQueryRuntimeStatistics</c>).
    /// </summary>
    /// <exception cref="GraphQLException">
    /// <see cref="AthenaErrorCodes.RuntimeStatisticsUnavailable"/>: Athena has none for this query.
    /// </exception>
    Task<AthenaRuntimeStatistics> GetRuntimeStatisticsAsync(string queryExecutionId, CancellationToken cancellationToken = default);
}

/// <summary>
/// What a runner needs to answer <see cref="IAthenaHistory"/>; <see cref="AthenaQueryRunner"/> implements it.
/// </summary>
public interface IAthenaHistoryRunner
{
    /// <summary>Lists the queries of a workgroup; <paramref name="principal"/> picks the client, see <see cref="AthenaStatement.Principal"/>.</summary>
    Task<AthenaHistoryPage> ListAsync(AthenaHistoryQuery query, string? principal, CancellationToken cancellationToken = default);

    /// <summary>Reads the statistics of the stages of a query.</summary>
    Task<AthenaRuntimeStatistics> GetRuntimeStatisticsAsync(string queryExecutionId, string? principal, CancellationToken cancellationToken = default);
}

internal sealed class AthenaHistory(IAthenaQueryRunner runner, AthenaRequestScope? scope = null) : IAthenaHistory
{
    public Task<AthenaHistoryPage> ListAsync(AthenaHistoryQuery? query = null, CancellationToken cancellationToken = default)
        => History.ListAsync(query ?? new AthenaHistoryQuery(), scope?.Principal, cancellationToken);

    public Task<AthenaRuntimeStatistics> GetRuntimeStatisticsAsync(string queryExecutionId, CancellationToken cancellationToken = default)
        => History.GetRuntimeStatisticsAsync(queryExecutionId, scope?.Principal, cancellationToken);

    private IAthenaHistoryRunner History
        => runner as IAthenaHistoryRunner
            ?? throw new NotSupportedException($"{runner.GetType().Name} cannot read the history: it does not implement {nameof(IAthenaHistoryRunner)}.");
}

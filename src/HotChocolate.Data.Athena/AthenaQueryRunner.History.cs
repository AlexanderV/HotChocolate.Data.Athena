using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Logging;

namespace HotChocolate.Data.Athena;

public sealed partial class AthenaQueryRunner : IAthenaHistoryRunner
{
    private const int HistoryMaxResults = 50;

    /// <inheritdoc />
    public async Task<AthenaHistoryPage> ListAsync(AthenaHistoryQuery query, string? principal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.MaxResults is < 1 or > HistoryMaxResults)
        {
            throw new ArgumentOutOfRangeException(nameof(query), $"A page lists 1 to {HistoryMaxResults} queries.");
        }

        using var lease = Rent(principal);

        try
        {
            var list = await InvokeAsync(
                AthenaApiCall.Other,
                () => lease.Client.ListQueryExecutionsAsync(
                    new ListQueryExecutionsRequest
                    {
                        WorkGroup = query.WorkGroup ?? _options.WorkGroup,
                        MaxResults = query.MaxResults,
                        NextToken = query.PageToken
                    },
                    cancellationToken),
                cancellationToken);

            var ids = list.QueryExecutionIds ?? [];
            var next = string.IsNullOrEmpty(list.NextToken) ? null : list.NextToken;

            if (ids.Count == 0)
            {
                return new AthenaHistoryPage([], next, []);
            }

            var batch = await InvokeAsync(
                AthenaApiCall.Status,
                () => lease.Client.BatchGetQueryExecutionAsync(new BatchGetQueryExecutionRequest { QueryExecutionIds = ids }, cancellationToken),
                cancellationToken);

            // Athena lists the newest first; a batch answers in no order of its own.
            var described = (batch.QueryExecutions ?? []).ToDictionary(e => e.QueryExecutionId, StringComparer.Ordinal);
            var entries = ids
                .Where(described.ContainsKey)
                .Select(id => CreateHistoryEntry(described[id], query.IncludeStatements))
                .ToList();

            return new AthenaHistoryPage(
                entries,
                next,
                [.. ids.Where(id => !described.ContainsKey(id))]);
        }
        catch (AmazonAthenaException ex)
        {
            throw RequestFailed(ex);
        }
    }

    /// <inheritdoc />
    public async Task<AthenaRuntimeStatistics> GetRuntimeStatisticsAsync(string queryExecutionId, string? principal, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(queryExecutionId);

        using var lease = Rent(principal);

        try
        {
            var response = await InvokeAsync(
                AthenaApiCall.Other,
                () => lease.Client.GetQueryRuntimeStatisticsAsync(
                    new GetQueryRuntimeStatisticsRequest { QueryExecutionId = queryExecutionId },
                    cancellationToken),
                cancellationToken);

            return CreateRuntimeStatistics(response.QueryRuntimeStatistics);
        }
        catch (InvalidRequestException ex)
        {
            // The query has not finished, has no stages, or is too old.
            _logger.LogInformation("Athena has no runtime statistics for query {QueryExecutionId}: {Reason}", queryExecutionId, ex.Message);

            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage("Athena has no runtime statistics for this query: it has not finished, has no stages or is too old.")
                .SetCode(AthenaErrorCodes.RuntimeStatisticsUnavailable)
                .SetExtension("queryExecutionId", queryExecutionId)
                .Build());
        }
        catch (AmazonAthenaException ex)
        {
            throw RequestFailed(ex);
        }
    }

    private AthenaHistoryEntry CreateHistoryEntry(QueryExecution execution, bool includeStatement)
        => new(
            CreateState(execution, execution.QueryExecutionId),
            ToOffset(execution.Status?.SubmissionDateTime),
            ToOffset(execution.Status?.CompletionDateTime),
            execution.WorkGroup,
            includeStatement ? execution.Query : null);

    // The SDK gives UTC times without a kind.
    private static DateTimeOffset? ToOffset(DateTime? time)
        => time is { } value
            ? new DateTimeOffset(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value)
            : null;

    private static AthenaRuntimeStatistics CreateRuntimeStatistics(QueryRuntimeStatistics? statistics)
        => new(
            statistics?.Timeline is { } timeline
                ? new AthenaRuntimeTimeline(
                    RuntimeMillis(timeline.QueryQueueTimeInMillis),
                    RuntimeMillis(timeline.QueryPlanningTimeInMillis),
                    RuntimeMillis(timeline.EngineExecutionTimeInMillis),
                    RuntimeMillis(timeline.ServicePreProcessingTimeInMillis),
                    RuntimeMillis(timeline.ServiceProcessingTimeInMillis),
                    RuntimeMillis(timeline.TotalExecutionTimeInMillis))
                : null,
            statistics?.Rows is { } rows
                ? new AthenaRuntimeRows(rows.InputRows, rows.InputBytes, rows.OutputRows, rows.OutputBytes)
                : null,
            statistics?.OutputStage is { } stage ? CreateStage(stage) : null);

    private static AthenaStage CreateStage(QueryStage stage)
        => new(
            stage.StageId,
            stage.State,
            stage.InputRows,
            stage.InputBytes,
            stage.OutputRows,
            stage.OutputBytes,
            RuntimeMillis(stage.ExecutionTime),
            stage.QueryStagePlan is { } plan ? CreatePlan(plan) : null,
            [.. (stage.SubStages ?? []).Select(CreateStage)]);

    private static AthenaPlanNode CreatePlan(QueryStagePlanNode node)
        => new(
            node.Name,
            node.Identifier,
            [.. (node.Children ?? []).Select(CreatePlan)],
            [.. node.RemoteSources ?? []]);

    private static TimeSpan? RuntimeMillis(long? milliseconds)
        => milliseconds is { } value ? TimeSpan.FromMilliseconds(value) : null;
}

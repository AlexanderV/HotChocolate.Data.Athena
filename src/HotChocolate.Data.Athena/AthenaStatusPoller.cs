using Amazon.Athena;
using Amazon.Athena.Model;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Collects the status polls of the queries that wait at the same time and asks Athena for all of them with one
/// <c>BatchGetQueryExecution</c> call (up to <see cref="MaxBatch"/> queries) instead of one
/// <c>GetQueryExecution</c> call each. Queries of different clients are never mixed: a client is a principal
/// with the rights of its own.
/// </summary>
internal sealed class AthenaStatusPoller(
    TimeSpan window,
    Func<IAmazonAthena, List<string>, Task<BatchGetQueryExecutionResponse>> batchGet)
{
    /// <summary>The most queries Athena accepts in one call.</summary>
    public const int MaxBatch = 50;

    private readonly object _sync = new();
    private readonly Dictionary<IAmazonAthena, List<Poll>> _pending = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Returns the state of the query, or <c>null</c> when Athena could not say this time
    /// (<c>UnprocessedQueryExecutionIds</c> with a failure of its own): the caller asks again.
    /// </summary>
    /// <exception cref="AmazonAthenaException">Athena refused to read the query, for example it does not exist.</exception>
    public async Task<QueryExecution?> GetAsync(IAmazonAthena client, string queryExecutionId, CancellationToken cancellationToken)
    {
        var poll = new Poll(queryExecutionId, cancellationToken);
        var start = false;

        lock (_sync)
        {
            if (!_pending.TryGetValue(client, out var polls))
            {
                polls = [];
                _pending.Add(client, polls);
                start = true;
            }

            polls.Add(poll);
        }

        if (start)
        {
            // The first poll opens the window; the others that come within it ride along.
            _ = Task.Run(() => FlushAsync(client));
        }

        return await poll.Source.Task.WaitAsync(cancellationToken);
    }

    private async Task FlushAsync(IAmazonAthena client)
    {
        try
        {
            if (window > TimeSpan.Zero)
            {
                await Task.Delay(window);
            }

            bool more;

            do
            {
                more = Take(client, out var batch);

                if (batch.Count > 0)
                {
                    await SendAsync(client, batch);
                }
            }
            while (more);
        }
        catch (Exception ex)
        {
            // Nothing may stay waiting for an answer that will not come.
            Fail(client, ex);
        }
    }

    // Takes the next batch; false when the polls of the client are used up (the entry is removed then).
    private bool Take(IAmazonAthena client, out List<Poll> batch)
    {
        lock (_sync)
        {
            var polls = _pending[client];
            var count = 0;
            batch = [];

            while (polls.Count > 0 && count < MaxBatch)
            {
                var poll = polls[0];
                polls.RemoveAt(0);

                // The caller has gone: it needs no answer, and the id need not be asked for.
                if (poll.CancellationToken.IsCancellationRequested)
                {
                    poll.Source.TrySetCanceled(poll.CancellationToken);
                    continue;
                }

                batch.Add(poll);
                count = batch.Select(p => p.QueryExecutionId).Distinct(StringComparer.Ordinal).Count();
            }

            if (polls.Count == 0)
            {
                _pending.Remove(client);
                return false;
            }

            return true;
        }
    }

    private async Task SendAsync(IAmazonAthena client, List<Poll> batch)
    {
        var ids = batch.Select(p => p.QueryExecutionId).Distinct(StringComparer.Ordinal).ToList();

        try
        {
            var response = await batchGet(client, ids);
            var found = (response.QueryExecutions ?? []).ToDictionary(e => e.QueryExecutionId, StringComparer.Ordinal);
            var unprocessed = (response.UnprocessedQueryExecutionIds ?? []).ToDictionary(u => u.QueryExecutionId, StringComparer.Ordinal);

            foreach (var poll in batch)
            {
                if (found.TryGetValue(poll.QueryExecutionId, out var execution))
                {
                    poll.Source.TrySetResult(execution);
                }
                else if (unprocessed.TryGetValue(poll.QueryExecutionId, out var failure) && !IsTemporary(failure))
                {
                    poll.Source.TrySetException(new AmazonAthenaException(
                        failure.ErrorMessage ?? $"Athena could not read the query {poll.QueryExecutionId}.")
                    {
                        ErrorCode = failure.ErrorCode
                    });
                }
                else
                {
                    // A failure on the side of Athena, or no word about the query: the poll that follows asks again.
                    poll.Source.TrySetResult(null);
                }
            }
        }
        catch (Exception ex)
        {
            foreach (var poll in batch)
            {
                poll.Source.TrySetException(ex);
            }
        }
    }

    private static bool IsTemporary(UnprocessedQueryExecutionId failure)
        => failure.ErrorCode is null or "INTERNAL_FAILURE" or "InternalFailure" or "ThrottlingException" or "TooManyRequestsException";

    private void Fail(IAmazonAthena client, Exception exception)
    {
        List<Poll> left;

        lock (_sync)
        {
            if (!_pending.Remove(client, out left!))
            {
                return;
            }
        }

        foreach (var poll in left)
        {
            poll.Source.TrySetException(exception);
        }
    }

    private sealed class Poll(string queryExecutionId, CancellationToken cancellationToken)
    {
        public string QueryExecutionId { get; } = queryExecutionId;

        public CancellationToken CancellationToken { get; } = cancellationToken;

        public TaskCompletionSource<QueryExecution?> Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Data.Athena.Antlr;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Drives the asynchronous life cycle of an Athena query: start, poll, read the result pages.
/// </summary>
public sealed class AthenaQueryRunner : IAthenaQueryRunner, IAthenaStoredResultRunner, IDisposable, IAsyncDisposable
{
    private readonly AthenaClientPool _clients;
    private readonly AthenaOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _concurrency;
    private readonly ConcurrentDictionary<string, IAmazonAthena> _running = new();
    private int _waiting;

    public AthenaQueryRunner(
        IAmazonAthena athenaClient,
        IOptions<AthenaOptions> options,
        ILogger<AthenaQueryRunner>? logger = null,
        IAthenaClientFactory? clientFactory = null)
    {
        _options = options.Value;
        _clients = new AthenaClientPool(athenaClient, clientFactory, _options);
        _logger = logger ?? NullLogger<AthenaQueryRunner>.Instance;
        _concurrency = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentQueries));
    }

    public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        => ExecuteAsync(statement, readRows: true, cancellationToken);

    /// <inheritdoc />
    public async Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        => (await ExecuteAsync(statement, readRows: false, cancellationToken)).Statistics!;

    /// <inheritdoc />
    public async Task<AthenaResultPage> ReadAsync(
        string queryExecutionId,
        string? pageToken,
        int maxRows,
        string? principal = null,
        CancellationToken cancellationToken = default)
    {
        if (maxRows is < 1 or > AthenaResultPage.MaxRows)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRows), $"A call reads 1 to {AthenaResultPage.MaxRows} rows.");
        }

        // Whether this principal may read the result of that query is for IAM to decide.
        using var lease = Rent(principal);
        var client = lease.Client;

        var request = new GetQueryResultsRequest
        {
            QueryExecutionId = queryExecutionId,
            NextToken = pageToken,
            // The first page begins with the header row.
            MaxResults = maxRows + (pageToken is null ? 1 : 0)
        };

        GetQueryResultsResponse response;

        try
        {
            response = await InvokeAsync(
                () => client.GetQueryResultsAsync(request, cancellationToken),
                cancellationToken);
        }
        catch (InvalidRequestException ex)
        {
            // The query is unknown, its result was deleted, or the token is not accepted any more.
            _logger.LogWarning("The result of Athena query {QueryExecutionId} cannot be read: {Reason}", queryExecutionId, ex.Message);

            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage("The result this cursor points to is no longer available. Request the first page again.")
                .SetCode(AthenaErrorCodes.InvalidCursor)
                .Build());
        }

        var rows = (response.ResultSet?.Rows ?? [])
            .Select(row => (IReadOnlyList<string?>)(row.Data ?? []).Select(d => d.VarCharValue).ToArray())
            .ToList();

        if (pageToken is null && rows.Count > 0)
        {
            rows.RemoveAt(0);
        }

        // Reading a stored result scans nothing.
        if (_options.MaxResultBytes is { } maxBytes && rows.Sum(Size) > maxBytes)
        {
            throw ResultTooLarge(queryExecutionId, 0, maxBytes);
        }

        return new AthenaResultPage(
            new AthenaResultSet((response.ResultSet?.ResultSetMetadata?.ColumnInfo ?? []).Select(c => c.Name).ToArray(), rows),
            string.IsNullOrEmpty(response.NextToken) ? null : response.NextToken);
    }

    private async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, bool readRows, CancellationToken cancellationToken)
    {
        // Athena would reject the statement after it has waited in the queue.
        if (System.Text.Encoding.UTF8.GetByteCount(statement.Sql) is var length && length > _options.MaxQueryLength)
        {
            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage($"The query is {length} bytes long, Athena accepts {_options.MaxQueryLength}.")
                .SetCode(AthenaErrorCodes.QueryTooLarge)
                .Build());
        }

        using var activity = AthenaDiagnostics.ActivitySource.StartActivity("athena.query", ActivityKind.Client);
        activity?.SetTag("db.system", "athena");

        if (activity is not null)
        {
            activity.SetTag("db.statement", Describe(statement));
        }

        var started = Stopwatch.GetTimestamp();

        // One deadline for everything that follows: the queue, throttled calls, restarts and the result pages.
        var totalTimeout = statement.Timeout ?? _options.TotalTimeout;

        if (totalTimeout == Timeout.InfiniteTimeSpan)
        {
            totalTimeout = null;
        }

        using var deadline = totalTimeout is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var caller = cancellationToken;

        if (deadline is not null)
        {
            deadline.CancelAfter(totalTimeout!.Value);
            cancellationToken = deadline.Token;
        }

        try
        {
            await EnterQueueAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (IsDeadline(deadline, caller))
        {
            activity?.SetStatus(ActivityStatusCode.Error, "timeout");
            AthenaDiagnostics.Queries.Add(1, new KeyValuePair<string, object?>("outcome", "failed"));
            throw TotalTimeout(totalTimeout!.Value);
        }

        try
        {
            using var lease = Rent(statement.Principal);
            var result = await ExecuteWithRestartsAsync(lease.Client, statement, readRows, cancellationToken);

            if (result.Statistics is { } statistics)
            {
                activity?.SetTag("athena.query_execution_id", statistics.QueryExecutionId);
                activity?.SetTag("athena.data_scanned_bytes", statistics.DataScannedInBytes);
                activity?.SetTag("athena.reused_previous_result", statistics.ReusedPreviousResult);
                AthenaDiagnostics.DataScanned.Add(statistics.DataScannedInBytes);
            }

            AthenaDiagnostics.Queries.Add(1, new KeyValuePair<string, object?>("outcome", "succeeded"));
            return result;
        }
        catch (OperationCanceledException) when (IsDeadline(deadline, caller))
        {
            // The running query was stopped where the cancellation was observed.
            activity?.SetStatus(ActivityStatusCode.Error, "timeout");
            AthenaDiagnostics.Queries.Add(1, new KeyValuePair<string, object?>("outcome", "failed"));
            throw TotalTimeout(totalTimeout!.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            AthenaDiagnostics.Queries.Add(1, new KeyValuePair<string, object?>("outcome", "failed"));

            if (ex is AmazonAthenaException rejected)
            {
                throw RequestFailed(rejected);
            }

            throw;
        }
        finally
        {
            AthenaDiagnostics.Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            _concurrency.Release();
        }
    }

    // The deadline has passed and the caller has not cancelled on its own.
    private static bool IsDeadline(CancellationTokenSource? deadline, CancellationToken caller)
        => deadline is { IsCancellationRequested: true } && !caller.IsCancellationRequested;

    private GraphQLException TotalTimeout(TimeSpan timeout)
    {
        _logger.LogWarning("An Athena statement did not complete within {Timeout} altogether", timeout);

        return new GraphQLException(ErrorBuilder.New()
            .SetMessage($"The Athena query did not complete within {timeout}, waiting and retries included.")
            .SetCode(AthenaErrorCodes.QueryTimeout)
            .Build());
    }

    /// <summary>
    /// Stops the queries that are still running, like <see cref="DisposeAsync"/>: a container that is disposed
    /// synchronously must not leave paid queries behind either. Waits for the stop calls for a few seconds at most.
    /// </summary>
    public void Dispose()
    {
        try
        {
            // The stop calls do not capture a context, so waiting for them here cannot deadlock.
            Task.Run(() => Task.WhenAll(_running.Select(q => StopAsync(q.Value, q.Key)))).Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // Best effort, like every stop.
        }

        _clients.Dispose();
        _concurrency.Dispose();
    }

    /// <summary>
    /// Stops the queries that are still running, so that a shutdown does not leave paid queries behind.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(_running.Select(q => StopAsync(q.Value, q.Key)));
        _clients.Dispose();
        _concurrency.Dispose();
    }

    // Waits for a free slot, but neither in an unbounded queue nor forever.
    private async Task EnterQueueAsync(CancellationToken cancellationToken)
    {
        // Taking the place and checking the limit is one step: callers of a burst cannot all see a free place.
        var position = Interlocked.Increment(ref _waiting);

        if (_options.MaxQueuedQueries is { } maxQueued && _concurrency.CurrentCount == 0 && position > maxQueued)
        {
            Interlocked.Decrement(ref _waiting);
            throw Busy($"{maxQueued} queries are already waiting.");
        }

        AthenaDiagnostics.Waiting.Add(1);

        try
        {
            if (!await _concurrency.WaitAsync(_options.QueueTimeout ?? Timeout.InfiniteTimeSpan, cancellationToken))
            {
                throw Busy($"No query slot became free within {_options.QueueTimeout}.");
            }
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
            AthenaDiagnostics.Waiting.Add(-1);
        }
    }

    private static GraphQLException Busy(string reason)
        => new(ErrorBuilder.New()
            .SetMessage($"The gateway is busy, try again later. {reason}")
            .SetCode(AthenaErrorCodes.Busy)
            .Build());

    // The client of the principal the statement runs for, or the client of the gateway.
    private AthenaClientPool.Lease Rent(string? principal)
    {
        try
        {
            return _clients.Rent(principal);
        }
        catch (Exception ex) when (ex is not GraphQLException)
        {
            // The reason names roles and accounts.
            _logger.LogError(ex, "No Athena client could be created for the principal of a request");

            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage(Describe("Athena cannot be reached for this request", ex.Message))
                .SetCode(AthenaErrorCodes.RequestFailed)
                .SetException(new AthenaQueryException(ex.Message, ex))
                .Build());
        }
    }

    private async Task<AthenaResultSet> ExecuteWithRestartsAsync(
        IAmazonAthena client,
        AthenaStatement statement,
        bool readRows,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await ExecuteOnceAsync(client, statement, readRows, cancellationToken);
            }
            catch (RetryableQueryException ex) when (attempt < (statement.MaxRetries ?? _options.MaxRetries))
            {
                _logger.LogWarning(
                    "Athena query {QueryExecutionId} failed with a retryable error, restarting: {Reason}",
                    ex.QueryExecutionId,
                    ex.Message);

                await Task.Delay(GetRetryDelay(attempt), cancellationToken);
            }
            catch (RetryableQueryException ex)
            {
                throw QueryFailed(ex.QueryExecutionId, ex.Status);
            }
        }
    }

    // Filter values may be personal data: logs and traces get the shape of the statement only.
    private string Describe(AthenaStatement statement)
        => _options.IncludeValuesInDiagnostics ? statement.Sql : PrestoSqlAntlrProcessor.Redact(statement.Sql);

    private async Task<AthenaResultSet> ExecuteOnceAsync(
        IAmazonAthena client,
        AthenaStatement statement,
        bool readRows,
        CancellationToken cancellationToken)
    {
        // The token makes retries of the start call idempotent.
        var request = CreateRequest(statement, Guid.NewGuid().ToString("N"));

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Starting Athena query: {Sql}", Describe(statement));
        }

        var startResponse = await InvokeAsync(
            () => client.StartQueryExecutionAsync(request, cancellationToken),
            cancellationToken);
        var queryExecutionId = startResponse.QueryExecutionId;

        QueryExecution execution;
        _running.TryAdd(queryExecutionId, client);

        try
        {
            execution = await WaitForCompletionAsync(
                client,
                queryExecutionId,
                statement.QueryTimeout ?? _options.QueryTimeout,
                statement.MaxScannedBytes ?? _options.MaxScannedBytesPerQuery,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The client is gone, do not let the query burn money.
            await StopAsync(client, queryExecutionId);
            throw;
        }
        finally
        {
            _running.TryRemove(queryExecutionId, out _);
        }

        var statistics = CreateStatistics(execution, queryExecutionId);

        _logger.LogInformation(
            "Athena query {QueryExecutionId} scanned {DataScannedInBytes} bytes in {TotalMilliseconds} ms (reused: {Reused})",
            statistics.QueryExecutionId,
            statistics.DataScannedInBytes,
            (long)statistics.TotalExecutionTime.TotalMilliseconds,
            statistics.ReusedPreviousResult);

        // The rows of a stored result are read later, page by page.
        return readRows
            ? await ReadResultsAsync(client, statistics, execution.StatementType, statement.MaxResultBytes ?? _options.MaxResultBytes, cancellationToken)
            : new AthenaResultSet([], [], statistics);
    }

    private StartQueryExecutionRequest CreateRequest(AthenaStatement statement, string clientRequestToken)
    {
        var request = new StartQueryExecutionRequest
        {
            QueryString = statement.Sql,
            ClientRequestToken = clientRequestToken
        };

        if (statement.Parameters.Count > 0)
        {
            request.ExecutionParameters = [.. statement.Parameters];
        }

        if (_options.Database is not null || _options.Catalog is not null)
        {
            request.QueryExecutionContext = new QueryExecutionContext
            {
                Database = _options.Database,
                Catalog = _options.Catalog
            };
        }

        if ((statement.WorkGroup ?? _options.WorkGroup) is { } workGroup)
        {
            request.WorkGroup = workGroup;
        }

        if (_options.OutputLocation is not null)
        {
            request.ResultConfiguration = new ResultConfiguration { OutputLocation = _options.OutputLocation };
        }

        // Athena finds the earlier result by the text of the query in the workgroup, not by who ran it.
        var reuse = statement.Principal is null || !_clients.HasFactory || _options.ResultReuseForPrincipals;

        if (reuse && (statement.ResultReuseMaxAge ?? _options.ResultReuseMaxAge) is { } maxAge && maxAge > TimeSpan.Zero)
        {
            request.ResultReuseConfiguration = new ResultReuseConfiguration
            {
                ResultReuseByAgeConfiguration = new ResultReuseByAgeConfiguration
                {
                    Enabled = true,
                    MaxAgeInMinutes = (int)maxAge.TotalMinutes
                }
            };
        }

        return request;
    }

    private async Task<QueryExecution> WaitForCompletionAsync(
        IAmazonAthena client,
        string queryExecutionId,
        TimeSpan queryTimeout,
        long? maxScannedBytes,
        CancellationToken cancellationToken)
    {
        var request = new GetQueryExecutionRequest { QueryExecutionId = queryExecutionId };
        var delay = _options.PollInterval;
        var deadline = DateTime.UtcNow + queryTimeout;

        while (true)
        {
            var response = await InvokeAsync(
                () => client.GetQueryExecutionAsync(request, cancellationToken),
                cancellationToken);
            var status = response.QueryExecution.Status;

            if (status.State == QueryExecutionState.SUCCEEDED)
            {
                return response.QueryExecution;
            }

            if (status.State == QueryExecutionState.FAILED || status.State == QueryExecutionState.CANCELLED)
            {
                if (status.AthenaError?.Retryable == true)
                {
                    throw new RetryableQueryException(queryExecutionId, status);
                }

                throw QueryFailed(queryExecutionId, status);
            }

            // The query is still running: stopping it now saves what it has not scanned yet.
            if (maxScannedBytes is { } budget && response.QueryExecution.Statistics?.DataScannedInBytes is { } scanned && scanned > budget)
            {
                await StopAsync(client, queryExecutionId);

                _logger.LogWarning(
                    "Athena query {QueryExecutionId} was stopped after scanning {DataScannedInBytes} bytes, its budget is {Budget} bytes",
                    queryExecutionId,
                    scanned,
                    budget);

                AthenaDiagnostics.DataScanned.Add(scanned);

                throw new GraphQLException(ErrorBuilder.New()
                    .SetMessage($"The Athena query was stopped: it has scanned {scanned} bytes, its budget is {budget} bytes.")
                    .SetCode(AthenaErrorCodes.ScanBudgetExceeded)
                    .SetExtension("queryExecutionId", queryExecutionId)
                    .SetExtension("dataScannedInBytes", scanned)
                    .Build());
            }

            if (DateTime.UtcNow + delay > deadline)
            {
                await StopAsync(client, queryExecutionId);

                _logger.LogWarning(
                    "Athena query {QueryExecutionId} was stopped after {Timeout}",
                    queryExecutionId,
                    queryTimeout);

                throw new GraphQLException(ErrorBuilder.New()
                    .SetMessage($"The Athena query did not finish within {queryTimeout}.")
                    .SetCode(AthenaErrorCodes.QueryTimeout)
                    .SetExtension("queryExecutionId", queryExecutionId)
                    .Build());
            }

            await Task.Delay(delay, cancellationToken);

            delay = TimeSpan.FromTicks(Math.Min((long)(delay.Ticks * 1.5), _options.MaxPollInterval.Ticks));
        }
    }

    private async Task<AthenaResultSet> ReadResultsAsync(
        IAmazonAthena client,
        AthenaQueryStatistics statistics,
        StatementType? statementType,
        long? maxBytes,
        CancellationToken cancellationToken)
    {
        var request = new GetQueryResultsRequest { QueryExecutionId = statistics.QueryExecutionId };
        var columns = new List<string>();
        var rows = new List<IReadOnlyList<string?>>();
        var isFirstPage = true;
        var bytes = 0L;

        do
        {
            var response = await InvokeAsync(
                () => client.GetQueryResultsAsync(request, cancellationToken),
                cancellationToken);
            var pageRows = response.ResultSet?.Rows ?? [];

            if (isFirstPage)
            {
                columns.AddRange((response.ResultSet?.ResultSetMetadata?.ColumnInfo ?? []).Select(c => c.Name));
            }

            foreach (var row in pageRows)
            {
                var values = (row.Data ?? []).Select(d => d.VarCharValue).ToArray();

                rows.Add(values);
                bytes += Size(values);
            }

            // The pages after this one are not read: they would only take more memory.
            if (bytes > maxBytes)
            {
                throw ResultTooLarge(statistics, maxBytes.Value);
            }

            // The first row of the first page of a query repeats the column names. Athena says whether the
            // statement was a query; without that information the row is recognized by its content.
            if (isFirstPage && rows.Count > 0 && (statementType == StatementType.DML || rows[0].SequenceEqual(columns)))
            {
                rows.RemoveAt(0);
            }

            isFirstPage = false;
            request.NextToken = response.NextToken;
        }
        while (!string.IsNullOrEmpty(request.NextToken));

        return new AthenaResultSet(columns, rows, statistics);
    }

    // What the values take in memory as .NET strings.
    private static long Size(IEnumerable<string?> values) => values.Sum(value => (long)(value?.Length ?? 0) * sizeof(char));

    private GraphQLException ResultTooLarge(AthenaQueryStatistics statistics, long maxBytes)
        => ResultTooLarge(statistics.QueryExecutionId, statistics.ReusedPreviousResult ? 0 : statistics.DataScannedInBytes, maxBytes);

    // The query has run: what it scanned is paid for, the caller counts it like that of a stopped query.
    private GraphQLException ResultTooLarge(string queryExecutionId, long scannedBytes, long maxBytes)
    {
        _logger.LogWarning(
            "The result of Athena query {QueryExecutionId} takes more than {MaxResultBytes} bytes and was not read to its end",
            queryExecutionId,
            maxBytes);

        return new GraphQLException(ErrorBuilder.New()
            .SetMessage(
                $"The result is larger than the {maxBytes} bytes the gateway reads into memory. "
                + "Select fewer fields or fewer rows.")
            .SetCode(AthenaErrorCodes.ResultTooLarge)
            .SetExtension("queryExecutionId", queryExecutionId)
            .SetExtension("dataScannedInBytes", scannedBytes)
            .SetExtension("maxResultBytes", maxBytes)
            .Build());
    }

    // Retries a single API call while Athena throttles it.
    private async Task<TResponse> InvokeAsync<TResponse>(Func<Task<TResponse>> call, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (AmazonAthenaException ex) when (IsThrottling(ex))
            {
                if (attempt >= _options.MaxRetries)
                {
                    throw new GraphQLException(ErrorBuilder.New()
                        .SetMessage("Athena is throttling requests, try again later.")
                        .SetCode(AthenaErrorCodes.Throttled)
                        .Build());
                }

                await Task.Delay(GetRetryDelay(attempt), cancellationToken);
            }
        }
    }

    private static bool IsThrottling(AmazonAthenaException exception)
        => exception is TooManyRequestsException
            || exception.ErrorCode is "ThrottlingException" or "TooManyRequestsException";

    private TimeSpan GetRetryDelay(int attempt)
        => TimeSpan.FromTicks(_options.RetryDelay.Ticks * (1L << Math.Min(attempt, 10)));

    // What Athena says about a failure names S3 paths, tables and principals: the client gets a general
    // message, a code and the id, the text goes to the log and to the exception of the error.
    private GraphQLException QueryFailed(string queryExecutionId, QueryExecutionStatus status)
    {
        var reason = status.StateChangeReason;
        var error = status.AthenaError;
        var cancelled = status.State == QueryExecutionState.CANCELLED;

        _logger.LogWarning(
            "Athena query {QueryExecutionId} {Outcome}: {Reason} (category {ErrorCategory}, type {ErrorType})",
            queryExecutionId,
            cancelled ? "was cancelled" : "failed",
            reason,
            error?.ErrorCategory,
            error?.ErrorType);

        // Category 1 is an error of the service, 2 of the query or its data, 3 anything else.
        var (code, message) = cancelled ? (AthenaErrorCodes.QueryCancelled, "The Athena query was cancelled")
            : error?.ErrorCategory == 1 ? (AthenaErrorCodes.ServiceError, "Athena could not run the query, try again later")
            : (AthenaErrorCodes.QueryFailed, "The Athena query failed");

        var builder = ErrorBuilder.New()
            .SetMessage(Describe(message, reason))
            .SetCode(code)
            .SetExtension("queryExecutionId", queryExecutionId)
            .SetException(new AthenaQueryException(reason ?? message)
            {
                QueryExecutionId = queryExecutionId,
                ErrorCategory = error?.ErrorCategory,
                ErrorType = error?.ErrorType,
                Retryable = error?.Retryable
            });

        if (error?.ErrorCategory is { } category)
        {
            builder.SetExtension("errorCategory", category switch { 1 => "SYSTEM", 2 => "USER", _ => "OTHER" });
        }

        if (error?.ErrorType is { } type)
        {
            builder.SetExtension("errorType", type);
        }

        if (error?.Retryable is { } retryable)
        {
            builder.SetExtension("retryable", retryable);
        }

        return new GraphQLException(builder.Build());
    }

    // The API refused a call: no access, an unknown workgroup, a statement the engine does not accept.
    private GraphQLException RequestFailed(AmazonAthenaException exception)
    {
        _logger.LogError(exception, "Athena rejected a request ({ErrorCode})", exception.ErrorCode);

        var builder = ErrorBuilder.New()
            .SetMessage(Describe("Athena rejected the request", exception.Message))
            .SetCode(AthenaErrorCodes.RequestFailed)
            .SetException(new AthenaQueryException(exception.Message, exception) { AwsErrorCode = exception.ErrorCode });

        if (!string.IsNullOrEmpty(exception.ErrorCode))
        {
            builder.SetExtension("awsErrorCode", exception.ErrorCode);
        }

        return new GraphQLException(builder.Build());
    }

    private string Describe(string message, string? details)
        => _options.IncludeErrorDetails && !string.IsNullOrEmpty(details) ? $"{message}: {details}" : $"{message}.";

    private static AthenaQueryStatistics CreateStatistics(QueryExecution execution, string queryExecutionId)
    {
        var statistics = execution.Statistics;

        return new AthenaQueryStatistics(
            queryExecutionId,
            statistics?.DataScannedInBytes ?? 0,
            TimeSpan.FromMilliseconds(statistics?.EngineExecutionTimeInMillis ?? 0),
            TimeSpan.FromMilliseconds(statistics?.QueryQueueTimeInMillis ?? 0),
            TimeSpan.FromMilliseconds(statistics?.TotalExecutionTimeInMillis ?? 0),
            statistics?.ResultReuseInformation?.ReusedPreviousResult ?? false);
    }

    private static async Task StopAsync(IAmazonAthena client, string queryExecutionId)
    {
        try
        {
            await client.StopQueryExecutionAsync(
                new StopQueryExecutionRequest { QueryExecutionId = queryExecutionId },
                CancellationToken.None);
        }
        catch (AmazonAthenaException)
        {
            // Best effort, the query may already be finished.
        }
    }

    private sealed class RetryableQueryException(string queryExecutionId, QueryExecutionStatus status)
        : Exception(status.StateChangeReason)
    {
        public string QueryExecutionId { get; } = queryExecutionId;

        public QueryExecutionStatus Status { get; } = status;
    }
}

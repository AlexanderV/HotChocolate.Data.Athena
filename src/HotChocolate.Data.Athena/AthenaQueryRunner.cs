using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Amazon.Athena;
using Amazon.Athena.Model;
using Amazon.Runtime;
using Amazon.S3;
using GetObjectRequest = Amazon.S3.Model.GetObjectRequest;
using HotChocolate.Data.Athena.Antlr;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Text;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Drives the asynchronous life cycle of an Athena query: start, poll, read the result pages.
/// </summary>
public sealed partial class AthenaQueryRunner : IAthenaQueryRunner, IAthenaStoredResultRunner, IAthenaJobRunner, IDisposable, IAsyncDisposable
{
    private readonly AthenaClientPool _clients;
    private readonly AthenaOptions _options;
    private readonly ILogger _logger;
    private readonly AthenaQueryScheduler _scheduler;
    private readonly AthenaDiagnosticEvents _events;
    private readonly ILogger _slowQueryLog;
    private readonly TimeProvider _time;
    private readonly AthenaStatusPoller? _poller;
    private readonly AthenaApiRateLimiter?[] _limiters;
    private readonly AthenaCircuitBreaker? _breaker;
    private readonly IAthenaCallPolicy? _policy;
    private readonly AthenaMetricTags _metricTags;
    private readonly ConcurrentDictionary<string, IAmazonAthena> _running = new();
    private readonly Lazy<ClientPool<IAmazonS3>?> _files;
    private readonly bool _hasFileClientFactory;

    /// <param name="athenaClient">The client of the gateway.</param>
    /// <param name="options">The options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="clientFactory">The Athena clients of the principals.</param>
    /// <param name="s3Client">
    /// Gives the S3 client the results are read with (<see cref="AthenaResultReader.S3"/>); called when the first
    /// result is read from S3, so a host that does not read from S3 needs no S3 configuration.
    /// </param>
    /// <param name="s3ClientFactory">The S3 clients of the principals.</param>
    /// <param name="listeners">The listeners of the diagnostic events (HC-09).</param>
    /// <param name="timeProvider">The clock of the circuit breaker (PERF-05).</param>
    /// <param name="callPolicy">Runs the calls to the Athena API the way the application says; without it the gateway retries the throttled calls itself (PERF-15).</param>
    /// <param name="metricTags">The tags of the dimensions of the metrics; shared with the cache of the gateway so that both keep to one limit of values (OBS-05).</param>
    /// <param name="loggerFactory">Gives the logger of the slow queries its own category (<see cref="AthenaSlowQueryLog.Category"/>, OBS-08); without it the entries go to <paramref name="logger"/>.</param>
    public AthenaQueryRunner(
        IAmazonAthena athenaClient,
        IOptions<AthenaOptions> options,
        ILogger<AthenaQueryRunner>? logger = null,
        IAthenaClientFactory? clientFactory = null,
        Func<IAmazonS3>? s3Client = null,
        IAthenaS3ClientFactory? s3ClientFactory = null,
        IEnumerable<IAthenaDiagnosticEventListener>? listeners = null,
        TimeProvider? timeProvider = null,
        IAthenaCallPolicy? callPolicy = null,
        AthenaMetricTags? metricTags = null,
        ILoggerFactory? loggerFactory = null)
    {
        _options = options.Value;
        _policy = callPolicy;
        _metricTags = metricTags ?? new AthenaMetricTags(_options);
        _logger = logger ?? NullLogger<AthenaQueryRunner>.Instance;
        _clients = new AthenaClientPool(
            athenaClient,
            clientFactory is null ? null : new AthenaSdkRetryReporter(clientFactory, _options, callPolicy is not null, _logger),
            _options);
        _slowQueryLog = loggerFactory?.CreateLogger(AthenaSlowQueryLog.Category) ?? _logger;
        _time = timeProvider ?? TimeProvider.System;
        _events = new AthenaDiagnosticEvents(listeners, _logger);
        _scheduler = new AthenaQueryScheduler(_options);
        _breaker = _options.CircuitBreaker is { } breaker
            ? new AthenaCircuitBreaker(breaker, timeProvider, CircuitChanged)
            : null;
        _limiters =
        [
            _options.ApiRateLimits.Start is { } start ? new AthenaApiRateLimiter(start) : null,
            _options.ApiRateLimits.Status is { } status ? new AthenaApiRateLimiter(status) : null,
            _options.ApiRateLimits.Results is { } results ? new AthenaApiRateLimiter(results) : null,
            _options.ApiRateLimits.Other is { } other ? new AthenaApiRateLimiter(other) : null
        ];
        _hasFileClientFactory = s3ClientFactory is not null;
        _files = new Lazy<ClientPool<IAmazonS3>?>(
            () => s3Client is null ? null : new ClientPool<IAmazonS3>(s3Client(), s3ClientFactory is null ? null : s3ClientFactory.CreateClient, _options),
            LazyThreadSafetyMode.ExecutionAndPublication);

        if (_options.BatchStatusPolling)
        {
            // The call belongs to many queries: it is not cancelled with any one of them.
            _poller = new AthenaStatusPoller(
                _options.StatusPollBatchWindow,
                (client, ids) => InvokeAsync(
                    AthenaApiCall.Status,
                    ct => client.BatchGetQueryExecutionAsync(
                        new BatchGetQueryExecutionRequest { QueryExecutionIds = ids },
                        ct),
                    CancellationToken.None));
        }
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
                AthenaApiCall.Results,
                ct => client.GetQueryResultsAsync(request, ct),
                cancellationToken);
        }
        catch (InvalidRequestException ex)
        {
            // The query is unknown, its result was deleted, or the token is not accepted any more.
            _logger.LogWarning("The result of Athena query {QueryExecutionId} cannot be read: {Reason}", queryExecutionId, ex.Message);

            throw AthenaException.Create(ErrorBuilder.New()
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
        if (_options.MaxResultBytes is { } maxBytes && rows.Sum(AthenaResultSize.Of) > maxBytes)
        {
            throw ResultTooLarge(queryExecutionId, 0, maxBytes);
        }

        return new AthenaResultPage(
            new AthenaResultSet((response.ResultSet?.ResultSetMetadata?.ColumnInfo ?? []).Select(c => c.Name).ToArray(), rows)
            {
                ColumnInfo = CreateColumnInfo(response.ResultSet?.ResultSetMetadata)
            },
            string.IsNullOrEmpty(response.NextToken) ? null : response.NextToken);
    }

    // The attempts of one statement, which the end of the query tells the listeners about.
    private sealed class Run
    {
        public int Attempts { get; set; }

        public string? QueryExecutionId { get; set; }

        // The dimensions of the metrics of this statement (OBS-05).
        public TagList Tags { get; init; }
    }

    private async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, bool readRows, CancellationToken cancellationToken)
    {
        var run = new Run { Tags = _metricTags.For(statement) };
        var begun = _time.GetTimestamp();

        try
        {
            var result = await ExecuteAsync(statement, readRows, run, cancellationToken);
            var elapsed = _time.GetElapsedTime(begun);

            Complete(statement, run, elapsed, AthenaQueryOutcome.Succeeded, result.Statistics, null);
            WatchQuery(statement, run, elapsed, AthenaQueryOutcome.Succeeded, result, readRows, null, null);

            return result;
        }
        catch (Exception ex)
        {
            var code = (ex as GraphQLException)?.Errors[0].Code;
            var outcome = ex is OperationCanceledException ? AthenaQueryOutcome.Cancelled
                : code == AthenaErrorCodes.QueryTimeout ? AthenaQueryOutcome.TimedOut
                : AthenaQueryOutcome.Failed;

            var elapsed = _time.GetElapsedTime(begun);

            Complete(statement, run, elapsed, outcome, null, code);
            WatchQuery(statement, run, elapsed, outcome, null, rowsRead: false, code, ex);

            throw;
        }
    }

    private void Complete(
        AthenaStatement statement,
        Run run,
        TimeSpan elapsed,
        AthenaQueryOutcome outcome,
        AthenaQueryStatistics? statistics,
        string? errorCode)
        => _events.Raise(
            () => new AthenaQueryCompletedEvent(
                Describe(statement),
                statement.Principal,
                outcome,
                elapsed,
                run.Attempts,
                statistics?.QueryExecutionId ?? run.QueryExecutionId,
                statistics?.DataScannedInBytes ?? 0,
                statistics?.ReusedPreviousResult ?? false,
                errorCode),
            static (listener, e) => listener.QueryCompleted(e));

    private async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, bool readRows, Run run, CancellationToken cancellationToken)
    {
        EnsureLength(statement);

        using var activity = AthenaDiagnostics.ActivitySource.StartActivity("athena.query", ActivityKind.Client);
        activity?.SetTag("db.system", "athena");

        if (activity is not null)
        {
            activity.SetTag("db.statement", Describe(statement));
        }

        // A query that would only meet an Athena that is down does not take a place in the queue.
        AthenaCircuitBreaker.Permit permit;

        try
        {
            permit = _breaker?.Enter() ?? AthenaCircuitBreaker.None;
        }
        catch (GraphQLException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "circuit open");
            CountQuery(run.Tags, "rejected");
            throw;
        }

        try
        {
            return await ExecuteInCircuitAsync(statement, readRows, run, activity, permit, cancellationToken);
        }
        finally
        {
            // A query that told nothing about Athena (cancelled, over its deadline) gives its place back.
            permit.Released();
        }
    }

    private async Task<AthenaResultSet> ExecuteInCircuitAsync(
        AthenaStatement statement,
        bool readRows,
        Run run,
        Activity? activity,
        AthenaCircuitBreaker.Permit permit,
        CancellationToken cancellationToken)
    {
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

        AthenaQueryScheduler.Place place;
        var queued = Stopwatch.GetTimestamp();

        try
        {
            // Waits for a free place, but neither in an unbounded queue nor forever; the principals take turns.
            place = await _scheduler.EnterAsync(statement.Principal, statement.Priority, cancellationToken);
            RecordQueueTime(run.Tags, queued, entered: true);
        }
        catch (OperationCanceledException) when (IsDeadline(deadline, caller))
        {
            RecordQueueTime(run.Tags, queued, entered: false);
            activity?.SetStatus(ActivityStatusCode.Error, "timeout");
            CountQuery(run.Tags, "failed");
            throw TotalTimeout(totalTimeout!.Value);
        }
        catch (OperationCanceledException)
        {
            // The caller gave up while waiting for a place.
            RecordQueueTime(run.Tags, queued, entered: false);
            CountQuery(run.Tags, "cancelled");
            throw;
        }
        catch (Exception)
        {
            // The queue refused the query: it is full, or the wait is over.
            RecordQueueTime(run.Tags, queued, entered: false);
            throw;
        }

        try
        {
            using var lease = Rent(statement.Principal);
            var result = await ExecuteWithRestartsAsync(lease.Client, statement, readRows, run, cancellationToken);
            permit.Succeeded();

            if (result.Statistics is { } statistics)
            {
                activity?.SetTag("athena.query_execution_id", statistics.QueryExecutionId);
                activity?.SetTag("athena.data_scanned_bytes", statistics.DataScannedInBytes);
                activity?.SetTag("athena.reused_previous_result", statistics.ReusedPreviousResult);
                AthenaDiagnostics.DataScanned.Add(statistics.DataScannedInBytes, run.Tags);
            }

            if (readRows)
            {
                RecordResultSize(run.Tags, result);
            }

            CountQuery(run.Tags, "succeeded");
            return result;
        }
        catch (OperationCanceledException) when (IsDeadline(deadline, caller))
        {
            // The running query was stopped where the cancellation was observed.
            activity?.SetStatus(ActivityStatusCode.Error, "timeout");
            CountQuery(run.Tags, "failed");
            throw TotalTimeout(totalTimeout!.Value);
        }
        catch (OperationCanceledException)
        {
            // The caller gave up; the running query was stopped where the cancellation was observed.
            CountQuery(run.Tags, "cancelled");
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            CountQuery(run.Tags, "failed");

            if (AthenaCircuitBreaker.IsServiceFailure(ex))
            {
                permit.Failed();
            }
            else if (AthenaCircuitBreaker.IsAnswer(ex))
            {
                permit.Succeeded();
            }

            if (ex is AmazonAthenaException rejected)
            {
                throw RequestFailed(rejected);
            }

            throw;
        }
        finally
        {
            AthenaDiagnostics.Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, run.Tags);
            place.Leave();
        }
    }

    private static void CountQuery(TagList tags, string outcome)
    {
        tags.Add("outcome", outcome);
        AthenaDiagnostics.Queries.Add(1, tags);
    }

    private static void RecordQueueTime(TagList tags, long started, bool entered)
    {
        tags.Add("entered", entered);
        AthenaDiagnostics.QueueDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tags);
    }

    private static void RecordResultSize(TagList tags, AthenaResultSet result)
    {
        AthenaDiagnostics.ResultRows.Record(result.Rows.Count, tags);
        AthenaDiagnostics.ResultBytes.Record(AthenaResultSize.Of(result), tags);
    }

    private static void CountThrottled(AthenaApiCall kind)
        => AthenaDiagnostics.ApiThrottled.Add(1, new KeyValuePair<string, object?>("call", kind.ToString().ToLowerInvariant()));

    private void CircuitChanged(AthenaCircuitStateChangedEvent changed)
    {
        if (changed.State == AthenaCircuitState.Open)
        {
            _logger.LogWarning(
                "The Athena circuit opened after {Failures} failed queries in a row, new queries are refused for {OpenFor}",
                changed.Failures,
                changed.OpenFor);
        }
        else
        {
            _logger.LogInformation("The Athena circuit is {State}", changed.State);
        }

        _events.Raise(() => changed, static (listener, e) => listener.CircuitStateChanged(e));
    }

    // Athena would reject the statement after it has waited in the queue.
    private void EnsureLength(AthenaStatement statement)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(statement.Sql) + AttributionLength(statement) is var length && length > _options.MaxQueryLength)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The query is {length} bytes long, Athena accepts {_options.MaxQueryLength}.")
                .SetCode(AthenaErrorCodes.QueryTooLarge)
                .Build());
        }
    }

    /// <inheritdoc />
    public async Task<string> BeginAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
    {
        EnsureLength(statement);

        using var lease = Rent(statement.Principal);

        // The token makes a repeated start call idempotent; a query that runs on its own is not restarted.
        var request = CreateRequest(statement, CreateClientRequestToken(statement, 0));

        try
        {
            var response = await InvokeAsync(
                AthenaApiCall.Start,
                ct => lease.Client.StartQueryExecutionAsync(request, ct),
                cancellationToken);

            _logger.LogInformation("Athena query {QueryExecutionId} was started in the background", response.QueryExecutionId);
            CountQuery(_metricTags.For(statement), "started");

            return response.QueryExecutionId;
        }
        catch (AmazonAthenaException ex)
        {
            throw RequestFailed(ex);
        }
    }

    /// <inheritdoc />
    public async Task<AthenaJobState> GetStateAsync(string queryExecutionId, string? principal = null, CancellationToken cancellationToken = default)
    {
        using var lease = Rent(principal);

        try
        {
            var response = await InvokeAsync(
                AthenaApiCall.Status,
                ct => lease.Client.GetQueryExecutionAsync(new GetQueryExecutionRequest { QueryExecutionId = queryExecutionId }, ct),
                cancellationToken);

            return CreateState(response.QueryExecution, queryExecutionId);
        }
        catch (AmazonAthenaException ex)
        {
            throw RequestFailed(ex);
        }
    }

    /// <inheritdoc />
    public async Task<AthenaJobState> CancelAsync(string queryExecutionId, string? principal = null, CancellationToken cancellationToken = default)
    {
        using var lease = Rent(principal);

        try
        {
            await InvokeAsync(
                AthenaApiCall.Other,
                ct => lease.Client.StopQueryExecutionAsync(new StopQueryExecutionRequest { QueryExecutionId = queryExecutionId }, ct),
                cancellationToken);

            _logger.LogInformation("Athena query {QueryExecutionId} was asked to stop", queryExecutionId);
        }
        catch (AmazonAthenaException ex)
        {
            throw RequestFailed(ex);
        }

        return await GetStateAsync(queryExecutionId, principal, cancellationToken);
    }

    private AthenaJobState CreateState(QueryExecution execution, string queryExecutionId)
    {
        var status = execution.Status;
        var statistics = CreateStatistics(execution, queryExecutionId);

        var state = status.State == QueryExecutionState.QUEUED ? AthenaJobStatus.Queued
            : status.State == QueryExecutionState.RUNNING ? AthenaJobStatus.Running
            : status.State == QueryExecutionState.SUCCEEDED ? AthenaJobStatus.Succeeded
            : status.State == QueryExecutionState.CANCELLED ? AthenaJobStatus.Cancelled
            : status.State == QueryExecutionState.FAILED ? AthenaJobStatus.Failed
            : AthenaJobStatus.Running;

        if (state is not (AthenaJobStatus.Failed or AthenaJobStatus.Cancelled))
        {
            return new AthenaJobState(queryExecutionId, state, statistics);
        }

        // The same code and message a client gets from a query that failed while it waited.
        var error = QueryFailed(queryExecutionId, status).Errors[0];

        return new AthenaJobState(queryExecutionId, state, statistics, error.Code, error.Message);
    }

    // The deadline has passed and the caller has not cancelled on its own.
    private static bool IsDeadline(CancellationTokenSource? deadline, CancellationToken caller)
        => deadline is { IsCancellationRequested: true } && !caller.IsCancellationRequested;

    private AthenaException TotalTimeout(TimeSpan timeout)
    {
        _logger.LogWarning("An Athena statement did not complete within {Timeout} altogether", timeout);

        return AthenaException.Create(ErrorBuilder.New()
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
    }

    /// <summary>
    /// Stops the queries that are still running, so that a shutdown does not leave paid queries behind.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(_running.Select(q => StopAsync(q.Value, q.Key)));
        _clients.Dispose();

        if (_files.IsValueCreated)
        {
            _files.Value?.Dispose();
        }
    }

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

            throw AthenaException.Create(ErrorBuilder.New()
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
        Run run,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await ExecuteOnceAsync(client, statement, readRows, attempt, run, cancellationToken);
            }
            catch (RetryableQueryException ex) when (attempt < (statement.MaxRetries ?? _options.MaxRetries))
            {
                _logger.LogWarning(
                    "Athena query {QueryExecutionId} failed with a retryable error, restarting: {Reason}",
                    ex.QueryExecutionId,
                    ex.Message);

                var delay = Jittered(GetRetryDelay(attempt));
                var failed = attempt;

                AthenaDiagnostics.QueryRetries.Add(1, run.Tags);

                _events.Raise(
                    () => new AthenaQueryRetriedEvent(ex.QueryExecutionId, failed, delay, ex.Message),
                    static (listener, e) => listener.QueryRetried(e));

                await Task.Delay(delay, cancellationToken);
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
        int attempt,
        Run run,
        CancellationToken cancellationToken)
    {
        // The token makes retries of the start call idempotent.
        var request = CreateRequest(statement, CreateClientRequestToken(statement, attempt));

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Starting Athena query: {Sql}", Describe(statement));
        }

        var startResponse = await InvokeAsync(
            AthenaApiCall.Start,
            ct => client.StartQueryExecutionAsync(request, ct),
            cancellationToken);
        var queryExecutionId = startResponse.QueryExecutionId;

        run.Attempts = attempt + 1;
        run.QueryExecutionId = queryExecutionId;

        if (!statement.Probe)
        {
            _events.Raise(
                () => new AthenaQueryStartedEvent(Describe(statement), statement.Principal, statement.WorkGroup ?? _options.WorkGroup, queryExecutionId, attempt),
                static (listener, e) => listener.QueryStarted(e));
        }

        QueryExecution execution;
        _running.TryAdd(queryExecutionId, client);

        try
        {
            execution = await WaitForCompletionAsync(
                client,
                queryExecutionId,
                statement.QueryTimeout ?? _options.QueryTimeout,
                statement.MaxScannedBytes ?? _options.MaxScannedBytesPerQuery,
                run.Tags,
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
            ? await ReadResultsAsync(client, statistics, execution.StatementType, statement, cancellationToken)
            : new AthenaResultSet([], [], statistics);
    }

    // Without a key every start is a new query. With one, the same request of a client gives the same token, and a
    // restart after a failure another one: Athena would hand the failed query back for the token of the failed one.
    private string CreateClientRequestToken(AthenaStatement statement, int attempt)
    {
        if (statement.IdempotencyKey is not { } key)
        {
            return Guid.NewGuid().ToString("N");
        }

        var builder = new StringBuilder();

        // Every part has its length in front of it, so that no part can be moved into the next one.
        foreach (var part in new[]
        {
            key,
            statement.Principal ?? string.Empty,
            statement.WorkGroup ?? _options.WorkGroup ?? string.Empty,
            statement.OutputLocation ?? _options.OutputLocation ?? string.Empty,
            statement.Sql,
            string.Join('\u001f', statement.Parameters),
            attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)
        })
        {
            builder.Append(part.Length).Append(':').Append(part).Append(';');
        }

        // 64 characters: Athena takes 32 to 128. The key itself is not sent.
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    // The comment and the space after it.
    private static int AttributionLength(AthenaStatement statement)
        => statement.Attribution is { } comment ? System.Text.Encoding.UTF8.GetByteCount(comment) + 1 : 0;

    private StartQueryExecutionRequest CreateRequest(AthenaStatement statement, string clientRequestToken)
    {
        var request = new StartQueryExecutionRequest
        {
            QueryString = statement.Attribution is { } comment ? $"{comment} {statement.Sql}" : statement.Sql,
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

        if (CreateResultConfiguration(statement.OutputLocation ?? _options.OutputLocation) is { } resultConfiguration)
        {
            request.ResultConfiguration = resultConfiguration;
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

    private ResultConfiguration? CreateResultConfiguration(string? outputLocation)
    {
        var configuration = new ResultConfiguration { OutputLocation = outputLocation };
        var set = outputLocation is not null;

        if (_options.ResultEncryption != AthenaResultEncryption.None)
        {
            configuration.EncryptionConfiguration = new EncryptionConfiguration
            {
                EncryptionOption = _options.ResultEncryption switch
                {
                    AthenaResultEncryption.SseS3 => EncryptionOption.SSE_S3,
                    AthenaResultEncryption.SseKms => EncryptionOption.SSE_KMS,
                    _ => EncryptionOption.CSE_KMS
                },
                KmsKey = _options.ResultKmsKey
            };
            set = true;
        }

        if (_options.ResultExpectedBucketOwner is not null)
        {
            configuration.ExpectedBucketOwner = _options.ResultExpectedBucketOwner;
            set = true;
        }

        if (_options.ResultBucketOwnerFullControl)
        {
            configuration.AclConfiguration = new AclConfiguration { S3AclOption = S3AclOption.BUCKET_OWNER_FULL_CONTROL };
            set = true;
        }

        return set ? configuration : null;
    }

    private async Task<QueryExecution> WaitForCompletionAsync(
        IAmazonAthena client,
        string queryExecutionId,
        TimeSpan queryTimeout,
        long? maxScannedBytes,
        TagList tags,
        CancellationToken cancellationToken)
    {
        var request = new GetQueryExecutionRequest { QueryExecutionId = queryExecutionId };
        var delay = _options.PollInterval;
        var deadline = DateTime.UtcNow + queryTimeout;

        while (true)
        {
            AthenaDiagnostics.Polls.Add(1, tags);

            // No word from the batch call this time: the query counts as still running.
            var execution = _poller is null
                ? (await InvokeAsync(AthenaApiCall.Status, ct => client.GetQueryExecutionAsync(request, ct), cancellationToken)).QueryExecution
                : await _poller.GetAsync(client, queryExecutionId, cancellationToken)
                    ?? new QueryExecution { Status = new QueryExecutionStatus { State = QueryExecutionState.RUNNING } };
            var status = execution.Status;

            if (status.State == QueryExecutionState.SUCCEEDED)
            {
                return execution;
            }

            if (status.State == QueryExecutionState.FAILED || status.State == QueryExecutionState.CANCELLED)
            {
                CountFailure(tags, status);

                if (status.AthenaError?.Retryable == true)
                {
                    throw new RetryableQueryException(queryExecutionId, status);
                }

                throw QueryFailed(queryExecutionId, status);
            }

            // The query is still running: stopping it now saves what it has not scanned yet.
            if (maxScannedBytes is { } budget && execution.Statistics?.DataScannedInBytes is { } scanned && scanned > budget)
            {
                await StopAsync(client, queryExecutionId);

                _logger.LogWarning(
                    "Athena query {QueryExecutionId} was stopped after scanning {DataScannedInBytes} bytes, its budget is {Budget} bytes",
                    queryExecutionId,
                    scanned,
                    budget);

                AthenaDiagnostics.DataScanned.Add(scanned, tags);

                throw AthenaException.Create(ErrorBuilder.New()
                    .SetMessage($"The Athena query was stopped: it has scanned {scanned} bytes, its budget is {budget} bytes.")
                    .SetCode(AthenaErrorCodes.ScanBudgetExceeded)
                    .SetExtension("queryExecutionId", queryExecutionId)
                    .SetExtension("dataScannedInBytes", scanned)
                    .Build());
            }

            // The pause as it is drawn (PERF-04): the query waits for the end of it, so the deadline is measured by it.
            var pause = Jittered(delay);

            if (DateTime.UtcNow + pause > deadline)
            {
                await StopAsync(client, queryExecutionId);

                _logger.LogWarning(
                    "Athena query {QueryExecutionId} was stopped after {Timeout}",
                    queryExecutionId,
                    queryTimeout);

                throw AthenaException.Create(ErrorBuilder.New()
                    .SetMessage($"The Athena query did not finish within {queryTimeout}.")
                    .SetCode(AthenaErrorCodes.QueryTimeout)
                    .SetExtension("queryExecutionId", queryExecutionId)
                    .Build());
            }

            await Task.Delay(pause, cancellationToken);

            delay = TimeSpan.FromTicks(Math.Min((long)(delay.Ticks * 1.5), _options.MaxPollInterval.Ticks));
        }
    }

    private async Task<AthenaResultSet> ReadResultsAsync(
        IAmazonAthena client,
        AthenaQueryStatistics statistics,
        StatementType? statementType,
        AthenaStatement statement,
        CancellationToken cancellationToken)
    {
        var maxBytes = statement.MaxResultBytes ?? _options.MaxResultBytes;

        if ((statement.ResultReader ?? _options.ResultReader) == AthenaResultReader.S3
            && await TryReadFileAsync(statistics, statementType, statement.Principal, maxBytes, cancellationToken) is { } fromFile)
        {
            return fromFile;
        }

        var request = new GetQueryResultsRequest { QueryExecutionId = statistics.QueryExecutionId };
        var columns = new List<string>();
        IReadOnlyList<AthenaColumnInfo>? columnInfo = null;
        var rows = new List<IReadOnlyList<string?>>();
        var isFirstPage = true;
        var bytes = 0L;

        do
        {
            var response = await InvokeAsync(
                AthenaApiCall.Results,
                ct => client.GetQueryResultsAsync(request, ct),
                cancellationToken);
            var pageRows = response.ResultSet?.Rows ?? [];

            if (isFirstPage)
            {
                columns.AddRange((response.ResultSet?.ResultSetMetadata?.ColumnInfo ?? []).Select(c => c.Name));
                columnInfo = CreateColumnInfo(response.ResultSet?.ResultSetMetadata);
            }

            foreach (var row in pageRows)
            {
                var values = (row.Data ?? []).Select(d => d.VarCharValue).ToArray();

                rows.Add(values);
                bytes += AthenaResultSize.Of(values);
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

        return new AthenaResultSet(columns, rows, statistics) { ColumnInfo = columnInfo };
    }

    private static IReadOnlyList<AthenaColumnInfo>? CreateColumnInfo(ResultSetMetadata? metadata)
        => metadata?.ColumnInfo is { Count: > 0 } info
            ? [.. info.Select(c => new AthenaColumnInfo(
                c.Name,
                c.Type,
                c.Precision,
                c.Scale,
                c.Nullable == ColumnNullable.NOT_NULL ? false : c.Nullable == ColumnNullable.NULLABLE ? true : null))]
            : null;

    // The CSV file Athena wrote for a query. null: the result is not read like this and the caller reads the pages.
    private async Task<AthenaResultSet?> TryReadFileAsync(
        AthenaQueryStatistics statistics,
        StatementType? statementType,
        string? principal,
        long? maxBytes,
        CancellationToken cancellationToken)
    {
        // The output of a statement that is not a query is not a CSV file; a file encrypted by the client
        // cannot be read without the key.
        if (statementType != StatementType.DML
            || _options.ResultEncryption == AthenaResultEncryption.CseKms
            || !TryParseLocation(statistics.OutputLocation, out var bucket, out var key)
            || !key.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
            || _files.Value is not { } files)
        {
            return null;
        }

        // Without an S3 client of its own, the principal's result is read with the rights of its Athena client.
        if (principal is not null && _clients.HasFactory && !_hasFileClientFactory)
        {
            _logger.LogDebug("The result of Athena query {QueryExecutionId} is read through the API: the principal has no S3 client", statistics.QueryExecutionId);

            return null;
        }

        try
        {
            using var lease = files.Rent(principal);
            using var response = await lease.Client.GetObjectAsync(
                new GetObjectRequest { BucketName = bucket, Key = key, ExpectedBucketOwner = _options.ResultExpectedBucketOwner },
                cancellationToken);
            using var text = new StreamReader(response.ResponseStream, new UTF8Encoding(false));
            var csv = new AthenaCsvReader(text);
            var columns = await csv.ReadRecordAsync(cancellationToken)
                ?? throw new FormatException("The file is empty.");
            var names = columns.Select(c => c ?? string.Empty).ToArray();
            var rows = new List<IReadOnlyList<string?>>();
            var bytes = 0L;

            while (await csv.ReadRecordAsync(cancellationToken) is { } row)
            {
                rows.Add(row);
                bytes += AthenaResultSize.Of(row);

                // The rest of the file is not read: it would only take more memory.
                if (bytes > maxBytes)
                {
                    throw ResultTooLarge(statistics, maxBytes.Value);
                }
            }

            return new AthenaResultSet(names, rows, statistics);
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or IOException or FormatException)
        {
            // The query ran and is paid for: its rows are still there to be read through the API.
            _logger.LogWarning(
                "The result of Athena query {QueryExecutionId} cannot be read from S3 ({Reason}); reading it through the API",
                statistics.QueryExecutionId,
                ex.Message);

            return null;
        }
    }

    private static bool TryParseLocation(string? location, out string bucket, out string key)
    {
        bucket = key = string.Empty;

        if (location is null || !location.StartsWith("s3://", StringComparison.Ordinal))
        {
            return false;
        }

        var slash = location.IndexOf('/', 5);

        if (slash < 0)
        {
            return false;
        }

        bucket = location[5..slash];
        key = location[(slash + 1)..];

        return bucket.Length > 0 && key.Length > 0;
    }

    private AthenaException ResultTooLarge(AthenaQueryStatistics statistics, long maxBytes)
        => ResultTooLarge(statistics.QueryExecutionId, statistics.ReusedPreviousResult ? 0 : statistics.DataScannedInBytes, maxBytes);

    // The query has run: what it scanned is paid for, the caller counts it like that of a stopped query.
    private AthenaException ResultTooLarge(string queryExecutionId, long scannedBytes, long maxBytes)
    {
        _logger.LogWarning(
            "The result of Athena query {QueryExecutionId} takes more than {MaxResultBytes} bytes and was not read to its end",
            queryExecutionId,
            maxBytes);

        return AthenaException.Create(ErrorBuilder.New()
            .SetMessage(
                $"The result is larger than the {maxBytes} bytes the gateway reads into memory. "
                + "Select fewer fields or fewer rows.")
            .SetCode(AthenaErrorCodes.ResultTooLarge)
            .SetExtension("queryExecutionId", queryExecutionId)
            .SetExtension("dataScannedInBytes", scannedBytes)
            .SetExtension("maxResultBytes", maxBytes)
            .Build());
    }

    // One API call: by the policy of the application when there is one, else with the retries of the gateway for throttling.
    private Task<TResponse> InvokeAsync<TResponse>(AthenaApiCall kind, Func<CancellationToken, Task<TResponse>> call, CancellationToken cancellationToken)
        => _policy is null ? RetryThrottledAsync(kind, call, cancellationToken) : InvokeWithPolicyAsync(_policy, kind, call, cancellationToken);

    // Retries a single API call while Athena throttles it; every attempt waits for its place under the limit of the gateway.
    private async Task<TResponse> RetryThrottledAsync<TResponse>(AthenaApiCall kind, Func<CancellationToken, Task<TResponse>> call, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await WaitForPlaceAsync(kind, attempt, cancellationToken);

                return await call(cancellationToken);
            }
            catch (AmazonAthenaException ex) when (AthenaTransientErrors.IsThrottling(ex))
            {
                var gaveUp = attempt >= _options.MaxRetries;
                var pause = gaveUp ? TimeSpan.Zero : Jittered(GetRetryDelay(attempt));

                CountThrottled(kind);
                RaiseThrottled(kind, attempt, pause, gaveUp);

                if (gaveUp)
                {
                    throw Throttled();
                }

                await Task.Delay(pause, cancellationToken);
            }
        }
    }

    // The policy of the application retries; every attempt it makes waits for its place under the limit of the gateway.
    private async Task<TResponse> InvokeWithPolicyAsync<TResponse>(
        IAthenaCallPolicy policy,
        AthenaApiCall kind,
        Func<CancellationToken, Task<TResponse>> call,
        CancellationToken cancellationToken)
    {
        var attempts = 0;

        try
        {
            return await policy.ExecuteAsync(
                kind,
                async ct =>
                {
                    var attempt = Interlocked.Increment(ref attempts) - 1;

                    await WaitForPlaceAsync(kind, attempt, ct);

                    try
                    {
                        return await call(ct);
                    }
                    catch (AmazonAthenaException ex) when (AthenaTransientErrors.IsThrottling(ex))
                    {
                        CountThrottled(kind);
                        RaiseThrottled(kind, attempt, TimeSpan.Zero, gaveUp: false);

                        throw;
                    }
                },
                cancellationToken);
        }
        catch (AmazonAthenaException ex) when (AthenaTransientErrors.IsThrottling(ex))
        {
            // The policy gave up: the throttling is the answer.
            RaiseThrottled(kind, Math.Max(attempts - 1, 0), TimeSpan.Zero, gaveUp: true);

            throw Throttled();
        }
    }

    private async Task WaitForPlaceAsync(AthenaApiCall kind, int attempt, CancellationToken cancellationToken)
    {
        var waitStarted = Stopwatch.GetTimestamp();

        if (_limiters[(int)kind] is { } limiter && await limiter.WaitAsync(cancellationToken))
        {
            AthenaDiagnostics.ApiRateLimited.Add(1, new KeyValuePair<string, object?>("call", kind.ToString().ToLowerInvariant()));

            var waited = Stopwatch.GetElapsedTime(waitStarted);

            _events.Raise(
                () => new AthenaApiThrottledEvent(kind.ToString().ToLowerInvariant(), AthenaThrottleSource.Gateway, attempt, waited, GaveUp: false),
                static (listener, e) => listener.ApiThrottled(e));
        }
    }

    private void RaiseThrottled(AthenaApiCall kind, int attempt, TimeSpan pause, bool gaveUp)
        => _events.Raise(
            () => new AthenaApiThrottledEvent(kind.ToString().ToLowerInvariant(), AthenaThrottleSource.Athena, attempt, pause, gaveUp),
            static (listener, e) => listener.ApiThrottled(e));

    private static AthenaException Throttled()
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage("Athena is throttling requests, try again later.")
            .SetCode(AthenaErrorCodes.Throttled)
            .Build());

    private TimeSpan GetRetryDelay(int attempt)
        => TimeSpan.FromTicks(_options.RetryDelay.Ticks * (1L << Math.Min(attempt, 10)));

    // Part of a pause is left to chance (PERF-04), so that what failed together does not retry together.
    private TimeSpan Jittered(TimeSpan pause) => AthenaJitter.Apply(pause, _options.Jitter, JitterSource);

    /// <summary>The state of the circuit breaker, for tests; <c>null</c> without one.</summary>
    internal AthenaCircuitState? CircuitState => _breaker?.State;

    /// <summary>The source of the random numbers of the jitter, for tests; <c>null</c> is <see cref="Random.Shared"/>.</summary>
    internal Func<double>? JitterSource { get; init; }

    // What Athena says about a failure names S3 paths, tables and principals: the client gets a general
    // message, a code and the id, the text goes to the log and to the exception of the error.
    private AthenaException QueryFailed(string queryExecutionId, QueryExecutionStatus status)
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

        return AthenaException.Create(builder.Build());
    }

    // The API refused a call: no access, an unknown workgroup, a statement the engine does not accept.
    private AthenaException RequestFailed(AmazonAthenaException exception)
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

        return AthenaException.Create(builder.Build());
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
            statistics?.ResultReuseInformation?.ReusedPreviousResult ?? false)
        {
            QueryPlanningTime = Millis(statistics?.QueryPlanningTimeInMillis),
            ServiceProcessingTime = Millis(statistics?.ServiceProcessingTimeInMillis),
            ServicePreProcessingTime = Millis(statistics?.ServicePreProcessingTimeInMillis),
            DataManifestLocation = statistics?.DataManifestLocation,
            DpuCount = (int?)statistics?.DpuCount,
            EngineVersion = execution.EngineVersion?.EffectiveEngineVersion,
            StatementType = execution.StatementType?.Value,
            OutputLocation = execution.ResultConfiguration?.OutputLocation
        };
    }

    // The category tells whose fault it is: 1 Athena or AWS, 2 the query or its data, 3 anything else.
    private static void CountFailure(TagList tags, QueryExecutionStatus status)
    {
        var error = status.AthenaError;

        tags.Add("outcome", status.State == QueryExecutionState.CANCELLED ? "cancelled" : "failed");
        tags.Add("error.category", error?.ErrorCategory switch { 1 => "system", 2 => "user", 3 => "other", _ => "unknown" });
        tags.Add("error.type", error?.ErrorType?.ToString() ?? "unknown");
        tags.Add("retryable", error?.Retryable == true);
        AthenaDiagnostics.QueryFailures.Add(1, tags);
    }

    private static TimeSpan? Millis(long? milliseconds)
        => milliseconds is { } value ? TimeSpan.FromMilliseconds(value) : null;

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

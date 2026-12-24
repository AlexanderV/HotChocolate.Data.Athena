using System.Diagnostics;
using System.Runtime.CompilerServices;
using HotChocolate.Resolvers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the Athena queries of one GraphQL request cost so far. Registered as a scoped service.
/// </summary>
public sealed class AthenaRequestScope(
    IOptions<AthenaOptions> options,
    IAthenaPrincipalProvider? principalProvider = null,
    AthenaScanQuotaTracker? quotas = null,
    IAthenaScanQuotaProvider? quotaProvider = null,
    TimeProvider? timeProvider = null,
    IEnumerable<IAthenaAuditSink>? auditSinks = null,
    ILogger<AthenaRequestScope>? logger = null,
    IAthenaIdempotencyKeyProvider? idempotencyKeyProvider = null,
    IServiceProvider? services = null) : IAsyncDisposable, IDisposable
{
    /// <summary>The key the scope is stored with in the context data of the request.</summary>
    public const string ContextDataKey = "HotChocolate.Data.Athena.RequestScope";

    private readonly AthenaOptions _options = options.Value;
    private readonly IAthenaAuditSink[] _auditSinks = auditSinks?.ToArray() ?? [];
    private readonly object _sync = new();
    private readonly List<string> _queryExecutionIds = [];
    private long _engineExecutionTimeMs;
    private long _queryPlanningTimeMs;
    private long _serviceProcessingTimeMs;
    private readonly SortedSet<string> _engineVersions = new(StringComparer.Ordinal);
    private readonly List<Dictionary<string, object?>> _details = [];
    private long _billedBytes;
    private int _started;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _limitsSync = new();
    private bool _limitsRead;
    private AthenaRequestLimits _limits = new();
    private DateTimeOffset? _deadline;

    private readonly Dictionary<object, object> _loaders = [];
    private readonly Lazy<string?> _principal = new(() => principalProvider?.GetPrincipal());

    /// <summary>
    /// The tenant or user the request runs for, <c>null</c> without an <see cref="IAthenaPrincipalProvider"/>.
    /// It is asked once per request.
    /// </summary>
    public string? Principal => _principalOverride ?? _principal.Value;

    // A request of the cache warmer may name the principal it runs for (PERF-13); a client cannot.
    private string? _principalOverride;

    private readonly Lazy<string?> _idempotencyKey = new(() => idempotencyKeyProvider?.GetKey() is { Length: > 0 } key && !string.IsNullOrWhiteSpace(key) ? key : null);

    /// <summary>
    /// The key the client chose for the request, <c>null</c> without an <see cref="IAthenaIdempotencyKeyProvider"/>
    /// or when the client gave none (an empty key is none). It is asked once per request.
    /// </summary>
    public string? IdempotencyKey => _idempotencyKey.Value;

    private Lazy<AthenaScanQuota?>? _quota;
    private IReadOnlyList<AthenaScanQuotaUsage> _quotaUsage = [];
    private long _countedSinceCheck;

    // The quota of the principal, asked once per request.
    private AthenaScanQuota? Quota
        => LazyInitializer.EnsureInitialized(ref _quota, () => new Lazy<AthenaScanQuota?>(() => quotaProvider?.GetQuota(Principal))).Value;

    /// <summary>
    /// Checks the scan quota of the principal before a query starts.
    /// </summary>
    /// <returns>The period with the least left, <c>null</c> when there is no quota.</returns>
    /// <exception cref="GraphQLException">The quota is used up.</exception>
    internal async ValueTask<AthenaScanQuotaUsage?> EnsureQuotaAsync(CancellationToken cancellationToken)
    {
        if (quotas is null)
        {
            return null;
        }

        var usage = await quotas.EnsureAsync(Principal, Quota, cancellationToken);

        lock (_sync)
        {
            _quotaUsage = usage;
            _countedSinceCheck = 0;
        }

        return usage.MinBy(u => u.RemainingBytes);
    }

    /// <summary>Counts what a query has scanned against the quota of the principal.</summary>
    internal async ValueTask ChargeAsync(long bytes, string? queryExecutionId)
    {
        if (quotas is null || bytes <= 0)
        {
            return;
        }

        await quotas.ChargeAsync(Principal, Quota, bytes, queryExecutionId);

        lock (_sync)
        {
            _countedSinceCheck += bytes;
        }
    }

    /// <summary>
    /// Reads the limits the client (<c>@athena</c>) and the server (<see cref="IAthenaRequestLimitsProvider"/>)
    /// put on the request, once: the first query a resolver creates does it, and the time limit counts from then.
    /// </summary>
    internal void ReadLimits(IResolverContext context)
    {
        lock (_limitsSync)
        {
            if (_limitsRead)
            {
                return;
            }

            _limits = AthenaRequestLimits.Read(context);
            AskExplain(
                _limits.Explain,
                _limits.DryRun,
                context.ContextData.TryGetValue("ClaimsPrincipal", out var user) ? user as System.Security.Claims.ClaimsPrincipal : null,
                context.Operation.Name);
            ReadWarmup(context.ContextData);
            ReadManifest(context.ContextData);
            _operationHash = context.Operation.Hash;
            _operation = !string.IsNullOrEmpty(_operationHash) && _options.Operations.TryGetValue(_operationHash, out var operation) ? operation : null;
            _user = ReadUserSettings();
            _limitsRead = true;

            if (_limits.Timeout is { } timeout)
            {
                _deadline = _time.GetUtcNow() + timeout;
            }
        }
    }

    // The server fixes what a known operation may do; a client may narrow it, as it does the global limit.
    // ... and the server fixes what the user may do, after the operation.
    private AthenaOperationSettings? _operation;
    private AthenaUserSettings? _user;
    private string? _operationHash;

    private long? ScanBudget => AthenaRequestLimits.Smaller(
        _user?.MaxScannedBytesPerRequest ?? _operation?.MaxScannedBytesPerRequest ?? _options.MaxScannedBytesPerRequest,
        _limits.MaxScannedBytes);

    private int? MaxQueries => AthenaRequestLimits.Smaller(
        _user?.MaxQueriesPerRequest ?? _operation?.MaxQueriesPerRequest ?? _options.MaxQueriesPerRequest,
        _limits.MaxQueries);

    // The function of the server is told the budget the request has so far: that of the operation, else the global one.
    private AthenaUserSettings? ReadUserSettings()
    {
        if (services?.GetService(typeof(IAthenaUserSettingsProvider)) is null)
        {
            return null;
        }

        var current = _options.Clone();
        current.MaxScannedBytesPerRequest = _operation?.MaxScannedBytesPerRequest ?? current.MaxScannedBytesPerRequest;
        current.MaxQueriesPerRequest = _operation?.MaxQueriesPerRequest ?? current.MaxQueriesPerRequest;

        if (_operation is not null)
        {
            _operation.Query.ApplyTo(current);
        }

        return AthenaUserLayer.ForRequest(services, Principal, current, _operationHash);
    }

    /// <summary>The request refuses a <c>take</c> or <c>skip</c> above the limits instead of lowering it.</summary>
    internal bool Strict => _limits.Strict;

    private readonly object _explainSync = new();
    private readonly List<Dictionary<string, object?>> _explanations = [];
    private AthenaExplainAccess? _explainAccess;
    private bool _explain;
    private bool _dryRun;

    /// <summary>The client or the server asked for the statements of the request, or for a dry run (GQL-14).</summary>
    internal bool ExplainAsked => _explain || _dryRun;

    // The plan is a query of Athena: a request that makes the manifest of its statements (SEC-16) sends nothing, so it never asks for one.
    internal bool ExplainRequested => _explain && _manifest is null;

    internal bool DryRun => _dryRun;

    internal AthenaExplainAccess ExplainAccess => _explainAccess ?? AthenaExplainAccess.None;

    /// <summary>
    /// Takes the wish for the statements of the request, and asks the server once who it comes from. The directive of the
    /// operation is read when the operation starts, so that the queries of the factory know about it too.
    /// </summary>
    internal void AskExplain(bool explain, bool dryRun, System.Security.Claims.ClaimsPrincipal? user, string? operation)
    {
        if (!explain && !dryRun)
        {
            return;
        }

        lock (_explainSync)
        {
            _explain |= explain;
            _dryRun |= dryRun;
            _explainAccess ??= services?.GetService(typeof(AthenaExplainPolicy)) is AthenaExplainPolicy policy
                ? policy.Access(new AthenaExplainRequest(services, user, Principal, operation))
                : AthenaExplainAccess.None;
        }
    }

    /// <exception cref="GraphQLException">The request asked for what it may not see.</exception>
    internal void EnsureExplainAllowed()
    {
        if (ExplainAsked && ExplainAccess == AthenaExplainAccess.None)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The statements of this request are not available: `explain` and `dryRun` of `@athena` are not allowed for it.")
                .SetCode(AthenaErrorCodes.ArgumentNotAllowed)
                .Build());
        }
    }

    internal void AddExplanation(Dictionary<string, object?> statement)
    {
        lock (_explainSync)
        {
            _explanations.Add(statement);
        }
    }

    /// <summary>The statements of the request, <c>null</c> when none were collected.</summary>
    internal List<Dictionary<string, object?>>? Explanations
    {
        get
        {
            lock (_explainSync)
            {
                return _explanations.Count == 0 ? null : [.. _explanations.Select(e => new Dictionary<string, object?>(e))];
            }
        }
    }

    private DateTimeOffset? _snapshotAt;

    /// <summary>
    /// The moment the Iceberg tables of the request are read at (SRC-17): the one the client or the server named, else the
    /// time of the first query that asks. <paramref name="pinned"/> says a client or a provider named it.
    /// </summary>
    internal DateTimeOffset SnapshotAt(out bool pinned)
    {
        lock (_limitsSync)
        {
            pinned = _limits.AsOf is not null;

            return _limits.AsOf ?? (_snapshotAt ??= _time.GetUtcNow());
        }
    }

    /// <summary>
    /// The time a statement may take: <paramref name="configured"/> or what is left of the time limit of the
    /// request, whichever is shorter. <see cref="Timeout.InfiniteTimeSpan"/> and <c>null</c> mean no limit.
    /// </summary>
    /// <exception cref="GraphQLException">The time limit of the request has passed.</exception>
    internal TimeSpan? NarrowTimeout(TimeSpan? configured)
    {
        if (_deadline is not { } deadline)
        {
            return configured;
        }

        var left = deadline - _time.GetUtcNow();

        if (left <= TimeSpan.Zero)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The Athena queries of the request have used the {_limits.Timeout!.Value.TotalSeconds:0.###} s it was given.")
                .SetCode(AthenaErrorCodes.QueryTimeout)
                .Build());
        }

        return configured is { } own && own != Timeout.InfiniteTimeSpan && own < left ? own : left;
    }

    /// <summary>The age the request accepts at the most (<c>@athena(maxAge:)</c>), <c>null</c> when it says nothing.</summary>
    internal TimeSpan? MaxAge => _limits.MaxAge;

    /// <summary>The class the client chose for the request (<c>@athena(priority:)</c>, PERF-14), <c>null</c> when it chose none.</summary>
    internal string? Priority => _limits.Priority;

    private AthenaWarmupMode? _warmup;

    /// <summary>
    /// Reads what the cache warmer put in the request (PERF-13). A statement of a DataLoader never reads the limits of the request,
    /// so the services of the fields of the query type read this too.
    /// </summary>
    internal void ReadWarmup(IDictionary<string, object?> contextData)
    {
        _warmup = contextData.TryGetValue(AthenaCacheWarmup.StateKey, out var mode) && mode is AthenaWarmupMode m ? m : null;
        // The request that makes the manifest of the statements (SEC-16) names its principal the same way.
        _principalOverride = (_warmup is not null || contextData.ContainsKey(AthenaSqlManifest.StateKey)) && contextData.TryGetValue(AthenaCacheWarmup.PrincipalKey, out var principal) ? principal as string : null;
    }

    private AthenaManifestCollector? _manifest;

    /// <summary>The request makes the manifest of its statements (SEC-16): it is a dry run that collects them, whatever the client or the policy of the server says.</summary>
    internal AthenaManifestCollector? Manifest => _manifest;

    /// <summary>
    /// Reads what the manifest of the statements put in the request (SEC-16): the collector, a dry run without a policy to ask and without
    /// the plan. The principal the request runs for is read with <see cref="ReadWarmup"/>. A client cannot set it: it is global state, which only the server writes.
    /// </summary>
    internal void ReadManifest(IDictionary<string, object?> contextData)
    {
        if (!contextData.TryGetValue(AthenaSqlManifest.StateKey, out var value) || value is not AthenaManifestCollector collector)
        {
            return;
        }

        lock (_explainSync)
        {
            _manifest = collector;
            _dryRun = true;
            _explainAccess = collector.Values ? AthenaExplainAccess.Plan : AthenaExplainAccess.Statements;
        }

        collector.Attach(this);
    }

    /// <summary>The budget the request has: what the layers and the operation say, and what is known of the document (SEC-16).</summary>
    internal (long? MaxScannedBytes, int? MaxQueries, string? OperationHash, bool Known) ManifestBudget
    {
        get
        {
            lock (_limitsSync)
            {
                return (ScanBudget, MaxQueries, _operationHash, _limitsRead);
            }
        }
    }

    /// <summary>The request is one of the cache warmer (<see cref="IAthenaCacheWarmer"/>), not of a client (PERF-13).</summary>
    internal bool Warmup => _warmup is not null;

    /// <summary>The cache warmer asks for fresh results: the statements of the request do not read the cache, they replace what is in it (PERF-13).</summary>
    internal bool WarmupRefresh => _warmup is AthenaWarmupMode.Refresh;

    /// <summary>The age a cached result may have: <paramref name="configured"/> or <c>maxAge</c>, whichever is shorter.</summary>
    internal TimeSpan? NarrowAge(TimeSpan? configured)
        => _limits.MaxAge is { } age && configured is { } own ? (own < age ? own : age) : configured;

    /// <summary>The age of a result Athena may reuse; it counts whole minutes, so under one the reuse is off.</summary>
    internal TimeSpan? NarrowReuse(TimeSpan? configured)
        => NarrowAge(configured) is { } age && age < TimeSpan.FromMinutes(1) && configured is not null ? TimeSpan.Zero : NarrowAge(configured);

    /// <summary>Some <see cref="IAthenaAuditSink"/> is registered: statements have audit entries.</summary>
    internal bool IsAudited => _auditSinks.Length > 0;

    internal TimeProvider Time => _time;

    /// <summary>
    /// Hands <paramref name="entry"/> to every sink. A sink that fails or does not answer within
    /// <see cref="AthenaOptions.AuditTimeout"/> is logged and does not keep the others from getting the entry.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="mayFail">
    /// Whether <see cref="AthenaOptions.AuditFailureMode"/> may turn a failure into an error of the request;
    /// not when the statement has failed already, its own error is the one to report.
    /// </param>
    /// <exception cref="GraphQLException">A sink failed and the failure mode is <see cref="AthenaAuditFailureMode.Fail"/>.</exception>
    internal async ValueTask WriteAuditAsync(AthenaAuditEntry entry, bool mayFail)
    {
        var timeout = _options.AuditTimeout > TimeSpan.Zero ? _options.AuditTimeout : Timeout.InfiniteTimeSpan;
        var failed = false;

        foreach (var sink in _auditSinks)
        {
            try
            {
                using var cancellation = new CancellationTokenSource(timeout);

                // A sink that ignores its token is given up on all the same.
                await sink.WriteAsync(entry, cancellation.Token).AsTask().WaitAsync(timeout);
            }
            catch (Exception ex)
            {
                failed = true;
                logger?.LogWarning(
                    ex,
                    "The audit sink {Sink} did not record the entry of Athena query {QueryExecutionId}",
                    sink.GetType().Name,
                    entry.QueryExecutionId);
            }
        }

        if (failed && mayFail && _options.AuditFailureMode == AthenaAuditFailureMode.Fail)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The query could not be recorded in the audit log, so its result is withheld.")
                .SetCode(AthenaErrorCodes.AuditFailed)
                .Build());
        }
    }

    // The errors that have an entry already: the failure of a statement, or a refusal seen by an inner check.
    private readonly ConditionalWeakTable<Exception, object> _recorded = new();
    private readonly HashSet<string> _refusals = [];
    private readonly List<Task> _pendingWrites = [];

    // These say that a result that was read could not be handed over: the statement has its entry.
    private static readonly HashSet<string> s_resultErrors =
    [
        AthenaErrorCodes.InvalidValue,
        AthenaErrorCodes.NullValue,
        AthenaErrorCodes.ValueOutOfRange,
        AthenaErrorCodes.ResultTruncated,
        AthenaErrorCodes.ResultTooLarge,
        AthenaErrorCodes.AuditFailed
    ];

    /// <summary><paramref name="exception"/> has an entry: a place it passes later does not record it again.</summary>
    internal void MarkRecorded(Exception exception) => _recorded.AddOrUpdate(exception, exception);

    /// <summary>
    /// The log lines of a statement carry a scope (<see cref="AthenaOptions.LogScopes"/>) and the logger writes something at all,
    /// so the origin of a query is worth copying out of the resolver context.
    /// </summary>
    internal bool LogScopesEnabled => AthenaLogScope.IsEnabled(logger, _options);

    /// <summary>
    /// Opens the log scope of a statement (OBS-09); <c>null</c> when there is nothing to open. The lines written below it in the same
    /// flow, by the runner and the cache too, carry the operation, the field, the workgroup and, if the server allows it, the principal.
    /// </summary>
    internal IDisposable? BeginLogScope(AthenaAuditOrigin? origin, string? workGroup, string? principal)
        => AthenaLogScope.Begin(logger, _options, origin, workGroup, principal);

    /// <summary>
    /// Records a query the gateway refused before its statement ran: the rights to a column, the partition check,
    /// the final stage, the limits of a filter or of an argument, a cursor. Only an error with a code of
    /// <see cref="AthenaErrorCodes"/> counts; one that has an entry already is skipped, and so is the same refusal
    /// at the same place of the request (a relation under every row of a list).
    /// </summary>
    /// <remarks>
    /// The check that refuses may run in a synchronous method, so the entry is handed to the sinks at once and the
    /// write is finished when the services of the request are disposed, before the sinks of the request are.
    /// </remarks>
    internal void RecordRefusal(Exception exception, AthenaAuditDetail detail, AthenaAuditOrigin? origin, string? table)
    {
        if (!IsAudited
            || detail == AthenaAuditDetail.Off
            || exception is not GraphQLException { Errors: [{ Code: { } code } error, ..] }
            || !code.StartsWith("ATHENA_", StringComparison.Ordinal)
            || s_resultErrors.Contains(code)
            || !_recorded.TryAdd(exception, exception))
        {
            return;
        }

        lock (_pendingWrites)
        {
            if (!_refusals.Add(string.Join('\u001f', origin?.Field, origin?.Path, table, code, error.Message)))
            {
                return;
            }
        }

        var entry = new AthenaAuditEntry
        {
            Timestamp = _time.GetUtcNow(),
            Outcome = AthenaAuditOutcome.Refused,
            ErrorCode = code,
            Message = error.Message,
            Principal = Principal,
            User = origin?.User,
            Operation = origin?.Operation,
            OperationType = origin?.OperationType,
            Field = origin?.Field,
            Path = origin?.Path,
            TraceId = Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.TraceId.ToString() : null,
            Table = table
        };

        Task write;

        // The lines the sinks write for the refusal say which field was refused, like the lines of a statement do.
        using (BeginLogScope(origin, workGroup: null, Principal))
        {
            write = WriteAuditAsync(entry, mayFail: false).AsTask();
        }

        lock (_pendingWrites)
        {
            _pendingWrites.Add(write);
        }
    }

    /// <summary>Waits for the entries of refusals the sinks have not finished writing.</summary>
    public async ValueTask DisposeAsync()
    {
        Task[] pending;

        lock (_pendingWrites)
        {
            pending = [.. _pendingWrites];
        }

        // A write never fails: a sink that does is logged.
        await Task.WhenAll(pending);
    }

    // Disposed without waiting, the writes finish on their own.
    public void Dispose()
    {
    }

    /// <summary>
    /// Returns the loader that batches the relation behind <paramref name="key"/> for this request.
    /// </summary>
    internal TLoader GetOrAddLoader<TLoader>(object key, Func<TLoader> create) where TLoader : class
    {
        lock (_loaders)
        {
            if (!_loaders.TryGetValue(key, out var loader))
            {
                _loaders.Add(key, loader = create());
            }

            return (TLoader)loader;
        }
    }

    /// <summary>The number of queries that were executed, including cached ones.</summary>
    public int Queries { get; private set; }

    /// <summary>The bytes Athena scanned for this request.</summary>
    public long DataScannedInBytes { get; private set; }

    public IReadOnlyList<string> QueryExecutionIds
    {
        get
        {
            lock (_sync)
            {
                return [.. _queryExecutionIds];
            }
        }
    }

    /// <summary>
    /// What is left of <see cref="AthenaOptions.MaxScannedBytesPerRequest"/> and not held by a running query
    /// (<see cref="AthenaOptions.ScanEstimate"/>), <c>null</c> when there is no budget. A query that starts now may scan this much.
    /// </summary>
    public long? RemainingScanBudget
    {
        get
        {
            lock (_sync)
            {
                return ScanBudget is { } budget ? Math.Max(0, budget - DataScannedInBytes - _reserved) : null;
            }
        }
    }

    // The bytes the running queries hold of the budget, and the signal that some were given back.
    private long _reserved;
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Holds <paramref name="estimate"/> bytes of the scan budget for a query that is about to start. When they do
    /// not fit into what is left, the query waits until a running query gives its bytes back; when no query is
    /// running, it is refused. A query without an estimate holds nothing, it only needs something to be left.
    /// </summary>
    /// <returns>
    /// The reservation, to be disposed when the query has finished and what it scanned is counted.
    /// Its <see cref="AthenaScanReservation.Limit"/> is what the query may scan.
    /// </returns>
    /// <exception cref="GraphQLException">The estimate exceeds what is left, or the time limit of the request has passed.</exception>
    internal async ValueTask<AthenaScanReservation> ReserveAsync(long? estimate, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task released;

            lock (_sync)
            {
                if (ScanBudget is not { } budget)
                {
                    return new AthenaScanReservation(this, 0, null);
                }

                var left = budget - DataScannedInBytes - _reserved;
                var bytes = estimate is > 0 ? estimate.Value : 0;

                if (left > 0 && bytes <= left)
                {
                    _reserved += bytes;
                    return new AthenaScanReservation(this, bytes, left);
                }

                if (_reserved == 0)
                {
                    throw AthenaException.Create(ErrorBuilder.New()
                        .SetMessage(
                            $"The query is expected to scan {bytes} bytes, the request has {Math.Max(0, left)} bytes "
                            + $"of its budget of {budget} bytes left.")
                        .SetCode(AthenaErrorCodes.ScanBudgetExceeded)
                        .SetExtension("estimatedBytes", bytes)
                        .SetExtension("remainingBytes", Math.Max(0, left))
                        .Build());
                }

                released = _released.Task;
            }

            await WaitForReleaseAsync(released, cancellationToken);
        }
    }

    // The queries that hold bytes end in their own time limits; the request may have one of its own.
    private async Task WaitForReleaseAsync(Task released, CancellationToken cancellationToken)
    {
        if (_deadline is not { } deadline)
        {
            await released.WaitAsync(cancellationToken);
            return;
        }

        var left = deadline - _time.GetUtcNow();

        try
        {
            await released.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, _time, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage(
                    $"The Athena queries of the request have used the {_limits.Timeout!.Value.TotalSeconds:0.###} s it was given: "
                    + "the query waited for running ones to give back the scan budget they hold.")
                .SetCode(AthenaErrorCodes.QueryTimeout)
                .Build());
        }
    }

    internal void Release(long bytes)
    {
        TaskCompletionSource released;

        lock (_sync)
        {
            _reserved -= bytes;
            released = _released;
            _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        released.TrySetResult();
    }

    /// <summary>Adds the bytes of a query that was stopped before it had a result.</summary>
    internal void RecordScanned(long bytes)
    {
        lock (_sync)
        {
            DataScannedInBytes += bytes;
        }
    }

    /// <exception cref="GraphQLException">The request has used up <see cref="AthenaOptions.MaxScannedBytesPerRequest"/>.</exception>
    public void EnsureBudget()
    {
        if (MaxQueries is { } maxQueries && Interlocked.Increment(ref _started) > maxQueries)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The request may not run more than {maxQueries} Athena queries.")
                .SetCode(AthenaErrorCodes.QueryLimitExceeded)
                .Build());
        }

        if (ScanBudget is { } budget && DataScannedInBytes >= budget)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The request has scanned {DataScannedInBytes} bytes, its budget is {budget} bytes.")
                .SetCode(AthenaErrorCodes.ScanBudgetExceeded)
                .Build());
        }
    }

    public void Record(AthenaResultSet result, string? path = null)
    {
        lock (_sync)
        {
            Queries++;
            _details.Add(CreateDetail(result, path));

            // A cached result did not touch Athena, a reused one did not scan anything.
            if (result is { FromCache: false, Statistics: { } statistics })
            {
                DataScannedInBytes += statistics.ReusedPreviousResult ? 0 : statistics.DataScannedInBytes;
                _engineExecutionTimeMs += (long)statistics.EngineExecutionTime.TotalMilliseconds;
                _queryPlanningTimeMs += (long)(statistics.QueryPlanningTime?.TotalMilliseconds ?? 0);
                _serviceProcessingTimeMs += (long)(statistics.ServiceProcessingTime?.TotalMilliseconds ?? 0);

                if (statistics.EngineVersion is { } version)
                {
                    _engineVersions.Add(version);
                }
                _queryExecutionIds.Add(statistics.QueryExecutionId);
            }
        }
    }

    // Where a result came from and what it cost: a result of the cache and one that Athena reused scanned nothing.
    private Dictionary<string, object?> CreateDetail(AthenaResultSet result, string? path)
    {
        var statistics = result.Statistics;
        var source = result.FromCache ? "cache" : statistics is { ReusedPreviousResult: true } ? "reused" : "athena";
        var scanned = source == "athena" ? statistics?.DataScannedInBytes ?? 0 : 0;
        var detail = new Dictionary<string, object?> { ["path"] = path, ["source"] = source };

        if (source != "cache" && statistics is not null)
        {
            detail["queryExecutionId"] = statistics.QueryExecutionId;
        }

        detail["scannedBytes"] = scanned;

        if (result.CachedAt is { } cachedAt)
        {
            detail["ageSeconds"] = (long)Math.Max(0, (_time.GetUtcNow() - cachedAt).TotalSeconds);
        }

        if (result.Stale)
        {
            detail["stale"] = true;
        }

        if (_options.PricePerTerabyte is { } price)
        {
            // Only a query that ran in Athena is billed, and the least it is billed for is the minimum.
            var billed = source == "athena" ? AthenaCost.BilledBytes(scanned, _options.MinBilledBytesPerQuery) : 0;

            _billedBytes += billed;
            detail["billedBytes"] = billed;
            detail["cost"] = AthenaCost.Price(billed, price);
        }

        return detail;
    }

    /// <summary>
    /// The statistics in the form they have in the <c>extensions</c> of the response.
    /// </summary>
    public Dictionary<string, object?> ToExtension()
    {
        lock (_sync)
        {
            var extension = new Dictionary<string, object?>
            {
                ["queries"] = Queries,
                ["dataScannedInBytes"] = DataScannedInBytes,
                ["engineExecutionTimeMs"] = _engineExecutionTimeMs,
                ["queryPlanningTimeMs"] = _queryPlanningTimeMs,
                ["serviceProcessingTimeMs"] = _serviceProcessingTimeMs,
                ["engineVersions"] = new List<string>(_engineVersions),
                ["queryExecutionIds"] = new List<string>(_queryExecutionIds),
                ["queryDetails"] = _details.Select(d => new Dictionary<string, object?>(d)).ToList()
            };

            if (!string.IsNullOrEmpty(_operationHash))
            {
                extension["operationHash"] = _operationHash;
            }

            if (_options.PricePerTerabyte is { } price)
            {
                extension["cost"] = new Dictionary<string, object?>
                {
                    ["currency"] = _options.PriceCurrency,
                    ["billedBytes"] = _billedBytes,
                    ["estimated"] = AthenaCost.Price(_billedBytes, price)
                };
            }

            if (_quotaUsage.Count > 0)
            {
                // What the last check saw plus what this request has added since.
                extension["quota"] = _quotaUsage
                    .Select(u => new Dictionary<string, object?>
                    {
                        ["period"] = u.Period,
                        ["usedBytes"] = u.UsedBytes + _countedSinceCheck,
                        ["limitBytes"] = u.LimitBytes,
                        ["resetsAt"] = u.ResetsAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture)
                    })
                    .ToList();
            }

            return extension;
        }
    }
}

/// <summary>The bytes of the scan budget a running query holds, see <see cref="AthenaRequestScope.ReserveAsync"/>.</summary>
internal sealed class AthenaScanReservation(AthenaRequestScope scope, long bytes, long? limit) : IDisposable
{
    private int _released;

    /// <summary>
    /// What the query may scan: what is left of the budget and not held by other running queries,
    /// <c>null</c> when the request has no budget.
    /// </summary>
    public long? Limit => limit;

    /// <summary>Gives the bytes back, once what the query has scanned is counted.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0 && limit is not null)
        {
            scope.Release(bytes);
        }
    }
}

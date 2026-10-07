using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the Athena queries of one GraphQL request cost so far. Registered as a scoped service.
/// </summary>
public sealed class AthenaRequestScope(
    IOptions<AthenaOptions> options,
    IAthenaPrincipalProvider? principalProvider = null,
    AthenaScanQuotaTracker? quotas = null,
    IAthenaScanQuotaProvider? quotaProvider = null)
{
    /// <summary>The key the scope is stored with in the context data of the request.</summary>
    public const string ContextDataKey = "HotChocolate.Data.Athena.RequestScope";

    private readonly AthenaOptions _options = options.Value;
    private readonly object _sync = new();
    private readonly List<string> _queryExecutionIds = [];
    private long _engineExecutionTimeMs;
    private int _started;

    private readonly Dictionary<object, object> _loaders = [];
    private readonly Lazy<string?> _principal = new(() => principalProvider?.GetPrincipal());

    /// <summary>
    /// The tenant or user the request runs for, <c>null</c> without an <see cref="IAthenaPrincipalProvider"/>.
    /// It is asked once per request.
    /// </summary>
    public string? Principal => _principal.Value;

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
    /// What is left of <see cref="AthenaOptions.MaxScannedBytesPerRequest"/>, <c>null</c> when there is no budget.
    /// A query that starts now may scan this much.
    /// </summary>
    public long? RemainingScanBudget
    {
        get
        {
            lock (_sync)
            {
                return _options.MaxScannedBytesPerRequest is { } budget ? Math.Max(0, budget - DataScannedInBytes) : null;
            }
        }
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
        if (_options.MaxQueriesPerRequest is { } maxQueries && Interlocked.Increment(ref _started) > maxQueries)
        {
            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage($"The request may not run more than {maxQueries} Athena queries.")
                .SetCode(AthenaErrorCodes.QueryLimitExceeded)
                .Build());
        }

        if (_options.MaxScannedBytesPerRequest is { } budget && DataScannedInBytes >= budget)
        {
            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage($"The request has scanned {DataScannedInBytes} bytes, its budget is {budget} bytes.")
                .SetCode(AthenaErrorCodes.ScanBudgetExceeded)
                .Build());
        }
    }

    public void Record(AthenaResultSet result)
    {
        lock (_sync)
        {
            Queries++;

            // A cached result did not touch Athena, a reused one did not scan anything.
            if (result is { FromCache: false, Statistics: { } statistics })
            {
                DataScannedInBytes += statistics.ReusedPreviousResult ? 0 : statistics.DataScannedInBytes;
                _engineExecutionTimeMs += (long)statistics.EngineExecutionTime.TotalMilliseconds;
                _queryExecutionIds.Add(statistics.QueryExecutionId);
            }
        }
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
                ["queryExecutionIds"] = new List<string>(_queryExecutionIds)
            };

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

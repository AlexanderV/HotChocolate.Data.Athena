using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the Athena queries of one GraphQL request cost so far. Registered as a scoped service.
/// </summary>
public sealed class AthenaRequestScope(IOptions<AthenaOptions> options, IAthenaPrincipalProvider? principalProvider = null)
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
            return new Dictionary<string, object?>
            {
                ["queries"] = Queries,
                ["dataScannedInBytes"] = DataScannedInBytes,
                ["engineExecutionTimeMs"] = _engineExecutionTimeMs,
                ["queryExecutionIds"] = new List<string>(_queryExecutionIds)
            };
        }
    }
}

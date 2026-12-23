using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HotChocolate.Data.Athena.Antlr;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Runs identical statements that arrive at the same time only once and, when
/// <see cref="AthenaOptions.CacheDuration"/> is set, keeps the results in memory: at most
/// <see cref="AthenaOptions.CacheMaxEntries"/> results and <see cref="AthenaOptions.CacheMaxBytes"/> of values,
/// the one used longest ago is evicted first, an expired one is removed. The result of a statement that cannot change
/// (<see cref="AthenaStatement.Immutable"/>) does not expire: only the limits push it out (MIX-07). With an
/// <see cref="IAthenaResultStore"/> the results are shared with the other instances of the gateway too (PERF-07): a result that is
/// not in the memory is looked for there before the query runs, and a result that was run is written there. With an
/// <see cref="IAthenaExecutionIndex"/> an instance that has no result reads it from the query another instance ran
/// (PERF-08) instead of starting one. <see cref="IAthenaCacheInvalidator"/> drops what a table or everything holds (PERF-11): the
/// results in the memory at once, the shared layers by the marks of <see cref="IAthenaInvalidationMarks"/>.
/// </summary>
public sealed class CachingAthenaQueryRunner(
    IAthenaQueryRunner inner,
    IOptions<AthenaOptions> options,
    TimeProvider? time = null,
    IEnumerable<IAthenaDiagnosticEventListener>? listeners = null,
    ILogger<CachingAthenaQueryRunner>? logger = null,
    IAthenaResultStore? store = null,
    IAthenaExecutionIndex? index = null,
    IAthenaInvalidationMarks? marks = null,
    AthenaMetricTags? metricTags = null)
    : IAthenaQueryRunner, IAthenaStoredResultRunner, IAthenaJobRunner, IAthenaHistoryRunner, IAthenaPartitionRunner, IAthenaNamedQueryRunner, IAthenaCacheInvalidator
{
    // Expired results are looked for at most this often: every call would walk the whole cache.
    private static readonly TimeSpan s_sweepInterval = TimeSpan.FromSeconds(1);

    private readonly AthenaOptions _options = options.Value;
    private readonly AthenaMetricTags _metricTags = metricTags ?? new AthenaMetricTags(options.Value);
    private readonly ILogger _logger = logger ?? NullLogger<CachingAthenaQueryRunner>.Instance;
    private readonly AthenaDiagnosticEvents _events = new(listeners, logger ?? NullLogger<CachingAthenaQueryRunner>.Instance);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _sync = new();
    private readonly Dictionary<Key, Flight> _flights = [];
    private readonly Dictionary<Key, LinkedListNode<Entry>> _cache = [];

    // When a table was invalidated, and when everything was cleared (PERF-11): what was stored or started before is out of date.
    private readonly Dictionary<string, DateTime> _invalidated = [];
    private DateTime? _clearedAt;

    // The results used most recently first.
    private readonly LinkedList<Entry> _recent = new();
    private long _cachedBytes;

    // A reader may accept an older result than the one that stored it: a result is useless only once it is older
    // than the longest duration a result was stored for.
    private TimeSpan _longestDuration;
    private DateTime _lastSweep;

    /// <summary>The number of results in the cache.</summary>
    internal int CachedCount
    {
        get
        {
            lock (_sync)
            {
                return _cache.Count;
            }
        }
    }

    /// <summary>The invalidations of tables that are still remembered, see <see cref="AthenaCacheInvalidationOptions.MarkLifetime"/>.</summary>
    internal int InvalidationCount
    {
        get
        {
            lock (_sync)
            {
                return _invalidated.Count;
            }
        }
    }

    /// <summary>The memory the values of the cached results take, see <see cref="AthenaOptions.CacheMaxBytes"/>.</summary>
    internal long CachedBytes
    {
        get
        {
            lock (_sync)
            {
                return _cachedBytes;
            }
        }
    }

    public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
    {
        // Callers with different deadlines do not share a run: the shorter one would end it for both.
        // Callers of different principals share nothing: what one may read the other may not.
        // A result is held only by callers that may hold one of its size.
        var key = new Key(
            statement.Principal,
            statement.Sql,
            string.Join('\u001f', statement.Parameters),
            statement.WorkGroup,
            statement.OutputLocation,
            statement.Timeout,
            statement.QueryTimeout,
            statement.MaxRetries,
            statement.ResultReuseMaxAge,
            statement.MaxResultBytes);
        var duration = statement.CacheDuration ?? _options.CacheDuration;
        var flight = (Flight)null!;
        AthenaResultSet? hit = null;
        var joined = false;
        var waiters = 0;

        lock (_sync)
        {
            var now = Now;

            Sweep(now);

            // A result is as fresh as the caller that reads it asks for, whoever stored it. One that cannot change is fresh always.
            // A statement that replaces an expired result does not read the cache.
            if (!statement.Revalidating && _cache.TryGetValue(key, out var cached))
            {
                var entry = cached.Value;
                var fresh = statement.Immutable && entry.Immutable || duration > TimeSpan.Zero && entry.Stored + duration > now;

                // Expired, but within the window the server allows: the result is served and, once in a while, a refresh is asked for.
                var expired = !fresh && !entry.Immutable && duration > TimeSpan.Zero
                    && statement.StaleWhileRevalidate is { } window && entry.Stored + duration + window > now;

                if (fresh || expired)
                {
                    var refresh = expired && !_flights.ContainsKey(key) && (entry.RefreshAsked is not { } asked || asked + _options.RevalidationRetryAfter <= now);

                    if (refresh)
                    {
                        entry.RefreshAsked = now;
                    }

                    _recent.Remove(cached);
                    _recent.AddFirst(cached);

                    hit = entry.Result with { FromCache = true, CachedAt = new DateTimeOffset(DateTime.SpecifyKind(entry.Stored, DateTimeKind.Utc)), Stale = expired, RefreshWanted = refresh };
                }
            }

            if (hit is null)
            {
                joined = _flights.TryGetValue(key, out flight!);

                if (!joined)
                {
                    // The flight is registered before it starts: it removes itself when it is done.
                    flight = new Flight { Tables = statement.Tables, Immutable = statement.Immutable };
                    _flights.Add(key, flight);
                    flight.Task = RunAsync(key, statement, flight, duration, statement.Immutable, now);
                }

                waiters = ++flight.Waiters;
            }
        }

        // The listeners are told outside of the lock: a slow one must not hold the cache.
        if (hit is not null)
        {
            var stored = hit.CachedAt!.Value;

            _events.Raise(
                () => new AthenaCacheHitEvent(Describe(statement), statement.Principal, stored, Now - stored.UtcDateTime, Stale: hit.Stale),
                static (listener, e) => listener.CacheHit(e));
            CountHit(statement, "memory", hit.Stale);

            return hit;
        }

        if (joined)
        {
            _events.Raise(
                () => new AthenaFlightJoinedEvent(Describe(statement), statement.Principal, waiters),
                static (listener, e) => listener.FlightJoined(e));
            AthenaDiagnostics.FlightJoined.Add(1, _metricTags.For(statement));
        }

        try
        {
            var result = await flight.Task.WaitAsync(cancellationToken);

            if (statement.Revalidating)
            {
                _events.Raise(() => new AthenaCacheRevalidatedEvent(Describe(statement), statement.Principal, true, null), static (listener, e) => listener.CacheRevalidated(e));
            }

            return result;
        }
        catch (Exception ex) when (statement.Revalidating && ex is not OperationCanceledException)
        {
            _events.Raise(
                () => new AthenaCacheRevalidatedEvent(Describe(statement), statement.Principal, false, (ex as GraphQLException)?.Errors.FirstOrDefault()?.Code),
                static (listener, e) => listener.CacheRevalidated(e));

            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_sync)
            {
                // The query keeps running for the other waiters.
                if (--flight.Waiters == 0 && !flight.Task.IsCompleted)
                {
                    // Nobody may join a run that is being cancelled: it ends with a cancellation of its own.
                    Unregister(key, flight);
                    flight.Cancel();
                }
            }

            throw;
        }
    }

    // The statement as the logs have it: filter values may be personal data.
    private string Describe(AthenaStatement statement)
        => _options.IncludeValuesInDiagnostics ? statement.Sql : PrestoSqlAntlrProcessor.Redact(statement.Sql);

    // A stored result is the cache of Athena itself: these calls are passed on as they are.
    public Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        => Stored.StartAsync(statement, cancellationToken);

    public Task<AthenaResultPage> ReadAsync(
        string queryExecutionId,
        string? pageToken,
        int maxRows,
        string? principal = null,
        CancellationToken cancellationToken = default)
        => Stored.ReadAsync(queryExecutionId, pageToken, maxRows, principal, cancellationToken);

    // A query that runs on its own is not the business of the cache: these calls are passed on as they are.
    public Task<string> BeginAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        => Jobs.BeginAsync(statement, cancellationToken);

    public Task<AthenaJobState> GetStateAsync(string queryExecutionId, string? principal = null, CancellationToken cancellationToken = default)
        => Jobs.GetStateAsync(queryExecutionId, principal, cancellationToken);

    public Task<AthenaJobState> CancelAsync(string queryExecutionId, string? principal = null, CancellationToken cancellationToken = default)
        => Jobs.CancelAsync(queryExecutionId, principal, cancellationToken);

    // The history of a workgroup is not the business of the cache either.
    public Task<AthenaHistoryPage> ListAsync(AthenaHistoryQuery query, string? principal, CancellationToken cancellationToken = default)
        => History.ListAsync(query, principal, cancellationToken);

    public Task<AthenaRuntimeStatistics> GetRuntimeStatisticsAsync(string queryExecutionId, string? principal, CancellationToken cancellationToken = default)
        => History.GetRuntimeStatisticsAsync(queryExecutionId, principal, cancellationToken);

    public Task<AthenaPartitionTable> GetPartitionTableAsync(AthenaTable table, string? principal, CancellationToken cancellationToken = default)
        => (inner as IAthenaPartitionRunner
            ?? throw new NotSupportedException($"{inner.GetType().Name} cannot read tables: it does not implement {nameof(IAthenaPartitionRunner)}."))
            .GetPartitionTableAsync(table, principal, cancellationToken);

    // The named queries are text, not results: what the gateway reads of them it keeps in its own place (API-27).
    public Task<AthenaNamedQuery?> GetNamedQueryAsync(string namedQueryId, string? principal, CancellationToken cancellationToken = default)
        => NamedQueries.GetNamedQueryAsync(namedQueryId, principal, cancellationToken);

    public Task<IReadOnlyList<AthenaNamedQuery>> FindNamedQueriesAsync(string name, string? workGroup, string? principal, CancellationToken cancellationToken = default)
        => NamedQueries.FindNamedQueriesAsync(name, workGroup, principal, cancellationToken);

    private IAthenaNamedQueryRunner NamedQueries
        => inner as IAthenaNamedQueryRunner
            ?? throw new NotSupportedException($"{inner.GetType().Name} cannot read named queries: it does not implement {nameof(IAthenaNamedQueryRunner)}.");

    private IAthenaHistoryRunner History
        => inner as IAthenaHistoryRunner
            ?? throw new NotSupportedException($"{inner.GetType().Name} cannot read the history: it does not implement {nameof(IAthenaHistoryRunner)}.");

    private IAthenaJobRunner Jobs
        => inner as IAthenaJobRunner
            ?? throw new NotSupportedException($"{inner.GetType().Name} cannot run queries in the background: it does not implement {nameof(IAthenaJobRunner)}.");

    private IAthenaStoredResultRunner Stored
        => inner as IAthenaStoredResultRunner
            ?? throw new NotSupportedException($"{inner.GetType().Name} cannot read stored results: it does not implement {nameof(IAthenaStoredResultRunner)}.");

    private void CountHit(AthenaStatement statement, string source, bool stale)
    {
        var tags = _metricTags.For(statement);

        tags.Add("source", source);
        tags.Add("stale", stale);
        AthenaDiagnostics.CacheHits.Add(1, tags);
    }

    private async Task<AthenaResultSet> RunAsync(Key key, AthenaStatement statement, Flight flight, TimeSpan? duration, bool immutable, DateTime started)
    {
        // Leaves the lock of the caller before the query starts.
        await Task.Yield();

        try
        {
            // The cache the instances share is asked once for the statements that are cached at all.
            var shared = store is not null && (immutable || duration > TimeSpan.Zero);

            if (shared && await ReadSharedAsync(key, statement, duration, immutable, flight.Cancellation.Token) is { } found)
            {
                return found;
            }

            // The query another instance ran holds the result in Athena: it is read from there.
            var indexed = index is not null && inner is IAthenaStoredResultRunner && (immutable || duration > TimeSpan.Zero);

            if (indexed && await ReadIndexedAsync(key, statement, duration, immutable, flight.Cancellation.Token) is { } read)
            {
                if (shared)
                {
                    await WriteSharedAsync(key, read, duration, immutable, flight.Cancellation.Token);
                }

                return read;
            }

            // The cache could have answered, and did not: a refresh of an expired result is not asked of the cache.
            if (!statement.Revalidating && (immutable || duration > TimeSpan.Zero))
            {
                AthenaDiagnostics.CacheMisses.Add(1, _metricTags.For(statement));
            }

            var result = await inner.ExecuteAsync(statement, flight.Cancellation.Token);

            // The data may have changed while the query ran: what it read is for the callers that waited for it, no one else.
            if (IsInvalidated(statement.Tables, immutable, started))
            {
                return result;
            }

            if (immutable)
            {
                Store(key, result, TimeSpan.Zero, immutable: true, tables: statement.Tables);
            }
            else if (duration is { } keep && keep > TimeSpan.Zero)
            {
                Store(key, result, keep, immutable: false, tables: statement.Tables, stale: statement.StaleWhileRevalidate);
            }

            if (shared)
            {
                await WriteSharedAsync(key, result, duration, immutable, flight.Cancellation.Token);
            }

            if (indexed && result.Statistics?.QueryExecutionId is { Length: > 0 } executionId)
            {
                await WriteIndexAsync(key, executionId, duration, immutable, flight.Cancellation.Token);
            }

            return result;
        }
        finally
        {
            lock (_sync)
            {
                Unregister(key, flight);
                flight.Dispose();
            }
        }
    }

    // A store that fails or does not answer in time is no reason to fail a query: the result is read from Athena as before.
    private async Task<AthenaResultSet?> ReadSharedAsync(Key key, AthenaStatement statement, TimeSpan? duration, bool immutable, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = SharedLimit(cancellationToken);
            var entry = await store!.GetAsync(SharedKey(key), limit.Token);

            if (entry is null)
            {
                return null;
            }

            var stored = entry.StoredAt.UtcDateTime;

            // The same freshness as of the cache of the memory: as the reader asks for, whoever stored it.
            if (!(immutable && entry.Immutable || duration > TimeSpan.Zero && stored + duration > Now))
            {
                return null;
            }

            // What was stored before the table was invalidated is out of date, whoever stored it.
            if (await IsInvalidatedSharedAsync(statement.Tables, entry.Immutable && immutable, stored, cancellationToken))
            {
                return null;
            }

            Store(key, entry.Result, duration ?? TimeSpan.Zero, entry.Immutable && immutable, stored, statement.Tables, statement.StaleWhileRevalidate);

            var age = Now - stored;

            _events.Raise(
                () => new AthenaCacheHitEvent(Describe(statement), statement.Principal, entry.StoredAt, age, Distributed: true),
                static (listener, e) => listener.CacheHit(e));
            CountHit(statement, "shared", stale: false);

            return entry.Result with { FromCache = true, CachedAt = entry.StoredAt };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The cache the instances share could not be read, the query runs");

            return null;
        }
    }

    private async Task WriteSharedAsync(Key key, AthenaResultSet result, TimeSpan? duration, bool immutable, CancellationToken cancellationToken)
    {
        var shared = _options.DistributedCache;

        if (AthenaResultSize.Of(result) > (shared.MaxBytes ?? long.MaxValue))
        {
            return;
        }

        try
        {
            using var limit = SharedLimit(cancellationToken);

            await store!.SetAsync(
                SharedKey(key),
                new AthenaStoredResult(result with { FromCache = false, CachedAt = null }, new DateTimeOffset(Now, TimeSpan.Zero), immutable),
                immutable ? null : duration,
                limit.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The result could not be written to the cache the instances share");
        }
    }

    // The rows of the query another instance ran are read page by page with the client of the principal that asks. Whatever goes
    // wrong (the files are gone, the principal may not read them, the result is too big) is a miss: the query runs and says it itself.
    private async Task<AthenaResultSet?> ReadIndexedAsync(Key key, AthenaStatement statement, TimeSpan? duration, bool immutable, CancellationToken cancellationToken)
    {
        try
        {
            AthenaExecutionPointer? pointer;

            using (var limit = IndexLimit(cancellationToken))
            {
                pointer = await index!.GetAsync(SharedKey(key), limit.Token);
            }

            if (pointer is null)
            {
                return null;
            }

            var stored = pointer.StoredAt.UtcDateTime;

            if (!(immutable && pointer.Immutable || duration > TimeSpan.Zero && stored + duration > Now))
            {
                return null;
            }

            if (await IsInvalidatedSharedAsync(statement.Tables, pointer.Immutable && immutable, stored, cancellationToken))
            {
                return null;
            }

            var reader = (IAthenaStoredResultRunner)inner;
            var maxBytes = statement.MaxResultBytes ?? _options.MaxResultBytes ?? long.MaxValue;
            var rows = new List<IReadOnlyList<string?>>();
            IReadOnlyList<string>? columns = null;
            IReadOnlyList<AthenaColumnInfo>? columnInfo = null;
            long bytes = 0;
            string? token = null;

            do
            {
                var page = await reader.ReadAsync(pointer.QueryExecutionId, token, AthenaResultPage.MaxRows, statement.Principal, cancellationToken);

                columns ??= page.Result.Columns;
                columnInfo ??= page.Result.ColumnInfo;

                foreach (var row in page.Result.Rows)
                {
                    bytes += AthenaResultSize.Of(row);
                    rows.Add(row);
                }

                if (bytes > maxBytes)
                {
                    return null;
                }

                token = page.NextToken;
            }
            while (token is not null);

            var result = new AthenaResultSet(columns ?? [], rows) { ColumnInfo = columnInfo };

            Store(key, result, duration ?? TimeSpan.Zero, pointer.Immutable && immutable, stored, statement.Tables, statement.StaleWhileRevalidate);

            var age = Now - stored;

            _events.Raise(
                () => new AthenaCacheHitEvent(Describe(statement), statement.Principal, pointer.StoredAt, age, Distributed: true),
                static (listener, e) => listener.CacheHit(e));
            CountHit(statement, "index", stale: false);

            return result with { FromCache = true, CachedAt = pointer.StoredAt };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The result another instance ran could not be read, the query runs");

            return null;
        }
    }

    private async Task WriteIndexAsync(Key key, string executionId, TimeSpan? duration, bool immutable, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = IndexLimit(cancellationToken);

            await index!.SetAsync(
                SharedKey(key),
                new AthenaExecutionPointer(executionId, new DateTimeOffset(Now, TimeSpan.Zero), immutable),
                immutable ? null : duration,
                limit.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The query could not be written to the index of executions");
        }
    }

    private CancellationTokenSource IndexLimit(CancellationToken cancellationToken)
        => Limit(cancellationToken, _options.ExecutionIndex.Timeout);

    private CancellationTokenSource SharedLimit(CancellationToken cancellationToken)
        => Limit(cancellationToken, _options.DistributedCache.Timeout);

    private static CancellationTokenSource Limit(CancellationToken cancellationToken, TimeSpan timeout)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        if (timeout != Timeout.InfiniteTimeSpan)
        {
            limit.CancelAfter(timeout);
        }

        return limit;
    }

    // What makes a statement the same one for every instance is what makes it the same one for this one; the principal is part of it.
    private static string SharedKey(Key key)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(
            '\u001e',
            "v1",
            key.Principal ?? "\u0000",
            key.Sql,
            key.Parameters,
            key.WorkGroup ?? "\u0000",
            key.OutputLocation ?? "\u0000",
            key.Timeout?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "\u0000",
            key.QueryTimeout?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "\u0000",
            key.MaxRetries?.ToString(CultureInfo.InvariantCulture) ?? "\u0000",
            key.ResultReuseMaxAge?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "\u0000",
            key.MaxResultBytes?.ToString(CultureInfo.InvariantCulture) ?? "\u0000"))));

    // A cancelled flight may already have been replaced by the flight of a later caller.
    private void Unregister(Key key, Flight flight)
    {
        if (_flights.TryGetValue(key, out var registered) && ReferenceEquals(registered, flight))
        {
            _flights.Remove(key);
        }
    }

    private void Store(Key key, AthenaResultSet result, TimeSpan duration, bool immutable, DateTime? stored = null, IReadOnlyList<string>? tables = null, TimeSpan? stale = null)
    {
        var size = AthenaResultSize.Of(result);

        lock (_sync)
        {
            var now = Now;

            // A result that never expires says nothing of how long the others may be kept; one that is served expired is kept as long.
            var useful = duration + (stale ?? TimeSpan.Zero);

            if (useful > _longestDuration)
            {
                _longestDuration = useful;
            }

            if (_cache.TryGetValue(key, out var replaced))
            {
                Remove(replaced);
            }

            // A result that alone takes more than the cache may hold would only push the others out.
            if (size > _options.CacheMaxBytes)
            {
                return;
            }

            _cache[key] = _recent.AddFirst(new Entry(key, result, stored ?? now, size, immutable, tables));
            _cachedBytes += size;

            Sweep(now);

            while (_cache.Count > Math.Max(1, _options.CacheMaxEntries) || _cachedBytes > _options.CacheMaxBytes)
            {
                Remove(_recent.Last!);
            }
        }
    }

    public async Task<AthenaCacheInvalidation> InvalidateTableAsync(string table, CancellationToken cancellationToken = default)
    {
        var name = AthenaTableNames.Normalize(table);
        int dropped;
        DateTime at;

        lock (_sync)
        {
            at = Now;
            _invalidated[name] = at;

            // A statement that comes now must not join a run that began before: it would read what the table held then.
            foreach (var flight in _flights.Where(f => !f.Value.Immutable && Reads(f.Value.Tables, name)).ToList())
            {
                _flights.Remove(flight.Key);
            }

            dropped = 0;

            for (var node = _recent.Last; node is not null;)
            {
                var previous = node.Previous;

                if (!node.Value.Immutable && Reads(node.Value.Tables, name))
                {
                    Remove(node);
                    dropped++;
                }

                node = previous;
            }
        }

        var shared = await MarkSharedAsync(name, at, cancellationToken);

        _events.Raise(() => new AthenaCacheInvalidatedEvent(name, dropped, shared), static (listener, e) => listener.CacheInvalidated(e));

        return new AthenaCacheInvalidation(dropped, shared);
    }

    public async Task<AthenaCacheInvalidation> ClearAsync(CancellationToken cancellationToken = default)
    {
        int dropped;
        DateTime at;

        lock (_sync)
        {
            at = Now;
            _clearedAt = at;
            dropped = _cache.Count;
            _cache.Clear();
            _recent.Clear();
            _cachedBytes = 0;
            _flights.Clear();
        }

        var shared = await MarkSharedAsync(AthenaTableNames.All, at, cancellationToken);

        _events.Raise(() => new AthenaCacheInvalidatedEvent(null, dropped, shared), static (listener, e) => listener.CacheInvalidated(e));

        return new AthenaCacheInvalidation(dropped, shared);
    }

    // The shared layers cannot be searched by a table: they are told when, and what they stored before is not read. A mark that
    // cannot be written fails the call, so that the one who invalidates knows the shared layers may still hold the old results.
    private async Task<bool> MarkSharedAsync(string name, DateTime at, CancellationToken cancellationToken)
    {
        if (marks is null)
        {
            return false;
        }

        using var limit = Limit(cancellationToken, _options.Invalidation.Timeout);

        await marks.MarkAsync(name, new DateTimeOffset(at, TimeSpan.Zero), limit.Token);

        return true;
    }

    private static bool Reads(IReadOnlyList<string>? tables, string name)
        => tables is null || tables.Any(table => AthenaTableNames.Matches(name, table));

    // Whether something that was stored or started at `since` is out of date: the cache was cleared, or a table it reads was
    // invalidated, since. A result that cannot change is out of date only after the whole cache was cleared.
    private bool IsInvalidated(IReadOnlyList<string>? tables, bool immutable, DateTime since)
    {
        lock (_sync)
        {
            if (_clearedAt >= since)
            {
                return true;
            }

            return !immutable && _invalidated.Any(mark => mark.Value >= since && Reads(tables, mark.Key));
        }
    }

    // The same for what a shared layer holds: the marks of the other instances count too. Whatever goes wrong with the marks makes
    // the result a miss: a result that may be out of date is not served.
    private async Task<bool> IsInvalidatedSharedAsync(IReadOnlyList<string>? tables, bool immutable, DateTime stored, CancellationToken cancellationToken)
    {
        if (IsInvalidated(tables, immutable, stored))
        {
            return true;
        }

        if (marks is null)
        {
            return false;
        }

        // The tables of a result that cannot change do not matter; a statement that does not know its tables answers to the whole cache only.
        var names = immutable || tables is null
            ? [AthenaTableNames.All]
            : tables.SelectMany(AthenaTableNames.Names).Append(AthenaTableNames.All).Distinct().ToList();

        using var limit = Limit(cancellationToken, _options.Invalidation.Timeout);

        return await marks.LatestAsync(names, limit.Token) is { } mark && mark.UtcDateTime >= stored;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // Called under the lock.
    private void Sweep(DateTime now)
    {
        if (now - _lastSweep < s_sweepInterval)
        {
            return;
        }

        _lastSweep = now;

        // A mark is of use for as long as something older than it may be stored.
        foreach (var mark in _invalidated.Where(mark => mark.Value + _options.Invalidation.MarkLifetime <= now).ToList())
        {
            _invalidated.Remove(mark.Key);
        }

        for (var node = _recent.Last; node is not null;)
        {
            var previous = node.Previous;

            if (!node.Value.Immutable && node.Value.Stored + _longestDuration <= now)
            {
                Remove(node);
            }

            node = previous;
        }
    }

    // Called under the lock.
    private void Remove(LinkedListNode<Entry> node)
    {
        _recent.Remove(node);
        _cache.Remove(node.Value.Key);
        _cachedBytes -= node.Value.Size;
    }

    private sealed record Entry(Key Key, AthenaResultSet Result, DateTime Stored, long Size, bool Immutable, IReadOnlyList<string>? Tables)
    {
        // When a refresh of the result was last asked for, see AthenaOptions.StaleWhileRevalidate.
        public DateTime? RefreshAsked { get; set; }
    }

    private sealed record Key(
        string? Principal,
        string Sql,
        string Parameters,
        string? WorkGroup,
        string? OutputLocation,
        TimeSpan? Timeout,
        TimeSpan? QueryTimeout,
        int? MaxRetries,
        TimeSpan? ResultReuseMaxAge,
        long? MaxResultBytes);

    private sealed class Flight
    {
        public Task<AthenaResultSet> Task { get; set; } = null!;

        public CancellationTokenSource Cancellation { get; } = new();

        public int Waiters { get; set; }

        // What the statement reads, to tell whether an invalidation concerns the run (PERF-11).
        public IReadOnlyList<string>? Tables { get; init; }

        public bool Immutable { get; init; }

        private bool _disposed;

        // Both are called under the lock of the runner: a waiter may cancel after the run has finished.
        public void Cancel()
        {
            if (!_disposed)
            {
                Cancellation.Cancel();
            }
        }

        public void Dispose()
        {
            _disposed = true;
            Cancellation.Dispose();
        }
    }
}

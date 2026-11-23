using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Runs identical statements that arrive at the same time only once and, when
/// <see cref="AthenaOptions.CacheDuration"/> is set, keeps the results in memory.
/// </summary>
public sealed class CachingAthenaQueryRunner(IAthenaQueryRunner inner, IOptions<AthenaOptions> options)
    : IAthenaQueryRunner, IAthenaStoredResultRunner
{
    private readonly AthenaOptions _options = options.Value;
    private readonly object _sync = new();
    private readonly Dictionary<Key, Flight> _flights = [];
    private readonly Dictionary<Key, (AthenaResultSet Result, DateTime Stored)> _cache = [];
    private readonly Queue<Key> _cacheOrder = new();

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
            statement.Timeout,
            statement.QueryTimeout,
            statement.MaxRetries,
            statement.ResultReuseMaxAge,
            statement.MaxResultBytes);
        var duration = statement.CacheDuration ?? _options.CacheDuration;
        Flight flight;

        lock (_sync)
        {
            // A result is as fresh as the caller that reads it asks for, whoever stored it.
            if (duration > TimeSpan.Zero && _cache.TryGetValue(key, out var cached) && cached.Stored + duration > DateTime.UtcNow)
            {
                return cached.Result with { FromCache = true };
            }

            if (!_flights.TryGetValue(key, out flight!))
            {
                // The flight is registered before it starts: it removes itself when it is done.
                flight = new Flight();
                _flights.Add(key, flight);
                flight.Task = RunAsync(key, statement, flight, duration > TimeSpan.Zero);
            }

            flight.Waiters++;
        }

        try
        {
            return await flight.Task.WaitAsync(cancellationToken);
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

    private IAthenaStoredResultRunner Stored
        => inner as IAthenaStoredResultRunner
            ?? throw new NotSupportedException($"{inner.GetType().Name} cannot read stored results: it does not implement {nameof(IAthenaStoredResultRunner)}.");

    private async Task<AthenaResultSet> RunAsync(Key key, AthenaStatement statement, Flight flight, bool store)
    {
        // Leaves the lock of the caller before the query starts.
        await Task.Yield();

        try
        {
            var result = await inner.ExecuteAsync(statement, flight.Cancellation.Token);

            if (store)
            {
                Store(key, result, DateTime.UtcNow);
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

    // A cancelled flight may already have been replaced by the flight of a later caller.
    private void Unregister(Key key, Flight flight)
    {
        if (_flights.TryGetValue(key, out var registered) && ReferenceEquals(registered, flight))
        {
            _flights.Remove(key);
        }
    }

    private void Store(Key key, AthenaResultSet result, DateTime stored)
    {
        lock (_sync)
        {
            if (!_cache.ContainsKey(key))
            {
                _cacheOrder.Enqueue(key);
            }

            _cache[key] = (result, stored);

            while (_cache.Count > Math.Max(1, _options.CacheMaxEntries))
            {
                _cache.Remove(_cacheOrder.Dequeue());
            }
        }
    }

    private sealed record Key(
        string? Principal,
        string Sql,
        string Parameters,
        string? WorkGroup,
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

using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// A result as the store of the gateway keeps it (<see cref="IAthenaResultStore"/>).
/// </summary>
/// <param name="Result">The result.</param>
/// <param name="StoredAt">When the gateway stored it: how fresh a reader finds it is counted from here.</param>
/// <param name="Immutable">The statement cannot change its result (<see cref="AthenaStatement.Immutable"/>).</param>
public sealed record AthenaStoredResult(AthenaResultSet Result, DateTimeOffset StoredAt, bool Immutable);

/// <summary>
/// The cache of results the instances of the gateway share (PERF-07): what one instance stored another reads without a query.
/// The cache in the memory of the instance stays in front of it. The key is made by the gateway from the statement and the
/// principal, it is opaque for the store.
/// </summary>
public interface IAthenaResultStore
{
    /// <summary>The result stored for the key, <c>null</c> when there is none.</summary>
    Task<AthenaStoredResult?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Stores the result.</summary>
    /// <param name="key">The key.</param>
    /// <param name="entry">The result.</param>
    /// <param name="lifetime">How long the store keeps it; <c>null</c> for a result that does not expire.</param>
    /// <param name="cancellationToken">The token.</param>
    Task SetAsync(string key, AthenaStoredResult entry, TimeSpan? lifetime, CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="IAthenaResultStore"/> over an <see cref="IDistributedCache"/> (Redis, SQL Server, ...): the result is kept as JSON,
/// the key is prefixed with <see cref="AthenaDistributedCacheOptions.KeyPrefix"/>. A result that does not expire is kept for
/// <see cref="AthenaDistributedCacheOptions.ImmutableLifetime"/>.
/// </summary>
public sealed class DistributedAthenaResultStore(
    IDistributedCache cache,
    IOptions<AthenaOptions> options,
    ILogger<DistributedAthenaResultStore>? logger = null) : IAthenaResultStore
{
    // The layout of what is stored: an entry of another layout is not read.
    private const int Version = 1;

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.General);

    private readonly AthenaDistributedCacheOptions _options = options.Value.DistributedCache;
    private readonly ILogger _logger = logger ?? NullLogger<DistributedAthenaResultStore>.Instance;

    public async Task<AthenaStoredResult?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var bytes = await cache.GetAsync(_options.KeyPrefix + key, cancellationToken);

        if (bytes is null)
        {
            return null;
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(bytes, s_json);

            return envelope is { Version: Version, Result: not null }
                ? new AthenaStoredResult(envelope.Result, envelope.StoredAt, envelope.Immutable)
                : null;
        }
        catch (JsonException ex)
        {
            // An entry that cannot be read is a miss: the query runs and writes it again.
            _logger.LogWarning(ex, "A result in the distributed cache could not be read and is ignored");

            return null;
        }
    }

    public Task SetAsync(string key, AthenaStoredResult entry, TimeSpan? lifetime, CancellationToken cancellationToken = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(Version, entry.StoredAt, entry.Immutable, entry.Result), s_json);

        return cache.SetAsync(
            _options.KeyPrefix + key,
            bytes,
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = lifetime ?? _options.ImmutableLifetime },
            cancellationToken);
    }

    private sealed record Envelope(int Version, DateTimeOffset StoredAt, bool Immutable, AthenaResultSet? Result);
}

/// <summary>
/// Which query in Athena holds the result of a statement (<see cref="IAthenaExecutionIndex"/>).
/// </summary>
/// <param name="QueryExecutionId">The query whose stored result is read with <c>GetQueryResults</c>.</param>
/// <param name="StoredAt">When the query had its result; how fresh a reader finds it is counted from here.</param>
/// <param name="Immutable">The statement cannot change its result (<see cref="AthenaStatement.Immutable"/>).</param>
public sealed record AthenaExecutionPointer(string QueryExecutionId, DateTimeOffset StoredAt, bool Immutable);

/// <summary>
/// What the instances of the gateway share about the statements that ran (PERF-08): not the rows, only which query in Athena
/// holds them. An instance that does not have the result reads it from that query, with the client of the principal that asks,
/// and starts nothing. The key is made by the gateway from the statement and the principal, it is opaque for the index.
/// </summary>
public interface IAthenaExecutionIndex
{
    /// <summary>The query that holds the result of the statement, <c>null</c> when there is none.</summary>
    Task<AthenaExecutionPointer?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Remembers the query.</summary>
    /// <param name="key">The key.</param>
    /// <param name="pointer">The query.</param>
    /// <param name="lifetime">How long the index keeps it; <c>null</c> for a result that does not expire.</param>
    /// <param name="cancellationToken">The token.</param>
    Task SetAsync(string key, AthenaExecutionPointer pointer, TimeSpan? lifetime, CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="IAthenaExecutionIndex"/> over an <see cref="IDistributedCache"/>: a few dozen bytes of JSON for a statement,
/// the key is prefixed with <see cref="AthenaExecutionIndexOptions.KeyPrefix"/>.
/// </summary>
public sealed class DistributedAthenaExecutionIndex(
    IDistributedCache cache,
    IOptions<AthenaOptions> options,
    ILogger<DistributedAthenaExecutionIndex>? logger = null) : IAthenaExecutionIndex
{
    // The layout of what is stored: an entry of another layout is not read.
    private const int Version = 1;

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.General);

    private readonly AthenaExecutionIndexOptions _options = options.Value.ExecutionIndex;
    private readonly ILogger _logger = logger ?? NullLogger<DistributedAthenaExecutionIndex>.Instance;

    public async Task<AthenaExecutionPointer?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var bytes = await cache.GetAsync(_options.KeyPrefix + key, cancellationToken);

        if (bytes is null)
        {
            return null;
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(bytes, s_json);

            return envelope is { Version: Version, QueryExecutionId.Length: > 0 }
                ? new AthenaExecutionPointer(envelope.QueryExecutionId, envelope.StoredAt, envelope.Immutable)
                : null;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "An entry in the index of executions could not be read and is ignored");

            return null;
        }
    }

    public Task SetAsync(string key, AthenaExecutionPointer pointer, TimeSpan? lifetime, CancellationToken cancellationToken = default)
        => cache.SetAsync(
            _options.KeyPrefix + key,
            JsonSerializer.SerializeToUtf8Bytes(new Envelope(Version, pointer.QueryExecutionId, pointer.StoredAt, pointer.Immutable), s_json),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = lifetime ?? _options.ImmutableLifetime },
            cancellationToken);

    private sealed record Envelope(int Version, string QueryExecutionId, DateTimeOffset StoredAt, bool Immutable);
}

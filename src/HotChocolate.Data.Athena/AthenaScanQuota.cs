using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The bytes a principal may have Athena scan per calendar day and month (UTC); <c>null</c> is no limit.
/// </summary>
public sealed record AthenaScanQuota(long? DailyBytes, long? MonthlyBytes);

/// <summary>
/// Gives a principal a quota of its own instead of <see cref="AthenaOptions.DailyScanQuota"/> and
/// <see cref="AthenaOptions.MonthlyScanQuota"/>. Registered as a scoped service, see <c>AddAthenaScanQuota</c>.
/// </summary>
public interface IAthenaScanQuotaProvider
{
    /// <param name="principal">The principal of the request, <c>null</c> when it has none.</param>
    /// <returns>The quota, or <c>null</c> to keep the quota of the options.</returns>
    AthenaScanQuota? GetQuota(string? principal);
}

/// <summary>
/// Keeps the counters of the scan quotas. The default keeps them in the memory of the process.
/// </summary>
public interface IAthenaQuotaStore
{
    /// <summary>Returns the bytes counted under <paramref name="key"/>, zero when there are none.</summary>
    ValueTask<long> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds <paramref name="bytes"/> to the counter <paramref name="key"/> and returns the new value.
    /// The counter may be forgotten after <paramref name="expiresAt"/>.
    /// </summary>
    ValueTask<long> AddAsync(string key, long bytes, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);
}

/// <summary>A period of a scan quota and what is used of it.</summary>
/// <param name="Period"><c>DAY</c> or <c>MONTH</c>.</param>
/// <param name="UsedBytes">The bytes scanned in the period so far.</param>
/// <param name="LimitBytes">The quota of the period.</param>
/// <param name="ResetsAt">The beginning of the next period.</param>
public sealed record AthenaScanQuotaUsage(string Period, long UsedBytes, long LimitBytes, DateTimeOffset ResetsAt)
{
    public long RemainingBytes => Math.Max(0, LimitBytes - UsedBytes);
}

internal sealed class DelegateAthenaScanQuotaProvider(Func<string?, IServiceProvider, AthenaScanQuota?> resolve, IServiceProvider services)
    : IAthenaScanQuotaProvider
{
    public AthenaScanQuota? GetQuota(string? principal) => resolve(principal, services);
}

/// <summary>
/// Counters in the memory of this process: a gateway with several instances gives every instance a quota of its own.
/// </summary>
public sealed class MemoryAthenaQuotaStore(TimeProvider? timeProvider = null) : IAthenaQuotaStore
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Counter> _counters = new(StringComparer.Ordinal);
    private long _nextSweep;

    public ValueTask<long> GetAsync(string key, CancellationToken cancellationToken = default)
        => new(_counters.TryGetValue(key, out var counter) && counter.ExpiresAt > _time.GetUtcNow() ? Interlocked.Read(ref counter.Bytes) : 0);

    public ValueTask<long> AddAsync(string key, long bytes, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();

        Sweep(now);

        while (true)
        {
            var counter = _counters.GetOrAdd(key, _ => new Counter(expiresAt));

            if (counter.ExpiresAt > now)
            {
                return new(Interlocked.Add(ref counter.Bytes, bytes));
            }

            // The counter of a period that is over: the key is used again only when periods are that short.
            _counters.TryRemove(new KeyValuePair<string, Counter>(key, counter));
        }
    }

    // The keys name their period, so old counters are never read again: they are only removed, once an hour.
    private void Sweep(DateTimeOffset now)
    {
        var next = Interlocked.Read(ref _nextSweep);

        if (now.UtcTicks < next || Interlocked.CompareExchange(ref _nextSweep, now.AddHours(1).UtcTicks, next) != next)
        {
            return;
        }

        foreach (var counter in _counters)
        {
            if (counter.Value.ExpiresAt <= now)
            {
                _counters.TryRemove(counter);
            }
        }
    }

    private sealed class Counter(DateTimeOffset expiresAt)
    {
        public long Bytes;

        public DateTimeOffset ExpiresAt { get; } = expiresAt;
    }
}

/// <summary>
/// Counters in an <see cref="IDistributedCache"/>, shared by the instances of the gateway. The cache has no
/// atomic increment: instances that finish queries of one principal at the same moment may lose one of the
/// additions. A store that must not lose any implements <see cref="IAthenaQuotaStore"/> over a counter
/// of its database.
/// </summary>
public sealed class DistributedCacheAthenaQuotaStore(IDistributedCache cache) : IAthenaQuotaStore
{
    private const string Prefix = "athena:quota:";

    // Within one process additions to a counter do not overtake each other.
    private readonly SemaphoreSlim _write = new(1, 1);

    public async ValueTask<long> GetAsync(string key, CancellationToken cancellationToken = default)
        => await cache.GetAsync(Prefix + key, cancellationToken) is { Length: sizeof(long) } value
            ? BinaryPrimitives.ReadInt64LittleEndian(value)
            : 0;

    public async ValueTask<long> AddAsync(string key, long bytes, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        await _write.WaitAsync(cancellationToken);

        try
        {
            var total = await GetAsync(key, cancellationToken) + bytes;
            var value = new byte[sizeof(long)];

            BinaryPrimitives.WriteInt64LittleEndian(value, total);
            await cache.SetAsync(
                Prefix + key,
                value,
                new DistributedCacheEntryOptions { AbsoluteExpiration = expiresAt },
                cancellationToken);

            return total;
        }
        finally
        {
            _write.Release();
        }
    }
}

/// <summary>
/// Counts what the principals have Athena scan and refuses queries of a principal whose quota is used up.
/// </summary>
public sealed class AthenaScanQuotaTracker(
    IOptions<AthenaOptions> options,
    IAthenaQuotaStore store,
    ILogger<AthenaScanQuotaTracker>? logger = null,
    TimeProvider? timeProvider = null)
{
    private readonly AthenaOptions _options = options.Value;
    private readonly ILogger _logger = logger ?? NullLogger<AthenaScanQuotaTracker>.Instance;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    // Callers that shared one run of a statement all report its bytes.
    private readonly ConcurrentDictionary<string, byte> _counted = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _countedOrder = new();

    /// <summary>
    /// Returns what <paramref name="principal"/> has used of its quota in the current day and month;
    /// a period without a quota is left out.
    /// </summary>
    /// <param name="principal">The principal, <c>null</c> for the requests that have none: they share one counter.</param>
    /// <param name="quota">The quota of the principal instead of the one in the options.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async ValueTask<IReadOnlyList<AthenaScanQuotaUsage>> GetUsageAsync(
        string? principal,
        AthenaScanQuota? quota = null,
        CancellationToken cancellationToken = default)
    {
        var usage = new List<AthenaScanQuotaUsage>(2);

        foreach (var period in Periods(principal, quota))
        {
            usage.Add(new AthenaScanQuotaUsage(
                period.Name,
                await store.GetAsync(period.Key, cancellationToken),
                period.Limit,
                period.End));
        }

        return usage;
    }

    /// <summary>
    /// Checks the quota before a query starts and returns the usage it was checked against.
    /// </summary>
    /// <exception cref="GraphQLException">A quota is used up, or the counters cannot be read.</exception>
    internal async ValueTask<IReadOnlyList<AthenaScanQuotaUsage>> EnsureAsync(
        string? principal,
        AthenaScanQuota? quota,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AthenaScanQuotaUsage> usage;

        try
        {
            usage = await GetUsageAsync(principal, quota, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "The scan quota counters cannot be read");

            if (_options.AllowQueriesWithoutQuotaStore)
            {
                return [];
            }

            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The scan quota cannot be checked, try again later.")
                .SetCode(AthenaErrorCodes.RequestFailed)
                .SetException(ex)
                .Build());
        }

        if (usage.FirstOrDefault(u => u.UsedBytes >= u.LimitBytes) is { } exceeded)
        {
            throw Exceeded(exceeded);
        }

        return usage;
    }

    /// <summary>Counts <paramref name="bytes"/> the query <paramref name="queryExecutionId"/> of <paramref name="principal"/> has scanned.</summary>
    internal async ValueTask ChargeAsync(string? principal, AthenaScanQuota? quota, long bytes, string? queryExecutionId)
    {
        if (bytes <= 0 || !Periods(principal, quota).Any())
        {
            return;
        }

        if (queryExecutionId is not null)
        {
            if (!_counted.TryAdd(queryExecutionId, 0))
            {
                return;
            }

            _countedOrder.Enqueue(queryExecutionId);

            while (_countedOrder.Count > 10_000 && _countedOrder.TryDequeue(out var old))
            {
                _counted.TryRemove(old, out _);
            }
        }

        foreach (var period in Periods(principal, quota))
        {
            try
            {
                // The counter outlives its period a little: clocks of instances differ.
                await store.AddAsync(period.Key, bytes, period.End.AddHours(1));
            }
            catch (Exception ex)
            {
                // The data is read and paid for: the request does not fail because it could not be counted.
                _logger.LogError(ex, "{Bytes} scanned bytes could not be counted against the scan quota", bytes);
            }
        }
    }

    internal static AthenaException Exceeded(AthenaScanQuotaUsage usage)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage(
                $"The {(usage.Period == "DAY" ? "daily" : "monthly")} scan quota of {usage.LimitBytes} bytes is used up. "
                + $"It resets at {usage.ResetsAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}.")
            .SetCode(AthenaErrorCodes.QuotaExceeded)
            .SetExtension("period", usage.Period)
            .SetExtension("limitBytes", usage.LimitBytes)
            .SetExtension("usedBytes", usage.UsedBytes)
            .SetExtension("resetsAt", usage.ResetsAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))
            .Build());

    private IEnumerable<(string Name, string Key, long Limit, DateTimeOffset End)> Periods(string? principal, AthenaScanQuota? quota)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        // The length of the name keeps `a` + `b:c` apart from `a:b` + `c`; requests without a principal share `-`.
        var owner = principal is null ? "-" : $"{principal.Length.ToString(CultureInfo.InvariantCulture)}:{principal}";

        if ((quota is null ? _options.DailyScanQuota : quota.DailyBytes) is { } daily)
        {
            var day = new DateTimeOffset(now.Date, TimeSpan.Zero);

            yield return ("DAY", $"{owner}:d:{day:yyyy-MM-dd}", daily, day.AddDays(1));
        }

        if ((quota is null ? _options.MonthlyScanQuota : quota.MonthlyBytes) is { } monthly)
        {
            var month = new DateTimeOffset(new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc), TimeSpan.Zero);

            yield return ("MONTH", $"{owner}:m:{month:yyyy-MM}", monthly, month.AddMonths(1));
        }
    }
}

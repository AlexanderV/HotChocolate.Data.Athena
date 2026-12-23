using System.Diagnostics;

namespace HotChocolate.Data.Athena;

/// <summary>
/// How many calls per second a kind of calls to the Athena API may make, see <see cref="AthenaApiRateLimits"/>.
/// </summary>
public sealed class AthenaApiRate
{
    /// <summary>The calls per second the gateway lets through in the long run, more than 0.</summary>
    public double CallsPerSecond { get; set; }

    /// <summary>
    /// The calls that may go at once after a pause, at least 1: the size of the bucket. Athena quotas have a burst too.
    /// </summary>
    public int Burst { get; set; } = 1;
}

/// <summary>
/// The limits the gateway puts on its own calls to the Athena API, a token bucket for each kind: Athena limits
/// the kinds by different quotas (per account and region, and the quota can be raised), and a call it throttles
/// costs a retry with a pause. <c>null</c>, the default, does not limit the kind. The limits are shared by every
/// principal of the gateway.
/// </summary>
public sealed class AthenaApiRateLimits
{
    /// <summary><c>StartQueryExecution</c>.</summary>
    public AthenaApiRate? Start { get; set; }

    /// <summary><c>GetQueryExecution</c> and <c>BatchGetQueryExecution</c>: the polls for the state of a query.</summary>
    public AthenaApiRate? Status { get; set; }

    /// <summary><c>GetQueryResults</c>.</summary>
    public AthenaApiRate? Results { get; set; }

    /// <summary>The rest: <c>StopQueryExecution</c>, <c>ListQueryExecutions</c>, <c>GetQueryRuntimeStatistics</c>, <c>GetNamedQuery</c>, <c>ListNamedQueries</c>, <c>BatchGetNamedQuery</c>.</summary>
    public AthenaApiRate? Other { get; set; }
}

/// <summary>The kinds of calls of the gateway to the Athena API: those <see cref="AthenaApiRateLimits"/> and <see cref="IAthenaCallPolicy"/> tell apart.</summary>
public enum AthenaApiCall
{
    /// <summary><c>StartQueryExecution</c>.</summary>
    Start,

    /// <summary><c>GetQueryExecution</c> and <c>BatchGetQueryExecution</c>: the polls for the state of a query.</summary>
    Status,

    /// <summary><c>GetQueryResults</c>.</summary>
    Results,

    /// <summary>The rest: <c>StopQueryExecution</c>, <c>ListQueryExecutions</c>, <c>GetQueryRuntimeStatistics</c>, <c>GetTableMetadata</c>, <c>GetNamedQuery</c>, <c>ListNamedQueries</c>, <c>BatchGetNamedQuery</c>.</summary>
    Other
}

/// <summary>
/// A token bucket: the bucket holds up to <see cref="AthenaApiRate.Burst"/> calls and gets
/// <see cref="AthenaApiRate.CallsPerSecond"/> of them back every second. A call takes a token; when there is none,
/// the call has its place in line and waits for the time its token comes. The calls that wait are served in the order
/// they came.
/// </summary>
internal sealed class AthenaApiRateLimiter
{
    private readonly object _sync = new();
    private readonly double _rate;
    private readonly double _burst;
    private readonly Func<long> _ticks;
    private double _tokens;
    private long _last;

    public AthenaApiRateLimiter(AthenaApiRate rate, Func<long>? ticks = null)
    {
        _rate = rate.CallsPerSecond;
        _burst = rate.Burst;
        _ticks = ticks ?? Stopwatch.GetTimestamp;
        _tokens = _burst;
        _last = _ticks();
    }

    /// <summary>
    /// Takes a token and says how long the call has to wait for it; zero when the bucket had one. A call that does
    /// not wait after all (it was cancelled) gives the token back with <see cref="Release"/>.
    /// </summary>
    public TimeSpan Reserve()
    {
        lock (_sync)
        {
            var now = _ticks();

            // A bucket holds no more than its size, however long nobody called.
            _tokens = Math.Min(_burst, _tokens + ((now - _last) / (double)Stopwatch.Frequency * _rate));
            _last = now;
            _tokens -= 1;

            return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / _rate);
        }
    }

    public void Release()
    {
        lock (_sync)
        {
            _tokens = Math.Min(_burst, _tokens + 1);
        }
    }

    /// <summary>Waits for a token. <c>true</c>: the call had to wait.</summary>
    public async Task<bool> WaitAsync(CancellationToken cancellationToken)
    {
        var wait = Reserve();

        if (wait <= TimeSpan.Zero)
        {
            return false;
        }

        try
        {
            await Task.Delay(wait, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Release();
            throw;
        }

        return true;
    }
}

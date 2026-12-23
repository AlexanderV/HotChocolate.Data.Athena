using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Receives what happens to the queries of the gateway: the way <c>IExecutionDiagnosticEventListener</c> receives what happens
/// to the requests of Hot Chocolate (HC-09). Add a listener with <c>AddAthenaDiagnosticListener</c>; any number of them may be added,
/// each gets every event. <see cref="AthenaDiagnosticEventListener"/> has an empty method for each event.
/// </summary>
/// <remarks>
/// The methods are called by the thread that runs the query, from many threads at once: they have to be quick and safe for
/// threads. A method that throws is logged and does not touch the query or the other listeners.
/// </remarks>
public interface IAthenaDiagnosticEventListener
{
    /// <summary>Athena accepted the statement. It is called for every attempt: a restart is another start.</summary>
    void QueryStarted(AthenaQueryStartedEvent e);

    /// <summary>The query has ended, whatever the outcome. It is called once for a query, however many attempts it took.</summary>
    void QueryCompleted(AthenaQueryCompletedEvent e);

    /// <summary>The query failed with an error Athena allows to repeat, and the gateway starts it again.</summary>
    void QueryRetried(AthenaQueryRetriedEvent e);

    /// <summary>A call to the API of Athena was held back, by Athena or by the rate limit of the gateway.</summary>
    void ApiThrottled(AthenaApiThrottledEvent e);

    /// <summary>The result was taken from the cache of results.</summary>
    void CacheHit(AthenaCacheHitEvent e);

    /// <summary>The statement joined an identical one that was already running, instead of starting a query of its own.</summary>
    void FlightJoined(AthenaFlightJoinedEvent e);

    /// <summary>The circuit breaker (<see cref="AthenaOptions.CircuitBreaker"/>) changed its state.</summary>
    void CircuitStateChanged(AthenaCircuitStateChangedEvent e);

    /// <summary>The cache was invalidated by a table or cleared (<see cref="IAthenaCacheInvalidator"/>).</summary>
    void CacheInvalidated(AthenaCacheInvalidatedEvent e);

    /// <summary>An expired result that was served was refreshed in the background, or the refresh failed (<see cref="AthenaOptions.StaleWhileRevalidate"/>).</summary>
    void CacheRevalidated(AthenaCacheRevalidatedEvent e);

    /// <summary>The cache warmer ran an operation, see <see cref="IAthenaCacheWarmer"/> (PERF-13).</summary>
    void CacheWarmed(AthenaCacheWarmedEvent e);

    /// <summary>
    /// A query reached a threshold of <see cref="AthenaOptions.SlowQueries"/>: it took long, scanned much or costs much (OBS-08). It is called
    /// once for a query, with the thresholds it reached in <see cref="AthenaSlowQueryEvent.Exceeded"/>. A result of the cache of the gateway
    /// and a statement that joined a run are no query of their own, so they are not told. The method has an empty body, so that a listener
    /// written before it keeps compiling.
    /// </summary>
    void SlowQuery(AthenaSlowQueryEvent e)
    {
    }
}

/// <summary>A listener of which an override of the events it needs is enough.</summary>
public abstract class AthenaDiagnosticEventListener : IAthenaDiagnosticEventListener
{
    /// <inheritdoc />
    public virtual void QueryStarted(AthenaQueryStartedEvent e)
    {
    }

    /// <inheritdoc />
    public virtual void QueryCompleted(AthenaQueryCompletedEvent e)
    {
    }

    /// <inheritdoc />
    public virtual void QueryRetried(AthenaQueryRetriedEvent e)
    {
    }

    /// <inheritdoc />
    public virtual void ApiThrottled(AthenaApiThrottledEvent e)
    {
    }

    /// <inheritdoc />
    public virtual void CacheHit(AthenaCacheHitEvent e)
    {
    }

    /// <inheritdoc />
    public virtual void CircuitStateChanged(AthenaCircuitStateChangedEvent e)
    {
    }

    /// <inheritdoc />
    public virtual void FlightJoined(AthenaFlightJoinedEvent e)
    {
    }

    /// <inheritdoc />
    public virtual void CacheInvalidated(AthenaCacheInvalidatedEvent e)
    {
    }

    /// <inheritdoc />
    public virtual void CacheRevalidated(AthenaCacheRevalidatedEvent e)
    {
    }

    /// <inheritdoc />
    public virtual void CacheWarmed(AthenaCacheWarmedEvent e)
    {
    }

    /// <inheritdoc />
    public virtual void SlowQuery(AthenaSlowQueryEvent e)
    {
    }
}

/// <summary>How a query ended.</summary>
public enum AthenaQueryOutcome
{
    /// <summary>Athena ran the query and the result was read.</summary>
    Succeeded,

    /// <summary>The query, or the gateway on the way to it, ended with an error.</summary>
    Failed,

    /// <summary>The time ran out: the statement's own (<see cref="AthenaOptions.TotalTimeout"/>) or that of a run (<see cref="AthenaOptions.QueryTimeout"/>).</summary>
    TimedOut,

    /// <summary>The caller cancelled the query.</summary>
    Cancelled
}

/// <summary>Who held a call to the API back.</summary>
public enum AthenaThrottleSource
{
    /// <summary>Athena answered that there are too many requests, and the call is repeated after a pause.</summary>
    Athena,

    /// <summary>The call waited for its place under the rate limit of the gateway (<see cref="AthenaOptions.ApiRateLimits"/>).</summary>
    Gateway
}

/// <summary>Athena accepted a statement.</summary>
/// <param name="Sql">The statement as the logs have it: the values are <c>?</c> unless <see cref="AthenaOptions.IncludeValuesInDiagnostics"/> is on.</param>
/// <param name="Principal">The principal the statement runs for, <c>null</c> for the gateway itself.</param>
/// <param name="WorkGroup">The workgroup, <c>null</c> when Athena chooses it.</param>
/// <param name="QueryExecutionId">The id Athena gave the query.</param>
/// <param name="Attempt">The number of the attempt, 0 for the first.</param>
public sealed record AthenaQueryStartedEvent(string Sql, string? Principal, string? WorkGroup, string QueryExecutionId, int Attempt);

/// <summary>A query has ended.</summary>
/// <param name="Sql">The statement, see <see cref="AthenaQueryStartedEvent.Sql"/>.</param>
/// <param name="Principal">The principal the statement ran for.</param>
/// <param name="Outcome">How the query ended.</param>
/// <param name="Duration">The time from the statement entering the gateway to the end, the wait in the queue included.</param>
/// <param name="Attempts">How many times Athena accepted the statement: 0 when the query never got to Athena, 2 after one restart.</param>
/// <param name="QueryExecutionId">The id of the last attempt, <c>null</c> without one.</param>
/// <param name="DataScannedInBytes">The bytes the successful query scanned; 0 for a query that failed.</param>
/// <param name="ReusedPreviousResult">Athena answered with the result of an earlier query (<see cref="AthenaOptions.ResultReuseMaxAge"/>).</param>
/// <param name="ErrorCode">The code of the error (<see cref="AthenaErrorCodes"/>) of a query that did not succeed.</param>
public sealed record AthenaQueryCompletedEvent(
    string Sql,
    string? Principal,
    AthenaQueryOutcome Outcome,
    TimeSpan Duration,
    int Attempts,
    string? QueryExecutionId,
    long DataScannedInBytes,
    bool ReusedPreviousResult,
    string? ErrorCode);

/// <summary>A query that failed with a retryable error is started again.</summary>
/// <param name="QueryExecutionId">The id of the attempt that failed.</param>
/// <param name="Attempt">The number of the attempt that failed, 0 for the first.</param>
/// <param name="Delay">The pause before the next attempt.</param>
/// <param name="Reason">What Athena says about the failure; it may name tables and paths, so it belongs to the server only.</param>
public sealed record AthenaQueryRetriedEvent(string QueryExecutionId, int Attempt, TimeSpan Delay, string Reason);

/// <summary>A call to the API was held back.</summary>
/// <param name="Call">The kind of the call: <c>start</c>, <c>status</c>, <c>results</c> or <c>other</c>, the tag of <c>athena.api.rate_limited</c>.</param>
/// <param name="Source">Who held it back.</param>
/// <param name="Attempt">The number of the call that was held back, 0 for the first.</param>
/// <param name="Delay">The pause before the call is repeated, or the time it waited under the rate limit.</param>
/// <param name="GaveUp">Athena throttled the call so often that the gateway stops repeating it: the call ends with <see cref="AthenaErrorCodes.Throttled"/>.</param>
public sealed record AthenaApiThrottledEvent(string Call, AthenaThrottleSource Source, int Attempt, TimeSpan Delay, bool GaveUp);

/// <summary>The circuit breaker changed its state.</summary>
/// <param name="State">The new state.</param>
/// <param name="PreviousState">The state before.</param>
/// <param name="Failures">The queries in a row that failed to bring it to <see cref="AthenaCircuitState.Open"/>; 0 when it closed.</param>
/// <param name="OpenFor">How long the circuit stays open, <c>null</c> when it does not open.</param>
public sealed record AthenaCircuitStateChangedEvent(AthenaCircuitState State, AthenaCircuitState PreviousState, int Failures, TimeSpan? OpenFor);

/// <summary>The cache was invalidated by a table or cleared.</summary>
/// <param name="Table">The table, as it was normalized (<c>sales.orders</c>); <c>null</c> when the whole cache was cleared.</param>
/// <param name="Entries">The results that were dropped from the memory of this instance.</param>
/// <param name="Shared">The shared layers were told (a mark was written, see <see cref="IAthenaInvalidationMarks"/>).</param>
public sealed record AthenaCacheInvalidatedEvent(string? Table, int Entries, bool Shared);

/// <summary>An expired result that was served (<see cref="AthenaOptions.StaleWhileRevalidate"/>) was refreshed, or the refresh failed.</summary>
/// <param name="Sql">The statement, see <see cref="AthenaQueryStartedEvent.Sql"/>.</param>
/// <param name="Principal">The principal whose result it is.</param>
/// <param name="Succeeded">The new result is in the cache.</param>
/// <param name="ErrorCode">The <see cref="AthenaErrorCodes"/> value of the failure, <c>null</c> when there is none or it has no code.</param>
public sealed record AthenaCacheRevalidatedEvent(string Sql, string? Principal, bool Succeeded, string? ErrorCode);

/// <summary>The cache warmer ran an operation for the cache of the gateway (<see cref="IAthenaCacheWarmer"/>).</summary>
/// <param name="Operation">The name of the operation, see <see cref="AthenaWarmupOperation.Name"/>.</param>
/// <param name="Refresh">The results were asked for fresh (a scheduled run), not read from the cache first (the run at the start).</param>
/// <param name="Succeeded">The operation answered without errors.</param>
/// <param name="ErrorCode">The code of the first error, <c>null</c> when there is none or it has no code.</param>
/// <param name="Duration">How long the operation took.</param>
public sealed record AthenaCacheWarmedEvent(string Operation, bool Refresh, bool Succeeded, string? ErrorCode, TimeSpan Duration);

/// <summary>A result came from the cache.</summary>
/// <param name="Sql">The statement, see <see cref="AthenaQueryStartedEvent.Sql"/>.</param>
/// <param name="Principal">The principal that asked.</param>
/// <param name="CachedAt">When the result was stored.</param>
/// <param name="Age">How old the result is.</param>
/// <param name="Distributed">The result came from the cache the instances share (<see cref="IAthenaResultStore"/>), not from the memory of this instance.</param>
/// <param name="Stale">The result is older than the cache term and was served in the window of <see cref="AthenaOptions.StaleWhileRevalidate"/>.</param>
public sealed record AthenaCacheHitEvent(string Sql, string? Principal, DateTimeOffset CachedAt, TimeSpan Age, bool Distributed = false, bool Stale = false);

/// <summary>A statement joined a query that was running already.</summary>
/// <param name="Sql">The statement, see <see cref="AthenaQueryStartedEvent.Sql"/>.</param>
/// <param name="Principal">The principal that asked.</param>
/// <param name="Waiters">How many callers wait for the query now, the one that joined included.</param>
public sealed record AthenaFlightJoinedEvent(string Sql, string? Principal, int Waiters);

/// <summary>Tells the listeners; nothing is built when there are none.</summary>
internal sealed class AthenaDiagnosticEvents(IEnumerable<IAthenaDiagnosticEventListener>? listeners, ILogger logger)
{
    private readonly IAthenaDiagnosticEventListener[] _listeners = listeners?.ToArray() ?? [];

    public void Raise<TEvent>(Func<TEvent> create, Action<IAthenaDiagnosticEventListener, TEvent> notify)
        where TEvent : class
    {
        if (_listeners.Length == 0)
        {
            return;
        }

        var e = create();

        foreach (var listener in _listeners)
        {
            try
            {
                notify(listener, e);
            }
            catch (Exception ex)
            {
                // A listener of the server is not allowed to take a query of a client down with it.
                logger.LogWarning(ex, "The diagnostic listener {Listener} failed on {Event}", listener.GetType().Name, typeof(TEvent).Name);
            }
        }
    }
}

/// <summary>Registers the listeners of the diagnostic events of the gateway.</summary>
public static class AthenaDiagnosticListenerExtensions
{
    /// <summary>
    /// Adds <typeparamref name="TListener"/> to the listeners of the diagnostic events (HC-09). One instance serves the whole
    /// application, so it may not depend on the services of a request.
    /// </summary>
    public static IServiceCollection AddAthenaDiagnosticListener<TListener>(this IServiceCollection services)
        where TListener : class, IAthenaDiagnosticEventListener
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAthenaDiagnosticEventListener, TListener>());

        return services;
    }

    /// <summary>Adds <paramref name="listener"/> to the listeners of the diagnostic events, see <see cref="AddAthenaDiagnosticListener{TListener}"/>.</summary>
    public static IServiceCollection AddAthenaDiagnosticListener(this IServiceCollection services, IAthenaDiagnosticEventListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);

        return services.AddSingleton(listener);
    }
}

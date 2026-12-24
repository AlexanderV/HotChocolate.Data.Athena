using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Amazon.Athena.Model;
using Amazon.Runtime;
using HotChocolate;

namespace HotChocolate.Data.Athena;

/// <summary>The state of the circuit breaker of the gateway (PERF-05).</summary>
public enum AthenaCircuitState
{
    /// <summary>Queries go to Athena.</summary>
    Closed,

    /// <summary>Athena failed so often that the gateway refuses new queries for a while, without asking it.</summary>
    Open,

    /// <summary>The break is over: one query is let through to see whether Athena has recovered.</summary>
    HalfOpen
}

/// <summary>
/// Stops sending queries to Athena after it failed several times in a row (PERF-05), so that a service that is down is not
/// hit by every request and the requests do not wait for their own failure. After <see cref="AthenaCircuitBreakerOptions.BreakDuration"/>
/// one query is let through; when it succeeds the circuit closes, when it fails it stays open for another break.
/// </summary>
internal sealed class AthenaCircuitBreaker
{
    private readonly object _sync = new();
    private readonly AthenaCircuitBreakerOptions _options;
    private readonly TimeProvider _time;
    private readonly Action<AthenaCircuitStateChangedEvent> _changed;
    private AthenaCircuitState _state;
    private int _failures;
    private DateTimeOffset _openUntil;
    private bool _probing;

    public AthenaCircuitBreaker(AthenaCircuitBreakerOptions options, TimeProvider? time, Action<AthenaCircuitStateChangedEvent> changed)
    {
        _options = options;
        _time = time ?? TimeProvider.System;
        _changed = changed;
    }

    public AthenaCircuitState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// What a query would meet now, without taking part: the readiness check (OBS-11) reads it and must neither move the circuit nor take the
    /// place of the query that tries after the break. An open circuit whose break is over is told as half-open: the next query is the one
    /// that tries.
    /// </summary>
    public AthenaCircuitStatus Peek()
    {
        lock (_sync)
        {
            if (_state != AthenaCircuitState.Open)
            {
                return new AthenaCircuitStatus(_state, null);
            }

            var left = _openUntil - _time.GetUtcNow();

            return left > TimeSpan.Zero
                ? new AthenaCircuitStatus(AthenaCircuitState.Open, left)
                : new AthenaCircuitStatus(AthenaCircuitState.HalfOpen, null);
        }
    }

    /// <summary>A place for a query that needs none: the gateway has no circuit breaker.</summary>
    public static Permit None { get; } = new(null, false);

    /// <summary>Lets the query in, or refuses it with <see cref="AthenaErrorCodes.CircuitOpen"/>.</summary>
    public Permit Enter()
    {
        AthenaCircuitStateChangedEvent? changed = null;
        Permit permit;

        lock (_sync)
        {
            switch (_state)
            {
                case AthenaCircuitState.Closed:
                    permit = new Permit(this, false);
                    break;

                case AthenaCircuitState.Open:
                    var left = _openUntil - _time.GetUtcNow();

                    if (left > TimeSpan.Zero)
                    {
                        throw Refused(left);
                    }

                    // The break is over: this query is the one that tries.
                    changed = Move(AthenaCircuitState.HalfOpen);
                    _probing = true;
                    permit = new Permit(this, true);
                    break;

                default:
                    if (_probing)
                    {
                        throw Refused(null);
                    }

                    _probing = true;
                    permit = new Permit(this, true);
                    break;
            }
        }

        Raise(changed);

        return permit;
    }

    /// <summary>Whether a failure means that Athena or the way to it is down, and not that the query or the caller is wrong.</summary>
    public static bool IsServiceFailure(Exception exception)
    {
        if (exception is GraphQLException graphQl)
        {
            var error = graphQl.Errors[0];

            return error.Code is AthenaErrorCodes.Throttled or AthenaErrorCodes.ServiceError
                || error.Exception is AthenaQueryException { Retryable: true };
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is InternalServerException
                or AmazonServiceException { StatusCode: >= HttpStatusCode.InternalServerError }
                or HttpRequestException or SocketException or IOException or TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether Athena answered: its answer may be an error of the query or a rejected call (an unknown workgroup, no access),
    /// but it was running. Whether the answer is a failure of the service is asked first, with <see cref="IsServiceFailure"/>.
    /// </summary>
    public static bool IsAnswer(Exception exception)
        => exception is Amazon.Athena.AmazonAthenaException
            || exception is GraphQLException graphQl && graphQl.Errors[0].Code is not AthenaErrorCodes.QueryTimeout;

    private AthenaException Refused(TimeSpan? retryAfter)
    {
        var builder = ErrorBuilder.New()
            .SetMessage("Athena is not answering, the gateway does not send queries to it for a while. Try again later.")
            .SetCode(AthenaErrorCodes.CircuitOpen);

        if (retryAfter is { } wait)
        {
            builder.SetExtension("retryAfterSeconds", (int)Math.Ceiling(wait.TotalSeconds));
        }

        return AthenaException.Create(builder.Build());
    }

    private void Succeeded(bool probe)
    {
        AthenaCircuitStateChangedEvent? changed = null;

        lock (_sync)
        {
            if (probe)
            {
                _probing = false;

                if (_state == AthenaCircuitState.HalfOpen)
                {
                    changed = Move(AthenaCircuitState.Closed);
                }
            }
            else if (_state == AthenaCircuitState.Closed)
            {
                _failures = 0;
            }
        }

        Raise(changed);
    }

    private void Failed(bool probe)
    {
        AthenaCircuitStateChangedEvent? changed = null;

        lock (_sync)
        {
            if (probe)
            {
                _probing = false;

                if (_state == AthenaCircuitState.HalfOpen)
                {
                    changed = Move(AthenaCircuitState.Open);
                }
            }
            else if (_state == AthenaCircuitState.Closed && ++_failures >= _options.FailureThreshold)
            {
                changed = Move(AthenaCircuitState.Open);
            }
        }

        Raise(changed);
    }

    private void Released(bool probe)
    {
        if (probe)
        {
            lock (_sync)
            {
                _probing = false;
            }
        }
    }

    // Called under the lock.
    private AthenaCircuitStateChangedEvent Move(AthenaCircuitState to)
    {
        var from = _state;
        _state = to;

        if (to == AthenaCircuitState.Open)
        {
            _openUntil = _time.GetUtcNow() + _options.BreakDuration;
        }

        var failures = _failures;

        if (to != AthenaCircuitState.Open)
        {
            _failures = 0;
        }

        return new AthenaCircuitStateChangedEvent(to, from, to == AthenaCircuitState.Closed ? 0 : failures, to == AthenaCircuitState.Open ? _options.BreakDuration : null);
    }

    private void Raise(AthenaCircuitStateChangedEvent? changed)
    {
        if (changed is not null)
        {
            _changed(changed);
        }
    }

    /// <summary>The place of one query; it is settled once, what follows is ignored.</summary>
    public sealed class Permit
    {
        private readonly AthenaCircuitBreaker? _breaker;
        private readonly bool _probe;
        private int _settled;

        internal Permit(AthenaCircuitBreaker? breaker, bool probe)
        {
            _breaker = breaker;
            _probe = probe;
        }

        /// <summary>Athena answered.</summary>
        public void Succeeded()
        {
            if (_breaker is not null && Interlocked.Exchange(ref _settled, 1) == 0)
            {
                _breaker.Succeeded(_probe);
            }
        }

        /// <summary>Athena is down.</summary>
        public void Failed()
        {
            if (_breaker is not null && Interlocked.Exchange(ref _settled, 1) == 0)
            {
                _breaker.Failed(_probe);
            }
        }

        /// <summary>The query told nothing about Athena: it was cancelled or the gateway stopped it.</summary>
        public void Released()
        {
            if (_breaker is not null && Interlocked.Exchange(ref _settled, 1) == 0)
            {
                _breaker.Released(_probe);
            }
        }
    }
}

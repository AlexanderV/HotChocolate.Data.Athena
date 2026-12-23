using HotChocolate.Data.Athena.Antlr;

namespace HotChocolate.Data.Athena;

/// <summary>The query the readiness check runs in every workgroup (OBS-11), and what a good answer is.</summary>
internal static class AthenaProbe
{
    public const string Sql = "SELECT 1";

    /// <summary>The one value of the one row a good answer has.</summary>
    public const string Answer = "1";

    /// <summary>The comment in front of the query, so that it is found in the history of Athena and in CloudTrail.</summary>
    public const string Attribution = "/* athena-gateway probe=readiness */";

    /// <summary>
    /// The statement as the guard of the gateway renders it: the probe is a single query like any other the gateway sends, and a guard
    /// that would refuse it stops the check at once instead of failing it quietly.
    /// </summary>
    public static readonly string GuardedSql = PrestoSqlAntlrProcessor.ValidateAndOptimize(Sql);
}

/// <summary>The state of the circuit breaker as a probe sees it; reading it changes nothing.</summary>
/// <param name="State">
/// <see cref="AthenaCircuitState.Open"/> while queries are refused; <see cref="AthenaCircuitState.HalfOpen"/> also when the break is over and
/// no query has tried yet (the circuit moves only when a query comes); <see cref="AthenaCircuitState.Closed"/>.
/// </param>
/// <param name="RetryAfter">How long the circuit stays open; <c>null</c> unless it is.</param>
internal readonly record struct AthenaCircuitStatus(AthenaCircuitState State, TimeSpan? RetryAfter);

public sealed partial class AthenaQueryRunner
{
    /// <summary>The state of the circuit breaker for the readiness check; <c>null</c> without one.</summary>
    internal AthenaCircuitStatus? CircuitStatus => _breaker?.Peek();

    /// <summary>
    /// Runs the probe of the readiness check in <paramref name="workGroup"/> and returns its answer. It is a start, a wait and a read like
    /// the run of any query, but it is not a query of a user: it does not ask the circuit breaker (it neither opens nor closes it, and it
    /// does not take the place of the query that tries after a break), takes no place in the queue (a busy gateway is not an unready one),
    /// is not counted by <c>athena.queries</c>, is not told to the diagnostic listeners and is never restarted. The cache of the gateway is
    /// not in front of it: it is the runner that is called, not <see cref="IAthenaQueryRunner"/>.
    /// </summary>
    /// <param name="workGroup">The workgroup to run in.</param>
    /// <param name="timeout">The time one run in Athena may take.</param>
    /// <param name="cancellationToken">Stops the wait and the query.</param>
    internal async Task<AthenaResultSet> ProbeAsync(string workGroup, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var statement = new AthenaStatement(AthenaProbe.GuardedSql, [])
        {
            Probe = true,
            WorkGroup = workGroup,
            Attribution = AthenaProbe.Attribution,
            QueryTimeout = timeout,
            MaxRetries = 0,
            // The result of an earlier probe would prove nothing.
            ResultReuseMaxAge = TimeSpan.Zero,
            // One row of one value: more is not read.
            MaxResultBytes = 1024
        };

        // The client of the gateway, not that of a principal: the health of the gateway does not depend on who asks.
        using var lease = Rent(null);

        return await ExecuteWithRestartsAsync(lease.Client, statement, readRows: true, new Run(), cancellationToken);
    }
}

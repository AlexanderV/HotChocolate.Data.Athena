using System.Globalization;
using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The tags the checks of <c>AddAthenaLiveness</c> and <c>AddAthenaReadiness</c> carry (OBS-11), for the predicate of the
/// endpoints an orchestrator calls: <c>/health/live</c> runs the checks tagged <see cref="Live"/>, <c>/health/ready</c> those
/// tagged <see cref="Ready"/>.
/// </summary>
public static class AthenaHealthTags
{
    /// <summary>The check says whether the gateway itself runs; it calls no one.</summary>
    public const string Live = "live";

    /// <summary>The check says whether the gateway can serve queries: Athena answers in every workgroup the gateway uses.</summary>
    public const string Ready = "ready";
}

/// <summary>How far the readiness check goes (<see cref="AthenaHealthOptions.Depth"/>).</summary>
public enum AthenaReadinessDepth
{
    /// <summary>
    /// <c>GetWorkGroup</c> for every workgroup the gateway uses: the credentials, the region, the permission to read the workgroup and
    /// its state. One light call of the API for each workgroup; no query.
    /// </summary>
    WorkGroups,

    /// <summary>
    /// <see cref="WorkGroups"/> and a <c>SELECT 1</c> in every workgroup that is enabled: Athena also accepts the query, writes the
    /// result where the gateway says and lets the gateway read it. It scans nothing.
    /// </summary>
    Query
}

/// <summary>
/// The settings of the readiness check (<see cref="AthenaOptions.Health"/>, OBS-11). Only the server has them: what a probe asks and how long
/// its answer is kept does not depend on a request.
/// </summary>
public sealed class AthenaHealthOptions
{
    /// <summary>How far a probe goes. <see cref="AthenaReadinessDepth.Query"/> by default.</summary>
    public AthenaReadinessDepth Depth { get; set; } = AthenaReadinessDepth.Query;

    /// <summary>
    /// How long the answer "ready" is kept: probes inside that time get it without a call to AWS. 30 seconds by default;
    /// zero asks Athena for every probe (probes that come at the same time still share one check).
    /// </summary>
    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long an answer that is not "ready" (a workgroup that is not enabled, a call or a probe query that failed) is kept. Shorter by
    /// default, 5 seconds, so that the recovery is seen soon and a failing Athena is still not asked by every probe.
    /// </summary>
    public TimeSpan FailureCacheDuration { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long one check, all its workgroups together, may take. A check that does not end in time is a failure, and a probe query
    /// that is still running is stopped. 10 seconds by default.
    /// </summary>
    public TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>Says that the gateway runs. It calls nobody: a restart cannot help when Athena is down.</summary>
internal sealed class AthenaLivenessCheck : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(HealthCheckResult.Healthy("The gateway is running."));
}

internal enum AthenaReadinessKind
{
    Healthy,
    Degraded,

    /// <summary>The status of a failure is the one the registration says (<see cref="HealthCheckRegistration.FailureStatus"/>).</summary>
    Failed
}

/// <summary>What a readiness check found, in the form that is kept for the window of the cache.</summary>
internal sealed record AthenaReadinessReport(
    AthenaReadinessKind Kind,
    string Description,
    IReadOnlyDictionary<string, object> Data,
    Exception? Exception,
    DateTimeOffset CheckedAt)
{
    /// <summary>The report was kept from an earlier check.</summary>
    public bool Cached { get; init; }
}

/// <summary>The readiness check as the health checks of ASP.NET Core see it; what it says comes from <see cref="AthenaReadiness"/>.</summary>
internal sealed class AthenaReadinessCheck(AthenaReadiness readiness) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var report = await readiness.CheckAsync(cancellationToken);
        var status = report.Kind switch
        {
            AthenaReadinessKind.Healthy => HealthStatus.Healthy,
            AthenaReadinessKind.Degraded => HealthStatus.Degraded,
            _ => context.Registration.FailureStatus
        };
        var data = new Dictionary<string, object>(report.Data)
        {
            ["cached"] = report.Cached,
            ["checkedAt"] = report.CheckedAt.ToString("o", CultureInfo.InvariantCulture)
        };

        return new HealthCheckResult(status, report.Description, report.Exception, data);
    }
}

/// <summary>
/// The deep check of readiness (OBS-11): every workgroup the gateway uses (<see cref="AthenaWorkGroups"/>) is read with
/// <c>GetWorkGroup</c> and, with <see cref="AthenaReadinessDepth.Query"/>, answers a <c>SELECT 1</c>. What AWS said is kept for
/// <see cref="AthenaHealthOptions.CacheDuration"/> (<see cref="AthenaHealthOptions.FailureCacheDuration"/> when it was not good) and shared
/// by the probes that arrive meanwhile and by every registration of the check, so that an orchestrator that asks often does not spend
/// the quota of calls. The circuit breaker of the gateway is no part of what is kept: it is read at every probe, costs no call
/// and decides before Athena is asked.
/// </summary>
internal sealed class AthenaReadiness
{
    private readonly IAmazonAthena _athena;
    private readonly AthenaOptions _options;
    private readonly AthenaQueryRunner? _runner;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly object _sync = new();
    private readonly string? _setupError;
    private Entry? _entry;
    private Task<Entry>? _running;

    public AthenaReadiness(
        IAmazonAthena athena,
        IOptions<AthenaOptions> options,
        AthenaQueryRunner? runner,
        TimeProvider? time = null,
        ILogger<AthenaReadiness>? logger = null)
    {
        _athena = athena;
        _options = options.Value;
        _runner = runner;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger<AthenaReadiness>.Instance;

        if (runner is null && _options.Health.Depth == AthenaReadinessDepth.Query)
        {
            // Said by every probe: a health check that throws is a page with an error, not an answer.
            _setupError = "The readiness check runs a probe query through the gateway: call AddAthenaGateway, or set "
                + $"{nameof(AthenaOptions.Health)}.{nameof(AthenaHealthOptions.Depth)} to {nameof(AthenaReadinessDepth.WorkGroups)}.";
            _logger.LogError("{Error}", _setupError);
        }
    }

    /// <summary>
    /// Says whether the gateway is ready. Never throws because of Athena: what is wrong is the answer. The caller may stop waiting
    /// (<paramref name="cancellationToken"/>); the check that is running goes on for the others.
    /// </summary>
    public async Task<AthenaReadinessReport> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (_setupError is not null)
        {
            return new AthenaReadinessReport(
                AthenaReadinessKind.Failed,
                _setupError,
                new Dictionary<string, object>(),
                new InvalidOperationException(_setupError),
                _time.GetUtcNow());
        }

        // Read at every probe: it costs no call, and a good answer in the cache must not hide an open circuit.
        var circuit = _runner?.CircuitStatus;

        if (circuit is { State: AthenaCircuitState.Open } open)
        {
            return CircuitOpen(open);
        }

        var (task, cached) = Begin();
        var entry = await task.WaitAsync(cancellationToken);
        var report = entry.Report with { Cached = cached };

        return circuit is { } status ? WithCircuit(report, status) : report;
    }

    private (Task<Entry> Task, bool Cached) Begin()
    {
        var now = _time.GetUtcNow();

        lock (_sync)
        {
            if (_entry is { } entry && now < entry.ExpiresAt)
            {
                return (Task.FromResult(entry), true);
            }

            // Probes that come while a check runs wait for it instead of starting their own.
            _running ??= Task.Run(RunAsync);

            return (_running, false);
        }
    }

    private async Task<Entry> RunAsync()
    {
        AthenaReadinessReport report;

        try
        {
            report = await CheckWorkGroupsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The Athena readiness check failed unexpectedly");
            report = new AthenaReadinessReport(
                AthenaReadinessKind.Failed,
                "The readiness check failed.",
                new Dictionary<string, object>(),
                ex,
                default);
        }

        lock (_sync)
        {
            var now = _time.GetUtcNow();
            var health = _options.Health;
            var window = report.Kind == AthenaReadinessKind.Healthy ? health.CacheDuration : health.FailureCacheDuration;
            var entry = new Entry(report with { CheckedAt = now }, now + window);

            _entry = entry;
            _running = null;

            return entry;
        }
    }

    private async Task<AthenaReadinessReport> CheckWorkGroupsAsync()
    {
        var health = _options.Health;
        var names = AthenaWorkGroups.Used(_options);

        using var deadline = new CancellationTokenSource(health.ProbeTimeout, _time);
        var outcomes = await Task.WhenAll(names.Select(name => CheckWorkGroupAsync(name, deadline.Token)));

        var details = _options.IncludeErrorDetails;
        var data = new Dictionary<string, object>
        {
            ["depth"] = health.Depth == AthenaReadinessDepth.Query ? "query" : "workgroups",
            ["workGroups"] = names.Count
        };

        if (details)
        {
            // The names of the workgroups and the texts of AWS are for the server: the page of a health check is often public.
            foreach (var outcome in outcomes)
            {
                data[$"workGroup:{outcome.Name}"] = outcome.State;
            }
        }

        var bad = outcomes.Where(o => o.Kind != AthenaReadinessKind.Healthy).ToList();

        if (bad.Count == 0)
        {
            var ran = health.Depth == AthenaReadinessDepth.Query;
            var text = names.Count == 1
                ? $"The workgroup is enabled{(ran ? " and runs queries" : string.Empty)}."
                : $"All {names.Count} workgroups are enabled{(ran ? " and run queries" : string.Empty)}.";

            return new AthenaReadinessReport(AthenaReadinessKind.Healthy, text, data, null, default);
        }

        _logger.LogWarning("The Athena readiness check found: {Findings}", string.Join(" ", bad.Select(b => b.Detail)));

        var description = names.Count == 1
            ? details ? bad[0].Detail : bad[0].Text
            : $"{bad.Count} of {names.Count} workgroups are not ready."
                + (details ? " " + string.Join(" ", bad.Select(b => b.Detail)) : string.Empty);
        var kind = bad.Any(b => b.Kind == AthenaReadinessKind.Failed) ? AthenaReadinessKind.Failed : AthenaReadinessKind.Degraded;

        return new AthenaReadinessReport(kind, description, data, bad.Select(b => b.Exception).FirstOrDefault(e => e is not null), default);
    }

    private async Task<Outcome> CheckWorkGroupAsync(string name, CancellationToken cancellationToken)
    {
        var health = _options.Health;

        try
        {
            var response = await _athena.GetWorkGroupAsync(new GetWorkGroupRequest { WorkGroup = name }, cancellationToken);

            if (response.WorkGroup?.State != WorkGroupState.ENABLED)
            {
                // A workgroup that is not enabled rejects its queries: there is no use in sending the probe there.
                var state = response.WorkGroup?.State?.Value ?? "in an unknown state";
                var text = $"The workgroup is {state}.";

                return new Outcome(name, AthenaReadinessKind.Degraded, text, $"The workgroup `{name}` is {state}.", state, null);
            }
        }
        catch (OperationCanceledException)
        {
            return TimedOut(name);
        }
        catch (Exception ex)
        {
            var reason = Reason(ex);

            return new Outcome(
                name,
                AthenaReadinessKind.Failed,
                "Athena is not reachable.",
                $"The workgroup `{name}` could not be read: {reason}.",
                reason,
                ex);
        }

        if (health.Depth == AthenaReadinessDepth.WorkGroups)
        {
            return Ready(name);
        }

        try
        {
            var result = await _runner!.ProbeAsync(name, health.ProbeTimeout, cancellationToken);

            if (result.Rows is [[AthenaProbe.Answer]])
            {
                return Ready(name);
            }

            var seen = result.Rows is [[var cell]] ? $"`{cell}` instead of 1" : $"{result.Rows.Count} rows instead of one";

            return new Outcome(
                name,
                AthenaReadinessKind.Failed,
                "The probe query returned an unexpected result.",
                $"The probe query in the workgroup `{name}` returned {seen}.",
                $"returned {seen}",
                null);
        }
        catch (OperationCanceledException)
        {
            return TimedOut(name);
        }
        catch (GraphQLException ex) when (ex.Errors[0].Code == AthenaErrorCodes.QueryTimeout)
        {
            return TimedOut(name);
        }
        catch (Exception ex)
        {
            var reason = Reason(ex);

            return new Outcome(
                name,
                AthenaReadinessKind.Failed,
                "The probe query failed.",
                $"The probe query in the workgroup `{name}` failed: {reason}.",
                reason,
                ex);
        }
    }

    private static Outcome Ready(string name) => new(name, AthenaReadinessKind.Healthy, string.Empty, string.Empty, "ready", null);

    private Outcome TimedOut(string name)
    {
        var text = $"Athena did not answer within {_options.Health.ProbeTimeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s.";

        return new Outcome(name, AthenaReadinessKind.Failed, text, text, "timed out", null);
    }

    // The text of the failure as Athena gave it: the gateway's own errors keep it in their exception.
    private static string Reason(Exception exception)
    {
        var message = exception is GraphQLException { Errors.Count: > 0 } graphQl
            ? graphQl.Errors[0].Exception?.Message ?? graphQl.Errors[0].Message
            : exception.Message;

        return message.TrimEnd('.', ' ');
    }

    private AthenaReadinessReport CircuitOpen(AthenaCircuitStatus open)
    {
        var seconds = (int)Math.Ceiling((open.RetryAfter ?? TimeSpan.Zero).TotalSeconds);

        return new AthenaReadinessReport(
            AthenaReadinessKind.Failed,
            $"Athena is not answering: the circuit of the gateway is open for another {seconds} s.",
            new Dictionary<string, object> { ["circuit"] = "open", ["retryAfterSeconds"] = seconds },
            null,
            _time.GetUtcNow());
    }

    // The probe skips the circuit, so a good probe does not mean that queries go through again: the circuit closes when a query does.
    private static AthenaReadinessReport WithCircuit(AthenaReadinessReport report, AthenaCircuitStatus status)
    {
        var data = new Dictionary<string, object>(report.Data) { ["circuit"] = status.State.ToString().ToLowerInvariant() };

        return status.State == AthenaCircuitState.HalfOpen && report.Kind == AthenaReadinessKind.Healthy
            ? report with
            {
                Kind = AthenaReadinessKind.Degraded,
                Description = "The circuit of the gateway is half-open: the next query tries Athena again.",
                Data = data
            }
            : report with { Data = data };
    }

    private sealed record Entry(AthenaReadinessReport Report, DateTimeOffset ExpiresAt);

    // Text and Detail are the sentence without and with the names and the words of AWS; State is what the data of the details say.
    private sealed record Outcome(string Name, AthenaReadinessKind Kind, string Text, string Detail, string State, Exception? Exception);
}

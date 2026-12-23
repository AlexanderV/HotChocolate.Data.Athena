using System.Diagnostics;
using System.Security.Claims;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Language;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>How the statements of a request of the cache warmer treat the cache.</summary>
internal enum AthenaWarmupMode
{
    /// <summary>A result the cache has is kept: a restarted instance fills its memory from the shared layers and runs only what is missing.</summary>
    Fill,

    /// <summary>The statements do not read the cache: they run again and replace what is in it.</summary>
    Refresh
}

/// <summary>The context data of the request the cache warmer runs; a client cannot set it.</summary>
internal static class AthenaCacheWarmup
{
    public const string StateKey = "HotChocolate.Data.Athena.Warmup";

    /// <summary>The principal of the gateway the request runs for, in place of the one the provider names.</summary>
    public const string PrincipalKey = "HotChocolate.Data.Athena.Warmup.Principal";
}

/// <summary>
/// Who an operation of the cache warmer is run for: a result is the result of the principal that asked, so what is warmed for one
/// principal is not read by another (PERF-13).
/// </summary>
/// <param name="Principal">
/// The principal of the gateway (<see cref="AthenaRequestScope.Principal"/>) the request runs for, in place of the one the
/// <see cref="IAthenaPrincipalProvider"/> names. <c>null</c>: the provider names it, as for any request.
/// </param>
/// <param name="User">The <c>ClaimsPrincipal</c> of the request: what the authorization of the schema and the settings of a user read. <c>null</c> for none.</param>
public sealed record AthenaWarmupIdentity(string? Principal = null, ClaimsPrincipal? User = null);

/// <summary>
/// An operation the cache warmer runs, so that the results of its statements are in the cache before a client asks (PERF-13):
/// a query of the schema, by its text or by the id it has in the store of persisted operations.
/// </summary>
public sealed class AthenaWarmupOperation
{
    /// <summary>The name in the events, the log and the results; <see cref="OperationName"/>, the id or the number of the operation when empty.</summary>
    public string? Name { get; set; }

    /// <summary>The text of the operation. Exactly one of <see cref="Query"/> and <see cref="DocumentId"/> is set.</summary>
    public string? Query { get; set; }

    /// <summary>The id of a persisted operation the store of the schema knows.</summary>
    public string? DocumentId { get; set; }

    /// <summary>Which operation of the document to run, when it has several.</summary>
    public string? OperationName { get; set; }

    /// <summary>The variables of the operation.</summary>
    public IReadOnlyDictionary<string, object?>? Variables { get; set; }

    /// <summary>
    /// Who the operation is run for, one request each. None: the operation is run once, as a request without a user whose principal
    /// the provider names.
    /// </summary>
    public IList<AthenaWarmupIdentity> Identities { get; } = [];

    /// <summary>Runs the operation for a principal (and a user), see <see cref="AthenaWarmupIdentity"/>.</summary>
    public AthenaWarmupOperation As(string? principal, ClaimsPrincipal? user = null)
    {
        Identities.Add(new AthenaWarmupIdentity(principal, user));

        return this;
    }

    /// <summary>
    /// Sets up the request before it runs, for what the application needs of it beyond a principal and a user. It gets the identity
    /// the request is for, <c>null</c> when there are none.
    /// </summary>
    public Action<OperationRequestBuilder, AthenaWarmupIdentity?>? Configure { get; set; }

    /// <summary>How often the operation is run again to refresh its results; <see cref="AthenaWarmupOptions.Interval"/> when empty.</summary>
    public TimeSpan? Interval { get; set; }
}

/// <summary>Configures the cache warmer, see <see cref="AthenaCacheWarmupExtensions.AddAthenaCacheWarmup"/>.</summary>
public sealed class AthenaWarmupOptions
{
    /// <summary>The schema the operations run on; the schema the warmer was added to when empty.</summary>
    public string? SchemaName { get; set; }

    /// <summary>
    /// Run the operations once when the application has started. A result the cache already has (from the shared layers, PERF-07 and
    /// PERF-08) is not run again. On by default.
    /// </summary>
    public bool RunOnStart { get; set; } = true;

    /// <summary>How long after the start of the application the first run waits: the application serves clients first. No wait by default.</summary>
    public TimeSpan StartDelay { get; set; }

    /// <summary>
    /// How often the operations run again to replace their results: the statements ignore what the cache has. Shorter than the
    /// <see cref="AthenaOptions.CacheDuration"/> of the statements, a client never finds the cache empty. No repeat by default.
    /// </summary>
    public TimeSpan? Interval { get; set; }

    /// <summary>
    /// How much shorter than the interval a wait may be, as a fraction (0 to 1): instances that started together do not run the same
    /// statements at the same moment. 0.1 by default; 0 waits exactly.
    /// </summary>
    public double Jitter { get; set; } = 0.1;

    /// <summary>How many operations run side by side; they queue for Athena like the queries of any request. 1 by default.</summary>
    public int MaxConcurrency { get; set; } = 1;

    /// <summary>The operations to run.</summary>
    public IList<AthenaWarmupOperation> Operations { get; } = [];

    /// <summary>Adds an operation by its text.</summary>
    public AthenaWarmupOperation Add(string query, Action<AthenaWarmupOperation>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        var operation = new AthenaWarmupOperation { Query = query };
        configure?.Invoke(operation);
        Operations.Add(operation);

        return operation;
    }

    /// <summary>Adds a persisted operation by its id.</summary>
    public AthenaWarmupOperation AddPersisted(string documentId, Action<AthenaWarmupOperation>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);

        var operation = new AthenaWarmupOperation { DocumentId = documentId };
        configure?.Invoke(operation);
        Operations.Add(operation);

        return operation;
    }
}

/// <summary>What one run of an operation of the cache warmer came to.</summary>
/// <param name="Operation">The name of the operation, see <see cref="AthenaWarmupOperation.Name"/>.</param>
/// <param name="Identity">Who the request was for, <c>null</c> when the operation has no identities.</param>
/// <param name="Refresh">The statements ignored what the cache had.</param>
/// <param name="Succeeded">The operation answered without errors.</param>
/// <param name="ErrorCode">The code of the first error, <c>null</c> when there is none or it has no code.</param>
/// <param name="Duration">How long it took.</param>
public sealed record AthenaWarmupResult(string Operation, AthenaWarmupIdentity? Identity, bool Refresh, bool Succeeded, string? ErrorCode, TimeSpan Duration);

/// <summary>
/// Runs the configured operations so that the cache of the gateway has their results before a client asks (PERF-13). Registered by
/// <see cref="AthenaCacheWarmupExtensions.AddAthenaCacheWarmup"/>; the application can also call it itself, for example after
/// <see cref="IAthenaCacheInvalidator.InvalidateTableAsync"/>.
/// </summary>
public interface IAthenaCacheWarmer
{
    /// <summary>
    /// Runs every operation once, for each of its users. A failure of an operation is in its result, it does not stop the others.
    /// </summary>
    /// <param name="refresh">
    /// <c>false</c> keeps what the cache has and runs only what is missing; <c>true</c> runs the statements again and replaces the results.
    /// </param>
    /// <param name="cancellationToken">Stops the runs that have not started and the ones that are running.</param>
    Task<IReadOnlyList<AthenaWarmupResult>> WarmAsync(bool refresh = false, CancellationToken cancellationToken = default);
}

internal sealed class AthenaCacheWarmer(
    IRequestExecutorProvider executors,
    IOptions<AthenaWarmupOptions> options,
    IEnumerable<IAthenaDiagnosticEventListener>? listeners = null,
    ILogger<AthenaCacheWarmer>? logger = null,
    TimeProvider? timeProvider = null) : IAthenaCacheWarmer
{
    private readonly AthenaWarmupOptions _options = options.Value;
    private readonly ILogger _logger = logger ?? NullLogger<AthenaCacheWarmer>.Instance;
    private readonly AthenaDiagnosticEvents _events = new(listeners, logger ?? NullLogger<AthenaCacheWarmer>.Instance);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public Task<IReadOnlyList<AthenaWarmupResult>> WarmAsync(bool refresh = false, CancellationToken cancellationToken = default)
        => RunAsync(Enumerable.Range(0, _options.Operations.Count).ToArray(), refresh, cancellationToken);

    /// <summary>Runs the operations with these numbers.</summary>
    internal async Task<IReadOnlyList<AthenaWarmupResult>> RunAsync(IReadOnlyList<int> operations, bool refresh, CancellationToken cancellationToken)
    {
        var jobs = new List<(int Number, AthenaWarmupOperation Operation, AthenaWarmupIdentity? Identity)>();

        foreach (var number in operations)
        {
            var operation = _options.Operations[number];

            if (operation.Identities.Count == 0)
            {
                jobs.Add((number, operation, null));
            }

            foreach (var identity in operation.Identities)
            {
                jobs.Add((number, operation, identity));
            }
        }

        using var places = new SemaphoreSlim(_options.MaxConcurrency);

        var runs = jobs.Select(async job =>
        {
            await places.WaitAsync(cancellationToken);

            try
            {
                return await RunOneAsync(job.Number, job.Operation, job.Identity, refresh, cancellationToken);
            }
            finally
            {
                places.Release();
            }
        });

        return await Task.WhenAll(runs);
    }

    private async Task<AthenaWarmupResult> RunOneAsync(
        int number,
        AthenaWarmupOperation operation,
        AthenaWarmupIdentity? identity,
        bool refresh,
        CancellationToken cancellationToken)
    {
        var name = operation.Name ?? operation.OperationName ?? operation.DocumentId ?? $"#{number + 1}";
        var started = _time.GetTimestamp();
        var succeeded = false;
        string? code = null;

        try
        {
            var executor = await executors.GetExecutorAsync(_options.SchemaName, cancellationToken);
            var result = await executor.ExecuteAsync(Request(operation, identity, refresh), cancellationToken);

            try
            {
                var errors = result.ExpectOperationResult().Errors;

                succeeded = errors is not { Count: > 0 };
                code = errors is { Count: > 0 } ? errors[0].Code : null;
            }
            finally
            {
                await result.DisposeAsync();
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The cache warmer could not run the operation {Operation}", name);
        }

        // A request that was cancelled answers with an error: it is no failure of the operation.
        cancellationToken.ThrowIfCancellationRequested();

        var duration = _time.GetElapsedTime(started);

        if (succeeded)
        {
            _logger.LogInformation("The cache warmer ran the operation {Operation} in {Duration} ms", name, (long)duration.TotalMilliseconds);
        }
        else
        {
            _logger.LogWarning("The cache warmer's operation {Operation} did not succeed: {ErrorCode}", name, code ?? "no code");
        }

        _events.Raise(
            () => new AthenaCacheWarmedEvent(name, refresh, succeeded, code, duration),
            static (listener, e) => listener.CacheWarmed(e));

        return new AthenaWarmupResult(name, identity, refresh, succeeded, code, duration);
    }

    private static IOperationRequest Request(AthenaWarmupOperation operation, AthenaWarmupIdentity? identity, bool refresh)
    {
        var builder = OperationRequestBuilder.New();

        if (operation.Query is not null)
        {
            builder.SetDocument(operation.Query);
        }
        else
        {
            builder.SetDocumentId(new OperationDocumentId(operation.DocumentId));
        }

        if (operation.OperationName is not null)
        {
            builder.SetOperationName(operation.OperationName);
        }

        if (operation.Variables is not null)
        {
            builder.SetVariableValues(operation.Variables);
        }

        builder.SetGlobalState(AthenaCacheWarmup.StateKey, refresh ? AthenaWarmupMode.Refresh : AthenaWarmupMode.Fill);

        if (identity?.User is { } user)
        {
            builder.SetGlobalState("ClaimsPrincipal", user);
        }

        if (identity?.Principal is { } principal)
        {
            builder.SetGlobalState(AthenaCacheWarmup.PrincipalKey, principal);
        }

        operation.Configure?.Invoke(builder, identity);

        return builder.Build();
    }
}

/// <summary>Runs the cache warmer at the start of the application and on its schedule.</summary>
internal sealed class AthenaCacheWarmupService(
    AthenaCacheWarmer warmer,
    IOptions<AthenaWarmupOptions> options,
    ILogger<AthenaCacheWarmupService>? logger = null,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private readonly AthenaWarmupOptions _options = options.Value;
    private readonly ILogger _logger = logger ?? NullLogger<AthenaCacheWarmupService>.Instance;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>How long to wait before the next run: the interval, shorter by up to <paramref name="jitter"/> of it.</summary>
    internal static TimeSpan Wait(TimeSpan interval, double jitter, double random)
        => TimeSpan.FromTicks((long)(interval.Ticks * (1 - jitter * random)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var operations = _options.Operations;
        var intervals = operations.Select(operation => operation.Interval ?? _options.Interval).ToArray();

        if (!_options.RunOnStart && intervals.All(interval => interval is null))
        {
            return;
        }

        try
        {
            if (_options.StartDelay > TimeSpan.Zero)
            {
                await Task.Delay(_options.StartDelay, _time, stoppingToken);
            }

            if (_options.RunOnStart)
            {
                await warmer.RunAsync(Enumerable.Range(0, operations.Count).ToArray(), refresh: false, stoppingToken);
            }

            var next = new DateTimeOffset?[operations.Count];

            for (var i = 0; i < next.Length; i++)
            {
                next[i] = Schedule(intervals[i]);
            }

            while (next.Any(due => due is not null))
            {
                var wait = next.Where(due => due is not null).Min()!.Value - _time.GetUtcNow();

                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, _time, stoppingToken);
                }

                var now = _time.GetUtcNow();
                var due = Enumerable.Range(0, next.Length).Where(i => next[i] is { } at && at <= now).ToArray();

                await warmer.RunAsync(due, refresh: true, stoppingToken);

                foreach (var i in due)
                {
                    next[i] = Schedule(intervals[i]);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private DateTimeOffset? Schedule(TimeSpan? interval)
        => interval is { } every ? _time.GetUtcNow() + Wait(every, _options.Jitter, Random.Shared.NextDouble()) : null;
}

internal sealed class AthenaWarmupOptionsValidator : IValidateOptions<AthenaWarmupOptions>
{
    public ValidateOptionsResult Validate(string? name, AthenaWarmupOptions options)
    {
        var failures = new List<string>();

        if (options.StartDelay < TimeSpan.Zero)
        {
            failures.Add($"{nameof(AthenaWarmupOptions.StartDelay)} may not be negative.");
        }

        if (options.Interval is { } interval && interval <= TimeSpan.Zero)
        {
            failures.Add($"{nameof(AthenaWarmupOptions.Interval)} must be positive.");
        }

        if (!(options.Jitter >= 0 && options.Jitter <= 1))
        {
            failures.Add($"{nameof(AthenaWarmupOptions.Jitter)} must be between 0 and 1.");
        }

        if (options.MaxConcurrency < 1)
        {
            failures.Add($"{nameof(AthenaWarmupOptions.MaxConcurrency)} must be at least 1.");
        }

        if (options.Operations.Count == 0)
        {
            failures.Add($"{nameof(AthenaWarmupOptions.Operations)} is empty: there is nothing to warm.");
        }

        for (var i = 0; i < options.Operations.Count; i++)
        {
            var operation = options.Operations[i];
            var at = $"{nameof(AthenaWarmupOptions.Operations)}[{i}]";

            if (string.IsNullOrWhiteSpace(operation.Query) == string.IsNullOrWhiteSpace(operation.DocumentId))
            {
                failures.Add($"{at} needs exactly one of {nameof(AthenaWarmupOperation.Query)} and {nameof(AthenaWarmupOperation.DocumentId)}.");
            }

            if (operation.Interval is { } own && own <= TimeSpan.Zero)
            {
                failures.Add($"{at}.{nameof(AthenaWarmupOperation.Interval)} must be positive.");
            }

            if (operation.Identities.Any(identity => identity is null))
            {
                failures.Add($"{at}.{nameof(AthenaWarmupOperation.Identities)} has an empty identity.");
            }
            else if (operation.Identities.Any(identity => identity.Principal is { } principal && string.IsNullOrWhiteSpace(principal)))
            {
                failures.Add($"{at}.{nameof(AthenaWarmupOperation.Identities)} has an empty principal: use null for the one the provider names.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>Adds the cache warmer to the application.</summary>
public static class AthenaCacheWarmupExtensions
{
    /// <summary>
    /// Runs operations of the schema when the application has started and, with an interval, again and again, so that the cache of the
    /// gateway has their results before a client asks (PERF-13). A restarted instance finds what the shared layers have (PERF-07,
    /// PERF-08) and runs only what is missing; the scheduled runs replace the results before they expire.
    /// </summary>
    /// <remarks>
    /// The operations run like a request of a client: the budget, the quota of the principal and the audit apply, and the audit entry
    /// says <see cref="AthenaAuditEntry.Warmup"/>. One warmer serves the application. A result is the result of the principal that asked:
    /// an operation that is run for principals names them, see <see cref="AthenaWarmupOperation.Identities"/>.
    /// </remarks>
    public static IRequestExecutorBuilder AddAthenaCacheWarmup(this IRequestExecutorBuilder builder, Action<AthenaWarmupOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var schema = builder.Name;

        builder.Services
            .AddOptions<AthenaWarmupOptions>()
            .Configure(configure)
            .PostConfigure(options => options.SchemaName ??= schema)
            .ValidateOnStart();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AthenaWarmupOptions>, AthenaWarmupOptionsValidator>());
        builder.Services.TryAddSingleton(sp => new AthenaCacheWarmer(
            sp.GetRequiredService<IRequestExecutorProvider>(),
            sp.GetRequiredService<IOptions<AthenaWarmupOptions>>(),
            sp.GetServices<IAthenaDiagnosticEventListener>(),
            sp.GetService<ILogger<AthenaCacheWarmer>>(),
            sp.GetService<TimeProvider>()));
        builder.Services.TryAddSingleton<IAthenaCacheWarmer>(sp => sp.GetRequiredService<AthenaCacheWarmer>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AthenaCacheWarmupService>());

        return builder;
    }
}

using System.Globalization;
using System.Text.RegularExpressions;
using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What happens when a check at startup finds something.
/// </summary>
public enum AthenaStartupCheckMode
{
    /// <summary>The check does not run, Athena is not called at startup.</summary>
    Off,

    /// <summary>The findings are logged as warnings, the application starts.</summary>
    Warn,

    /// <summary>The application does not start.</summary>
    Fail
}

/// <summary>
/// What the workgroups of the gateway have to look like, see <see cref="AthenaOptions.WorkGroupCheck"/>.
/// </summary>
public sealed class AthenaWorkGroupCheckOptions
{
    public AthenaStartupCheckMode Mode { get; set; }

    /// <summary>
    /// The engine version the workgroup has to run. The gateway generates SQL for version 3. <c>null</c> skips the rule.
    /// </summary>
    public int? RequiredEngineVersion { get; set; } = 3;

    /// <summary>
    /// The workgroup has to limit the bytes one query may scan (<c>BytesScannedCutoffPerQuery</c>): it is the only
    /// limit that stops a running query.
    /// </summary>
    public bool RequireBytesScannedCutoff { get; set; } = true;

    /// <summary>The biggest <c>BytesScannedCutoffPerQuery</c> that is accepted. <c>null</c> accepts any.</summary>
    public long? MaxBytesScannedCutoff { get; set; }

    /// <summary>
    /// The workgroup has to enforce its configuration (<c>EnforceWorkGroupConfiguration</c>), so that the result
    /// location and the encryption do not depend on the caller.
    /// </summary>
    public bool RequireEnforcedConfiguration { get; set; }

    /// <summary>
    /// The workgroups that are checked besides <see cref="AthenaOptions.WorkGroup"/> and those that <see cref="AthenaOptions.PriorityClasses"/>, <see cref="AthenaOptions.Entities"/>,
    /// <see cref="AthenaOptions.Fields"/> and <see cref="AthenaOptions.Operations"/> name: those passed to <c>WithWorkGroup</c>, set by <c>[AthenaSettings]</c> or by <c>AddAthenaUserSettings</c>.
    /// The readiness check (<see cref="AthenaOptions.Health"/>) checks them too.
    /// </summary>
    public IList<string> AdditionalWorkGroups { get; } = [];
}

/// <summary>
/// Compares the workgroups of the gateway with <see cref="AthenaOptions.WorkGroupCheck"/>. Reads their
/// configuration with <c>GetWorkGroup</c>, which scans nothing.
/// </summary>
public sealed partial class AthenaWorkGroupChecker(IAmazonAthena athenaClient, IOptions<AthenaOptions> options)
{
    private readonly AthenaOptions _options = options.Value;

    /// <summary>
    /// Returns what is wrong, one sentence per finding; nothing when the workgroups are as required.
    /// </summary>
    public async Task<IReadOnlyList<string>> CheckAsync(CancellationToken cancellationToken = default)
    {
        var findings = new List<string>();
        foreach (var name in AthenaWorkGroups.Used(_options))
        {
            WorkGroup? workGroup;

            try
            {
                workGroup = (await athenaClient.GetWorkGroupAsync(new GetWorkGroupRequest { WorkGroup = name }, cancellationToken))
                    .WorkGroup;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                findings.Add($"The workgroup `{name}` could not be read: {ex.Message}");
                continue;
            }

            Check(name, workGroup, findings);
        }

        return findings;
    }

    private void Check(string name, WorkGroup? workGroup, List<string> findings)
    {
        var rules = _options.WorkGroupCheck;
        var configuration = workGroup?.Configuration;

        if (workGroup?.State != WorkGroupState.ENABLED)
        {
            findings.Add($"The workgroup `{name}` is {workGroup?.State?.Value ?? "in an unknown state"}: Athena rejects its queries.");
        }

        if (rules.RequiredEngineVersion is { } required)
        {
            var effective = configuration?.EngineVersion?.EffectiveEngineVersion;
            var match = EngineVersionNumber().Match(effective ?? string.Empty);

            if (!match.Success || int.Parse(match.Value, CultureInfo.InvariantCulture) != required)
            {
                findings.Add(
                    $"The workgroup `{name}` runs `{effective ?? "an unknown engine version"}`, "
                    + $"the gateway needs Athena engine version {required}.");
            }
        }

        var cutoff = configuration?.BytesScannedCutoffPerQuery;

        if (cutoff is null && rules.RequireBytesScannedCutoff)
        {
            findings.Add(
                $"The workgroup `{name}` has no BytesScannedCutoffPerQuery: nothing stops a query that scans too much.");
        }
        else if (cutoff > rules.MaxBytesScannedCutoff)
        {
            findings.Add(
                $"The workgroup `{name}` lets a query scan {cutoff} bytes (BytesScannedCutoffPerQuery), "
                + $"more than the {rules.MaxBytesScannedCutoff} bytes that are allowed.");
        }

        var enforced = configuration?.EnforceWorkGroupConfiguration == true;
        var location = configuration?.ResultConfiguration?.OutputLocation;

        if (!enforced && rules.RequireEnforcedConfiguration)
        {
            findings.Add(
                $"The workgroup `{name}` does not enforce its configuration (EnforceWorkGroupConfiguration): "
                + "the result location and the encryption are whatever the caller sends.");
        }

        if (enforced && _options.OutputLocation is { } configured && configured != location)
        {
            findings.Add(
                $"The workgroup `{name}` enforces its configuration: {nameof(AthenaOptions.OutputLocation)} of the gateway "
                + $"is ignored, the results go to `{location ?? "the location Athena manages"}`.");
        }

        if (enforced && _options.PrincipalOutputLocation is not null)
        {
            findings.Add(
                $"The workgroup `{name}` enforces its configuration: {nameof(AthenaOptions.PrincipalOutputLocation)} of the gateway "
                + "is ignored, the results of all principals go to one location.");
        }

        if (location is null
            && configuration?.ManagedQueryResultsConfiguration?.Enabled != true
            && (enforced || _options.OutputLocation is null))
        {
            findings.Add(
                $"The workgroup `{name}` has no result location and the gateway sets none that applies "
                + $"({nameof(AthenaOptions.OutputLocation)}): queries cannot store their results.");
        }
    }

    // "Athena engine version 3"
    [GeneratedRegex(@"\d+\s*$")]
    private static partial Regex EngineVersionNumber();
}

/// <summary>
/// Runs <see cref="AthenaWorkGroupChecker"/> and <see cref="AthenaTableChecker"/> when the host starts.
/// </summary>
internal sealed class AthenaStartupCheck(
    AthenaWorkGroupChecker workGroups,
    AthenaTableChecker tables,
    IOptions<AthenaOptions> options,
    IAmazonAthena athena,
    IAthenaCallPolicy? callPolicy = null,
    ILogger<AthenaStartupCheck>? logger = null) : IHostedService
{
    private readonly ILogger _logger = logger ?? NullLogger<AthenaStartupCheck>.Instance;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // The retries of the SDK next to those of the gateway (API-32): read from the configuration of the client, Athena is not called.
        if (options.Value.SdkRetries.Check != AthenaStartupCheckMode.Off)
        {
            var sdk = AthenaSdkRetryCheck.Evaluate("default", athena.Config, options.Value, callPolicy is not null);

            if (sdk.Findings.Count > 0 && options.Value.SdkRetries.Check == AthenaStartupCheckMode.Fail)
            {
                throw new InvalidOperationException(
                    "The Athena SDK retries check failed:" + Environment.NewLine + string.Join(Environment.NewLine, sdk.Findings));
            }

            AthenaSdkRetryCheck.Log(_logger, sdk);
        }

        await RunAsync("workgroup", options.Value.WorkGroupCheck.Mode, workGroups.CheckAsync, cancellationToken);
        await RunAsync("table", options.Value.TableCheck.Mode, tables.CheckAsync, cancellationToken);
    }

    private async Task RunAsync(
        string name,
        AthenaStartupCheckMode mode,
        Func<CancellationToken, Task<IReadOnlyList<string>>> check,
        CancellationToken cancellationToken)
    {
        if (mode == AthenaStartupCheckMode.Off)
        {
            return;
        }

        var findings = await check(cancellationToken);

        if (findings.Count == 0)
        {
            _logger.LogInformation("The Athena {Check} check found nothing", name);
            return;
        }

        if (mode == AthenaStartupCheckMode.Fail)
        {
            throw new InvalidOperationException(
                $"The Athena {name} check failed:" + Environment.NewLine + string.Join(Environment.NewLine, findings));
        }

        foreach (var finding in findings)
        {
            _logger.LogWarning("Athena {Check} check: {Finding}", name, finding);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

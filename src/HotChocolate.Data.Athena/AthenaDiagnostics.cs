using System.Diagnostics;
using System.Diagnostics.Metrics;
using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The tracing source and the meter of the gateway, both named <see cref="Name"/>.
/// </summary>
public static class AthenaDiagnostics
{
    public const string Name = "HotChocolate.Data.Athena";

    internal static readonly ActivitySource ActivitySource = new(Name);

    private static readonly Meter s_meter = new(Name);

    internal static readonly Counter<long> Queries =
        s_meter.CreateCounter<long>("athena.queries", description: "The number of executed queries.");

    internal static readonly Counter<long> DataScanned =
        s_meter.CreateCounter<long>("athena.data_scanned", "By", "The bytes scanned by the queries.");

    internal static readonly Histogram<double> Duration =
        s_meter.CreateHistogram<double>("athena.query.duration", "ms", "The total time of a query.");

    internal static readonly Counter<long> ValuesReplaced =
        s_meter.CreateCounter<long>(
            "athena.values.replaced",
            description: "The values that could not be read and were replaced as the value handling settings say.");

    internal static readonly Counter<long> ApiRateLimited =
        s_meter.CreateCounter<long>(
            "athena.api.rate_limited",
            description: "The calls to the Athena API that waited for the rate limit of the gateway, by the kind of call.");

    internal static readonly Counter<long> QueryFailures =
        s_meter.CreateCounter<long>(
            "athena.query.failures",
            description: "The queries Athena ended with an error or a cancellation, by the category and type Athena gives the error.");

    internal static readonly UpDownCounter<long> Waiting =
        s_meter.CreateUpDownCounter<long>("athena.queries.waiting", description: "The queries waiting in the gateway.");
}

/// <summary>
/// Checks the credentials, the region and the workgroup without scanning any data.
/// </summary>
internal sealed class AthenaHealthCheck(IAmazonAthena athenaClient, IOptions<AthenaOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var workGroup = options.Value.WorkGroup ?? "primary";

        try
        {
            var response = await athenaClient.GetWorkGroupAsync(
                new GetWorkGroupRequest { WorkGroup = workGroup },
                cancellationToken);

            // The page of a health check is often public: the name of the workgroup and the text of AWS,
            // with its ARNs, are shown only when the server asks for details.
            var name = options.Value.IncludeErrorDetails ? $"The workgroup `{workGroup}`" : "The workgroup";

            return response.WorkGroup?.State == WorkGroupState.ENABLED
                ? HealthCheckResult.Healthy($"{name} is enabled.")
                : HealthCheckResult.Degraded($"{name} is {response.WorkGroup?.State}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy(
                options.Value.IncludeErrorDetails ? $"Athena is not reachable: {ex.Message}" : "Athena is not reachable.",
                ex);
        }
    }
}

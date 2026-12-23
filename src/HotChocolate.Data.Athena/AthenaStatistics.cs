using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the rule that shows the statistics of a response knows about the request (OBS-12), see
/// <c>AddAthenaStatistics(request =&gt; ...)</c>. The rule is called once for every request that has an operation to run.
/// </summary>
public sealed class AthenaStatisticsRequest
{
    private readonly Lazy<string?> _principal;

    internal AthenaStatisticsRequest(IServiceProvider services, ClaimsPrincipal? user, string? operation, bool clientAsked, Func<string?> principal)
    {
        Services = services;
        User = user;
        Operation = operation;
        ClientAsked = clientAsked;
        _principal = new Lazy<string?>(principal);
    }

    /// <summary>The services of the request. The rule may take what it needs from them, for example <see cref="IHostEnvironment"/>.</summary>
    public IServiceProvider Services { get; }

    /// <summary>The user of the request, <c>null</c> when there is none.</summary>
    public ClaimsPrincipal? User { get; }

    /// <summary>The name of the operation, <c>null</c> for an anonymous one.</summary>
    public string? Operation { get; }

    /// <summary>
    /// The client asked for the statistics: <c>@athena(statistics: true)</c> stands on the operation (with a variable, in every set of
    /// values of a batch of variables). The client can only ask; the rule decides, and it may show the statistics to a client that did not.
    /// </summary>
    public bool ClientAsked { get; }

    /// <summary>
    /// The principal of the request (<see cref="IAthenaPrincipalProvider"/>), <c>null</c> without a provider. It is asked
    /// when the rule reads it, not for every request.
    /// </summary>
    public string? Principal => _principal.Value;

    /// <summary>The environment of the application (<c>Development</c>, <c>Production</c>), <c>null</c> when the services have none.</summary>
    public IHostEnvironment? Environment => Services.GetService<IHostEnvironment>();
}

internal sealed record AthenaStatisticsPolicy(Func<AthenaStatisticsRequest, bool> Show);

/// <summary>
/// The decision whether the response of a request carries the statistics (OBS-12): taken once, when the operation starts, and kept in
/// the context data of the request; the response reads it when it is complete.
/// </summary>
internal static class AthenaStatisticsDecision
{
    /// <summary>The key of the decision (a <see cref="bool"/>) in the context data of the request.</summary>
    public const string ContextDataKey = "HotChocolate.Data.Athena.Statistics.Shown";

    /// <summary>
    /// Whether the request shows the statistics, as decided when its operation started. Where nobody decided, the listener of the
    /// statistics is not there and no response carries them.
    /// </summary>
    public static bool Shown(IDictionary<string, object?> contextData) => contextData.TryGetValue(ContextDataKey, out var shown) && shown is true;

    /// <summary>
    /// Whether the statistics are shown: what the rule of the server says, or, where the server has no rule,
    /// <see cref="AthenaOptions.IncludeStatisticsInExtensions"/>. A rule that fails shows nothing and is logged.
    /// </summary>
    public static bool Decide(
        IServiceProvider services,
        AthenaOptions? options,
        ClaimsPrincipal? user,
        string? operation,
        bool clientAsked,
        Func<string?> principal)
    {
        if (services.GetService<AthenaStatisticsPolicy>() is not { } policy)
        {
            return options?.IncludeStatisticsInExtensions == true;
        }

        try
        {
            return policy.Show(new AthenaStatisticsRequest(services, user, operation, clientAsked, principal));
        }
        catch (Exception ex)
        {
            // A rule that cannot say yes says no: the response is the same as without the statistics.
            services.GetService<ILoggerFactory>()?
                .CreateLogger("HotChocolate.Data.Athena.Statistics")
                .LogWarning(ex, "The rule that shows the statistics of a response failed; the response goes without them.");

            return false;
        }
    }
}

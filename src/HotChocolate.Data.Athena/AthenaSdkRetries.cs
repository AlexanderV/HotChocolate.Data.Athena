using Amazon.Athena;
using Amazon.Runtime;
using Microsoft.Extensions.Logging;

namespace HotChocolate.Data.Athena;

/// <summary>
/// How the AWS SDK retries a call of the Athena client on its own (API-32), see <see cref="AthenaOptions.SdkRetries"/>. The SDK retries a
/// throttled call, a 5xx answer and a broken connection before the gateway sees a failure at all; the retries of the gateway
/// (<see cref="AthenaOptions.MaxRetries"/>) or of the call policy of the application (<see cref="IAthenaCallPolicy"/>) come on top, so one
/// attempt of theirs may be several requests to Athena. Nothing is set by default: the client keeps what the SDK does on its own, that is
/// its defaults and the <c>AWS_RETRY_MODE</c> and <c>AWS_MAX_ATTEMPTS</c> variables and the shared configuration file of the machine.
/// </summary>
public sealed class AthenaSdkRetryOptions
{
    /// <summary>
    /// The retry mode of the SDK client. <c>null</c> leaves the choice to the SDK. <see cref="RequestRetryMode.Adaptive"/> makes the SDK slow
    /// its own calls down after a throttling, which the gateway does not see either.
    /// </summary>
    public RequestRetryMode? Mode { get; set; }

    /// <summary>
    /// How many retry requests the SDK makes for one call after the first one (<c>ClientConfig.MaxErrorRetry</c>). <c>null</c> leaves the
    /// number to the SDK. <c>0</c> makes the SDK send each call once: the retries of the gateway, or of the call policy, are then the
    /// only ones, and every request to Athena is an attempt the gateway sees. It is not only the throttling: the SDK stops retrying a 5xx
    /// answer and a broken connection as well, which the gateway itself does not retry (a call policy can,
    /// <see cref="AthenaTransientErrors.IsTransient"/>).
    /// </summary>
    public int? MaxErrorRetry { get; set; }

    /// <summary>
    /// What happens when the host starts and the Athena client retries in a way that hides attempts: a call policy is registered while the SDK
    /// retries on top of it, or these settings are not what the client has because the client does not come from the gateway.
    /// <see cref="AthenaStartupCheckMode.Warn"/> by default logs the finding as a warning, <see cref="AthenaStartupCheckMode.Fail"/> stops the
    /// start, <see cref="AthenaStartupCheckMode.Off"/> does not look. The clients of principals (<see cref="IAthenaClientFactory"/>) are looked at
    /// when the first of them is created, and are only logged.
    /// </summary>
    public AthenaStartupCheckMode Check { get; set; } = AthenaStartupCheckMode.Warn;

    /// <summary>
    /// Puts the settings that are not <c>null</c> into the configuration of a client of the SDK. The gateway does it for the Athena client it
    /// creates itself; the Athena clients of the application (the registered <c>IAmazonAthena</c>, the clients of
    /// <see cref="IAthenaClientFactory"/>) are the application's own and it calls this on their configuration.
    /// </summary>
    public void ApplyTo(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        // The mode does not touch an explicit number of retries, so the order of the two does not matter.
        if (Mode is { } mode)
        {
            config.RetryMode = mode;
        }

        if (MaxErrorRetry is { } retries)
        {
            config.MaxErrorRetry = retries;
        }
    }

    /// <summary>The Athena client of the gateway when the application registered none.</summary>
    internal IAmazonAthena CreateClient()
    {
        if (Mode is null && MaxErrorRetry is null)
        {
            // As before: the client of the SDK with everything it takes from the machine.
            return new AmazonAthenaClient();
        }

        var config = new AmazonAthenaConfig();

        ApplyTo(config);

        return new AmazonAthenaClient(config);
    }
}

/// <summary>Looks at the retries of the Athena clients next to the retries of the gateway (API-32).</summary>
internal static class AthenaSdkRetryCheck
{
    /// <summary>What the check says about a client: findings are what <see cref="AthenaStartupCheckMode.Fail"/> stops for, the note is for the log only.</summary>
    internal sealed record Result(IReadOnlyList<string> Findings, string? Note);

    public static Result Evaluate(string client, IClientConfig? config, AthenaOptions options, bool hasPolicy)
    {
        var findings = new List<string>();

        if (config is null)
        {
            return new Result(findings, null);
        }

        var sdk = options.SdkRetries;
        var retries = config.MaxErrorRetry;

        // The settings of the gateway are not what this client does: it did not come from the gateway.
        if ((sdk.Mode is { } mode && config.RetryMode != mode) || (sdk.MaxErrorRetry is { } wanted && retries != wanted))
        {
            findings.Add(
                $"{nameof(AthenaOptions.SdkRetries)} ask for {Describe(sdk.Mode, sdk.MaxErrorRetry)}, but the {client} Athena client has "
                + $"{config.RetryMode} mode with {retries} retries: the gateway puts the settings only into the client it creates itself, "
                + $"so a client of the application takes them with {nameof(AthenaOptions.SdkRetries)}.{nameof(AthenaSdkRetryOptions.ApplyTo)}(config).");
        }

        if (retries <= 0)
        {
            return new Result(findings, null);
        }

        if (hasPolicy)
        {
            findings.Add(
                $"A call policy ({nameof(IAthenaCallPolicy)}) is registered and the AWS SDK of the {client} Athena client still retries on its own "
                + $"({config.RetryMode} mode, {retries} retries): one attempt of the policy may be {retries + 1} requests to Athena that neither the policy, "
                + $"the events and the metric athena.api.throttled nor {nameof(AthenaOptions.ApiRateLimits)} see. Set {nameof(AthenaOptions.SdkRetries)}"
                + $".{nameof(AthenaSdkRetryOptions.MaxErrorRetry)} to 0 and let the policy retry ({nameof(AthenaTransientErrors)}.{nameof(AthenaTransientErrors.IsTransient)}).");

            return new Result(findings, null);
        }

        if (options.MaxRetries > 0)
        {
            return new Result(
                findings,
                $"The AWS SDK of the {client} Athena client retries a call {retries} times ({config.RetryMode} mode) and the gateway retries a throttled call "
                + $"{options.MaxRetries} times on top ({nameof(AthenaOptions.MaxRetries)}): a throttled call may be up to {(retries + 1) * (options.MaxRetries + 1)} requests to Athena, "
                + $"of which the gateway sees {options.MaxRetries + 1}. {nameof(AthenaOptions.SdkRetries)}.{nameof(AthenaSdkRetryOptions.MaxErrorRetry)} = 0 leaves the retries to the gateway.");
        }

        return new Result(findings, null);
    }

    public static void Log(ILogger logger, Result result)
    {
        foreach (var finding in result.Findings)
        {
            logger.LogWarning("Athena SDK retries: {Finding}", finding);
        }

        if (result.Note is { } note)
        {
            logger.LogInformation("Athena SDK retries: {Note}", note);
        }
    }

    private static string Describe(RequestRetryMode? mode, int? retries)
        => string.Join(" and ", new[] { mode is { } m ? $"{m} mode" : null, retries is { } r ? $"{r} retries" : null }.OfType<string>());
}

/// <summary>Looks at the first Athena client of a principal that the application creates (API-32).</summary>
internal sealed class AthenaSdkRetryReporter(IAthenaClientFactory inner, AthenaOptions options, bool hasPolicy, ILogger logger) : IAthenaClientFactory
{
    private int _reported;

    public IAmazonAthena CreateClient(string principal)
    {
        var client = inner.CreateClient(principal);

        if (options.SdkRetries.Check != AthenaStartupCheckMode.Off && Interlocked.Exchange(ref _reported, 1) == 0)
        {
            AthenaSdkRetryCheck.Log(logger, AthenaSdkRetryCheck.Evaluate("principal", client.Config, options, hasPolicy));
        }

        return client;
    }
}

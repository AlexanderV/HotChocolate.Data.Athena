using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Polly;
using Polly.Registry;

namespace HotChocolate.Data.Athena;

/// <summary>What a resilience pipeline of the gateway can read from its context (PERF-15).</summary>
public static class AthenaResilience
{
    /// <summary>The name of the pipeline <see cref="AthenaResilienceExtensions.AddAthenaResilience(IServiceCollection, Action{ResiliencePipelineBuilder})"/> defines.</summary>
    public const string DefaultPipelineName = "athena";

    /// <summary>
    /// The key of the kind of the call (<see cref="AthenaApiCall"/>) in <c>ResilienceContext.Properties</c>: a pipeline can
    /// treat the polls for the state of a query otherwise than the start of one.
    /// </summary>
    public static readonly ResiliencePropertyKey<AthenaApiCall> CallKey = new("athena.call");
}

/// <summary>Puts the calls of the gateway to the Athena API into a Polly pipeline (PERF-15).</summary>
public static class AthenaResilienceExtensions
{
    /// <summary>
    /// Runs every call of the gateway to the Athena API (<see cref="AthenaApiCall"/>) through the pipeline named
    /// <paramref name="pipelineName"/> of the registry of the application (<c>AddResiliencePipeline</c>). The retries of the gateway
    /// for throttling then do not run: the pipeline decides what is retried, how often and after what pause.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="pipelineName">The name of the pipeline; the application defines it.</param>
    public static IServiceCollection AddAthenaResilience(this IServiceCollection services, string pipelineName = AthenaResilience.DefaultPipelineName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(pipelineName);

        services.RemoveAll<IAthenaCallPolicy>();

        return services.AddSingleton<IAthenaCallPolicy>(sp => new AthenaResilienceCallPolicy(sp.GetRequiredService<ResiliencePipelineProvider<string>>(), pipelineName));
    }

    /// <summary>
    /// Defines the pipeline <see cref="AthenaResilience.DefaultPipelineName"/> with <paramref name="configure"/> and runs the calls of the
    /// gateway through it (see <see cref="AddAthenaResilience(IServiceCollection, string)"/>).
    /// </summary>
    public static IServiceCollection AddAthenaResilience(this IServiceCollection services, Action<ResiliencePipelineBuilder> configure)
    {
        services.AddResiliencePipeline(AthenaResilience.DefaultPipelineName, configure);

        return services.AddAthenaResilience(AthenaResilience.DefaultPipelineName);
    }
}

internal sealed class AthenaResilienceCallPolicy(ResiliencePipelineProvider<string> provider, string pipelineName) : IAthenaCallPolicy
{
    public async Task<TResponse> ExecuteAsync<TResponse>(
        AthenaApiCall call,
        Func<CancellationToken, Task<TResponse>> action,
        CancellationToken cancellationToken)
    {
        var pipeline = provider.GetPipeline(pipelineName);
        var context = ResilienceContextPool.Shared.Get(cancellationToken);

        try
        {
            context.Properties.Set(AthenaResilience.CallKey, call);

            return await pipeline.ExecuteAsync(
                static (context, action) => new ValueTask<TResponse>(action(context.CancellationToken)),
                context,
                action);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }
}

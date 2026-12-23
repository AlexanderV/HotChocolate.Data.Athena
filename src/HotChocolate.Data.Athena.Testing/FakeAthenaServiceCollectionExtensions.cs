using HotChocolate.Execution.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Testing;

/// <summary>Where the fake stands among the layers the gateway puts around the runner of Athena.</summary>
public enum FakeAthenaPlacement
{
    /// <summary>
    /// The fake is the runner: <see cref="IAthenaQueryRunner"/> is the fake itself. The gateway cache, the merging of equal queries, the queue,
    /// the retries and the circuit breaker are not there, so the fake sees every statement the application asks for, and the test is not
    /// affected by what an earlier statement left in a cache. The default.
    /// </summary>
    InPlaceOfRunner,

    /// <summary>
    /// The fake stands where Athena stands, below the cache of the gateway (<see cref="CachingAthenaQueryRunner"/>, built the way
    /// <c>AddAthenaGateway</c> builds it): equal statements that arrive together reach the fake once, a result the cache keeps does not reach it
    /// again, and <see cref="IAthenaCacheInvalidator"/> works. Use it to test the cache settings of the application; the fake then records
    /// only what would have gone to Athena. The queue, the retries and the breaker belong to the real runner and are still not there.
    /// </summary>
    BelowCache
}

/// <summary>Puts a <see cref="FakeAthenaRunner"/> in the place of the Athena runner of the gateway.</summary>
public static class FakeAthenaServiceCollectionExtensions
{
    /// <summary>
    /// Makes <paramref name="fake"/> the runner the gateway uses (<see cref="IAthenaQueryRunner"/> and, through it, everything that runs
    /// statements). Works before and after <c>AddAthenaGateway</c>; a runner registered earlier is replaced.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="fake">The fake; it is also registered as <see cref="FakeAthenaRunner"/>.</param>
    /// <param name="placement">Whether the fake is the runner or stands below the cache.</param>
    public static IServiceCollection AddFakeAthena(
        this IServiceCollection services,
        FakeAthenaRunner fake,
        FakeAthenaPlacement placement = FakeAthenaPlacement.InPlaceOfRunner)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(fake);

        if (!Enum.IsDefined(placement))
        {
            throw new ArgumentException($"{placement} is not a place of the fake.", nameof(placement));
        }

        services.Replace(ServiceDescriptor.Singleton(fake));

        if (placement == FakeAthenaPlacement.InPlaceOfRunner)
        {
            services.Replace(ServiceDescriptor.Singleton<IAthenaQueryRunner>(fake));
        }
        else
        {
            services.Replace(ServiceDescriptor.Singleton<IAthenaQueryRunner>(sp => new CachingAthenaQueryRunner(
                fake,
                sp.GetRequiredService<IOptions<AthenaOptions>>(),
                sp.GetService<TimeProvider>(),
                sp.GetServices<IAthenaDiagnosticEventListener>(),
                sp.GetService<ILogger<CachingAthenaQueryRunner>>(),
                sp.GetService<IAthenaResultStore>(),
                sp.GetService<IAthenaExecutionIndex>(),
                sp.GetService<IAthenaInvalidationMarks>())));
        }

        return services;
    }

    /// <summary>
    /// Makes a new <see cref="FakeAthenaRunner"/> the runner the gateway uses, prepares it with <paramref name="configure"/>, and registers it as
    /// <see cref="FakeAthenaRunner"/>: the test takes it from the container to read the statements.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="configure">Adds the rules; <c>null</c> for a fake that answers every statement with an empty result.</param>
    /// <param name="placement">Whether the fake is the runner or stands below the cache.</param>
    public static IServiceCollection AddFakeAthena(
        this IServiceCollection services,
        Action<FakeAthenaRunner>? configure = null,
        FakeAthenaPlacement placement = FakeAthenaPlacement.InPlaceOfRunner)
    {
        var fake = new FakeAthenaRunner();
        configure?.Invoke(fake);

        return services.AddFakeAthena(fake, placement);
    }

    /// <summary>Like <see cref="AddFakeAthena(IServiceCollection, FakeAthenaRunner, FakeAthenaPlacement)"/>, from the builder of the schema.</summary>
    public static IRequestExecutorBuilder AddFakeAthena(
        this IRequestExecutorBuilder builder,
        FakeAthenaRunner fake,
        FakeAthenaPlacement placement = FakeAthenaPlacement.InPlaceOfRunner)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddFakeAthena(fake, placement);

        return builder;
    }

    /// <summary>Like <see cref="AddFakeAthena(IServiceCollection, Action{FakeAthenaRunner}?, FakeAthenaPlacement)"/>, from the builder of the schema.</summary>
    public static IRequestExecutorBuilder AddFakeAthena(
        this IRequestExecutorBuilder builder,
        Action<FakeAthenaRunner>? configure = null,
        FakeAthenaPlacement placement = FakeAthenaPlacement.InPlaceOfRunner)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddFakeAthena(configure, placement);

        return builder;
    }
}

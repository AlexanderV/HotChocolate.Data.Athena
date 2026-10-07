using Amazon.Athena;
using HotChocolate.Data.Athena;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

public static class AthenaServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Athena gateway. Unless an <see cref="IAmazonAthena"/> is registered,
    /// a client with the default AWS credentials and region resolution is used.
    /// </summary>
    public static IServiceCollection AddAthenaGateway(
        this IServiceCollection services,
        Action<AthenaOptions>? configure = null)
    {
        var options = services.AddOptions<AthenaOptions>();

        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.TryAddSingleton<IAmazonAthena>(_ => new AmazonAthenaClient());
        services.TryAddSingleton<AthenaQueryRunner>();
        services.TryAddSingleton<IAthenaQueryRunner>(sp => new CachingAthenaQueryRunner(
            sp.GetRequiredService<AthenaQueryRunner>(),
            sp.GetRequiredService<IOptions<AthenaOptions>>()));
        services.TryAddSingleton<AthenaWorkGroupChecker>();
        services.TryAddSingleton<AthenaTableChecker>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AthenaStartupCheck>());
        services.TryAddScoped<AthenaRequestScope>();
        services.TryAddScoped<IAthenaQueryFactory, AthenaQueryFactory>();

        return services;
    }

    /// <summary>
    /// Adds predicates to every query against <typeparamref name="T"/>: field queries, aggregations,
    /// counts and factory queries. The query is not executed when <paramref name="configure"/> throws.
    /// </summary>
    public static IServiceCollection AddAthenaRowFilter<T>(
        this IServiceCollection services,
        Action<AthenaRowFilter<T>, IServiceProvider> configure)
        => services.AddSingleton<IAthenaQueryInterceptor>(new AthenaRowFilterInterceptor<T>(configure));

    /// <summary>
    /// Registers <typeparamref name="T"/> and its table for the check at startup
    /// (<see cref="AthenaOptions.TableCheck"/>): columns, types and partition keys are compared with the catalog.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="table">The table <typeparamref name="T"/> is read from.</param>
    /// <param name="timeTravel">The table is read with <c>asOf</c> / <c>asOfVersion</c> and has to be an Iceberg table.</param>
    public static IServiceCollection AddAthenaTableCheck<T>(
        this IServiceCollection services,
        AthenaTable table,
        bool timeTravel = false)
        where T : class
        => services.AddSingleton(new AthenaTableRegistration(typeof(T), table, timeTravel));

    /// <summary>
    /// Adds a health check that reads the configured workgroup.
    /// </summary>
    public static IHealthChecksBuilder AddAthena(
        this IHealthChecksBuilder builder,
        string name = "athena",
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null)
        => builder.Add(new HealthCheckRegistration(
            name,
            sp => new AthenaHealthCheck(
                sp.GetRequiredService<IAmazonAthena>(),
                sp.GetRequiredService<IOptions<AthenaOptions>>()),
            failureStatus,
            tags));
}

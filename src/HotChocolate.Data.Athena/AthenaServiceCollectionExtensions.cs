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
    /// Sets <see cref="AthenaSettings"/> for the queries against <typeparamref name="T"/>. They come after
    /// <see cref="AthenaSettingsAttribute"/> on the class and before the settings of a field.
    /// </summary>
    public static IServiceCollection ConfigureAthenaEntity<T>(this IServiceCollection services, Action<AthenaSettings> configure)
        where T : class
        => services.Configure<AthenaOptions>(options => configure(GetOrAdd(options.Entities, typeof(T).FullName ?? typeof(T).Name)));

    /// <summary>
    /// Sets <see cref="AthenaSettings"/> for the queries of one field. They come after
    /// <see cref="AthenaSettingsAttribute"/> on its resolver and before <c>.WithSettings(...)</c>.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="field">The GraphQL type and field name: <c>Query.orders</c>.</param>
    /// <param name="configure">Sets the values.</param>
    public static IServiceCollection ConfigureAthenaField(this IServiceCollection services, string field, Action<AthenaSettings> configure)
        => services.Configure<AthenaOptions>(options => configure(GetOrAdd(options.Fields, field)));

    private static AthenaSettings GetOrAdd(IDictionary<string, AthenaSettings> layers, string key)
    {
        if (!layers.TryGetValue(key, out var layer))
        {
            layers.Add(key, layer = new AthenaSettings());
        }

        return layer;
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
    /// Masks a column of <typeparamref name="T"/>: the engine computes the masked value, and everything the
    /// client does with the column — reading, filtering, sorting, grouping — is done with it.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="property">The property of the column.</param>
    /// <param name="mask">What is read instead of the value.</param>
    /// <param name="when">
    /// Decides for the current request whether the mask applies, from the services of that request;
    /// without it the column is masked for everybody.
    /// </param>
    public static IServiceCollection AddAthenaColumnMask<T, TValue>(
        this IServiceCollection services,
        System.Linq.Expressions.Expression<Func<T, TValue>> property,
        AthenaColumnMask mask,
        Func<IServiceProvider, bool>? when = null)
    {
        ArgumentNullException.ThrowIfNull(mask);

        var name = AthenaPropertyMasker.GetName(property);

        return services.AddScoped<IAthenaColumnMasker>(sp => new AthenaPropertyMasker(typeof(T), name, mask, when, sp));
    }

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

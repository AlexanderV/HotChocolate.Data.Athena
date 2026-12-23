using Amazon.Athena;
using Amazon.S3;
using HotChocolate.Data.Athena;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

public static class AthenaServiceCollectionExtensions
{
    // A service that runs queries is made with the scope of the GraphQL request, not with that of the field it is made for.
    private static T Joined<T>(IServiceProvider services)
        => ActivatorUtilities.CreateInstance<T>(services, services.GetRequiredService<AthenaScopeLink>().Scope);

    /// <summary>
    /// Shares the cache of results between the instances of the gateway through the <see cref="IDistributedCache"/> of the
    /// application (PERF-07, <see cref="AthenaOptions.DistributedCache"/>). The cache has to be registered too, and is trusted
    /// as the database of the application is: the results are kept in it as they are. It also registers the marks that
    /// <see cref="IAthenaCacheInvalidator"/> leaves in it (PERF-11).
    /// </summary>
    public static IServiceCollection AddAthenaDistributedCache(this IServiceCollection services)
    {
        services.TryAddSingleton<IAthenaResultStore>(sp => new DistributedAthenaResultStore(
            sp.GetRequiredService<IDistributedCache>(),
            sp.GetRequiredService<IOptions<AthenaOptions>>(),
            sp.GetService<ILogger<DistributedAthenaResultStore>>()));
        services.TryAddSingleton<IAthenaInvalidationMarks>(sp => new DistributedAthenaInvalidationMarks(
            sp.GetRequiredService<IDistributedCache>(),
            sp.GetRequiredService<IOptions<AthenaOptions>>()));

        return services;
    }

    /// <summary>
    /// Lets the instances of the gateway tell each other, through the <see cref="IDistributedCache"/> of the application, which
    /// query in Athena holds the result of a statement (PERF-08, <see cref="AthenaOptions.ExecutionIndex"/>): an instance that
    /// does not have the result reads it from that query and starts none.
    /// </summary>
    public static IServiceCollection AddAthenaExecutionIndex(this IServiceCollection services)
    {
        services.TryAddSingleton<IAthenaExecutionIndex>(sp => new DistributedAthenaExecutionIndex(
            sp.GetRequiredService<IDistributedCache>(),
            sp.GetRequiredService<IOptions<AthenaOptions>>(),
            sp.GetService<ILogger<DistributedAthenaExecutionIndex>>()));
        services.TryAddSingleton<IAthenaInvalidationMarks>(sp => new DistributedAthenaInvalidationMarks(
            sp.GetRequiredService<IDistributedCache>(),
            sp.GetRequiredService<IOptions<AthenaOptions>>()));

        return services;
    }

    /// <summary>
    /// Registers the Athena gateway. Unless an <see cref="IAmazonAthena"/> is registered,
    /// a client with the default AWS credentials and region resolution is used.
    /// </summary>
    public static IServiceCollection AddAthenaGateway(
        this IServiceCollection services,
        Action<AthenaOptions>? configure = null)
    {
        // A value the gateway cannot use stops the start of the host, not the first query.
        var options = services.AddOptions<AthenaOptions>().ValidateOnStart();

        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AthenaOptions>, AthenaOptionsValidator>());

        services.TryAddSingleton<IAmazonAthena>(sp => sp.GetRequiredService<IOptions<AthenaOptions>>().Value.SdkRetries.CreateClient());
        services.TryAddSingleton<IAmazonS3>(_ => new AmazonS3Client());
        services.TryAddSingleton(sp => new AthenaQueryRunner(
            sp.GetRequiredService<IAmazonAthena>(),
            sp.GetRequiredService<IOptions<AthenaOptions>>(),
            sp.GetService<ILogger<AthenaQueryRunner>>(),
            sp.GetService<IAthenaClientFactory>(),
            () => sp.GetRequiredService<IAmazonS3>(),
            sp.GetService<IAthenaS3ClientFactory>(),
            sp.GetServices<IAthenaDiagnosticEventListener>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<IAthenaCallPolicy>(),
            sp.GetRequiredService<AthenaMetricTags>(),
            sp.GetService<ILoggerFactory>()));
        // One set of values per dimension for every runner: they keep to one limit together (OBS-05).
        services.TryAddSingleton(sp => new AthenaMetricTags(sp.GetRequiredService<IOptions<AthenaOptions>>().Value));
        services.TryAddSingleton<IAthenaQueryRunner>(sp => new CachingAthenaQueryRunner(
            sp.GetRequiredService<AthenaQueryRunner>(),
            sp.GetRequiredService<IOptions<AthenaOptions>>(),
            sp.GetService<TimeProvider>(),
            sp.GetServices<IAthenaDiagnosticEventListener>(),
            sp.GetService<ILogger<CachingAthenaQueryRunner>>(),
            sp.GetService<IAthenaResultStore>(),
            sp.GetService<IAthenaExecutionIndex>(),
            sp.GetService<IAthenaInvalidationMarks>(),
            sp.GetRequiredService<AthenaMetricTags>()));
        services.TryAddSingleton<IAthenaCacheInvalidator>(sp => sp.GetRequiredService<IAthenaQueryRunner>() as IAthenaCacheInvalidator
            ?? throw new InvalidOperationException(
                $"The registered {nameof(IAthenaQueryRunner)} ({sp.GetRequiredService<IAthenaQueryRunner>().GetType().Name}) is not the cache of the gateway: it cannot be invalidated."));
        services.TryAddSingleton<AthenaWorkGroupChecker>();
        services.TryAddSingleton<AthenaTableChecker>();
        services.TryAddSingleton<IAthenaTableSizes>(sp => new AthenaTableSizes(
            sp.GetRequiredService<IAthenaQueryRunner>(),
            sp.GetRequiredService<IOptions<AthenaOptions>>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AthenaStartupCheck>());
        services.TryAddSingleton<IAthenaQuotaStore>(sp => new MemoryAthenaQuotaStore(sp.GetService<TimeProvider>()));
        services.TryAddSingleton<AthenaScanQuotaTracker>();
        services.TryAddScoped<AthenaRequestScope>();

        // A field of the query type has a service scope of its own: what runs queries there counts them for the request.
        services.TryAddScoped<AthenaScopeLink>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IServiceScopeInitializer, AthenaScopeInitializer>());
        services.TryAddScoped<IAthenaJobs>(sp => Joined<AthenaJobs>(sp));
        services.TryAddScoped<IAthenaHistory>(sp => Joined<AthenaHistory>(sp));
        services.TryAddScoped<IAthenaPartitions>(sp => Joined<AthenaPartitions>(sp));
        services.TryAddScoped<IAthenaQueryFactory>(sp => Joined<AthenaQueryFactory>(sp));
        services.TryAddSingleton<IAthenaTableCatalog>(sp => new AthenaTableCatalog(
            sp.GetRequiredService<IAmazonAthena>(),
            sp.GetRequiredService<IOptions<AthenaOptions>>(),
            sp.GetService<TimeProvider>()));
        services.TryAddScoped<IAthenaRowQueryFactory>(sp => new AthenaRowQueryFactory(
            sp.GetRequiredService<IAthenaQueryFactory>(),
            sp.GetRequiredService<IAthenaTableCatalog>()));

        return services;
    }

    /// <summary>
    /// Registers the Athena gateway with its <see cref="AthenaOptions"/> read from a configuration section (DX-06):
    /// <c>AddAthenaGateway(configuration.GetSection("Athena"))</c>. The section comes from any provider (<c>appsettings.json</c>,
    /// environment variables, user secrets, a vault); the options are bound once, when they are first read.
    /// </summary>
    /// <remarks>
    /// The order is the order of the registrations: the defaults of <see cref="AthenaOptions"/>, then the section, then
    /// <paramref name="configure"/>, which can change what the section set and does what the section cannot (lift a limit with
    /// <c>null</c>, remove a name from <see cref="AthenaOptions.NondeterministicFunctions"/>). What another call of
    /// <c>AddAthenaGateway</c> or <c>Configure&lt;AthenaOptions&gt;</c> registers before this call comes before the section,
    /// what it registers after comes after. The values are checked as <see cref="AthenaOptionsValidator"/> checks any options (DX-01).
    /// </remarks>
    /// <param name="services">The services.</param>
    /// <param name="configuration">The section of the options, <c>configuration.GetSection("Athena")</c>; not the whole configuration.</param>
    /// <param name="configure">Changes the options after the section; may be <c>null</c>.</param>
    /// <param name="checkMode">
    /// What happens to a key that is not a property of the options, a value that cannot be converted and one that .NET reads
    /// differently from what it says (<see cref="AthenaConfigurationCheckMode"/>). The default refuses to start: the binder of .NET
    /// ignores a typo like <c>MaxRetrys</c> and drops a bad value inside of a dictionary or a list without a word.
    /// </param>
    public static IServiceCollection AddAthenaGateway(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<AthenaOptions>? configure = null,
        AthenaConfigurationCheckMode checkMode = AthenaConfigurationCheckMode.Fail)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if (!Enum.IsDefined(checkMode))
        {
            throw new ArgumentOutOfRangeException(nameof(checkMode), checkMode, null);
        }

        // The section goes first so that the code after it has the last word.
        AthenaConfigurationBinding.Add(services, configuration, checkMode);

        return services.AddAthenaGateway(configure);
    }

    /// <summary>
    /// Names the tenant or user a request runs for. Requests of different principals never share a cached
    /// result or a running query, and with <see cref="AddAthenaClientFactory"/> each principal's statements
    /// run with a client of its own.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="resolve">
    /// Returns the key of the principal from the services of the request, <c>null</c> for nobody in particular.
    /// It is called once per request.
    /// </param>
    public static IServiceCollection AddAthenaPrincipal(this IServiceCollection services, Func<IServiceProvider, string?> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);

        return services.AddScoped<IAthenaPrincipalProvider>(sp => new DelegateAthenaPrincipalProvider(resolve, sp));
    }

    /// <summary>
    /// Declares the tables a query may read in place of one another: one for each tenant, or the data sets a client may
    /// choose from. <c>IAthenaTables.Select</c> picks from the set; the name of a table is never made of what a client
    /// sent. With a schema builder use <c>AddAthenaTableSet</c> there: it adds the enum a client chooses from.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="name">The name of the set; it makes the name of the enum type (<c>orders</c> gives <c>OrdersDataset</c>).</param>
    /// <param name="configure">Declares the tables.</param>
    public static IServiceCollection AddAthenaTableSet(this IServiceCollection services, string name, Action<AthenaTableSetBuilder> configure)
        => AthenaTableSetRegistration.Add(services, name, configure);

    /// <summary>
    /// Sets the limits, the workgroup, the timeouts, the cache and the rest that depend on who asks: a tenant with a larger
    /// plan, a user with a stricter budget. The layer comes last, after the global settings, the entity, the field and
    /// the operation, and only the code of the resolver (<c>.WithSettings(...)</c>) comes after it. The client cannot
    /// reach it: it only narrows a request with <c>@athena</c>.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="resolve">
    /// Told the principal and the values the layers before it made, returns what changes for this user, or <c>null</c>.
    /// It is called for every query of a request and once for the budget of the request; keep it quick.
    /// </param>
    public static IServiceCollection AddAthenaUserSettings(
        this IServiceCollection services,
        Func<AthenaUserSettingsContext, AthenaUserSettings?> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);

        return services.AddScoped<IAthenaUserSettingsProvider>(_ => new DelegateAthenaUserSettingsProvider(resolve));
    }

    /// <summary>
    /// Makes the queries of a request that a client repeats the same queries: <paramref name="resolve"/> returns the key
    /// the client chose (an <c>Idempotency-Key</c> header, for instance), and the <c>ClientRequestToken</c> of every
    /// start call becomes a hash of the key, the path of the field and the statement. A repeat of the request, while the
    /// first one runs or after it, finds the queries Athena already has instead of starting them again and paying for
    /// the scan twice. Without a key every start is new.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="resolve">
    /// Returns the key from the services of the request, <c>null</c> for a request without one. It is called once per request.
    /// </param>
    public static IServiceCollection AddAthenaIdempotencyKey(this IServiceCollection services, Func<IServiceProvider, string?> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);

        return services.AddScoped<IAthenaIdempotencyKeyProvider>(sp => new DelegateAthenaIdempotencyKeyProvider(resolve, sp));
    }

    /// <summary>
    /// Runs the statements of a principal (<see cref="AddAthenaPrincipal"/>) with a client of its own — its role,
    /// session tags, region or account — so that IAM and Lake Formation apply the rights of that principal.
    /// Statements without a principal, the startup checks and the health check use the registered
    /// <see cref="IAmazonAthena"/>.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="create">
    /// Creates the client of a principal. The gateway keeps it for the later requests of the principal and
    /// disposes it; use credentials that renew themselves or set <see cref="AthenaOptions.PrincipalClientLifetime"/>.
    /// </param>
    public static IServiceCollection AddAthenaClientFactory(
        this IServiceCollection services,
        Func<string, IServiceProvider, IAmazonAthena> create)
    {
        ArgumentNullException.ThrowIfNull(create);

        return services.AddSingleton<IAthenaClientFactory>(sp => new DelegateAthenaClientFactory(create, sp));
    }

    /// <summary>
    /// Reads the results of a principal (<see cref="AddAthenaPrincipal"/>) from S3 with a client of its own, so that IAM
    /// applies the rights of that principal to the bucket of the results; see <see cref="AthenaResultReader.S3"/>.
    /// Without it the results of principals are read with <c>GetQueryResults</c> through their Athena client.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="create">
    /// Creates the S3 client of a principal. The gateway keeps it and disposes it, like the Athena client
    /// of <see cref="AddAthenaClientFactory"/>.
    /// </param>
    public static IServiceCollection AddAthenaS3ClientFactory(
        this IServiceCollection services,
        Func<string, IServiceProvider, IAmazonS3> create)
    {
        ArgumentNullException.ThrowIfNull(create);

        return services.AddSingleton<IAthenaS3ClientFactory>(sp => new DelegateAthenaS3ClientFactory(create, sp));
    }

    /// <summary>
    /// Records who ran which Athena statement, what it cost and what it returned: <paramref name="write"/> gets
    /// an <see cref="AthenaAuditEntry"/> for every statement, and one with <see cref="AthenaAuditOutcome.Refused"/> for
    /// every query a check refused before it had a statement. How much of the statement the entry holds, and what
    /// happens when a sink fails, are <see cref="AthenaOptions.AuditDetail"/> and <see cref="AthenaOptions.AuditFailureMode"/>.
    /// Any number of sinks may be added; each gets every entry.
    /// </summary>
    public static IServiceCollection AddAthenaAudit(
        this IServiceCollection services,
        Func<AthenaAuditEntry, CancellationToken, ValueTask> write)
    {
        ArgumentNullException.ThrowIfNull(write);

        return services.AddSingleton<IAthenaAuditSink>(new DelegateAthenaAuditSink(write));
    }

    /// <summary>
    /// Adds <typeparamref name="TSink"/> as a sink of the audit entries, see
    /// <see cref="AddAthenaAudit(IServiceCollection, Func{AthenaAuditEntry, CancellationToken, ValueTask})"/>.
    /// It is created for every request, so it may depend on the services of the request.
    /// </summary>
    public static IServiceCollection AddAthenaAudit<TSink>(this IServiceCollection services)
        where TSink : class, IAthenaAuditSink
        => services.AddScoped<IAthenaAuditSink, TSink>();

    /// <summary>
    /// Writes the audit entries to <c>ILogger</c>, category <c>HotChocolate.Data.Athena.Audit</c>: <c>Information</c> for a
    /// statement that succeeded, <c>Warning</c> for any other. A sink that is added once, however often this is called.
    /// </summary>
    public static IServiceCollection AddAthenaAuditLog(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAthenaAuditSink, LoggerAthenaAuditSink>());

        return services;
    }

    /// <summary>
    /// Gives principals scan quotas of their own instead of <see cref="AthenaOptions.DailyScanQuota"/> and
    /// <see cref="AthenaOptions.MonthlyScanQuota"/>: a plan, a trial, an exempt service account.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="resolve">
    /// Returns the quota of a principal (<c>null</c> for a request without one) from the services of the
    /// request, or <c>null</c> to keep the quota of the options. It is called once per request.
    /// </param>
    public static IServiceCollection AddAthenaScanQuota(
        this IServiceCollection services,
        Func<string?, IServiceProvider, AthenaScanQuota?> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);

        return services.AddScoped<IAthenaScanQuotaProvider>(sp => new DelegateAthenaScanQuotaProvider(resolve, sp));
    }

    /// <summary>
    /// Keeps the counters of the scan quotas in the registered <c>IDistributedCache</c>, so that the
    /// instances of the gateway count together. Call it before or after <see cref="AddAthenaGateway"/>.
    /// </summary>
    public static IServiceCollection AddAthenaDistributedQuotaStore(this IServiceCollection services)
        => services.Replace(ServiceDescriptor.Singleton<IAthenaQuotaStore, DistributedCacheAthenaQuotaStore>());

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
    /// Says who may see the statements of a request (GQL-14), asked once for a request that asked with
    /// <c>@athena(explain: true)</c> or <c>@athena(dryRun: true)</c> (<c>AddAthenaDirective(o => { o.Explain = true; o.DryRun = true; })</c>)
    /// or for which <see cref="IAthenaRequestLimitsProvider"/> asked. Without this call nobody may.
    /// </summary>
    public static IServiceCollection AddAthenaExplain(this IServiceCollection services, Func<AthenaExplainRequest, AthenaExplainAccess> access)
    {
        ArgumentNullException.ThrowIfNull(access);

        return services.AddSingleton(new AthenaExplainPolicy(access));
    }

    /// <summary>
    /// Adds the predicate to the queries of fields that read <typeparamref name="T"/> whose <c>where</c> names none of the
    /// columns it reads (GQL-13): lists, pages, counts, aggregations and relations, not the queries of the factory. Unlike a row
    /// filter it protects nothing: a condition of the client on those columns takes its place. The function is called for
    /// each query with the services of the request, so its values can follow the time or the user.
    /// <see cref="AthenaOptions.DefaultFilters"/> turns the defaults off for an entity or a field.
    /// </summary>
    public static IServiceCollection AddAthenaDefaultFilter<T>(
        this IServiceCollection services,
        Func<IServiceProvider, System.Linq.Expressions.Expression<Func<T, bool>>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        return services.AddSingleton<IAthenaDefaultFilter>(new AthenaDefaultFilter<T>(predicate));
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
    /// Gives the server the last word over a query: <paramref name="review"/> runs after the arguments of the
    /// client are applied, for the queries of fields, pages, aggregations, relations and counts. It returns the
    /// query to run (changed or not) or throws <see cref="AthenaFinalQuery.Refuse"/> to refuse it. It sees the entity,
    /// the field, the user and the query as it will be sent, and is called for every entity: check
    /// <see cref="AthenaFinalQuery.EntityType"/>.
    /// </summary>
    public static IServiceCollection AddAthenaFinalQuery(
        this IServiceCollection services,
        Func<AthenaFinalQuery, AthenaQueryDefinition> review)
    {
        ArgumentNullException.ThrowIfNull(review);

        return services.AddSingleton<IAthenaQueryInterceptor>(new AthenaFinalQueryInterceptor(review));
    }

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

    /// <summary>
    /// Adds the check of liveness (OBS-11): it says that the gateway runs and calls no one, so that an orchestrator that restarts
    /// what is not alive does not restart the service because Athena is down. It carries the tag <see cref="AthenaHealthTags.Live"/>.
    /// </summary>
    /// <param name="builder">The health checks.</param>
    /// <param name="name">The name of the check.</param>
    /// <param name="failureStatus">Not used: the check does not fail.</param>
    /// <param name="tags">Replaces the tag <see cref="AthenaHealthTags.Live"/>.</param>
    public static IHealthChecksBuilder AddAthenaLiveness(
        this IHealthChecksBuilder builder,
        string name = "athena-live",
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null)
        => builder.Add(new HealthCheckRegistration(
            name,
            _ => new AthenaLivenessCheck(),
            failureStatus,
            tags ?? [AthenaHealthTags.Live]));

    /// <summary>
    /// Adds the deep check of readiness (OBS-11): <c>GetWorkGroup</c> and, by default, a <c>SELECT 1</c> in every workgroup the gateway
    /// uses, with the answer kept for a short time (<see cref="AthenaOptions.Health"/>), so that probes that come often cost the quota of calls
    /// no more than one check does. An open circuit breaker is told at once and without a call. It carries the tag <see cref="AthenaHealthTags.Ready"/>.
    /// With <see cref="AthenaReadinessDepth.Query"/> (the default) it needs <see cref="AddAthenaGateway"/>.
    /// </summary>
    /// <param name="builder">The health checks.</param>
    /// <param name="name">The name of the check.</param>
    /// <param name="failureStatus">The status of a failure of Athena or of the circuit; <see cref="HealthStatus.Unhealthy"/> when <c>null</c>. A workgroup that is not enabled is <see cref="HealthStatus.Degraded"/>.</param>
    /// <param name="tags">Replaces the tag <see cref="AthenaHealthTags.Ready"/>.</param>
    public static IHealthChecksBuilder AddAthenaReadiness(
        this IHealthChecksBuilder builder,
        string name = "athena-ready",
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null)
    {
        // One check and one window for every registration, whatever the name.
        builder.Services.TryAddSingleton(sp => new AthenaReadiness(
            sp.GetRequiredService<IAmazonAthena>(),
            sp.GetRequiredService<IOptions<AthenaOptions>>(),
            sp.GetService<AthenaQueryRunner>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<AthenaReadiness>>()));

        return builder.Add(new HealthCheckRegistration(
            name,
            sp => new AthenaReadinessCheck(sp.GetRequiredService<AthenaReadiness>()),
            failureStatus,
            tags ?? [AthenaHealthTags.Ready]));
    }
}

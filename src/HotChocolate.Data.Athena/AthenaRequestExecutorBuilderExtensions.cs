using HotChocolate;
using HotChocolate.Collections.Immutable;
using HotChocolate.Data;
using HotChocolate.Data.Athena;
using HotChocolate.Configuration;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Filters.Expressions;
using HotChocolate.Data.Sorting;
using HotChocolate.Data.Sorting.Expressions;
using HotChocolate.Types;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Execution.Instrumentation;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Language;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

public static class AthenaRequestExecutorBuilderExtensions
{
    /// <summary>
    /// Adds filtering with the default operations of Hot Chocolate plus the string operations of
    /// <see cref="AthenaFilterOperations"/>: <c>matches</c>, <c>ieq</c>, <c>icontains</c>,
    /// <c>istartsWith</c>, <c>iendsWith</c>, <c>like</c>, <c>nlike</c>, <c>ilike</c>, <c>nilike</c>, <c>isNan</c> and <c>isFinite</c> for floating point fields,
    /// and <c>neqOrNull</c>, <c>ninOrNull</c> beside every <c>neq</c> and <c>nin</c>.
    /// </summary>
    /// <param name="builder">The schema builder.</param>
    /// <param name="configure">Changes the convention further.</param>
    /// <param name="disabledOperators">The names of the operators that are not in the schema at all (FLT-23).</param>
    /// <param name="removeUntranslatable">
    /// Takes out of <c>where</c> what the library cannot turn into SQL (HC-07): a property that is not a column,
    /// <c>JsonElement</c>, <c>byte[]</c>, a dictionary that is not a map with a filter, a property of a type of the framework that
    /// is no row, the elements of an array that are arrays or no rows, and the hour and the time of day of a date. Without it
    /// the client sees them and gets an error when it asks.
    /// </param>
    public static IRequestExecutorBuilder AddAthenaFiltering(
        this IRequestExecutorBuilder builder,
        Action<IFilterConventionDescriptor>? configure = null,
        IEnumerable<string>? disabledOperators = null,
        bool removeUntranslatable = true)
    {
        builder.AddAthenaTypes();

        if (removeUntranslatable)
        {
            builder.TryAddTypeInterceptor(new AthenaFilterCleanup());
        }

        return builder
            .TryAddTypeInterceptor(new AthenaOperatorRemoval(disabledOperators)).TryAddTypeInterceptor<AthenaNullSafeOperations>().TryAddTypeInterceptor<AthenaJsonFields>().TryAddTypeInterceptor<AthenaHierarchyFields>().TryAddTypeInterceptor(new AthenaRelativeTimeOperations(removeUntranslatable)).TryAddTypeInterceptor(new AthenaDatePartOperations(removeUntranslatable)).TryAddTypeInterceptor<AthenaRelationFilterFields>().TryAddTypeInterceptor<AthenaPartitionContract>().AddFiltering(convention =>
        {
            convention.AddDefaults();

            convention.BindRuntimeType<AthenaDecimal, ComparableOperationFilterInputType<AthenaDecimal>>();
            convention.BindRuntimeType<AthenaDecimal?, ComparableOperationFilterInputType<AthenaDecimal?>>();
            convention.BindRuntimeType<System.Net.IPAddress, AthenaIpAddressOperationFilterInputType>();

            convention.Operation(AthenaFilterOperations.Matches).Name("matches");
            convention.Operation(AthenaFilterOperations.IEquals).Name("ieq");
            convention.Operation(AthenaFilterOperations.IContains).Name("icontains");
            convention.Operation(AthenaFilterOperations.IStartsWith).Name("istartsWith");
            convention.Operation(AthenaFilterOperations.IEndsWith).Name("iendsWith");
            convention.Operation(AthenaFilterOperations.Like).Name("like");
            convention.Operation(AthenaFilterOperations.NotLike).Name("nlike");
            convention.Operation(AthenaFilterOperations.ILike).Name("ilike");
            convention.Operation(AthenaFilterOperations.NotILike).Name("nilike");

            convention.Configure<StringOperationFilterInputType>(type =>
            {
                type.Operation(AthenaFilterOperations.Matches).Type<StringType>();
                type.Operation(AthenaFilterOperations.IEquals).Type<StringType>();
                type.Operation(AthenaFilterOperations.IContains).Type<StringType>();
                type.Operation(AthenaFilterOperations.IStartsWith).Type<StringType>();
                type.Operation(AthenaFilterOperations.IEndsWith).Type<StringType>();
                type.Operation(AthenaFilterOperations.Like).Type<StringType>().Description(AthenaLikePattern.LikeDescription);
                type.Operation(AthenaFilterOperations.NotLike).Type<StringType>().Description(AthenaLikePattern.NotLikeDescription);
                type.Operation(AthenaFilterOperations.ILike).Type<StringType>().Description(AthenaLikePattern.ILikeDescription);
                type.Operation(AthenaFilterOperations.NotILike).Type<StringType>().Description(AthenaLikePattern.NotILikeDescription);
            });

            convention.Operation(AthenaFilterOperations.IsNaN).Name("isNan");
            convention.Operation(AthenaFilterOperations.IsFinite).Name("isFinite");
            convention.Operation(AthenaFilterOperations.HasKey).Name("hasKey");
            convention.Operation(AthenaFilterOperations.InLast).Name(AthenaRelativeTimeOperations.InLast);
            convention.Operation(AthenaFilterOperations.InNext).Name(AthenaRelativeTimeOperations.InNext);

            foreach (var part in AthenaDateParts.Parts.Concat(AthenaDateParts.Periods))
            {
                convention.Operation(part.Id).Name(part.Name);
            }

            // Hot Chocolate 16 has one filter type for double and float.
            convention.Configure<FloatOperationFilterInputType>(type =>
            {
                type.Operation(AthenaFilterOperations.IsNaN).Type<BooleanType>();
                type.Operation(AthenaFilterOperations.IsFinite).Type<BooleanType>();
            });

            // map(varchar, V): its entries are filtered like an array of rows, and a key is looked for with hasKey.
            foreach (var valueType in AthenaMapFilters.ValueTypes)
            {
                AthenaMapFilters.Bind(convention, valueType);
            }

            // Hot Chocolate wants a handler for every operation; these are translated by PrestoFilterVisitor.
            convention.AddProviderExtension(
                new QueryableFilterProviderExtension(provider => provider.AddFieldHandler(new AthenaFilterFieldHandler())));

            configure?.Invoke(convention);
        });
    }

    /// <summary>
    /// <c>AddSorting()</c> of Hot Chocolate with the values <c>ASC_NULLS_FIRST</c>, <c>ASC_NULLS_LAST</c>,
    /// <c>DESC_NULLS_FIRST</c> and <c>DESC_NULLS_LAST</c> beside <c>ASC</c> and <c>DESC</c> (GQL-15): the client says where the
    /// rows without a value stand, and cursor pages follow that.
    /// </summary>
    /// <param name="builder">The schema builder.</param>
    /// <param name="configure">Changes the convention further.</param>
    /// <param name="removeUntranslatable">
    /// Takes out of <c>order</c> what the library cannot turn into <c>ORDER BY</c> (HC-07): a property that is not a column,
    /// <c>JsonElement</c> (the engine does not order <c>json</c>) and a row none of whose fields the engine orders (a row with such
    /// fields is ordered by them, MIX-01). Without it the client sees them and gets an error when it asks.
    /// </param>
    /// <param name="ignoreCase">
    /// Adds the values that sort text without regard to case (FLT-20): <c>ASC_IGNORE_CASE</c>, <c>DESC_IGNORE_CASE</c> and the four
    /// with <c>NULLS_FIRST</c> / <c>NULLS_LAST</c> in front of <c>IGNORE_CASE</c>. <c>false</c> leaves them out of the schema;
    /// <see cref="AthenaOptions.SortIgnoreCase"/> and the layers of the settings refuse them where the schema has them.
    /// </param>
    public static IRequestExecutorBuilder AddAthenaSorting(
        this IRequestExecutorBuilder builder,
        Action<ISortConventionDescriptor>? configure = null,
        bool removeUntranslatable = true,
        bool ignoreCase = true)
    {
        if (removeUntranslatable)
        {
            builder.TryAddTypeInterceptor(new AthenaSortCleanup());
        }

        builder.TryAddTypeInterceptor<AthenaHierarchyFields>();

        return builder.AddSorting(convention =>
        {
            convention.AddDefaults();

            // An address is one value, not an object to sort by its parts (TYPE-13).
            convention.BindRuntimeType<System.Net.IPAddress, DefaultSortEnumType>();

            var operations = ignoreCase ? [.. AthenaSortOperations.All, .. AthenaSortOperations.IgnoreCase] : AthenaSortOperations.All;

            foreach (var (id, name) in operations)
            {
                convention.Operation(id).Name(name);
            }

            convention.ConfigureEnum<DefaultSortEnumType>(type =>
            {
                foreach (var (id, _) in operations)
                {
                    type.Operation(id);
                }
            });

            convention.AddProviderExtension(
                new QueryableSortProviderExtension(provider => provider.AddOperationHandler(new AthenaSortOperationHandler())));

            configure?.Invoke(convention);
        });
    }

    /// <summary>
    /// Maps <see cref="AthenaDecimal"/> to the scalar <c>BigDecimal</c> and <see cref="System.Net.IPAddress"/> (<c>ipaddress</c>, TYPE-13)
    /// to the scalar <c>IpAddress</c>. A scalar appears in the schema only when a field uses its type.
    /// <see cref="AddAthenaFiltering"/> calls this already.
    /// </summary>
    public static IRequestExecutorBuilder AddAthenaTypes(this IRequestExecutorBuilder builder)
        => builder.BindRuntimeType<AthenaDecimal, AthenaDecimalType>().BindRuntimeType<System.Net.IPAddress, AthenaIpAddressType>().TryAddTypeInterceptor<AthenaTotalCountTypes>();

    /// <summary>
    /// Declares a table set and adds the enum of its keys to the schema, <c>OrdersDataset</c> for the set <c>orders</c>,
    /// for the argument <c>dataset</c> of <see cref="AthenaDatasetAttribute"/>: a client chooses a table from this list and
    /// nothing else. Only the keys are in the schema, never the names of the tables.
    /// </summary>
    /// <param name="builder">The schema builder.</param>
    /// <param name="name">The name of the set.</param>
    /// <param name="configure">Declares the tables.</param>
    public static IRequestExecutorBuilder AddAthenaTableSet(
        this IRequestExecutorBuilder builder,
        string name,
        Action<AthenaTableSetBuilder> configure)
    {
        AthenaTableSetRegistration.Add(builder.Services, name, configure, out var set);

        return builder.AddType(new EnumType(descriptor =>
        {
            descriptor.Name(set.TypeName).Description($"The data sets of `{set.Name}` a client may choose from.");

            foreach (var key in set.Keys)
            {
                descriptor.Value(key).Name(key);
            }
        }));
    }

    /// <summary>
    /// Writes every <see cref="long"/> of the schema (<c>bigint</c> of Athena) as the string scalar <c>BigInt</c>
    /// (<see cref="AthenaBigIntType"/>) instead of the number <c>Long</c>: JavaScript reads a number above 2^53
    /// with other digits. Fields, arguments and filters change alike. For a single field use
    /// <c>[GraphQLType&lt;AthenaBigIntType&gt;]</c> on its property instead.
    /// </summary>
    public static IRequestExecutorBuilder AddAthenaLongAsString(this IRequestExecutorBuilder builder)
        => builder.BindRuntimeType<long, AthenaBigIntType>().TryAddTypeInterceptor<AthenaBigIntFilters>();

    /// <summary>
    /// Writes every <see cref="DateTime"/> of the schema (<c>timestamp</c> of Athena, without a zone) as the scalar <c>LocalDateTime</c>
    /// (<see cref="AthenaLocalDateTimeType"/>), a date and a time of the wall clock without <c>Z</c>, and reads such a column as
    /// <see cref="DateTimeKind.Unspecified"/> instead of a moment of UTC (TYPE-07). Fields, arguments and filters change alike.
    /// </summary>
    public static IRequestExecutorBuilder AddAthenaLocalDateTime(this IRequestExecutorBuilder builder)
    {
        builder.Services.Configure<AthenaOptions>(o => o.LocalTimestamps = true);

        return builder
            .BindRuntimeType<DateTime, AthenaLocalDateTimeType>()
            .AddConvention<IFilterConvention>(_ => new FilterConventionExtension(convention =>
            {
                convention.BindRuntimeType<DateTime, AthenaLocalDateTimeOperationFilterInputType>();
                convention.BindRuntimeType<DateTime?, AthenaLocalDateTimeOperationFilterInputType>();
            }));
    }

    /// <summary>
    /// Adds the directive <c>query @athena(timeout: 10, maxScannedBytes: 1000000, maxQueries: 3, maxAge: 60)</c>:
    /// the client narrows what the whole operation may do with Athena. The server's limits stay, the smaller
    /// of the two applies. Without this call the directive does not exist.
    /// </summary>
    /// <param name="builder">The schema builder.</param>
    /// <param name="configure">Turns single arguments off; an argument that is off is not in the schema.</param>
    public static IRequestExecutorBuilder AddAthenaDirective(
        this IRequestExecutorBuilder builder,
        Action<AthenaDirectiveOptions>? configure = null)
    {
        var options = new AthenaDirectiveOptions();
        configure?.Invoke(options);

        // The statements of a request go into the response by the listener of the statistics (GQL-14), and so do the statistics
        // the client asks for (OBS-12).
        if (options.Explain || options.DryRun || options.Statistics)
        {
            builder.AddAthenaStatistics();
        }

        return builder.AddDirectiveType(new AthenaDirectiveType(options));
    }

    /// <summary>
    /// Adds the mutations <c>invalidateAthenaTable(table: "sales.orders")</c> and <c>clearAthenaCache</c>, which drop the results of
    /// a table or everything from the cache of the gateway (PERF-11, <see cref="IAthenaCacheInvalidator"/>). The mutations go to the
    /// type named <c>Mutation</c>, which this call creates when the schema has none; an application that has its own
    /// (<c>AddMutationType</c>) registers it before this call. The schema has them only after this call. The server says for every request whether it may
    /// invalidate (the user, the principal and the table are in <see cref="AthenaCacheAdminRequest"/>); a request that may not gets
    /// <see cref="AthenaErrorCodes.Forbidden"/>.
    /// </summary>
    /// <param name="builder">The schema builder.</param>
    /// <param name="allow">Whether the request may invalidate; there is no default: nobody may unless it says so.</param>
    public static IRequestExecutorBuilder AddAthenaCacheAdmin(this IRequestExecutorBuilder builder, Func<AthenaCacheAdminRequest, bool> allow)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(allow);

        builder.Services.AddSingleton(new AthenaCacheAdminPolicy(allow));

        return builder
            .ConfigureSchema(schema =>
            {
                try
                {
                    schema.AddMutationType(d => d.Name(OperationTypeNames.Mutation));
                }
                catch (ArgumentException)
                {
                    // The application has a Mutation type of its own, registered before: the mutations come beside its fields.
                }
            })
            .AddTypeExtension<AthenaCacheMutations>();
    }

    /// <summary>
    /// Turns <c>@defer</c> on (GQL-11): the client puts the expensive parts of a response - <c>totalCount</c>, aggregations,
    /// relations - into a deferred fragment, and the rest comes first. A <c>totalCount</c> that is deferred is counted after
    /// the page is returned; <see cref="AthenaOptions.DeferTotalCount"/> turns that off for an entity or a field. Without
    /// this call (or <c>EnableDefer</c> of Hot Chocolate) the schema has no <c>@defer</c>.
    /// </summary>
    public static IRequestExecutorBuilder AddAthenaDefer(this IRequestExecutorBuilder builder)
        => builder.AddAthenaTypes().TryAddTypeInterceptor<AthenaDeferredCountTypes>().ModifyOptions(o => o.EnableDefer = true);

    /// <summary>
    /// Compares the settings of Hot Chocolate with those of the gateway when the executor of the schema is created:
    /// the <c>ExecutionTimeout</c> of a request against <see cref="AthenaOptions.QueryTimeout"/> and
    /// <see cref="AthenaOptions.TotalTimeout"/>, and the <c>MaxPageSize</c> of a field against
    /// <see cref="AthenaOptions.MaxLimit"/>. <see cref="AthenaOptions.SettingsCheck"/> says what a finding does.
    /// </summary>
    public static IRequestExecutorBuilder AddAthenaSettingsCheck(this IRequestExecutorBuilder builder)
        => builder.ConfigureOnRequestExecutorCreated(executor => AthenaSettingsCheckRunner.Run(executor.Schema));

    /// <summary>
    /// Puts the fields of <typeparamref name="T"/> on the query type without a resolver: <c>orders</c>,
    /// <c>ordersPage</c>, <c>ordersConnection</c>, <c>ordersAggregate</c> and, with
    /// <see cref="AthenaEntityOptions.SingularName"/>, the field by key. The fields go to the type named
    /// <c>Query</c> (<c>AddQueryType(d =&gt; d.Name(OperationTypeNames.Query))</c>), beside the fields you wrote.
    /// The rules of the library work on them as on any other field: column authorization, masks, row filters,
    /// the partition check and every limit.
    /// </summary>
    /// <param name="builder">The schema builder.</param>
    /// <param name="name">The name of the list field; the others are <c>{name}Page</c>, <c>{name}Connection</c>, <c>{name}Aggregate</c>.</param>
    /// <param name="table">The table; without it the <see cref="AthenaTableAttribute"/> of <typeparamref name="T"/> names it.</param>
    /// <param name="configure">Chooses the fields and their arguments.</param>
    public static IRequestExecutorBuilder AddAthenaEntity<T>(
        this IRequestExecutorBuilder builder,
        string name,
        AthenaTable? table = null,
        Action<AthenaEntityOptions>? configure = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = new AthenaEntityOptions();
        configure?.Invoke(options);

        var registration = AthenaEntityRegistration.Create(typeof(T), name, table, options);

        // The startup check of the tables reads the same pair; a table read with asOf has to be an Iceberg table.
        builder.Services.AddSingleton(new AthenaTableRegistration(
            typeof(T),
            registration.Table,
            options.Arguments.HasFlag(AthenaArguments.AsOf) || options.Arguments.HasFlag(AthenaArguments.AsOfVersion)
                || options.IcebergMetadata != AthenaIcebergMetadata.None));

        if (options.Settings is { } settings)
        {
            builder.Services.ConfigureAthenaEntity<T>(settings);
        }

        return builder
            .AddTypeExtension(new ObjectTypeExtension(descriptor =>
            {
                descriptor.Name(OperationTypeNames.Query);
                AthenaEntityFieldBuilder.Configure<T>(descriptor, registration);
            }))
            .ConfigureOnRequestExecutorCreated(executor => AthenaEntityFieldBuilder.Verify(executor.Schema, registration));
    }

    /// <summary>
    /// Gives the fields of Athena the arguments, the filter and the order that the attributes
    /// <c>[UseAthenaArguments]</c>, <c>[UseFiltering]</c> and <c>[UseSorting]</c> give a field written by hand (HC-03), without
    /// naming them on every field: the fields that return an <c>IExecutable&lt;T&gt;</c> of an entity of Athena (a class with
    /// <see cref="AthenaTableAttribute"/>, or one named by <see cref="AthenaDefaultsOptions.Entity{T}"/>), and, in a
    /// document (schema-first), the fields with <c>@athenaTable(name: "sales.orders")</c>, which the library also resolves.
    /// A field that has any of those already, or was made by <c>UseAthena</c> or <c>AddAthenaEntity</c>, is left as its author
    /// made it. Needs <c>AddAthenaFiltering()</c> (or <c>AddFiltering()</c>) and <c>AddSorting()</c>. Call it once.
    /// </summary>
    /// <param name="builder">The schema builder.</param>
    /// <param name="configure">Chooses the arguments the fields get and declares the entities.</param>
    public static IRequestExecutorBuilder AddAthenaDefaults(
        this IRequestExecutorBuilder builder,
        Action<AthenaDefaultsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = new AthenaDefaultsOptions();
        configure?.Invoke(options);

        foreach (var bind in options.Bindings)
        {
            bind(builder);
        }

        return builder
            .AddDirectiveType<AthenaTableDirectiveType>()
            .TryAddTypeInterceptor(new AthenaDefaultsInterceptor(options));
    }

    /// <summary>
    /// Gives the fields that read Athena weights in the cost analysis of Hot Chocolate (HC-04): one for a table, one for a field
    /// by its coordinates, or one derived from the size of the table. Hot Chocolate weighs every field with a resolver 10
    /// whatever it reads; with these a query of a table of terabytes weighs more than one of a table of rows, and
    /// <c>MaxFieldCost</c> refuses it before a statement is sent. Nothing changes without this call.
    /// </summary>
    /// <param name="builder">The schema builder.</param>
    /// <param name="configure">Gives the weights.</param>
    public static IRequestExecutorBuilder AddAthenaCostWeights(
        this IRequestExecutorBuilder builder,
        Action<AthenaCostWeightOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new AthenaCostWeightOptions();
        configure(options);

        return builder.TryAddTypeInterceptor(new AthenaCostWeightInterceptor(options));
    }

    /// <summary>
    /// Writes the statistics of the Athena queries of a request into the <c>extensions</c> of its response
    /// when <see cref="AthenaOptions.IncludeStatisticsInExtensions"/> is set. For the server to decide for every request,
    /// use <see cref="AddAthenaStatistics(IRequestExecutorBuilder, Func{AthenaStatisticsRequest, bool})"/>.
    /// </summary>
    public static IRequestExecutorBuilder AddAthenaStatistics(this IRequestExecutorBuilder builder)
        => builder.AddDiagnosticEventListener<AthenaStatisticsListener>();

    /// <summary>
    /// Writes the statistics of the Athena queries of a request into the <c>extensions</c> of its response for the requests that
    /// <paramref name="show"/> says yes to (OBS-12). The function is called once for every request, with the user, the services (so the
    /// environment), the name of the operation and whether the client asked with <c>@athena(statistics: true)</c> (the argument is in
    /// the schema when <see cref="AthenaDirectiveOptions.Statistics"/> is set); it may say "only for administrators", "only in
    /// Development", "only when the client asked" or "always". Where a rule is set, it replaces
    /// <see cref="AthenaOptions.IncludeStatisticsInExtensions"/>; a rule that throws shows nothing. One rule for the application: the
    /// last call wins.
    /// </summary>
    /// <param name="builder">The schema builder.</param>
    /// <param name="show">Whether the response of the request carries the statistics.</param>
    public static IRequestExecutorBuilder AddAthenaStatistics(this IRequestExecutorBuilder builder, Func<AthenaStatisticsRequest, bool> show)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(show);

        builder.Services.AddSingleton(new AthenaStatisticsPolicy(show));

        return builder.AddAthenaStatistics();
    }
}

/// <summary>
/// Accepts the operations with an id of <see cref="AthenaFilterOperations.FirstCustomId"/> and above,
/// so that the schema can be built. The filter itself is turned into SQL, never into an expression.
/// </summary>
internal sealed class AthenaFilterFieldHandler : FilterFieldHandler<QueryableFilterContext, System.Linq.Expressions.Expression>
{
    public override bool CanHandle(
        ITypeCompletionContext context,
        IFilterInputTypeConfiguration typeConfiguration,
        IFilterFieldConfiguration fieldConfiguration)
        => fieldConfiguration is FilterOperationFieldConfiguration { Id: >= AthenaFilterOperations.FirstCustomId };
}

internal sealed class AthenaStatisticsListener : ExecutionDiagnosticEventListener
{
    // Whether the response carries the statistics is decided when the operation starts (OBS-12) and read when the response is complete.
    public override IDisposable ExecuteRequest(RequestContext context) => new RequestScope(context);

    // `explain` and `dryRun` of the directive (GQL-14) hold for the queries of the factory too, which have no field to read
    // them from: they are read when the operation starts.
    public override IDisposable ExecuteOperation(RequestContext context)
    {
        if (!context.TryGetOperationDefinition(out var operation))
        {
            return EmptyScope;
        }

        var athena = operation.Directives.FirstOrDefault(d => d.Name.Value == AthenaDirectiveType.DirectiveName);
        DecideStatistics(context, operation, athena);

        if (athena is { } directive && context.RequestServices.GetService<AthenaRequestScope>() is { } scope)
        {
            bool Is(string argument)
            {
                var node = directive.Arguments.FirstOrDefault(a => a.Name.Value == argument)?.Value;

                if (node is HotChocolate.Language.VariableNode variable && context.VariableValues.Length > 0)
                {
                    node = context.VariableValues[0].TryGetValue<HotChocolate.Language.IValueNode>(variable.Name.Value, out var value) ? value : null;
                }

                return node is HotChocolate.Language.BooleanValueNode { Value: true };
            }

            var explain = Is(AthenaDirectiveType.Explain);
            var dryRun = Is(AthenaDirectiveType.DryRun);

            if (explain || dryRun)
            {
                scope.AskExplain(
                    explain,
                    dryRun,
                    context.ContextData.TryGetValue("ClaimsPrincipal", out var user) ? user as System.Security.Claims.ClaimsPrincipal : null,
                    operation.Name?.Value);
                context.ContextData[AthenaRequestScope.ContextDataKey] = scope;
            }
        }

        return EmptyScope;
    }

    // Registered twice (statistics and the directive), the first listener decides. The cache warmer reads no response: it is
    // not asked, so a rule that expects a user is not called for it.
    private static void DecideStatistics(RequestContext context, OperationDefinitionNode operation, DirectiveNode? directive)
    {
        var data = context.ContextData;

        if (data.ContainsKey(AthenaStatisticsDecision.ContextDataKey))
        {
            return;
        }

        var services = context.RequestServices;

        data[AthenaStatisticsDecision.ContextDataKey] = !data.ContainsKey(AthenaCacheWarmup.StateKey)
            && AthenaStatisticsDecision.Decide(
                services,
                services.GetService<IOptions<AthenaOptions>>()?.Value,
                data.TryGetValue("ClaimsPrincipal", out var user) ? user as System.Security.Claims.ClaimsPrincipal : null,
                operation.Name?.Value,
                ClientAsked(context, directive),
                () => services.GetService<AthenaRequestScope>()?.Principal);
    }

    // `@athena(statistics: true)`, or a variable that is true. Where a batch of variables runs the operation once for each set of
    // values, the client asks when every set does.
    private static bool ClientAsked(RequestContext context, DirectiveNode? directive)
    {
        var node = directive?.Arguments.FirstOrDefault(a => a.Name.Value == AthenaDirectiveType.Statistics)?.Value;

        return node switch
        {
            BooleanValueNode literal => literal.Value,
            VariableNode variable => context.VariableValues.All(values => values.TryGetValue<IValueNode>(variable.Name.Value, out var value) && value is BooleanValueNode { Value: true }),
            _ => false
        };
    }

    private sealed class RequestScope(RequestContext context) : IDisposable
    {
        private const string Done = "HotChocolate.Data.Athena.Statistics";

        public void Dispose()
        {
            // Registered twice (statistics and the directive), the first one does the work.
            if (!context.ContextData.TryAdd(Done, null))
            {
                return;
            }

            // A request whose queries all came from the factory has no field that left its scope here.
            if (!context.ContextData.ContainsKey(AthenaRequestScope.ContextDataKey)
                && context.RequestServices.GetService<AthenaRequestScope>() is { } scope)
            {
                context.ContextData[AthenaRequestScope.ContextDataKey] = scope;
            }

            var statistics = context.ContextData.TryGetValue(AthenaStatisticsDecision.ContextDataKey, out var shown) && shown is true;

            if (context.Result is OperationResult result)
            {
                Add(result, context.ContextData, statistics);
            }
            else if (context.Result is ResponseStream stream)
            {
                // A response in parts (`@defer`): the deferred parts run queries after this point, so the statistics of the
                // request are complete with the last part only.
                var data = context.ContextData;
                var include = statistics;
                var parts = new ResponseStream(() => WithStatistics(stream, data, include), stream.Kind);

                parts.RegisterForCleanup(stream);
                context.Result = parts;
            }
        }

        private static async IAsyncEnumerable<OperationResult> WithStatistics(
            ResponseStream stream,
            IDictionary<string, object?> data,
            bool statistics)
        {
            await foreach (var part in stream.ReadResultsAsync())
            {
                if (part.HasNext != true)
                {
                    Add(part, data, statistics);
                }

                yield return part;
            }
        }

        private static void Add(OperationResult result, IDictionary<string, object?> data, bool statistics)
        {
            if (!data.TryGetValue(AthenaRequestScope.ContextDataKey, out var value) || value is not AthenaRequestScope scope)
            {
                return;
            }

            var athena = statistics && scope.Queries > 0 ? scope.ToExtension() : null;

            if (scope.Explanations is { } explanations)
            {
                (athena ??= [])["explain"] = explanations;
            }

            if (athena is not null)
            {
                var extensions = result.Extensions ?? ImmutableOrderedDictionary<string, object?>.Empty;
                result.Extensions = extensions.SetItem("athena", athena);
            }
        }
    }
}

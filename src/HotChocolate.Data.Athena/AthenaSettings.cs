using HotChocolate.Data.Athena.Metadata;
using System.Globalization;
using System.Reflection;
using HotChocolate.Resolvers;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the server fixes for an operation it knows (<see cref="AthenaOptions.Operations"/>): the settings of its
/// queries and the budget of the whole request. What is not set stays what it is without the operation.
/// </summary>
public sealed class AthenaOperationSettings
{
    /// <summary>The settings of every query of the operation; they come after those of the entity and of the field.</summary>
    public AthenaSettings Query { get; set; } = new();

    /// <summary>
    /// The bytes all the queries of the request may scan together, instead of <see cref="AthenaOptions.MaxScannedBytesPerRequest"/>.
    /// The operation is known, so this may be more than the global limit as well as less. A client may still narrow it.
    /// </summary>
    public long? MaxScannedBytesPerRequest { get; set; }

    /// <summary>The queries the request may run, instead of <see cref="AthenaOptions.MaxQueriesPerRequest"/>.</summary>
    public int? MaxQueriesPerRequest { get; set; }
}

/// <summary>
/// The settings of <see cref="AthenaOptions"/> that can differ per entity and per field. Every value is
/// optional: what a layer does not set comes from the layer before it. The order is global
/// (<see cref="AthenaOptions"/>), entity, field; the narrower layer wins and may lower a value as well as raise it.
/// </summary>
public sealed class AthenaSettings
{
    /// <summary>Lifts a limit that is a number of rows, values or conditions.</summary>
    public const int Unlimited = int.MaxValue;

    /// <inheritdoc cref="AthenaOptions.DefaultLimit"/>
    public int? DefaultLimit { get; set; }

    /// <inheritdoc cref="AthenaOptions.MaxLimit"/>
    public int? MaxLimit { get; set; }

    /// <summary>The biggest <c>skip</c>, see <see cref="AthenaOptions.MaxOffset"/>. <see cref="Unlimited"/> lifts it.</summary>
    public int? MaxOffset { get; set; }

    /// <inheritdoc cref="AthenaOptions.TakeOverLimit"/>
    public AthenaLimitHandling? TakeOverLimit { get; set; }

    /// <inheritdoc cref="AthenaOptions.SkipOverLimit"/>
    public AthenaLimitHandling? SkipOverLimit { get; set; }

    /// <inheritdoc cref="AthenaOptions.NegationMatchesNull"/>
    public bool? NegationMatchesNull { get; set; }

    /// <inheritdoc cref="AthenaOptions.JoinRelations"/>
    public bool? JoinRelations { get; set; }

    /// <inheritdoc cref="AthenaOptions.BatchByKey"/>
    public bool? BatchByKey { get; set; }

    /// <inheritdoc cref="AthenaOptions.ConsistentRead"/>
    public bool? ConsistentRead { get; set; }

    /// <inheritdoc cref="AthenaOptions.SnapshotCursors"/>
    public bool? SnapshotCursors { get; set; }

    /// <inheritdoc cref="AthenaOptions.SnapshotCache"/>
    public bool? SnapshotCache { get; set; }

    /// <inheritdoc cref="AthenaOptions.RelationBatchWindow"/>
    public TimeSpan? RelationBatchWindow { get; set; }

    /// <inheritdoc cref="AthenaOptions.Arguments"/>
    public AthenaArgumentPolicy Arguments { get; set; } = new();

    /// <inheritdoc cref="AthenaOptions.DefaultOrder"/>
    public string? DefaultOrder { get; set; }

    /// <inheritdoc cref="AthenaOptions.ForcedOrder"/>
    public string? ForcedOrder { get; set; }

    /// <inheritdoc cref="AthenaOptions.SortIgnoreCase"/>
    public bool? SortIgnoreCase { get; set; }

    /// <inheritdoc cref="AthenaOptions.StoredResultMaxRows"/>
    public int? StoredResultMaxRows { get; set; }

    /// <inheritdoc cref="AthenaOptions.RequirePartitionFilter"/>
    public bool? RequirePartitionFilter { get; set; }

    /// <inheritdoc cref="AthenaOptions.RequireAllPartitionFilters"/>
    public bool? RequireAllPartitionFilters { get; set; }

    /// <inheritdoc cref="AthenaOptions.RequireBoundedPartitionRanges"/>
    public bool? RequireBoundedPartitionRanges { get; set; }

    /// <inheritdoc cref="AthenaOptions.WorkGroup"/>
    public string? WorkGroup { get; set; }

    /// <inheritdoc cref="AthenaOptions.OutputLocation"/>
    public string? OutputLocation { get; set; }

    /// <inheritdoc cref="AthenaOptions.PrincipalOutputLocation"/>
    public string? PrincipalOutputLocation { get; set; }

    /// <summary>
    /// The time a query may take altogether, see <see cref="AthenaOptions.TotalTimeout"/>.
    /// <see cref="Timeout.InfiniteTimeSpan"/> lifts it.
    /// </summary>
    public TimeSpan? TotalTimeout { get; set; }

    /// <inheritdoc cref="AthenaOptions.QueryTimeout"/>
    public TimeSpan? QueryTimeout { get; set; }

    /// <summary>How often a query that failed with a retryable error is started again, see <see cref="AthenaOptions.MaxRetries"/>.</summary>
    public int? MaxRetries { get; set; }

    /// <summary>How long the gateway keeps a result in memory, see <see cref="AthenaOptions.CacheDuration"/>. Zero turns the cache off.</summary>
    public TimeSpan? CacheDuration { get; set; }

    /// <summary>
    /// How long after the cache term an expired result is still served while a fresh one is fetched, see
    /// <see cref="AthenaOptions.StaleWhileRevalidate"/>. Zero turns it off.
    /// </summary>
    public TimeSpan? StaleWhileRevalidate { get; set; }

    /// <summary>
    /// How old a result Athena may reuse, see <see cref="AthenaOptions.ResultReuseMaxAge"/>. Zero turns the reuse off.
    /// </summary>
    public TimeSpan? ResultReuseMaxAge { get; set; }

    /// <inheritdoc cref="AthenaOptions.UseExecutionParameters"/>
    public bool? UseExecutionParameters { get; set; }

    /// <inheritdoc cref="AthenaOptions.ParameterizeTypedLiterals"/>
    public bool? ParameterizeTypedLiterals { get; set; }

    /// <inheritdoc cref="AthenaOptions.Attribution"/>
    public AthenaAttribution? Attribution { get; set; }

    /// <inheritdoc cref="AthenaOptions.TotalCountWithPage"/>
    public bool? TotalCountWithPage { get; set; }

    /// <inheritdoc cref="AthenaOptions.DeferTotalCount"/>
    public bool? DeferTotalCount { get; set; }

    /// <inheritdoc cref="AthenaOptions.DefaultFilters"/>
    public bool? DefaultFilters { get; set; }

    /// <summary>The most rows <c>totalCount</c> counts, see <see cref="AthenaOptions.MaxTotalCount"/>. <see cref="Unlimited"/> lifts it.</summary>
    public int? MaxTotalCount { get; set; }

    /// <inheritdoc cref="AthenaOptions.ResultReader"/>
    public AthenaResultReader? ResultReader { get; set; }

    /// <summary>
    /// The operators of the filter that this layer switches off (<c>false</c>) or on again (<c>true</c>), by their names in the
    /// schema, see <see cref="AthenaOptions.FilterOperators"/>. The names of the layers before stay as they are.
    /// </summary>
    public IDictionary<string, bool> FilterOperators { get; } = new Dictionary<string, bool>(StringComparer.Ordinal);

    /// <summary>See <see cref="AthenaFilterLimits.MaxPredicates"/>. <see cref="Unlimited"/> lifts it.</summary>
    public int? MaxFilterPredicates { get; set; }

    /// <summary>See <see cref="AthenaFilterLimits.MaxDepth"/>. <see cref="Unlimited"/> lifts it.</summary>
    public int? MaxFilterDepth { get; set; }

    /// <summary>See <see cref="AthenaFilterLimits.MaxListSize"/>. <see cref="Unlimited"/> lifts it.</summary>
    public int? MaxFilterListSize { get; set; }

    /// <summary>See <see cref="AthenaFilterLimits.MaxPatternLength"/>. <see cref="Unlimited"/> lifts it.</summary>
    public int? MaxFilterPatternLength { get; set; }

    /// <summary>See <see cref="AthenaFilterLimits.MaxRelationFilters"/>. <see cref="Unlimited"/> lifts it, <c>0</c> turns the filter by relations off.</summary>
    public int? MaxFilterRelations { get; set; }

    /// <inheritdoc cref="AthenaOptions.MaxQueryLength"/>
    public int? MaxQueryLength { get; set; }

    /// <summary>
    /// The bytes one query may scan, see <see cref="AthenaOptions.MaxScannedBytesPerQuery"/>.
    /// <see cref="long.MaxValue"/> lifts the limit.
    /// </summary>
    public long? MaxScannedBytesPerQuery { get; set; }

    /// <summary>
    /// The memory the values of a result may take, see <see cref="AthenaOptions.MaxResultBytes"/>.
    /// <see cref="long.MaxValue"/> lifts the limit.
    /// </summary>
    public long? MaxResultBytes { get; set; }

    /// <summary>The bytes a query is expected to scan, see <see cref="AthenaOptions.ScanEstimate"/>. Zero removes the estimate.</summary>
    public long? ScanEstimate { get; set; }

    /// <summary>
    /// The bytes a query scans for one value of a partition column, see <see cref="AthenaOptions.PartitionScanEstimates"/>.
    /// The columns named here replace those of the layer before, the others stay.
    /// </summary>
    public IDictionary<string, long> PartitionScanEstimates { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc cref="AthenaOptions.NullHandling"/>
    public AthenaNullHandling? NullHandling { get; set; }

    /// <inheritdoc cref="AthenaOptions.InvalidValueHandling"/>
    public AthenaInvalidValueHandling? InvalidValueHandling { get; set; }

    /// <inheritdoc cref="AthenaOptions.NonFiniteNumberHandling"/>
    public AthenaNonFiniteHandling? NonFiniteNumberHandling { get; set; }

    /// <inheritdoc cref="AthenaOptions.AuditDetail"/>
    public AthenaAuditDetail? AuditDetail { get; set; }

    /// <inheritdoc cref="AthenaOptions.SlowQueries"/>
    public AthenaSlowQueryOptions SlowQueries { get; set; } = new();

    /// <summary>
    /// The class of the queries (PERF-14, <see cref="AthenaOptions.PriorityClasses"/>): its workgroup and its place in the queue.
    /// A name that is not declared is an error of the configuration. The narrower layer wins; a client may choose a less urgent class.
    /// </summary>
    public string? Priority { get; set; }

    /// <summary>Writes what is set into <paramref name="options"/>, which is a copy that belongs to one query.</summary>
    internal void ApplyTo(AthenaOptions options)
    {
        options.DefaultLimit = DefaultLimit ?? options.DefaultLimit;
        options.MaxLimit = MaxLimit ?? options.MaxLimit;
        options.MaxOffset = Limit(MaxOffset, options.MaxOffset);
        options.TakeOverLimit = TakeOverLimit ?? options.TakeOverLimit;
        options.SkipOverLimit = SkipOverLimit ?? options.SkipOverLimit;
        options.NegationMatchesNull = NegationMatchesNull ?? options.NegationMatchesNull;
        options.JoinRelations = JoinRelations ?? options.JoinRelations;
        options.BatchByKey = BatchByKey ?? options.BatchByKey;
        options.ConsistentRead = ConsistentRead ?? options.ConsistentRead;
        options.SnapshotCursors = SnapshotCursors ?? options.SnapshotCursors;
        options.SnapshotCache = SnapshotCache ?? options.SnapshotCache;
        options.RelationBatchWindow = RelationBatchWindow ?? options.RelationBatchWindow;
        options.Arguments.Merge(Arguments);
        options.DefaultOrder = DefaultOrder ?? options.DefaultOrder;
        options.ForcedOrder = ForcedOrder ?? options.ForcedOrder;
        options.SortIgnoreCase = SortIgnoreCase ?? options.SortIgnoreCase;
        options.StoredResultMaxRows = StoredResultMaxRows ?? options.StoredResultMaxRows;
        options.RequirePartitionFilter = RequirePartitionFilter ?? options.RequirePartitionFilter;
        options.RequireAllPartitionFilters = RequireAllPartitionFilters ?? options.RequireAllPartitionFilters;
        options.RequireBoundedPartitionRanges = RequireBoundedPartitionRanges ?? options.RequireBoundedPartitionRanges;
        options.WorkGroup = WorkGroup ?? options.WorkGroup;
        options.OutputLocation = OutputLocation ?? options.OutputLocation;
        options.PrincipalOutputLocation = PrincipalOutputLocation ?? options.PrincipalOutputLocation;
        options.TotalTimeout = TotalTimeout ?? options.TotalTimeout;
        options.QueryTimeout = QueryTimeout ?? options.QueryTimeout;
        options.MaxRetries = MaxRetries ?? options.MaxRetries;
        options.CacheDuration = CacheDuration ?? options.CacheDuration;
        options.StaleWhileRevalidate = StaleWhileRevalidate ?? options.StaleWhileRevalidate;
        options.ResultReuseMaxAge = ResultReuseMaxAge ?? options.ResultReuseMaxAge;
        options.UseExecutionParameters = UseExecutionParameters ?? options.UseExecutionParameters;
        options.ParameterizeTypedLiterals = ParameterizeTypedLiterals ?? options.ParameterizeTypedLiterals;
        options.Attribution = Attribution ?? options.Attribution;
        options.MaxTotalCount = Limit(MaxTotalCount, options.MaxTotalCount);
        options.TotalCountWithPage = TotalCountWithPage ?? options.TotalCountWithPage;
        options.DeferTotalCount = DeferTotalCount ?? options.DeferTotalCount;
        options.DefaultFilters = DefaultFilters ?? options.DefaultFilters;
        options.ResultReader = ResultReader ?? options.ResultReader;
        options.MaxQueryLength = MaxQueryLength ?? options.MaxQueryLength;
        options.MaxScannedBytesPerQuery = MaxScannedBytesPerQuery switch
        {
            null => options.MaxScannedBytesPerQuery,
            long.MaxValue => null,
            var bytes => bytes
        };
        options.MaxResultBytes = MaxResultBytes switch
        {
            null => options.MaxResultBytes,
            long.MaxValue => null,
            var bytes => bytes
        };
        options.ScanEstimate = ScanEstimate switch
        {
            null => options.ScanEstimate,
            <= 0 => null,
            var bytes => bytes
        };

        foreach (var (column, bytes) in PartitionScanEstimates)
        {
            options.PartitionScanEstimates[column] = bytes;
        }

        foreach (var (name, on) in FilterOperators)
        {
            options.FilterOperators[name] = on;
        }

        options.NullHandling = NullHandling ?? options.NullHandling;
        options.InvalidValueHandling = InvalidValueHandling ?? options.InvalidValueHandling;
        options.NonFiniteNumberHandling = NonFiniteNumberHandling ?? options.NonFiniteNumberHandling;
        options.AuditDetail = AuditDetail ?? options.AuditDetail;
        options.SlowQueries.Merge(SlowQueries);
        options.Priority = Priority ?? options.Priority;

        options.FilterLimits.MaxPredicates = Limit(MaxFilterPredicates, options.FilterLimits.MaxPredicates);
        options.FilterLimits.MaxDepth = Limit(MaxFilterDepth, options.FilterLimits.MaxDepth);
        options.FilterLimits.MaxListSize = Limit(MaxFilterListSize, options.FilterLimits.MaxListSize);
        options.FilterLimits.MaxPatternLength = Limit(MaxFilterPatternLength, options.FilterLimits.MaxPatternLength);
        options.FilterLimits.MaxRelationFilters = Limit(MaxFilterRelations, options.FilterLimits.MaxRelationFilters);
    }

    private static int? Limit(int? value, int? configured)
        => value switch { null => configured, Unlimited => null, _ => value };

    /// <summary>
    /// The options of a query against <paramref name="entityType"/>: the global ones with the layers of the
    /// entity and of the field that is being resolved on top. Without a layer these are the global options themselves.
    /// </summary>
    internal static AthenaOptions Resolve(AthenaOptions global, Type entityType, IResolverContext? context = null)
    {
        if (context is null)
        {
            return Resolve(global, entityType, null, null);
        }

        // The field of a type extension has its method in ResolverMember only.
        var member = context.Selection.Field is ObjectField field ? field.ResolverMember ?? field.Member : null;
        var fieldKey = $"{context.Selection.DeclaringType.Name}.{context.Selection.Field.Name}";

        return Resolve(
            global,
            entityType,
            fieldKey,
            member,
            context.Operation.Hash,
            AthenaUserLayer.For(context.RequestServices, entityType, fieldKey, context.Operation.Hash));
    }

    /// <param name="global">The global options.</param>
    /// <param name="entityType">The entity.</param>
    /// <param name="fieldKey">The GraphQL type and field name (<c>Query.orders</c>) of the field, if there is one.</param>
    /// <param name="fieldMember">The method or property that resolves the field.</param>
    /// <param name="operationHash">The hash of the document of the operation, whose layer comes after the one of the field.</param>
    /// <param name="user">
    /// The layer of the user: told the values the layers before it made, it returns what the user changes. It is the last layer.
    /// </param>
    internal static AthenaOptions Resolve(
        AthenaOptions global,
        Type entityType,
        string? fieldKey,
        MemberInfo? fieldMember,
        string? operationHash = null,
        Func<AthenaOptions, AthenaSettings?>? user = null)
    {
        var layers = new List<AthenaSettings>(4);

        // A setting in the configuration can be changed without a build, so it comes after the attribute.
        // In a hierarchy over one table (GQL-10) the settings of the base types hold for a subtype, which can change them.
        foreach (var type in AthenaHierarchy.For(entityType) is { } hierarchy ? hierarchy.Chain(entityType).Reverse() : [entityType])
        {
            Add(type.GetCustomAttribute<AthenaSettingsAttribute>(inherit: false)?.Settings);
            Add(Find(global.Entities, type.Name));
            Add(type.FullName is { } fullName ? Find(global.Entities, fullName) : null);
        }

        if (fieldKey is not null)
        {
            Add(fieldMember?.GetCustomAttribute<AthenaSettingsAttribute>()?.Settings);
            Add(Find(global.Fields, fieldKey));
        }

        if (!string.IsNullOrEmpty(operationHash) && global.Operations.TryGetValue(operationHash, out var operation))
        {
            Add(operation.Query);
        }

        if (layers.Count == 0 && user is null)
        {
            return global;
        }

        var options = global.Clone();

        foreach (var layer in layers)
        {
            layer.ApplyTo(options);
        }

        // The user layer is told what the others made, and has the last word over them.
        user?.Invoke(options)?.ApplyTo(options);

        return options;

        void Add(AthenaSettings? layer)
        {
            if (layer is not null)
            {
                layers.Add(layer);
            }
        }
    }

    private static AthenaSettings? Find(IDictionary<string, AthenaSettings> layers, string key)
        => layers.TryGetValue(key, out var layer) ? layer : null;
}

/// <summary>
/// Sets <see cref="AthenaSettings"/> for an entity (on its class) or for a field (on the resolver method,
/// or on a property with <see cref="AthenaRelationAttribute"/>). What is not set comes from the layer before.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Property)]
public sealed class AthenaSettingsAttribute : Attribute
{
    /// <inheritdoc cref="AthenaSettings.Unlimited"/>
    public const int Unlimited = AthenaSettings.Unlimited;

    internal AthenaSettings Settings { get; } = new();

    /// <inheritdoc cref="AthenaSettings.DefaultLimit"/>
    public int DefaultLimit
    {
        get => Settings.DefaultLimit ?? default;
        set => Settings.DefaultLimit = value;
    }

    /// <inheritdoc cref="AthenaSettings.MaxLimit"/>
    public int MaxLimit
    {
        get => Settings.MaxLimit ?? default;
        set => Settings.MaxLimit = value;
    }

    /// <inheritdoc cref="AthenaSettings.MaxOffset"/>
    public int MaxOffset
    {
        get => Settings.MaxOffset ?? default;
        set => Settings.MaxOffset = value;
    }

    /// <inheritdoc cref="AthenaSettings.TakeOverLimit"/>
    public AthenaLimitHandling TakeOverLimit
    {
        get => Settings.TakeOverLimit ?? default;
        set => Settings.TakeOverLimit = value;
    }

    /// <inheritdoc cref="AthenaSettings.SkipOverLimit"/>
    public AthenaLimitHandling SkipOverLimit
    {
        get => Settings.SkipOverLimit ?? default;
        set => Settings.SkipOverLimit = value;
    }

    /// <inheritdoc cref="AthenaSettings.NegationMatchesNull"/>
    public bool NegationMatchesNull
    {
        get => Settings.NegationMatchesNull ?? default;
        set => Settings.NegationMatchesNull = value;
    }

    /// <inheritdoc cref="AthenaSettings.JoinRelations"/>
    public bool JoinRelations
    {
        get => Settings.JoinRelations ?? default;
        set => Settings.JoinRelations = value;
    }

    /// <inheritdoc cref="AthenaSettings.BatchByKey"/>
    public bool BatchByKey
    {
        get => Settings.BatchByKey ?? default;
        set => Settings.BatchByKey = value;
    }

    /// <inheritdoc cref="AthenaSettings.ConsistentRead"/>
    public bool ConsistentRead
    {
        get => Settings.ConsistentRead ?? default;
        set => Settings.ConsistentRead = value;
    }

    /// <inheritdoc cref="AthenaSettings.SnapshotCursors"/>
    public bool SnapshotCursors
    {
        get => Settings.SnapshotCursors ?? default;
        set => Settings.SnapshotCursors = value;
    }

    /// <inheritdoc cref="AthenaSettings.SnapshotCache"/>
    public bool SnapshotCache
    {
        get => Settings.SnapshotCache ?? default;
        set => Settings.SnapshotCache = value;
    }

    /// <summary><see cref="AthenaSettings.RelationBatchWindow"/> in milliseconds; zero starts the query of the relation at once.</summary>
    public double RelationBatchWindowMilliseconds
    {
        get => Settings.RelationBatchWindow?.TotalMilliseconds ?? default;
        set => Settings.RelationBatchWindow = TimeSpan.FromMilliseconds(value);
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.AllowSkip"/>
    public bool AllowSkip
    {
        get => Settings.Arguments.AllowSkip ?? default;
        set => Settings.Arguments.AllowSkip = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.AllowTake"/>
    public bool AllowTake
    {
        get => Settings.Arguments.AllowTake ?? default;
        set => Settings.Arguments.AllowTake = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.AllowDistinct"/>
    public bool AllowDistinct
    {
        get => Settings.Arguments.AllowDistinct ?? default;
        set => Settings.Arguments.AllowDistinct = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.AllowAsOf"/>
    public bool AllowAsOf
    {
        get => Settings.Arguments.AllowAsOf ?? default;
        set => Settings.Arguments.AllowAsOf = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.AllowAsOfVersion"/>
    public bool AllowAsOfVersion
    {
        get => Settings.Arguments.AllowAsOfVersion ?? default;
        set => Settings.Arguments.AllowAsOfVersion = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.AllowSample"/>
    public bool AllowSample
    {
        get => Settings.Arguments.AllowSample ?? default;
        set => Settings.Arguments.AllowSample = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.AllowSampleMethod"/>
    public bool AllowSampleMethod
    {
        get => Settings.Arguments.AllowSampleMethod ?? default;
        set => Settings.Arguments.AllowSampleMethod = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.AllowedSampleMethods"/>
    public AthenaSampleMethods AllowedSampleMethods
    {
        get => Settings.Arguments.AllowedSampleMethods ?? default;
        set => Settings.Arguments.AllowedSampleMethods = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.DefaultSampleMethod"/>
    public AthenaSampleMethod DefaultSampleMethod
    {
        get => Settings.Arguments.DefaultSampleMethod ?? default;
        set => Settings.Arguments.DefaultSampleMethod = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.AllowFullScan"/>
    public bool AllowFullScan
    {
        get => Settings.Arguments.AllowFullScan ?? default;
        set => Settings.Arguments.AllowFullScan = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.AllowMaxAge"/>
    public bool AllowMaxAge
    {
        get => Settings.Arguments.AllowMaxAge ?? default;
        set => Settings.Arguments.AllowMaxAge = value;
    }

    /// <summary><see cref="AthenaArgumentPolicy.MinMaxAge"/> in seconds; zero lifts the bound.</summary>
    public double MinMaxAgeSeconds
    {
        get => Settings.Arguments.MinMaxAge?.TotalSeconds ?? default;
        set => Settings.Arguments.MinMaxAge = TimeSpan.FromSeconds(value);
    }

    /// <summary><see cref="AthenaArgumentPolicy.DefaultMaxAge"/> in seconds; a negative number lifts the default.</summary>
    public double DefaultMaxAgeSeconds
    {
        get => Settings.Arguments.DefaultMaxAge?.TotalSeconds ?? default;
        set => Settings.Arguments.DefaultMaxAge = value < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(value);
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.DefaultDistinct"/>
    public bool DefaultDistinct
    {
        get => Settings.Arguments.DefaultDistinct ?? default;
        set => Settings.Arguments.DefaultDistinct = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.DefaultSample"/>
    public double DefaultSample
    {
        get => Settings.Arguments.DefaultSample ?? default;
        set => Settings.Arguments.DefaultSample = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.MinSample"/>
    public double MinSample
    {
        get => Settings.Arguments.MinSample ?? default;
        set => Settings.Arguments.MinSample = value;
    }

    /// <inheritdoc cref="AthenaArgumentPolicy.MaxSample"/>
    public double MaxSample
    {
        get => Settings.Arguments.MaxSample ?? default;
        set => Settings.Arguments.MaxSample = value;
    }

    /// <summary>
    /// <see cref="AthenaArgumentPolicy.MinAsOf"/> as a date in ISO 8601 form (an attribute cannot hold a
    /// <see cref="DateTimeOffset"/>); a date without an offset is UTC.
    /// </summary>
    public string MinAsOf
    {
        get => Settings.Arguments.MinAsOf?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;
        set => Settings.Arguments.MinAsOf = DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }

    /// <summary><see cref="AthenaArgumentPolicy.MaxAsOfAge"/> in days; a negative number lifts the bound.</summary>
    public double MaxAsOfAgeDays
    {
        get => Settings.Arguments.MaxAsOfAge?.TotalDays ?? default;
        set => Settings.Arguments.MaxAsOfAge = value < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromDays(value);
    }

    /// <inheritdoc cref="AthenaSettings.DefaultOrder"/>
    public string? DefaultOrder
    {
        get => Settings.DefaultOrder;
        set => Settings.DefaultOrder = value;
    }

    /// <inheritdoc cref="AthenaSettings.ForcedOrder"/>
    public string? ForcedOrder
    {
        get => Settings.ForcedOrder;
        set => Settings.ForcedOrder = value;
    }

    /// <inheritdoc cref="AthenaSettings.SortIgnoreCase"/>
    public bool SortIgnoreCase
    {
        get => Settings.SortIgnoreCase ?? default;
        set => Settings.SortIgnoreCase = value;
    }

    /// <inheritdoc cref="AthenaSettings.StoredResultMaxRows"/>
    public int StoredResultMaxRows
    {
        get => Settings.StoredResultMaxRows ?? default;
        set => Settings.StoredResultMaxRows = value;
    }

    /// <inheritdoc cref="AthenaSettings.RequirePartitionFilter"/>
    public bool RequirePartitionFilter
    {
        get => Settings.RequirePartitionFilter ?? default;
        set => Settings.RequirePartitionFilter = value;
    }

    /// <inheritdoc cref="AthenaSettings.RequireAllPartitionFilters"/>
    public bool RequireAllPartitionFilters
    {
        get => Settings.RequireAllPartitionFilters ?? default;
        set => Settings.RequireAllPartitionFilters = value;
    }

    /// <inheritdoc cref="AthenaSettings.RequireBoundedPartitionRanges"/>
    public bool RequireBoundedPartitionRanges
    {
        get => Settings.RequireBoundedPartitionRanges ?? default;
        set => Settings.RequireBoundedPartitionRanges = value;
    }

    /// <inheritdoc cref="AthenaSettings.WorkGroup"/>
    public string? WorkGroup
    {
        get => Settings.WorkGroup;
        set => Settings.WorkGroup = value;
    }

    /// <inheritdoc cref="AthenaSettings.Priority"/>
    public string? Priority
    {
        get => Settings.Priority;
        set => Settings.Priority = value;
    }

    /// <inheritdoc cref="AthenaSettings.OutputLocation"/>
    public string? OutputLocation
    {
        get => Settings.OutputLocation;
        set => Settings.OutputLocation = value;
    }

    /// <inheritdoc cref="AthenaSettings.PrincipalOutputLocation"/>
    public string? PrincipalOutputLocation
    {
        get => Settings.PrincipalOutputLocation;
        set => Settings.PrincipalOutputLocation = value;
    }

    /// <summary><see cref="AthenaSettings.TotalTimeout"/> in seconds; a negative number lifts the limit.</summary>
    public double TotalTimeoutSeconds
    {
        get => Settings.TotalTimeout?.TotalSeconds ?? default;
        set => Settings.TotalTimeout = value < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(value);
    }

    /// <summary><see cref="AthenaSettings.QueryTimeout"/> in seconds.</summary>
    public double QueryTimeoutSeconds
    {
        get => Settings.QueryTimeout?.TotalSeconds ?? default;
        set => Settings.QueryTimeout = TimeSpan.FromSeconds(value);
    }

    /// <inheritdoc cref="AthenaSettings.MaxRetries"/>
    public int MaxRetries
    {
        get => Settings.MaxRetries ?? default;
        set => Settings.MaxRetries = value;
    }

    /// <summary><see cref="AthenaSettings.CacheDuration"/> in seconds; zero turns the cache off.</summary>
    public double CacheSeconds
    {
        get => Settings.CacheDuration?.TotalSeconds ?? default;
        set => Settings.CacheDuration = TimeSpan.FromSeconds(value);
    }

    /// <summary><see cref="AthenaSettings.StaleWhileRevalidate"/> in seconds; zero turns it off.</summary>
    public double StaleSeconds
    {
        get => Settings.StaleWhileRevalidate?.TotalSeconds ?? default;
        set => Settings.StaleWhileRevalidate = TimeSpan.FromSeconds(value);
    }

    /// <summary><see cref="AthenaSettings.ResultReuseMaxAge"/> in minutes; zero turns the reuse off.</summary>
    public int ResultReuseMinutes
    {
        get => (int)(Settings.ResultReuseMaxAge?.TotalMinutes ?? default);
        set => Settings.ResultReuseMaxAge = TimeSpan.FromMinutes(value);
    }

    /// <inheritdoc cref="AthenaSettings.UseExecutionParameters"/>
    public bool UseExecutionParameters
    {
        get => Settings.UseExecutionParameters ?? default;
        set => Settings.UseExecutionParameters = value;
    }

    /// <inheritdoc cref="AthenaSettings.ParameterizeTypedLiterals"/>
    public bool ParameterizeTypedLiterals
    {
        get => Settings.ParameterizeTypedLiterals ?? default;
        set => Settings.ParameterizeTypedLiterals = value;
    }

    /// <inheritdoc cref="AthenaSettings.Attribution"/>
    public AthenaAttribution Attribution
    {
        get => Settings.Attribution ?? default;
        set => Settings.Attribution = value;
    }

    /// <inheritdoc cref="AthenaSettings.TotalCountWithPage"/>
    public bool TotalCountWithPage
    {
        get => Settings.TotalCountWithPage ?? default;
        set => Settings.TotalCountWithPage = value;
    }

    /// <inheritdoc cref="AthenaSettings.DefaultFilters"/>
    public bool DefaultFilters
    {
        get => Settings.DefaultFilters ?? true;
        set => Settings.DefaultFilters = value;
    }

    /// <inheritdoc cref="AthenaSettings.DeferTotalCount"/>
    public bool DeferTotalCount
    {
        get => Settings.DeferTotalCount ?? true;
        set => Settings.DeferTotalCount = value;
    }

    /// <inheritdoc cref="AthenaSettings.MaxTotalCount"/>
    public int MaxTotalCount
    {
        get => Settings.MaxTotalCount ?? default;
        set => Settings.MaxTotalCount = value;
    }

    /// <inheritdoc cref="AthenaSettings.ResultReader"/>
    public AthenaResultReader ResultReader
    {
        get => Settings.ResultReader ?? default;
        set => Settings.ResultReader = value;
    }

    /// <inheritdoc cref="AthenaSettings.MaxScannedBytesPerQuery"/>
    public long MaxScannedBytesPerQuery
    {
        get => Settings.MaxScannedBytesPerQuery ?? default;
        set => Settings.MaxScannedBytesPerQuery = value;
    }

    /// <inheritdoc cref="AthenaSettings.MaxResultBytes"/>
    public long MaxResultBytes
    {
        get => Settings.MaxResultBytes ?? default;
        set => Settings.MaxResultBytes = value;
    }

    /// <inheritdoc cref="AthenaSettings.ScanEstimate"/>
    public long ScanEstimate
    {
        get => Settings.ScanEstimate ?? default;
        set => Settings.ScanEstimate = value;
    }

    /// <inheritdoc cref="AthenaSettings.MaxQueryLength"/>
    public int MaxQueryLength
    {
        get => Settings.MaxQueryLength ?? default;
        set => Settings.MaxQueryLength = value;
    }

    /// <inheritdoc cref="AthenaSettings.NullHandling"/>
    public AthenaNullHandling NullHandling
    {
        get => Settings.NullHandling ?? default;
        set => Settings.NullHandling = value;
    }

    /// <inheritdoc cref="AthenaSettings.InvalidValueHandling"/>
    public AthenaInvalidValueHandling InvalidValueHandling
    {
        get => Settings.InvalidValueHandling ?? default;
        set => Settings.InvalidValueHandling = value;
    }

    /// <inheritdoc cref="AthenaSettings.NonFiniteNumberHandling"/>
    public AthenaNonFiniteHandling NonFiniteNumberHandling
    {
        get => Settings.NonFiniteNumberHandling ?? default;
        set => Settings.NonFiniteNumberHandling = value;
    }

    /// <inheritdoc cref="AthenaSettings.AuditDetail"/>
    public AthenaAuditDetail AuditDetail
    {
        get => Settings.AuditDetail ?? default;
        set => Settings.AuditDetail = value;
    }

    /// <summary>Seconds from which a query is reported as slow, see <see cref="AthenaSlowQueryOptions.SlowThreshold"/>. A negative value lifts the threshold of the layer before.</summary>
    public double SlowQuerySeconds
    {
        get => Settings.SlowQueries.SlowThreshold?.TotalSeconds ?? default;
        set => Settings.SlowQueries.SlowThreshold = value < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(value);
    }

    /// <summary>Bytes from which a query is reported as expensive, see <see cref="AthenaSlowQueryOptions.ExpensiveThresholdBytes"/>. A negative value, or <see cref="long.MaxValue"/>, lifts the threshold of the layer before.</summary>
    public long ExpensiveQueryBytes
    {
        get => Settings.SlowQueries.ExpensiveThresholdBytes ?? default;
        set => Settings.SlowQueries.ExpensiveThresholdBytes = value < 0 ? long.MaxValue : value;
    }

    /// <summary>The price from which a query is reported as expensive, see <see cref="AthenaSlowQueryOptions.ExpensiveThresholdPrice"/>. A negative value lifts the threshold of the layer before.</summary>
    public double ExpensiveQueryPrice
    {
        get => (double?)Settings.SlowQueries.ExpensiveThresholdPrice ?? default;
        set => Settings.SlowQueries.ExpensiveThresholdPrice = value < 0 ? decimal.MaxValue : (decimal)value;
    }

    /// <summary>The level of the log entry of a slow query, see <see cref="AthenaSlowQueryOptions.Level"/>.</summary>
    public Microsoft.Extensions.Logging.LogLevel SlowQueryLogLevel
    {
        get => Settings.SlowQueries.Level ?? default;
        set => Settings.SlowQueries.Level = value;
    }

    /// <summary>The operators of the filter that are switched off, by their names in the schema: <c>["matches", "icontains"]</c>.</summary>
    public string[] DisabledFilterOperators
    {
        get => [.. Settings.FilterOperators.Where(pair => !pair.Value).Select(pair => pair.Key)];
        set
        {
            foreach (var name in value)
            {
                Settings.FilterOperators[name] = false;
            }
        }
    }

    /// <inheritdoc cref="AthenaSettings.MaxFilterPredicates"/>
    public int MaxFilterPredicates
    {
        get => Settings.MaxFilterPredicates ?? default;
        set => Settings.MaxFilterPredicates = value;
    }

    /// <inheritdoc cref="AthenaSettings.MaxFilterDepth"/>
    public int MaxFilterDepth
    {
        get => Settings.MaxFilterDepth ?? default;
        set => Settings.MaxFilterDepth = value;
    }

    /// <inheritdoc cref="AthenaSettings.MaxFilterListSize"/>
    public int MaxFilterListSize
    {
        get => Settings.MaxFilterListSize ?? default;
        set => Settings.MaxFilterListSize = value;
    }

    /// <inheritdoc cref="AthenaSettings.MaxFilterPatternLength"/>
    public int MaxFilterPatternLength
    {
        get => Settings.MaxFilterPatternLength ?? default;
        set => Settings.MaxFilterPatternLength = value;
    }

    /// <inheritdoc cref="AthenaSettings.MaxFilterRelations"/>
    public int MaxFilterRelations
    {
        get => Settings.MaxFilterRelations ?? default;
        set => Settings.MaxFilterRelations = value;
    }
}

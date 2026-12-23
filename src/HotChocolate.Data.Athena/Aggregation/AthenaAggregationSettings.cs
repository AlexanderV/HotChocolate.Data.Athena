using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena;

/// <summary>The aggregate functions a client may use, see <see cref="AthenaAggregationSettings.Functions"/>.</summary>
[Flags]
public enum AthenaAggregateFunctions
{
    None = 0,
    Count = 1,
    CountDistinct = 2,
    ApproxDistinct = 4,
    Sum = 8,
    Avg = 16,
    Min = 32,
    Max = 64,
    ApproxPercentile = 128,
    CountIf = 256,
    BoolAnd = 512,
    BoolOr = 1024,
    MinBy = 2048,
    MaxBy = 4096,
    ArrayAgg = 8192,
    ListAgg = 16384,
    MapAgg = 32768,

    /// <summary><c>stddev_samp</c>, the field <c>stddevSamp</c> (AGG-13).</summary>
    StddevSamp = 65536,

    /// <summary><c>stddev_pop</c>, the field <c>stddevPop</c> (AGG-13).</summary>
    StddevPop = 131072,

    /// <summary><c>var_samp</c>, the field <c>varSamp</c> (AGG-13).</summary>
    VarSamp = 262144,

    /// <summary><c>var_pop</c>, the field <c>varPop</c> (AGG-13).</summary>
    VarPop = 524288,

    /// <summary><c>skewness</c> (AGG-13).</summary>
    Skewness = 1048576,

    /// <summary><c>kurtosis</c> (AGG-13).</summary>
    Kurtosis = 2097152,

    /// <summary><c>geometric_mean</c>, the field <c>geometricMean</c> (AGG-13).</summary>
    GeometricMean = 4194304,

    /// <summary><c>corr(y, x)</c>: the fields of the columns have the argument <c>x</c> (AGG-13).</summary>
    Corr = 8388608,

    /// <summary><c>covar_pop(y, x)</c>, the field <c>covarPop</c> (AGG-13).</summary>
    CovarPop = 16777216,

    /// <summary><c>covar_samp(y, x)</c>, the field <c>covarSamp</c> (AGG-13).</summary>
    CovarSamp = 33554432,

    /// <summary><c>regr_slope(y, x)</c>, the field <c>regrSlope</c> (AGG-13).</summary>
    RegrSlope = 67108864,

    /// <summary><c>regr_intercept(y, x)</c>, the field <c>regrIntercept</c> (AGG-13).</summary>
    RegrIntercept = 134217728,

    /// <summary>The statistics of one column: <c>StddevSamp</c> to <c>GeometricMean</c> (AGG-13).</summary>
    Statistics = StddevSamp | StddevPop | VarSamp | VarPop | Skewness | Kurtosis | GeometricMean,

    /// <summary>The statistics of two columns: <c>Corr</c> to <c>RegrIntercept</c> (AGG-13).</summary>
    Correlations = Corr | CovarPop | CovarSamp | RegrSlope | RegrIntercept,

    /// <summary><c>histogram</c>, the field <c>histogram</c>: how many rows of the group have each value (AGG-14).</summary>
    Histogram = 268435456,

    /// <summary><c>numeric_histogram</c>, the field <c>numericHistogram</c>: the values of a number in a few buckets (AGG-14).</summary>
    NumericHistogram = 536870912,

    /// <summary>Both histograms: <c>Histogram</c> and <c>NumericHistogram</c> (AGG-14).</summary>
    Histograms = Histogram | NumericHistogram,

    All = 1073741823
}

/// <summary>The subtotals a client may ask for, see <see cref="AthenaAggregationSettings.Groupings"/>.</summary>
[Flags]
public enum AthenaGroupings
{
    None = 0,
    Rollup = 1,
    Cube = 2,
    Sets = 4,
    All = 7
}

/// <summary>The lengths of a time bucket a client may use, see <see cref="AthenaAggregationSettings.TimeUnits"/>.</summary>
[Flags]
public enum AthenaTimeUnits
{
    None = 0,
    Minute = 1,
    Hour = 2,
    Day = 4,
    Week = 8,
    Month = 16,
    Quarter = 32,
    Year = 64,
    All = 127
}

/// <summary>
/// What a client may do with an aggregation field. Whatever is not allowed is not in the schema:
/// the client sees the contract in the introspection and a request beyond it fails the validation.
/// </summary>
public sealed class AthenaAggregationSettings
{
    /// <summary>
    /// The prefix of the generated types, the name of the entity when not set. Two fields over one entity
    /// that allow different things need different names.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The <c>where</c> of the field cannot be left out and has to restrict the required partition columns (GQL-12), see
    /// <see cref="AthenaRequiredFilterInputType{T}"/>. Off by default.
    /// </summary>
    public bool RequiredFiltering { get; set; }

    /// <summary>
    /// The field has <c>fullScan: Boolean</c> (GQL-26), the consent of the client to aggregate the table without a filter on its
    /// partitions; <see cref="AthenaArgumentPolicy.AllowFullScan"/> takes it away. Off by default.
    /// </summary>
    public bool FullScan { get; set; }

    /// <summary>The functions the client may compute, filter the groups by and sort by.</summary>
    public AthenaAggregateFunctions Functions { get; set; } = AthenaAggregateFunctions.All;

    /// <summary>
    /// The properties the client may group by; all scalar columns and all arrays of plain values when <c>null</c>.
    /// The name of an array lets the client group by its elements (<c>groupByElement</c>).
    /// </summary>
    public string[]? GroupByFields { get; set; }

    /// <summary>The properties the client may apply a function to; all scalar columns when <c>null</c>.</summary>
    public string[]? AggregateFields { get; set; }

    /// <summary>The subtotals the client may ask for with <c>grouping</c>.</summary>
    public AthenaGroupings Groupings { get; set; } = AthenaGroupings.All;

    /// <summary>The biggest number of keys, <c>groupBy</c> and <c>timeBuckets</c> together; not limited when 0.</summary>
    public int MaxGroupKeys { get; set; }

    /// <summary>
    /// The keys of a request that names neither <c>groupBy</c> nor <c>timeBuckets</c>. An empty <c>groupBy</c>
    /// still asks for the totals.
    /// </summary>
    public string[]? DefaultGroupBy { get; set; }

    /// <summary>The lengths of a bucket of <c>timeBuckets</c>; <see cref="AthenaTimeUnits.None"/> removes the argument.</summary>
    public AthenaTimeUnits TimeUnits { get; set; } = AthenaTimeUnits.All;

    /// <summary>The time zones <c>timeBuckets</c> accepts; any known zone when <c>null</c>.</summary>
    public string[]? TimeZones { get; set; }

    /// <summary>The time zone of a bucket the client gave none for.</summary>
    public string? DefaultTimeZone { get; set; }

    /// <summary>The most sets <c>groupingSets</c> may have; not limited when 0.</summary>
    public int MaxGroupingSets { get; set; } = 32;

    /// <summary>The most values <c>arrayAgg</c> returns for a group: its default and the biggest <c>limit</c> a client may ask for.</summary>
    public int MaxCollected { get; set; } = 100;

    /// <summary>
    /// The most buckets a client may ask for (AGG-14): the <c>count</c> of an item of <c>valueBuckets</c> and the <c>buckets</c> of
    /// <c>numericHistogram</c>. At least 2, the engine builds no histogram of one bucket.
    /// </summary>
    public int MaxBuckets { get; set; } = 100;

    /// <summary>
    /// The field has the argument <c>valueBuckets</c> (AGG-14): the rows are grouped by the bucket of equal width a number falls into;
    /// <c>false</c> removes it. It names the numeric columns among the ones the client may group by.
    /// </summary>
    public bool ValueBuckets { get; set; } = true;

    /// <summary>
    /// The fields of the functions and <c>count</c> take a <c>where</c> argument: the function sees only the rows that satisfy it.
    /// <c>false</c> removes the argument.
    /// </summary>
    public bool FieldFilters { get; set; } = true;

    /// <summary>The most fields of one request that may carry a <c>where</c>; not limited when 0.</summary>
    public int MaxFieldFilters { get; set; } = 8;

    /// <summary>
    /// The field is a connection of the groups (MIX-04): <c>first</c> and <c>after</c> take the place of <c>skip</c> and
    /// <c>take</c>, the result has <c>edges { cursor node }</c>, <c>nodes</c>, <c>pageInfo</c> and <c>totalCount</c>, and the
    /// resolver returns <c>context.AthenaAggregation&lt;T&gt;(table).ToConnectionAsync(context)</c>. The pages follow the groups by
    /// their order, and the groups have to be told apart by their keys: <c>grouping</c> and <c>groupingSets</c> make subtotals
    /// that have no keys of their own, so the field does not have them. Off by default.
    /// </summary>
    public bool Connection { get; set; }

    /// <summary>
    /// The relations of the entity (<see cref="AthenaRelationAttribute"/>, <see cref="AthenaRelationAggregateAttribute{TChild}"/>)
    /// are fields of <c>keys</c> (MIX-10): <c>keys { customer buyer { name } }</c> reads the related row of every group by the key
    /// the groups are made of, with one statement for all the groups. Only a relation whose keys (and partition) are columns the
    /// client may group by is offered, and a group has the related rows only when the request groups by those columns.
    /// <c>false</c> removes them from the schema of the field.
    /// </summary>
    public bool Relations { get; set; } = true;
}

/// <summary>
/// <see cref="AthenaAggregationSettings"/> applied to an entity: the columns, functions and modes of one field.
/// </summary>
internal sealed class AthenaAggregationModel
{
    private static readonly AthenaAggregateFunction[] s_functions = Enum.GetValues<AthenaAggregateFunction>();

    private AthenaAggregationModel(Type entityType, AthenaAggregationSettings settings)
    {
        EntityType = entityType;
        Name = settings.Name ?? entityType.Name;

        if (string.IsNullOrWhiteSpace(Name))
        {
            throw new ArgumentException("The name of an aggregation must not be empty.");
        }

        var columns = AthenaAggregateSchema.Columns(entityType).ToArray();

        // The field of a row is named by the names of the row and of the field together: `Address.City` is `addressCity`.
        foreach (var clash in new[] { columns.GroupBy(AthenaAggregateSchema.FieldName), columns.GroupBy(AthenaAggregateSchema.EnumName) }
            .SelectMany(groups => groups)
            .Where(group => group.Count() > 1))
        {
            throw new ArgumentException(
                $"{string.Join(" and ", clash.Select(c => $"`{AthenaAggregateSchema.Id(c)}`"))} are both called `{clash.Key}`: rename one of the properties.");
        }

        AllColumns = columns;
        var arrays = AthenaAggregateSchema.ArrayColumns(entityType).ToArray();

        foreach (var name in settings.GroupByFields ?? [])
        {
            if (columns.Concat(arrays).All(c => AthenaAggregateSchema.Id(c) != name))
            {
                throw new ArgumentException($"`{nameof(settings.GroupByFields)}` names `{name}`, which is not a column the aggregation can use.");
            }
        }

        KeyColumns = Pick(columns, settings.GroupByFields?.Where(n => columns.Any(c => AthenaAggregateSchema.Id(c) == n)).ToArray(), nameof(settings.GroupByFields));
        ElementColumns = Pick(arrays, settings.GroupByFields?.Where(n => arrays.Any(c => AthenaAggregateSchema.Id(c) == n)).ToArray(), nameof(settings.GroupByFields));
        ValueColumns = Pick(columns, settings.AggregateFields, nameof(settings.AggregateFields));
        Functions = s_functions.Where(f => settings.Functions.HasFlag((AthenaAggregateFunctions)(1 << (int)f))).ToArray();
        TimeUnits = Enum.GetValues<AthenaTimeUnit>().Where(u => settings.TimeUnits.HasFlag((AthenaTimeUnits)(1 << (int)u))).ToArray();
        TimeColumns = TimeUnits.Length == 0 ? [] : KeyColumns.Where(AthenaAggregateSchema.IsTime).ToArray();

        Groupings = KeyColumns.Length == 0
            ? []
            : new[] { AthenaGroupingMode.Rollup, AthenaGroupingMode.Cube }
                .Where(m => settings.Groupings.HasFlag(m == AthenaGroupingMode.Rollup ? AthenaGroupings.Rollup : AthenaGroupings.Cube))
                .Prepend(AthenaGroupingMode.Default)
                .ToArray();

        if (!Functions.Contains(AthenaAggregateFunction.Count) && !ColumnFunctions.Any() && KeyColumns.Length == 0 && ElementColumns.Length == 0)
        {
            throw new ArgumentException("Neither a key nor a function is allowed, the field would have nothing to return.");
        }

        MaxGroupKeys = settings.MaxGroupKeys >= 0
            ? settings.MaxGroupKeys
            : throw new ArgumentException($"`{nameof(settings.MaxGroupKeys)}` must not be negative.");

        DefaultKeys = Pick(KeyColumns, settings.DefaultGroupBy ?? [], nameof(settings.DefaultGroupBy));

        if (MaxGroupKeys > 0 && DefaultKeys.Length > MaxGroupKeys)
        {
            throw new ArgumentException(
                $"`{nameof(settings.DefaultGroupBy)}` has more keys than `{nameof(settings.MaxGroupKeys)}` allows.");
        }

        foreach (var zone in (settings.TimeZones ?? []).Append(settings.DefaultTimeZone).OfType<string>())
        {
            if (!AthenaTimeZone.IsKnown(zone))
            {
                throw new ArgumentException($"The time zone `{zone}` is not known.");
            }
        }

        TimeZones = settings.TimeZones;
        DefaultTimeZone = settings.DefaultTimeZone;

        HasSets = KeyColumns.Length > 0 && settings.Groupings.HasFlag(AthenaGroupings.Sets);
        MaxGroupingSets = settings.MaxGroupingSets >= 0
            ? settings.MaxGroupingSets
            : throw new ArgumentException($"`{nameof(settings.MaxGroupingSets)}` must not be negative.");

        MaxCollected = settings.MaxCollected > 0
            ? settings.MaxCollected
            : throw new ArgumentException($"`{nameof(settings.MaxCollected)}` has to be positive.");

        MaxBuckets = settings.MaxBuckets >= 2
            ? settings.MaxBuckets
            : throw new ArgumentException($"`{nameof(settings.MaxBuckets)}` has to be at least 2: a histogram has two buckets at least.");

        ValueBucketColumns = settings.ValueBuckets ? KeyColumns.Where(AthenaAggregateSchema.IsNumeric).ToArray() : [];

        IsConnection = settings.Connection;
        HasFieldFilters = settings.FieldFilters;
        Relations = settings.Relations ? FindRelations(entityType, KeyColumns) : [];
        MaxFieldFilters = settings.MaxFieldFilters >= 0
            ? settings.MaxFieldFilters
            : throw new ArgumentException($"`{nameof(settings.MaxFieldFilters)}` must not be negative.");

        if (DefaultTimeZone is not null && TimeZones is not null && !TimeZones.Contains(DefaultTimeZone))
        {
            throw new ArgumentException(
                $"`{nameof(settings.DefaultTimeZone)}` is not among `{nameof(settings.TimeZones)}`.");
        }
    }

    public Type EntityType { get; }

    /// <summary>The prefix of the generated types.</summary>
    public string Name { get; }

    public AthenaColumn[] AllColumns { get; }

    public AthenaColumn[] KeyColumns { get; }

    /// <summary>The array columns <c>groupByElement</c> can name.</summary>
    public AthenaColumn[] ElementColumns { get; }

    public bool HasElements => ElementColumns.Length > 0;

    public AthenaColumn[] ValueColumns { get; }

    /// <summary>The value columns that are numbers: the ones the statistics (AGG-13) take.</summary>
    public AthenaColumn[] NumericColumns => ValueColumns.Where(AthenaAggregateSchema.IsNumeric).ToArray();

    /// <summary>The key columns <c>timeBuckets</c> can group by.</summary>
    public AthenaColumn[] TimeColumns { get; }

    public AthenaAggregateFunction[] Functions { get; }

    public AthenaTimeUnit[] TimeUnits { get; }

    /// <summary>The values of <c>grouping</c>; empty when there is nothing to group by.</summary>
    public AthenaGroupingMode[] Groupings { get; }

    public int MaxGroupKeys { get; }

    public AthenaColumn[] DefaultKeys { get; }

    public string[]? TimeZones { get; }

    public string? DefaultTimeZone { get; }

    public int MaxCollected { get; }

    /// <summary>The most buckets of <c>valueBuckets</c> and of <c>numericHistogram</c>.</summary>
    public int MaxBuckets { get; }

    /// <summary>The key columns <c>valueBuckets</c> can group by: the numbers among them (AGG-14).</summary>
    public AthenaColumn[] ValueBucketColumns { get; }

    public bool HasValueBuckets => ValueBucketColumns.Length > 0;

    /// <summary>The argument <c>groupingSets</c> is there.</summary>
    public bool HasSets { get; }

    public int MaxGroupingSets { get; }

    /// <summary>The field is a connection of the groups, see <see cref="AthenaAggregationSettings.Connection"/>.</summary>
    public bool IsConnection { get; }

    /// <summary>The fields of the functions have the argument <c>where</c>.</summary>
    public bool HasFieldFilters { get; }

    public int MaxFieldFilters { get; }

    /// <summary>The relations of the entity that are fields of <c>keys</c>: those the groups can be matched to by their keys (MIX-10).</summary>
    public System.Reflection.PropertyInfo[] Relations { get; }

    /// <summary>The functions that have a field of their own with the columns they apply to.</summary>
    public IEnumerable<AthenaAggregateFunction> ColumnFunctions
        => Functions.Where(f => f != AthenaAggregateFunction.Count && Columns(f).Any());

    /// <summary>The functions <c>having</c> and <c>order</c> can name: a function of two columns cannot be named by one <c>field</c>.</summary>
    public AthenaAggregateFunction[] ConditionFunctions
        => Functions.Where(f => f == AthenaAggregateFunction.Count || (!AthenaAggregateSchema.IsFieldOnly(f) && Columns(f).Any())).ToArray();

    /// <summary>Functions exist that <c>having</c> and <c>order</c> can name.</summary>
    public bool HasFunctions => ConditionFunctions.Length > 0;

    public bool HasGrouping => Groupings.Length > 1;

    public bool HasTimeBuckets => TimeColumns.Length > 0;

    /// <summary>
    /// Whatever shapes the generated types. Two fields whose types have the same name have to agree in it.
    /// </summary>
    public string Signature
        => string.Join(
            "|",
            EntityType.FullName,
            Names(KeyColumns),
            Names(ElementColumns),
            Names(ValueColumns),
            string.Join(",", Functions),
            string.Join(",", TimeUnits),
            string.Join(",", Groupings),
            HasSets,
            MaxGroupingSets,
            MaxCollected,
            MaxBuckets,
            Names(ValueBucketColumns),
            HasFieldFilters,
            string.Join(",", Relations.Select(r => r.Name)));

    public static AthenaAggregationModel Create(Type entityType, AthenaAggregationSettings settings)
        => new(entityType, settings);

    // A group is matched to the related rows by its keys: all the columns the relation is loaded by have to be keys of the field.
    private static System.Reflection.PropertyInfo[] FindRelations(Type entityType, AthenaColumn[] keyColumns)
        => [.. entityType.GetProperties()
            .Where(property => property.GetCustomAttributes(typeof(AthenaRelationAttribute), inherit: true).FirstOrDefault() is AthenaRelationAttribute relation
                && relation.ParentKeys
                    .Concat(relation.ParentPartition is null ? [] : [relation.ParentPartition])
                    .All(name => keyColumns.Any(c => AthenaAggregateSchema.Id(c) == name)))
            .OrderBy(property => property.MetadataToken)];

    /// <summary>The columns <paramref name="function"/> may be applied to.</summary>
    public IEnumerable<AthenaColumn> Columns(AthenaAggregateFunction function)
        => ValueColumns.Where(c => AthenaAggregateSchema.Supports(function, c));

    private static AthenaColumn[] Pick(AthenaColumn[] columns, string[]? names, string setting)
    {
        if (names is null)
        {
            return columns;
        }

        foreach (var name in names)
        {
            if (columns.All(c => AthenaAggregateSchema.Id(c) != name))
            {
                throw new ArgumentException($"`{setting}` names `{name}`, which is not a column the aggregation can use.");
            }
        }

        // The order of the entity, so that the same set always gives the same schema.
        return columns.Where(c => names.Contains(AthenaAggregateSchema.Id(c))).ToArray();
    }

    private static string Names(IEnumerable<AthenaColumn> columns) => string.Join(",", columns.Select(AthenaAggregateSchema.Id));
}

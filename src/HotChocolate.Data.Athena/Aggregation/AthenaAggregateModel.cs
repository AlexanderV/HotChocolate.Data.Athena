using System.Collections;
using System.Text;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

public enum AthenaAggregateFunction
{
    Count,
    CountDistinct,
    ApproxDistinct,
    Sum,
    Avg,
    Min,
    Max,
    ApproxPercentile,
    CountIf,
    BoolAnd,
    BoolOr,
    MinBy,
    MaxBy,
    ArrayAgg,
    ListAgg,
    MapAgg,
    StddevSamp,
    StddevPop,
    VarSamp,
    VarPop,
    Skewness,
    Kurtosis,
    GeometricMean,
    Corr,
    CovarPop,
    CovarSamp,
    RegrSlope,
    RegrIntercept,
    Histogram,
    NumericHistogram
}

public enum AthenaSortDirection
{
    Asc,
    Desc
}

/// <summary>Where the groups without a value go in <c>order</c>.</summary>
public enum AthenaNullOrder
{
    First,
    Last
}

/// <summary>The length of a bucket of <c>timeBuckets</c>.</summary>
public enum AthenaTimeUnit
{
    Minute,
    Hour,
    Day,
    Week,
    Month,
    Quarter,
    Year
}

/// <summary>
/// An item of the <c>timeBuckets</c> argument: the rows are grouped by the start of the bucket their value falls into.
/// </summary>
public sealed class AthenaTimeBucket
{
    public string Field { get; set; } = string.Empty;

    public AthenaTimeUnit Unit { get; set; }

    /// <summary>The zone the borders of the buckets are in: <c>Europe/Kyiv</c>, <c>+02:00</c>, <c>UTC</c>.</summary>
    public string? TimeZone { get; set; }
}

/// <summary>
/// An item of the <c>valueBuckets</c> argument (AGG-14): the rows are grouped by the number of the bucket of equal width their
/// value falls into, <c>width_bucket(value, low, high, count)</c>: 0 below <see cref="Low"/>, 1 to <see cref="Count"/> from
/// <see cref="Low"/> up to <see cref="High"/>, <see cref="Count"/> + 1 from <see cref="High"/> on.
/// </summary>
public sealed class AthenaValueBucket
{
    public string Field { get; set; } = string.Empty;

    /// <summary>Where the first bucket starts.</summary>
    public double Low { get; set; }

    /// <summary>Where the last bucket ends; it belongs to the bucket after it. Bigger than <see cref="Low"/>.</summary>
    public double High { get; set; }

    /// <summary>The number of the buckets between <see cref="Low"/> and <see cref="High"/>.</summary>
    public int Count { get; set; }
}

/// <summary>What the field <c>approxPercentile</c> hands to its children: the group and the percentile asked for.</summary>
internal sealed record AthenaPercentileRow(AthenaAggregateRow Row, double Percentile);

/// <summary>
/// A group of an aggregation that was requested through GraphQL: its keys and aggregate values.
/// </summary>
/// <summary>One entry of the dictionary <c>mapAgg</c> returns.</summary>
internal sealed record AthenaMapPair(string Key, object? Value);

/// <summary>One entry of the dictionary <c>histogram</c> returns: a value (as text) and how many rows have it (AGG-14).</summary>
internal sealed record AthenaHistogramPair(string Key, long Count);

/// <summary>One entry of the dictionary <c>numericHistogram</c> returns: the centre of a bucket and its weight (AGG-14).</summary>
internal sealed record AthenaNumericBucket(double Center, double? Weight);

public sealed class AthenaAggregateRow
{
    private readonly IReadOnlyDictionary<string, string?> _values;

    public AthenaAggregateRow()
        : this(new Dictionary<string, string?>())
    {
    }

    private readonly AthenaNonFiniteHandling _nonFinite;

    internal AthenaAggregateRow(IReadOnlyDictionary<string, string?> values, AthenaNonFiniteHandling nonFinite = default)
    {
        _values = values;
        _nonFinite = nonFinite;
    }

    /// <summary>The groups of a result, a row each.</summary>
    internal static AthenaAggregateRow[] From(AthenaResultSet result, AthenaNonFiniteHandling nonFinite)
        => result.Rows
            .Select(row => new AthenaAggregateRow(
                result.Columns
                    .Select((column, i) => (column, value: i < row.Count ? row[i] : null))
                    .ToDictionary(x => x.column, x => x.value, StringComparer.OrdinalIgnoreCase),
                nonFinite))
            .ToArray();

    /// <summary>
    /// Returns the value of the result column <paramref name="alias"/>, or <c>null</c> when it was not computed.
    /// </summary>
    public object? GetValue(string alias, Type type)
    {
        if (!_values.TryGetValue(alias, out var raw) || raw is null)
        {
            return null;
        }

        object value;

        try
        {
            // The values a group gathers come as JSON.
            value = typeof(IEnumerable).IsAssignableFrom(type) && type != typeof(string) && type != typeof(byte[])
                ? AthenaRowMapper.ConvertJson(raw, type, _nonFinite)!
                : AthenaRowMapper.ConvertValue(raw, type);
        }
        catch (Exception ex) when (AthenaRowMapper.IsConversionError(ex))
        {
            throw AthenaRowMapper.InvalidValue(alias, type, ex);
        }

        if (!AthenaRowMapper.IsNonFinite(value) || _nonFinite == AthenaNonFiniteHandling.Keep)
        {
            return value;
        }

        if (_nonFinite == AthenaNonFiniteHandling.Error)
        {
            throw AthenaRowMapper.InvalidValue(alias, type, new AthenaRowMapper.NonFiniteException());
        }

        AthenaDiagnostics.ValuesReplaced.Add(1);
        return null;
    }
}

/// <summary>
/// A condition on an aggregate, an item of the <c>having</c> argument.
/// </summary>
public sealed class AthenaAggregateCondition
{
    public AthenaAggregateFunction Function { get; set; }

    /// <summary>The property the function is applied to, not needed for <see cref="AthenaAggregateFunction.Count"/>.</summary>
    public string? Field { get; set; }

    /// <summary>The percentile of <see cref="AthenaAggregateFunction.ApproxPercentile"/> within [0, 1], 0.5 when omitted.</summary>
    public double? Percentile { get; set; }

    public double? Eq { get; set; }

    public double? Neq { get; set; }

    public double? Gt { get; set; }

    public double? Gte { get; set; }

    public double? Lt { get; set; }

    public double? Lte { get; set; }
}

/// <summary>
/// An item of the <c>order</c> argument: a group key, or a function applied to a field.
/// </summary>
public sealed class AthenaAggregateOrder
{
    public string? Key { get; set; }

    public AthenaAggregateFunction? Function { get; set; }

    public string? Field { get; set; }

    /// <summary>The percentile of <see cref="AthenaAggregateFunction.ApproxPercentile"/> within [0, 1], 0.5 when omitted.</summary>
    public double? Percentile { get; set; }

    public AthenaSortDirection Direction { get; set; }

    /// <summary>Where the groups without a value go; the engine puts them last when nothing is said.</summary>
    public AthenaNullOrder? Nulls { get; set; }

    /// <summary>The array column whose elements the groups are sorted by, see <c>groupByElement</c>.</summary>
    public string? Element { get; set; }
}

/// <summary>
/// The naming and typing rules shared by the generated schema and the SQL generator.
/// </summary>
internal static class AthenaAggregateSchema
{
    private static readonly HashSet<Type> s_integers = [typeof(byte), typeof(short), typeof(int), typeof(long)];
    private static readonly HashSet<Type> s_fractions = [typeof(float), typeof(double), typeof(decimal), typeof(AthenaDecimal)];

    /// <summary>
    /// Only plain values can be grouped and aggregated; what a converter turns into another type cannot (TYPE-05). The plain
    /// fields of the rows of the entity are among them (MIX-02), see <see cref="AthenaRowFields.Of"/>.
    /// </summary>
    public static IEnumerable<AthenaColumn> Columns(Type entityType)
    {
        var map = AthenaEntityMap.For(entityType);

        return map.Columns
            .Where(c => c.Kind == AthenaColumnKind.Scalar && c.Arguments is null && !c.IsConverted)
            .Concat(AthenaRowFields.Of(map));
    }

    /// <summary>
    /// What names the column to the schema and to the settings: the name of its property, and <c>Address.City</c> for the field
    /// of a row.
    /// </summary>
    public static string Id(AthenaColumn column) => column.RowField?.Id ?? column.Property.Name;

    /// <summary><c>customerUpper</c>, and <c>addressCity</c> for the field <c>City</c> of the row <c>Address</c>.</summary>
    public static string FieldName(AthenaColumn column)
    {
        var name = Id(column).Replace(".", string.Empty, StringComparison.Ordinal);

        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary><c>CustomerUpper</c> becomes <c>CUSTOMER_UPPER</c>, <c>Address.City</c> becomes <c>ADDRESS_CITY</c>.</summary>
    public static string EnumName(AthenaColumn column) => string.Join('_', Id(column).Split('.').Select(EnumPart));

    private static string EnumPart(string name)
    {
        var builder = new StringBuilder();

        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1]))
            {
                builder.Append('_');
            }

            builder.Append(char.ToUpperInvariant(name[i]));
        }

        return builder.ToString();
    }

    public static string KeyAlias(AthenaColumn column) => $"k_{column.Name}";

    /// <summary><c>g_zone</c>: whether the key is aggregated away in the row, see <c>rolledUp</c>.</summary>
    public static string GroupingAlias(AthenaColumn column) => $"g_{column.Name}";

    /// <summary>The array columns whose elements can be grouped by.</summary>
    public static IEnumerable<AthenaColumn> ArrayColumns(Type entityType)
        => AthenaEntityMap.For(entityType).Columns.Where(c => ElementType(c) is not null);

    /// <summary>The type of the elements of an array of plain values, <c>null</c> for anything else.</summary>
    public static Type? ElementType(AthenaColumn column)
    {
        if (column.Kind != AthenaColumnKind.Json)
        {
            return null;
        }

        var type = column.Property.PropertyType;
        var element = type.IsArray
            ? type.GetElementType()
            : type == typeof(string)
                ? null
                : type.GetInterfaces().Append(type)
                    .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    ?.GetGenericArguments()[0];

        element = element is null ? null : Nullable.GetUnderlyingType(element) ?? element;

        return element is not null && IsPlain(element) ? element : null;
    }

    private static bool IsPlain(Type type)
        => type.IsPrimitive || type.IsEnum
            || type == typeof(string) || type == typeof(decimal) || type == typeof(AthenaDecimal) || type == typeof(Guid)
            || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly) || type == typeof(TimeOnly)
            || type == typeof(System.Net.IPAddress);

    /// <summary>The nullable type of a key that is an element of <paramref name="column"/>.</summary>
    public static Type ElementKeyType(AthenaColumn column)
    {
        var type = ElementType(column)!;
        return type.IsValueType ? typeof(Nullable<>).MakeGenericType(type) : type;
    }

    /// <summary>The function takes a second column that picks the row: the field of a group has an argument <c>by</c>.</summary>
    public static bool NeedsBy(AthenaAggregateFunction function) => function is AthenaAggregateFunction.MinBy or AthenaAggregateFunction.MaxBy;

    /// <summary>The function gathers the values of a group, with an order of their own.</summary>
    public static bool Collects(AthenaAggregateFunction function) => function is AthenaAggregateFunction.ArrayAgg or AthenaAggregateFunction.ListAgg;

    /// <summary>
    /// The statistics of the values of one numeric column (AGG-13): the result is a <c>double</c> whatever the type of the column,
    /// <c>NULL</c> when the rows of the group have too few values.
    /// </summary>
    public static bool IsStatistic(AthenaAggregateFunction function)
        => function is AthenaAggregateFunction.StddevSamp or AthenaAggregateFunction.StddevPop or AthenaAggregateFunction.VarSamp
            or AthenaAggregateFunction.VarPop or AthenaAggregateFunction.Skewness or AthenaAggregateFunction.Kurtosis
            or AthenaAggregateFunction.GeometricMean;

    /// <summary>
    /// The statistics of two numeric columns of a row, <c>corr(y, x)</c> (AGG-13): the field of the column <c>y</c> has an
    /// argument <see cref="PairArgument"/> that names the column <c>x</c>.
    /// </summary>
    public static bool IsPair(AthenaAggregateFunction function)
        => function is AthenaAggregateFunction.Corr or AthenaAggregateFunction.CovarPop or AthenaAggregateFunction.CovarSamp
            or AthenaAggregateFunction.RegrSlope or AthenaAggregateFunction.RegrIntercept;

    /// <summary>The argument of the field of a function of two columns that names the second one.</summary>
    public const string PairArgument = "x";

    /// <summary>
    /// The function has no single number to compare with or to sort by: it cannot be named by <c>field</c>
    /// alone in <c>having</c> and <c>order</c>.
    /// </summary>
    public static bool IsFieldOnly(AthenaAggregateFunction function)
        => NeedsBy(function) || IsPair(function) || Collects(function) || function == AthenaAggregateFunction.MapAgg || IsHistogram(function);

    /// <summary>
    /// The functions that give a dictionary of numbers (AGG-14): <c>histogram</c> counts the rows of every value, <c>numeric_histogram</c>
    /// puts the values of a number into a few buckets and weighs them. The client reads the entries as pairs.
    /// </summary>
    public static bool IsHistogram(AthenaAggregateFunction function)
        => function is AthenaAggregateFunction.Histogram or AthenaAggregateFunction.NumericHistogram;

    /// <summary>The name of a statistical function in SQL.</summary>
    public static string StatisticName(AthenaAggregateFunction function)
        => function switch
        {
            AthenaAggregateFunction.StddevSamp => "stddev_samp",
            AthenaAggregateFunction.StddevPop => "stddev_pop",
            AthenaAggregateFunction.VarSamp => "var_samp",
            AthenaAggregateFunction.VarPop => "var_pop",
            AthenaAggregateFunction.Skewness => "skewness",
            AthenaAggregateFunction.Kurtosis => "kurtosis",
            AthenaAggregateFunction.GeometricMean => "geometric_mean",
            AthenaAggregateFunction.Corr => "corr",
            AthenaAggregateFunction.CovarPop => "covar_pop",
            AthenaAggregateFunction.CovarSamp => "covar_samp",
            AthenaAggregateFunction.RegrSlope => "regr_slope",
            AthenaAggregateFunction.RegrIntercept => "regr_intercept",
            _ => throw new ArgumentOutOfRangeException(nameof(function))
        };

    // The engine takes an integer or a decimal where it has a real and a double form of the function, and then chooses the real
    // one: `corr` and `geometric_mean` of a decimal column keep seven digits. The double form is asked for.
    private static string AsDouble(AthenaColumn column) => $"CAST({column.Sql} AS double)";

    /// <summary><c>stddev_samp("amount")</c>: a statistic of the values of one column.</summary>
    public static string StatisticSql(AthenaAggregateFunction function, AthenaColumn column)
        => $"{StatisticName(function)}({(function == AthenaAggregateFunction.GeometricMean ? AsDouble(column) : column.Sql)})";

    /// <summary>
    /// <c>corr(CAST("price" AS double), CAST("qty" AS double))</c>: a statistic of the pairs of <paramref name="column"/> (the
    /// dependent value <c>y</c>) and <paramref name="x"/>; a row where either is <c>NULL</c> is left out.
    /// </summary>
    public static string PairSql(AthenaAggregateFunction function, AthenaColumn column, AthenaColumn x)
        => $"{StatisticName(function)}({AsDouble(column)}, {AsDouble(x)})";

    /// <summary>What the field of a statistical function tells the client, <c>null</c> for the other functions.</summary>
    public static string? Describe(AthenaAggregateFunction function)
        => function switch
        {
            AthenaAggregateFunction.StddevSamp => "The sample standard deviation of the values of the group; null for fewer than two values.",
            AthenaAggregateFunction.StddevPop => "The population standard deviation of the values of the group; 0 for one value.",
            AthenaAggregateFunction.VarSamp => "The sample variance of the values of the group; null for fewer than two values.",
            AthenaAggregateFunction.VarPop => "The population variance of the values of the group; 0 for one value.",
            AthenaAggregateFunction.Skewness => "The skewness of the values of the group; null for fewer than three values, NaN when they are all equal.",
            AthenaAggregateFunction.Kurtosis => "The excess kurtosis of the values of the group; null for fewer than four values, NaN when they are all equal.",
            AthenaAggregateFunction.GeometricMean => "The geometric mean of the values of the group; 0 when one of them is 0, NaN when one is negative.",
            AthenaAggregateFunction.Corr => "The correlation coefficient of the column and `x`; null for fewer than two rows where both are not null, or when one of them is constant.",
            AthenaAggregateFunction.CovarPop => "The population covariance of the column and `x`; 0 for one row where both are not null.",
            AthenaAggregateFunction.CovarSamp => "The sample covariance of the column and `x`; null for fewer than two rows where both are not null.",
            AthenaAggregateFunction.RegrSlope => "The slope of the line that fits the column (the dependent value) to `x` (the independent value); null for fewer than two rows where both are not null, or when `x` is constant.",
            AthenaAggregateFunction.RegrIntercept => "The intercept of the line that fits the column (the dependent value) to `x` (the independent value); null for fewer than two rows where both are not null, or when `x` is constant.",
            _ => null
        };

    /// <summary>The longest separator of <c>listAgg</c>.</summary>
    public const int MaxSeparator = 16;

    /// <summary>What <c>listagg</c> puts at the cut when the text is longer than the engine allows, with the number of values left out.</summary>
    public const string Truncation = "...";

    private static string Direction(bool descending) => descending ? "desc" : "asc";

    /// <summary><c>arrayagg_note_day_desc_5</c>: the value column, the order and the number of values.</summary>
    public static string ArrayAlias(AthenaColumn column, AthenaColumn? by, bool descending, int limit)
        => $"arrayagg_{column.Name}_{(by is null ? "none" : $"{by.Name}_{Direction(descending)}")}_{limit}";

    /// <summary><c>listagg_note_day_asc_2c20</c>: the value column, the order and the separator in hex.</summary>
    public static string ListAlias(AthenaColumn column, AthenaColumn? by, bool descending, string separator)
        => $"listagg_{column.Name}_{(by is null ? "none" : $"{by.Name}_{Direction(descending)}")}_{Convert.ToHexString(Encoding.UTF8.GetBytes(separator))}";

    /// <summary><c>mapagg_amount_customer_100</c>: the value column, the column of the keys and the number of entries.</summary>
    public static string MapAlias(AthenaColumn column, AthenaColumn key, int limit) => $"mapagg_{column.Name}_{key.Name}_{limit}";

    /// <summary>The type of the dictionary <c>mapAgg</c> reads for <paramref name="column"/>: the keys are text.</summary>
    public static Type MapType(AthenaColumn column) => typeof(Dictionary<,>).MakeGenericType(typeof(string), KeyType(column));

    /// <summary>
    /// <c>map_agg</c> of the keys (as text) and the values of the group, the first <paramref name="limit"/> entries in the order
    /// of the keys, read as JSON. A row whose key is <c>NULL</c> is skipped, when a key occurs in several rows the engine keeps one
    /// of the values.
    /// </summary>
    public static string MapSql(AthenaColumn column, AthenaColumn key, int limit, string? condition = null)
    {
        var map = AthenaFieldFilters.With($"map_agg(CAST({key.ValueSql} AS varchar), {column.ValueSql})", condition);
        var sorted = $"map_from_entries(slice(array_sort(map_entries({map})), 1, {limit}))";

        return AthenaJsonProjection.Build(MapType(column), sorted, sorted, column.IsFixedLength);
    }

    /// <summary>The element type of the list <c>arrayAgg</c> returns for <paramref name="column"/>.</summary>
    public static Type ArrayType(AthenaColumn column) => typeof(List<>).MakeGenericType(Unwrap(column));

    /// <summary>
    /// <c>array_agg</c> of the values that are not <c>NULL</c>, in the order of <paramref name="by"/>, at most <paramref name="limit"/>
    /// of them, read as JSON.
    /// </summary>
    public static string ArraySql(AthenaColumn column, AthenaColumn? by, bool descending, int limit, string? condition = null)
    {
        var order = by is null ? string.Empty : $" ORDER BY {by.Sql} {(descending ? "DESC" : "ASC")}";
        var rows = condition is null ? $"{column.Sql} IS NOT NULL" : $"{column.Sql} IS NOT NULL AND ({condition})";
        var array = $"slice(array_agg({column.ValueSql}{order}) FILTER (WHERE {rows}), 1, {limit})";

        return AthenaJsonProjection.Build(ArrayType(column), array, array, column.IsFixedLength);
    }

    /// <summary>
    /// <c>listagg</c> of the values that are not <c>NULL</c>, in the order of <paramref name="by"/> (the values themselves
    /// without it); the text the engine cannot hold ends with <see cref="Truncation"/> and the number of values left out.
    /// </summary>
    public static string ListSql(AthenaColumn column, AthenaColumn? by, bool descending, string separator)
        => ListSql(column, by, descending, separator, Truncation);

    public static string ListSql(AthenaColumn column, AthenaColumn? by, bool descending, string separator, string? truncation)
    {
        var text = Unwrap(column) == typeof(string) ? column.ValueSql : $"CAST({column.ValueSql} AS varchar)";
        var overflow = truncation is null ? string.Empty : $" ON OVERFLOW TRUNCATE {PrestoSqlFormatter.FormatValue(truncation)} WITH COUNT";
        var order = by is null ? text : by.Sql;

        return $"listagg({text}, {PrestoSqlFormatter.FormatValue(separator)}{overflow}) WITHIN GROUP (ORDER BY {order} {(descending ? "DESC" : "ASC")})";
    }

    /// <summary><c>histogram_status_100</c>: the column and the number of entries.</summary>
    public static string HistogramAlias(AthenaColumn column, int limit) => $"histogram_{column.Name}_{limit}";

    /// <summary>The type of the dictionary <c>histogram</c> reads: the values as text, and how many rows have each.</summary>
    public static Type HistogramType => typeof(Dictionary<string, long>);

    /// <summary>
    /// <c>histogram</c> of the values of the column as text: how many rows of the group have each value, the first
    /// <paramref name="limit"/> entries in the order of the values, read as JSON. A row without a value is not counted.
    /// </summary>
    public static string HistogramSql(AthenaColumn column, int limit, string? condition = null)
    {
        var counts = AthenaFieldFilters.With($"histogram(CAST({column.ValueSql} AS varchar))", condition);

        return $"CAST(map_from_entries(slice(array_sort(map_entries({counts})), 1, {limit})) AS JSON)";
    }

    /// <summary><c>numerichistogram_price_10_qty</c>: the column, the number of buckets and the column of the weights.</summary>
    public static string NumericHistogramAlias(AthenaColumn column, int buckets, AthenaColumn? weight)
        => $"numerichistogram_{column.Name}_{buckets}{(weight is null ? string.Empty : $"_{weight.Name}")}";

    /// <summary>The type of the dictionary <c>numeric_histogram</c> reads: the centre of a bucket and its weight.</summary>
    public static Type NumericHistogramType => typeof(Dictionary<double, double?>);

    /// <summary>
    /// <c>numeric_histogram(buckets, value, weight)</c>. The values and the weights are doubles: with an integer or
    /// a decimal the engine takes the form of <c>real</c> and keeps seven digits. A value that is not finite is left out, a
    /// row without a value or a weight is not counted.
    /// </summary>
    public static string NumericHistogramSql(AthenaColumn column, int buckets, AthenaColumn? weight, string? condition = null)
    {
        var value = AsDouble(column);

        if (IsFloating(column))
        {
            value = $"IF(is_finite({value}), {value})";
        }

        var histogram = $"numeric_histogram({buckets}, {value}{(weight is null ? string.Empty : $", {AsDouble(weight)}")})";

        return AthenaFieldFilters.With(histogram, condition);
    }

    /// <summary><c>kb_price</c>: the number of the bucket a key of <c>valueBuckets</c> is read from.</summary>
    public static string BucketAlias(AthenaColumn column) => $"kb_{column.Name}";

    /// <summary>
    /// <c>width_bucket(value, low, high, count)</c>: 0 below <paramref name="low"/>, 1 to <paramref name="count"/> between the bounds,
    /// <paramref name="count"/> + 1 from <paramref name="high"/> on; <c>NULL</c> for no value. A value that is not a number is no value
    /// either: the engine fails the whole statement for it.
    /// </summary>
    public static string WidthBucketSql(AthenaColumn column, double low, double high, int count)
    {
        var value = AsDouble(column);

        if (IsFloating(column))
        {
            value = $"IF(is_nan({value}), NULL, {value})";
        }

        return $"width_bucket({value}, {PrestoSqlFormatter.FormatValue(low)}, {PrestoSqlFormatter.FormatValue(high)}, {count})";
    }

    private static bool IsFloating(AthenaColumn column) => Unwrap(column) == typeof(float) || Unwrap(column) == typeof(double);

    /// <summary><c>maxby_status_updated</c>, <c>corr_price_qty</c>: the column of the field and the second column of the function.</summary>
    public static string ByAlias(AthenaAggregateFunction function, AthenaColumn column, AthenaColumn by)
        => $"{function.ToString().ToLowerInvariant()}_{column.Name}_{by.Name}";

    /// <summary><c>max_by(status, updated)</c>: the value of the row with the biggest (or smallest) <paramref name="by"/>.</summary>
    public static string BySql(AthenaAggregateFunction function, AthenaColumn column, AthenaColumn by)
        => $"{(function == AthenaAggregateFunction.MinBy ? "min_by" : "max_by")}({column.ValueSql}, {by.Sql})";

    /// <summary>The field of a group that holds the values of <paramref name="function"/>: <c>countDistinct</c>.</summary>
    public static string FunctionFieldName(AthenaAggregateFunction function)
    {
        var name = function.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    public static AthenaAggregateFunction? FunctionOfField(string fieldName)
        => Enum.GetValues<AthenaAggregateFunction>()
            .Where(f => f != AthenaAggregateFunction.Count && FunctionFieldName(f) == fieldName)
            .Cast<AthenaAggregateFunction?>()
            .FirstOrDefault();

    public const double DefaultPercentile = 0.5;

    public static string Alias(AthenaAggregateFunction function, AthenaColumn? column, double percentile = DefaultPercentile)
        => column is null ? "count"
            : function == AthenaAggregateFunction.ApproxPercentile ? PercentileAlias(column, percentile)
            : $"{function.ToString().ToLowerInvariant()}_{column.Name}";

    /// <summary><c>approxpercentile_0_9_amount</c>: several percentiles of a column live in one statement.</summary>
    public static string PercentileAlias(AthenaColumn column, double percentile)
    {
        var number = new string(
            PrestoSqlFormatter.FormatValue(percentile).Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());

        return $"approxpercentile_{number}_{column.Name}";
    }

    /// <summary>
    /// <c>approx_percentile</c> takes bigint, real and double. A decimal would be coerced to real and lose
    /// all but seven digits, so it is computed as a double.
    /// </summary>
    public static string PercentileSql(AthenaColumn column, double percentile)
    {
        var type = Unwrap(column);
        var value = type == typeof(decimal) || type == typeof(AthenaDecimal) ? $"CAST({column.Sql} AS double)" : column.Sql;

        return $"approx_percentile({value}, {PrestoSqlFormatter.FormatValue(percentile)})";
    }

    public static bool IsPercentile(double percentile) => percentile is >= 0 and <= 1;

    public static bool IsTime(AthenaColumn column)
        => Unwrap(column) is var type && (type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly));

    public static bool IsDate(AthenaColumn column) => Unwrap(column) == typeof(DateOnly);

    /// <summary>The columns <c>timeBuckets</c> can group by.</summary>
    public static IEnumerable<AthenaColumn> TimeColumns(Type entityType) => Columns(entityType).Where(IsTime);

    public static string Sql(AthenaAggregateFunction function, AthenaColumn? column, double percentile = DefaultPercentile)
        => function switch
        {
            AthenaAggregateFunction.ApproxPercentile => PercentileSql(column!, percentile),
            AthenaAggregateFunction.Count => "count(*)",
            AthenaAggregateFunction.CountDistinct => $"count(DISTINCT {column!.Sql})",
            AthenaAggregateFunction.ApproxDistinct => $"approx_distinct({column!.Sql})",
            AthenaAggregateFunction.Sum => $"sum({column!.Sql})",
            AthenaAggregateFunction.Avg => $"avg({column!.Sql})",
            AthenaAggregateFunction.Min => $"min({column!.ValueSql})",
            AthenaAggregateFunction.Max => $"max({column!.ValueSql})",
            AthenaAggregateFunction.CountIf => $"count_if({column!.Sql})",
            AthenaAggregateFunction.BoolAnd => $"bool_and({column!.Sql})",
            AthenaAggregateFunction.BoolOr => $"bool_or({column!.Sql})",
            _ when IsStatistic(function) => StatisticSql(function, column!),
            _ => throw new ArgumentOutOfRangeException(nameof(function))
        };

    public static bool Supports(AthenaAggregateFunction function, AthenaColumn column)
        => function switch
        {
            AthenaAggregateFunction.Sum or AthenaAggregateFunction.Avg or AthenaAggregateFunction.ApproxPercentile or AthenaAggregateFunction.NumericHistogram => IsNumeric(column),
            AthenaAggregateFunction.CountIf or AthenaAggregateFunction.BoolAnd or AthenaAggregateFunction.BoolOr => IsBoolean(column),
            _ when IsStatistic(function) || IsPair(function) => IsNumeric(column),
            _ => true
        };

    /// <summary>The functions that give a truth value: it has no number to compare with in <c>having</c>.</summary>
    public static bool IsBooleanResult(AthenaAggregateFunction function)
        => function is AthenaAggregateFunction.BoolAnd or AthenaAggregateFunction.BoolOr;

    /// <summary>The nullable .NET type of the result of <paramref name="function"/>.</summary>
    public static Type ResultType(AthenaAggregateFunction function, AthenaColumn column)
    {
        var type = Unwrap(column);

        switch (function)
        {
            case AthenaAggregateFunction.Sum:
                return s_integers.Contains(type) ? typeof(long?)
                    : type == typeof(decimal) ? typeof(decimal?)
                    : type == typeof(AthenaDecimal) ? typeof(AthenaDecimal?)
                    : typeof(double?);
            case AthenaAggregateFunction.Avg:
                return typeof(double?);
            case AthenaAggregateFunction.ApproxPercentile:
                return s_integers.Contains(type) ? typeof(long?) : typeof(double?);
            case AthenaAggregateFunction.Min or AthenaAggregateFunction.Max or AthenaAggregateFunction.MinBy or AthenaAggregateFunction.MaxBy:
                return KeyType(column);
            case AthenaAggregateFunction.BoolAnd or AthenaAggregateFunction.BoolOr:
                return typeof(bool?);
            case AthenaAggregateFunction.ArrayAgg:
                return ArrayType(column);
            case AthenaAggregateFunction.ListAgg:
                return typeof(string);
            case AthenaAggregateFunction.MapAgg:
                return MapType(column);
            case AthenaAggregateFunction.Histogram:
                return HistogramType;
            case AthenaAggregateFunction.NumericHistogram:
                return NumericHistogramType;
            case var statistic when IsStatistic(statistic) || IsPair(statistic):
                return typeof(double?);
            default:
                return typeof(long?);
        }
    }

    public static Type KeyType(AthenaColumn column)
    {
        var type = Unwrap(column);
        return type.IsValueType ? typeof(Nullable<>).MakeGenericType(type) : type;
    }

    private static bool IsBoolean(AthenaColumn column) => Unwrap(column) == typeof(bool);

    internal static bool IsNumeric(AthenaColumn column)
        => s_integers.Contains(Unwrap(column)) || s_fractions.Contains(Unwrap(column));

    internal static Type Unwrap(AthenaColumn column)
        => Nullable.GetUnderlyingType(column.Property.PropertyType) ?? column.Property.PropertyType;
}

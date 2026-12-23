using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Describes how the properties of <typeparamref name="TResult"/> are computed from the rows of <typeparamref name="TSource"/>.
/// </summary>
public sealed class AthenaAggregateBuilder<TSource, TResult>
{
    private readonly AthenaEntityMap _sourceMap = AthenaEntityMap.For(typeof(TSource));
    private readonly AthenaEntityMap _resultMap = AthenaEntityMap.For(typeof(TResult));
    private readonly List<Func<AthenaQueryDefinition, AthenaQueryDefinition>> _predicates = [];
    private readonly List<string> _having = [];
    private readonly List<string> _groupFilter = [];
    private AthenaGroupingMode _groupingMode;
    private bool _latest;
    private bool _marksSubtotals;
    private AthenaColumn[][]? _sets;
    private AthenaUnnest? _unnest;

    internal List<AthenaAggregateItem> Items { get; } = [];

    // The engine groups and aggregates what the column holds, and the result would be read as the property (TYPE-05).
    private AthenaColumn SourceColumn(LambdaExpression property)
    {
        var column = AthenaRowFields.FromExpression(_sourceMap, property);

        return !column.IsConverted
            ? column
            : throw new InvalidOperationException(
                $"`{typeof(TSource).Name}.{column.Property.Name}` has a converter: the column holds {column.StoredType.Name}, and an aggregate or a group of it would be read as {column.Property.PropertyType.Name}.");
    }

    /// <summary>The properties the conditions of <see cref="WhereResult"/> read.</summary>
    internal List<AthenaColumn> FilterColumns { get; } = [];

    /// <summary>Groups by a column of the source.</summary>
    public AthenaAggregateBuilder<TSource, TResult> Key<TValue>(
        Expression<Func<TResult, TValue>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, SourceColumn(source).ValueSql, isKey: true);

    /// <summary><c>count(*)</c></summary>
    public AthenaAggregateBuilder<TSource, TResult> Count<TTarget>(Expression<Func<TResult, TTarget>> target)
        => Add(target, "count(*)");

    /// <summary><c>count(DISTINCT column)</c></summary>
    public AthenaAggregateBuilder<TSource, TResult> CountDistinct<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"count(DISTINCT {SourceColumn(source).Sql})");

    public AthenaAggregateBuilder<TSource, TResult> Sum<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"sum({SourceColumn(source).Sql})");

    public AthenaAggregateBuilder<TSource, TResult> Avg<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"avg({SourceColumn(source).Sql})");

    public AthenaAggregateBuilder<TSource, TResult> Min<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"min({SourceColumn(source).ValueSql})");

    public AthenaAggregateBuilder<TSource, TResult> Max<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"max({SourceColumn(source).ValueSql})");

    /// <summary><c>approx_distinct(column)</c>: much cheaper than an exact distinct count on big tables.</summary>
    public AthenaAggregateBuilder<TSource, TResult> ApproxDistinct<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"approx_distinct({SourceColumn(source).Sql})");

    /// <summary>
    /// <c>approx_percentile(column, percentile)</c>, the percentile is within [0, 1]. A decimal column is
    /// computed as a double: the function has no decimal form.
    /// </summary>
    public AthenaAggregateBuilder<TSource, TResult> ApproxPercentile<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source,
        double percentile)
    {
        if (percentile is not (>= 0 and <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(percentile), "The percentile has to be within [0, 1].");
        }

        return Add(target, AthenaAggregateSchema.PercentileSql(SourceColumn(source), percentile));
    }

    /// <summary>
    /// <c>count_if(condition)</c>: how many rows of the group satisfy <paramref name="condition"/>,
    /// e.g. <c>l => l.Kind == "refund"</c> or a boolean column <c>l => l.Paid</c>.
    /// </summary>
    /// <exception cref="NotSupportedException">A part of the condition has no translation into SQL.</exception>
    public AthenaAggregateBuilder<TSource, TResult> CountIf<TTarget>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, bool>> condition)
        => Add(target, $"count_if({AthenaPredicateTranslator.ToSql(condition, _sourceMap)})");

    /// <summary><c>bool_and(condition)</c>: whether every row of the group satisfies <paramref name="condition"/>; <c>NULL</c> for no rows.</summary>
    public AthenaAggregateBuilder<TSource, TResult> BoolAnd<TTarget>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, bool>> condition)
        => Add(target, $"bool_and({AthenaPredicateTranslator.ToSql(condition, _sourceMap)})");

    /// <summary><c>bool_or(condition)</c>: whether at least one row of the group satisfies <paramref name="condition"/>; <c>NULL</c> for no rows.</summary>
    public AthenaAggregateBuilder<TSource, TResult> BoolOr<TTarget>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, bool>> condition)
        => Add(target, $"bool_or({AthenaPredicateTranslator.ToSql(condition, _sourceMap)})");

    /// <summary>
    /// <c>max_by(value, by)</c>: the value of <paramref name="value"/> in the row of the group where <paramref name="by"/> is
    /// the biggest, e.g. the status of the newest record. Rows where <paramref name="by"/> is <c>NULL</c> are skipped;
    /// when several rows tie, the engine picks one of them.
    /// </summary>
    public AthenaAggregateBuilder<TSource, TResult> MaxBy<TTarget, TValue, TBy>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> value,
        Expression<Func<TSource, TBy>> by)
        => Add(target, AthenaAggregateSchema.BySql(AthenaAggregateFunction.MaxBy, SourceColumn(value), SourceColumn(by)));

    /// <summary><c>min_by(value, by)</c>: like <see cref="MaxBy{TTarget, TValue, TBy}"/> for the smallest <paramref name="by"/>, e.g. the first record.</summary>
    public AthenaAggregateBuilder<TSource, TResult> MinBy<TTarget, TValue, TBy>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> value,
        Expression<Func<TSource, TBy>> by)
        => Add(target, AthenaAggregateSchema.BySql(AthenaAggregateFunction.MinBy, SourceColumn(value), SourceColumn(by)));

    /// <summary>
    /// <c>array_agg(value ORDER BY ...)</c>: the values of the group as a list, e.g. the tags of an owner. The property
    /// is a <c>List&lt;T&gt;</c>. A group can be large: <paramref name="limit"/> keeps the first values only.
    /// <c>NULL</c> values are in the list unless <paramref name="skipNulls"/> is set.
    /// </summary>
    public AthenaAggregateBuilder<TSource, TResult> ArrayAgg<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> value,
        int? limit = null,
        bool skipNulls = false)
        => CollectArray(target, SourceColumn(value), null, descending: false, limit, skipNulls);

    /// <inheritdoc cref="ArrayAgg{TTarget, TValue}"/>
    /// <param name="target">The list property of the result.</param>
    /// <param name="value">The column whose values are gathered.</param>
    /// <param name="orderBy">The column the values are ordered by.</param>
    /// <param name="descending">Orders from the biggest.</param>
    /// <param name="limit">The most values kept, all when <c>null</c>.</param>
    /// <param name="skipNulls">Leaves <c>NULL</c> values out.</param>
    public AthenaAggregateBuilder<TSource, TResult> ArrayAgg<TTarget, TValue, TOrder>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> value,
        Expression<Func<TSource, TOrder>> orderBy,
        bool descending = false,
        int? limit = null,
        bool skipNulls = false)
        => CollectArray(target, SourceColumn(value), SourceColumn(orderBy), descending, limit, skipNulls);

    /// <summary>
    /// <c>listagg(value, separator) WITHIN GROUP (ORDER BY value)</c>: the values of the group as one text. A value that is
    /// not text is converted. The values are ordered by themselves; <c>NULL</c> is skipped. A text over the limit of the
    /// engine (1 MiB) fails the query, unless <paramref name="truncation"/> says what to end the cut text with: it is followed
    /// by the number of the values left out.
    /// </summary>
    public AthenaAggregateBuilder<TSource, TResult> ListAgg<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> value,
        string separator = ", ",
        bool descending = false,
        string? truncation = null)
        => Add(target, AthenaAggregateSchema.ListSql(SourceColumn(value), null, descending, separator, truncation));

    /// <inheritdoc cref="ListAgg{TTarget, TValue}"/>
    /// <param name="target">The text property of the result.</param>
    /// <param name="value">The column whose values are joined.</param>
    /// <param name="orderBy">The column the values are ordered by.</param>
    /// <param name="separator">The text between the values.</param>
    /// <param name="descending">Orders from the biggest.</param>
    /// <param name="truncation">The end of a cut text; the engine fails the query when <c>null</c>.</param>
    public AthenaAggregateBuilder<TSource, TResult> ListAgg<TTarget, TValue, TOrder>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> value,
        Expression<Func<TSource, TOrder>> orderBy,
        string separator = ", ",
        bool descending = false,
        string? truncation = null)
        => Add(target, AthenaAggregateSchema.ListSql(SourceColumn(value), SourceColumn(orderBy), descending, separator, truncation));

    /// <summary>
    /// <c>map_agg(key, value)</c>: the group as a dictionary. The property is a <c>Dictionary&lt;K, V&gt;</c>. A row whose key is
    /// <c>NULL</c> is skipped; when a key occurs in several rows, the engine keeps one of the values.
    /// </summary>
    public AthenaAggregateBuilder<TSource, TResult> MapAgg<TTarget, TKey, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TKey>> key,
        Expression<Func<TSource, TValue>> value)
        => Add(target, $"map_agg({SourceColumn(key).ValueSql}, {SourceColumn(value).ValueSql})");

    /// <summary>
    /// <c>stddev_samp(column)</c>, <c>stddev</c> of SQL: the sample standard deviation. The result is a <c>double</c>, <c>NULL</c>
    /// for a group with fewer than two values. A row where the column is <c>NULL</c> is left out, like in every aggregate.
    /// </summary>
    /// <exception cref="ArgumentException">The column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> StddevSamp<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Statistic(target, AthenaAggregateFunction.StddevSamp, source);

    /// <summary><c>stddev_pop(column)</c>: the population standard deviation, 0 for one value.</summary>
    /// <exception cref="ArgumentException">The column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> StddevPop<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Statistic(target, AthenaAggregateFunction.StddevPop, source);

    /// <summary><c>var_samp(column)</c>, <c>variance</c> of SQL: the sample variance, <c>NULL</c> for fewer than two values.</summary>
    /// <exception cref="ArgumentException">The column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> VarSamp<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Statistic(target, AthenaAggregateFunction.VarSamp, source);

    /// <summary><c>var_pop(column)</c>: the population variance, 0 for one value.</summary>
    /// <exception cref="ArgumentException">The column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> VarPop<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Statistic(target, AthenaAggregateFunction.VarPop, source);

    /// <summary><c>skewness(column)</c>: <c>NULL</c> for fewer than three values, <c>NaN</c> when the values are all equal.</summary>
    /// <exception cref="ArgumentException">The column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> Skewness<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Statistic(target, AthenaAggregateFunction.Skewness, source);

    /// <summary><c>kurtosis(column)</c>, the excess kurtosis: <c>NULL</c> for fewer than four values, <c>NaN</c> when the values are all equal.</summary>
    /// <exception cref="ArgumentException">The column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> Kurtosis<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Statistic(target, AthenaAggregateFunction.Kurtosis, source);

    /// <summary>
    /// <c>geometric_mean(column)</c>: 0 when a value is 0, <c>NaN</c> when one is negative. The column is cast to <c>double</c>:
    /// for an integer or a decimal the engine would answer with a <c>real</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> GeometricMean<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Statistic(target, AthenaAggregateFunction.GeometricMean, source);

    /// <summary>
    /// <c>corr(y, x)</c>: the correlation coefficient of two columns over the rows where neither is <c>NULL</c>; <c>NULL</c> for
    /// fewer than two such rows or when a column is constant. Both columns are cast to <c>double</c>: for an integer or a decimal
    /// the engine would answer with a <c>real</c>.
    /// </summary>
    /// <exception cref="ArgumentException">A column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> Corr<TTarget, TY, TX>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TY>> y,
        Expression<Func<TSource, TX>> x)
        => Pair(target, AthenaAggregateFunction.Corr, y, x);

    /// <summary><c>covar_pop(y, x)</c>: the population covariance, 0 for one row where neither is <c>NULL</c>.</summary>
    /// <exception cref="ArgumentException">A column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> CovarPop<TTarget, TY, TX>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TY>> y,
        Expression<Func<TSource, TX>> x)
        => Pair(target, AthenaAggregateFunction.CovarPop, y, x);

    /// <summary><c>covar_samp(y, x)</c>: the sample covariance, <c>NULL</c> for fewer than two rows where neither is <c>NULL</c>.</summary>
    /// <exception cref="ArgumentException">A column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> CovarSamp<TTarget, TY, TX>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TY>> y,
        Expression<Func<TSource, TX>> x)
        => Pair(target, AthenaAggregateFunction.CovarSamp, y, x);

    /// <summary>
    /// <c>regr_slope(y, x)</c>: the slope of the line that fits <paramref name="y"/> (the dependent value) to <paramref name="x"/>
    /// (the independent one); <c>NULL</c> for fewer than two rows where neither is <c>NULL</c> or when <paramref name="x"/> is constant.
    /// </summary>
    /// <exception cref="ArgumentException">A column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> RegrSlope<TTarget, TY, TX>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TY>> y,
        Expression<Func<TSource, TX>> x)
        => Pair(target, AthenaAggregateFunction.RegrSlope, y, x);

    /// <summary><c>regr_intercept(y, x)</c>: where the line of <see cref="RegrSlope{TTarget, TY, TX}"/> crosses the axis of <paramref name="y"/>.</summary>
    /// <exception cref="ArgumentException">A column is not a number.</exception>
    public AthenaAggregateBuilder<TSource, TResult> RegrIntercept<TTarget, TY, TX>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TY>> y,
        Expression<Func<TSource, TX>> x)
        => Pair(target, AthenaAggregateFunction.RegrIntercept, y, x);

    private AthenaAggregateBuilder<TSource, TResult> Statistic(
        LambdaExpression target,
        AthenaAggregateFunction function,
        LambdaExpression source)
        => Add(target, AthenaAggregateSchema.StatisticSql(function, NumericSource(AthenaAggregateSchema.StatisticName(function), source)));

    private AthenaAggregateBuilder<TSource, TResult> Pair(
        LambdaExpression target,
        AthenaAggregateFunction function,
        LambdaExpression y,
        LambdaExpression x)
    {
        var name = AthenaAggregateSchema.StatisticName(function);

        return Add(target, AthenaAggregateSchema.PairSql(function, NumericSource(name, y), NumericSource(name, x)));
    }

    // The statistics take numbers; a column of another type would be cast to a double and give a number nobody asked for.
    private AthenaColumn NumericSource(string function, LambdaExpression property)
    {
        var column = SourceColumn(property);

        return AthenaAggregateSchema.IsNumeric(column)
            ? column
            : throw new ArgumentException(
                $"`{typeof(TSource).Name}.{column.Property.Name}` is not a number: `{function}` takes numeric columns.");
    }

    /// <summary>
    /// <c>histogram(column)</c> (AGG-14): how many rows of the group have each value, as a dictionary: the property is a
    /// <c>Dictionary&lt;K, long&gt;</c>, <c>K</c> the type of the column. A row without a value is not counted; a group without
    /// values has no dictionary (<c>NULL</c>). The whole dictionary is read, however many values there are: a column with many different
    /// values is better grouped by (<c>Key</c> and <c>Count</c>).
    /// </summary>
    public AthenaAggregateBuilder<TSource, TResult> Histogram<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> value)
        => Add(target, $"histogram({SourceColumn(value).ValueSql})");

    /// <summary>
    /// <c>numeric_histogram(buckets, value)</c> (AGG-14): the values of a number in at most <paramref name="buckets"/> buckets as a
    /// dictionary from the centre of a bucket (the mean of its values) to the number of its values: the property is a
    /// <c>Dictionary&lt;double, double&gt;</c>. The histogram is approximate. A row without a value is not counted, nor a value that is
    /// not finite (<c>NaN</c>, infinity); a group without values has no dictionary (<c>NULL</c>). The value is cast to <c>double</c>:
    /// for an integer or a decimal the engine would take the form of <c>real</c> and keep seven digits.
    /// </summary>
    /// <exception cref="ArgumentException">The column is not a number.</exception>
    /// <exception cref="ArgumentOutOfRangeException">There are fewer than two buckets.</exception>
    public AthenaAggregateBuilder<TSource, TResult> NumericHistogram<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        int buckets,
        Expression<Func<TSource, TValue>> value)
        => Add(target, AthenaAggregateSchema.NumericHistogramSql(NumericSource("numeric_histogram", value), CheckBuckets(buckets), null));

    /// <summary>
    /// <c>numeric_histogram(buckets, value, weight)</c> (AGG-14): like <see cref="NumericHistogram{TTarget, TValue}"/>, a value counts
    /// as much as its <paramref name="weight"/>, and the dictionary holds the sum of the weights of every bucket. A row without a
    /// value or without a weight is not counted. The engine does not refuse a weight below zero.
    /// </summary>
    /// <exception cref="ArgumentException">A column is not a number.</exception>
    /// <exception cref="ArgumentOutOfRangeException">There are fewer than two buckets.</exception>
    public AthenaAggregateBuilder<TSource, TResult> NumericHistogram<TTarget, TValue, TWeight>(
        Expression<Func<TResult, TTarget>> target,
        int buckets,
        Expression<Func<TSource, TValue>> value,
        Expression<Func<TSource, TWeight>> weight)
        => Add(
            target,
            AthenaAggregateSchema.NumericHistogramSql(NumericSource("numeric_histogram", value), CheckBuckets(buckets), NumericSource("numeric_histogram", weight)));

    /// <summary>
    /// Groups by the number of the bucket of equal width a number falls into (AGG-14), <c>width_bucket(value, low, high, count)</c>:
    /// 0 below <paramref name="low"/>, 1 to <paramref name="count"/> from <paramref name="low"/> up to <paramref name="high"/>,
    /// <paramref name="count"/> + 1 from <paramref name="high"/> on (<paramref name="high"/> itself is already in the bucket
    /// <paramref name="count"/> + 1). A row without a value, or whose value is <c>NaN</c>, is in the group <c>NULL</c>. The value is compared as a
    /// <c>double</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The column is not a number.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="low"/> is not smaller than <paramref name="high"/>, a bound is not finite, or there are no buckets.</exception>
    public AthenaAggregateBuilder<TSource, TResult> KeyOfBuckets<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source,
        double low,
        double high,
        int count)
    {
        if (!double.IsFinite(low) || !double.IsFinite(high) || low >= high)
        {
            throw new ArgumentOutOfRangeException(nameof(low), "`low` has to be smaller than `high`, both finite numbers.");
        }

        if (count < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "There has to be at least one bucket.");
        }

        return Add(target, AthenaAggregateSchema.WidthBucketSql(NumericSource("width_bucket", source), low, high, count), isKey: true);
    }

    private static int CheckBuckets(int buckets)
        => buckets >= 2
            ? buckets
            : throw new ArgumentOutOfRangeException(nameof(buckets), "A histogram has two buckets at least.");

    /// <summary>
    /// Restricts the aggregate declared last to the rows that satisfy <paramref name="condition"/>:
    /// <c>FILTER (WHERE ...)</c>. The other aggregates of the group still see all of its rows.
    /// </summary>
    /// <exception cref="InvalidOperationException">The last item is not an aggregate, or has a filter already.</exception>
    /// <exception cref="NotSupportedException">A part of the condition has no translation into SQL.</exception>
    public AthenaAggregateBuilder<TSource, TResult> Filter(Expression<Func<TSource, bool>> condition)
    {
        var last = Items.Count > 0 ? Items[^1] : null;

        if (last is null or { IsKey: true } or { IsWindow: true })
        {
            throw new InvalidOperationException("`Filter` restricts the aggregate declared just before it.");
        }

        if (last.IsFiltered)
        {
            throw new InvalidOperationException(
                $"`{last.Target.Property.Name}` has a filter already: join the conditions with `&&` in one `Filter`.");
        }

        var core = $"{last.Core ?? last.Sql} FILTER (WHERE {AthenaPredicateTranslator.ToSql(condition, _sourceMap)})";

        Items[^1] = last with
        {
            Core = core,
            Sql = last.Wrap is null ? core : last.Wrap.Replace("{0}", core),
            IsFiltered = true
        };

        return this;
    }

    /// <summary>
    /// Keeps the groups whose aggregate <paramref name="target"/> compares to <paramref name="value"/>.
    /// The aggregate has to be declared before.
    /// </summary>
    public AthenaAggregateBuilder<TSource, TResult> Having<TTarget>(
        Expression<Func<TResult, TTarget>> target,
        AthenaComparison comparison,
        object value)
    {
        var column = _resultMap.GetColumn(target);
        var item = Items.FirstOrDefault(i => i.Target == column && !i.IsKey)
            ?? throw new InvalidOperationException($"`{column.Property.Name}` is not a declared aggregate.");

        if (item.IsWindow)
        {
            // The engine computes a window after HAVING: there is no value to compare yet.
            throw new InvalidOperationException($"`{column.Property.Name}` is a window function, `Having` cannot filter by it.");
        }

        var symbol = comparison switch
        {
            AthenaComparison.Equal => "=",
            AthenaComparison.NotEqual => "<>",
            AthenaComparison.GreaterThan => ">",
            AthenaComparison.GreaterThanOrEqual => ">=",
            AthenaComparison.LessThan => "<",
            AthenaComparison.LessThanOrEqual => "<=",
            _ => throw new ArgumentOutOfRangeException(nameof(comparison))
        };

        _having.Add($"{item.Sql} {symbol} {PrestoSqlFormatter.FormatValue(value)}");
        return this;
    }

    /// <summary>
    /// Marks the rows of subtotals: <paramref name="target"/> (a <c>bool</c>) is <c>true</c> in the rows of
    /// <see cref="Rollup"/>, <see cref="Cube"/> or <see cref="GroupingSets"/> that do not group by <paramref name="key"/>, and
    /// <c>false</c> in its groups, even when the value of the key there is <c>NULL</c>: <c>grouping(key) = 1</c>. The key has to be
    /// declared with <c>Key</c> before; the subtotals are checked when the query is built.
    /// </summary>
    /// <exception cref="InvalidOperationException">The key was not declared with <c>Key</c> before.</exception>
    public AthenaAggregateBuilder<TSource, TResult> RolledUp<TTarget>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TResult, object?>> key)
    {
        var column = _resultMap.GetColumn(key);
        var item = Items.LastOrDefault(i => i.Target == column && i.IsKey)
            ?? throw new InvalidOperationException($"`{column.Property.Name}` is not a key declared with `Key` before `RolledUp`.");

        _marksSubtotals = true;

        return Add(target, $"grouping({item.Sql}) = 1");
    }

    /// <summary>
    /// Keeps the groups whose properties satisfy <paramref name="condition"/>, which may read a window function:
    /// <c>r => r.Position &lt;= 3</c> keeps the three best groups of every window. <see cref="Having"/> cannot do it,
    /// the engine computes a window after <c>HAVING</c>; the condition is checked in an outer query instead, after
    /// <c>HAVING</c> and the windows. Paging, sorting and the total count see the groups it leaves. The properties
    /// have to be declared before; several calls are joined with <c>AND</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The condition reads a property that was not declared before.</exception>
    /// <exception cref="NotSupportedException">A part of the condition has no translation into SQL.</exception>
    public AthenaAggregateBuilder<TSource, TResult> WhereResult(Expression<Func<TResult, bool>> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);

        var columns = new ResultReads(condition.Parameters[0]);
        columns.Visit(condition.Body);

        foreach (var member in columns.Members)
        {
            var column = _resultMap.FindByMember(member)
                ?? throw new InvalidOperationException($"`{member.Name}` is not a mapped property of the result.");

            if (Items.All(i => i.Target != column))
            {
                throw new InvalidOperationException(
                    $"`{member.Name}` is not a key or an aggregate declared before the condition that uses it.");
            }

            if (!FilterColumns.Contains(column))
            {
                FilterColumns.Add(column);
            }
        }

        _groupFilter.Add(AthenaPredicateTranslator.ToSql(condition, _resultMap));
        return this;
    }

    private sealed class ResultReads(ParameterExpression parameter) : ExpressionVisitor
    {
        public List<MemberInfo> Members { get; } = [];

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression == parameter)
            {
                Members.Add(node.Member);
            }

            return base.VisitMember(node);
        }
    }

    /// <summary>Adds subtotals for every prefix of the keys: <c>GROUP BY ROLLUP (...)</c>.</summary>
    public AthenaAggregateBuilder<TSource, TResult> Rollup()
    {
        RequireNoSets();
        _groupingMode = AthenaGroupingMode.Rollup;
        return this;
    }

    /// <summary>Adds subtotals for every combination of the keys: <c>GROUP BY CUBE (...)</c>.</summary>
    public AthenaAggregateBuilder<TSource, TResult> Cube()
    {
        RequireNoSets();
        _groupingMode = AthenaGroupingMode.Cube;
        return this;
    }

    /// <summary>
    /// Groups by the sets of keys that are named, all in one pass: <c>GROUP BY GROUPING SETS ((zone, species), (zone), ())</c>.
    /// Each set lists keys declared with <c>Key</c>; an empty set is the total. A key that a row is not grouped by in a
    /// set is <c>NULL</c> there. Every key has to be in at least one set, and equal sets count once.
    /// </summary>
    /// <example><code>g.Key(...).Key(...).GroupingSets([[s => s.Zone, s => s.Species], [s => s.Zone], []])</code></example>
    /// <exception cref="InvalidOperationException">Subtotals are set with <see cref="Rollup"/> or <see cref="Cube"/>, or the sets are set already.</exception>
    /// <exception cref="ArgumentException">There are no sets.</exception>
    public AthenaAggregateBuilder<TSource, TResult> GroupingSets(Expression<Func<TResult, object?>>[][] sets)
    {
        ArgumentNullException.ThrowIfNull(sets);

        if (sets.Length == 0)
        {
            throw new ArgumentException("There has to be at least one set; an empty set is the total.", nameof(sets));
        }

        if (_groupingMode != AthenaGroupingMode.Default || _sets is not null)
        {
            throw new InvalidOperationException("The subtotals are set already: use `Rollup`, `Cube` or `GroupingSets`, not several.");
        }

        _sets = [.. sets.Select(set => set.Select(key => _resultMap.GetColumn(key)).Distinct().ToArray())];
        return this;
    }

    private void RequireNoSets()
    {
        if (_sets is not null)
        {
            throw new InvalidOperationException("The subtotals are set already: use `Rollup`, `Cube` or `GroupingSets`, not several.");
        }
    }

    /// <summary>
    /// Groups by the elements of an array column: every row is counted once for each of its elements, e.g. the number of
    /// rows per tag. A row whose array is empty or <c>NULL</c> is left out unless <paramref name="keepEmpty"/> is set: then it
    /// forms a group with the key <c>NULL</c>. Only one array can be a key.
    /// </summary>
    /// <exception cref="ArgumentException">The column is not an array of plain values.</exception>
    /// <exception cref="InvalidOperationException">An array is a key already.</exception>
    public AthenaAggregateBuilder<TSource, TResult> KeyOfElements<TValue>(
        Expression<Func<TResult, TValue>> target,
        Expression<Func<TSource, IEnumerable<TValue>?>> array,
        bool keepEmpty = false)
    {
        var column = SourceColumn(array);

        if (AthenaAggregateSchema.ElementType(column) is null)
        {
            throw new ArgumentException($"`{column.Property.Name}` is not an array of plain values.", nameof(array));
        }

        if (_unnest is not null || _sourceMap.Unnest is not null)
        {
            throw new InvalidOperationException(
                _unnest is not null
                    ? "An array is a key already: only one array can be unnested."
                    : $"`{typeof(TSource).Name}` unnests an array already ([AthenaUnnest]): only one array can be unnested.");
        }

        _unnest = new AthenaUnnest(column.Sql, keepEmpty);

        return Add(target, AthenaQueryDefinition.ElementAlias, isKey: true);
    }

    /// <summary>
    /// Reads only the newest row of every <paramref name="key"/>: the current state of a table that stores each change of a
    /// record. The newest row is the one with the biggest <paramref name="orderBy"/>. Every predicate, of the server and of
    /// the client, chooses the rows to pick from; what the picked row has to satisfy is <see cref="WhereLatest"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The rows are picked by <c>LatestBy</c> already.</exception>
    public AthenaAggregateBuilder<TSource, TResult> LatestBy<TKey, TOrder>(
        Expression<Func<TSource, TKey>> key,
        Expression<Func<TSource, TOrder>> orderBy,
        bool descending = true)
    {
        if (_latest)
        {
            throw new InvalidOperationException("The rows are picked by `LatestBy` already.");
        }

        var keyColumn = SourceColumn(key);
        var orderColumn = SourceColumn(orderBy);

        _predicates.Add(query => query.LatestBy(keyColumn, orderColumn, descending));
        _latest = true;
        return this;
    }

    /// <summary>Adds a column to the key of <see cref="LatestBy{TKey, TOrder}"/>: a record with a composite key.</summary>
    public AthenaAggregateBuilder<TSource, TResult> LatestKey<TKey>(Expression<Func<TSource, TKey>> key)
    {
        RequireLatest(nameof(LatestKey));

        var column = SourceColumn(key);

        _predicates.Add(query => query.LatestKey(column));
        return this;
    }

    /// <summary>Adds a column that orders the rows of one key when the ones before it are equal, so that the newest row is certain.</summary>
    public AthenaAggregateBuilder<TSource, TResult> LatestThenBy<TOrder>(Expression<Func<TSource, TOrder>> orderBy, bool descending = true)
    {
        RequireLatest(nameof(LatestThenBy));

        var column = SourceColumn(orderBy);

        _predicates.Add(query => query.LatestThenBy(column, descending));
        return this;
    }

    /// <summary>
    /// Keeps the rows <see cref="LatestBy{TKey, TOrder}"/> picked that satisfy <paramref name="condition"/>, e.g.
    /// <c>r => r.Op != "delete"</c>: a record whose newest row is a deletion is left out altogether.
    /// </summary>
    /// <exception cref="NotSupportedException">A part of the condition has no translation into SQL.</exception>
    public AthenaAggregateBuilder<TSource, TResult> WhereLatest(Expression<Func<TSource, bool>> condition)
    {
        RequireLatest(nameof(WhereLatest));

        var sql = AthenaPredicateTranslator.ToSql(condition, _sourceMap);

        _predicates.Add(query => query.WhereLatest(sql));
        return this;
    }

    private void RequireLatest(string method)
    {
        if (!_latest)
        {
            throw new InvalidOperationException($"`{method}` follows `LatestBy`.");
        }
    }

    /// <summary>
    /// Restricts the source rows with <c>column = value</c>. The client cannot weaken this predicate.
    /// </summary>
    public AthenaAggregateBuilder<TSource, TResult> Where<TValue>(Expression<Func<TSource, TValue>> property, TValue value)
    {
        var column = SourceColumn(property);
        _predicates.Add(query => query.WhereEquals(column, value));
        return this;
    }

    /// <summary>
    /// Restricts the source rows with a predicate of any operators: <c>e => e.Day >= from &amp;&amp; e.Size > 0</c>.
    /// The client cannot weaken this predicate.
    /// </summary>
    /// <exception cref="NotSupportedException">A part of the predicate has no translation into SQL.</exception>
    public AthenaAggregateBuilder<TSource, TResult> Where(Expression<Func<TSource, bool>> predicate)
    {
        _predicates.Add(query => AthenaPredicateTranslator.Apply(query, predicate, _sourceMap));
        return this;
    }

    /// <summary>
    /// Restricts the source rows with <c>column IN (values)</c>. The client cannot weaken this predicate.
    /// </summary>
    public AthenaAggregateBuilder<TSource, TResult> WhereIn<TValue>(
        Expression<Func<TSource, TValue>> property,
        IEnumerable<TValue> values)
    {
        var column = SourceColumn(property);
        var items = values.Cast<object?>().ToArray();
        _predicates.Add(query => query.WhereIn(column, items));
        return this;
    }

    /// <summary><c>row_number()</c> over the groups: 1, 2, 3, ... in the order of the window.</summary>
    public AthenaAggregateBuilder<TSource, TResult> RowNumber<TTarget>(
        Expression<Func<TResult, TTarget>> target,
        Action<AthenaWindowBuilder<TResult>>? window = null)
        => Window(target, "row_number()", AthenaWindowKind.Ranking, window);

    /// <summary><c>rank()</c>: groups that tie share a rank and the next one skips the numbers they took.</summary>
    public AthenaAggregateBuilder<TSource, TResult> Rank<TTarget>(
        Expression<Func<TResult, TTarget>> target,
        Action<AthenaWindowBuilder<TResult>>? window = null)
        => Window(target, "rank()", AthenaWindowKind.Ranking, window);

    /// <summary><c>dense_rank()</c>: like <see cref="Rank{TTarget}"/> without gaps.</summary>
    public AthenaAggregateBuilder<TSource, TResult> DenseRank<TTarget>(
        Expression<Func<TResult, TTarget>> target,
        Action<AthenaWindowBuilder<TResult>>? window = null)
        => Window(target, "dense_rank()", AthenaWindowKind.Ranking, window);

    /// <summary><c>percent_rank()</c>: the rank as a share within [0, 1].</summary>
    public AthenaAggregateBuilder<TSource, TResult> PercentRank<TTarget>(
        Expression<Func<TResult, TTarget>> target,
        Action<AthenaWindowBuilder<TResult>>? window = null)
        => Window(target, "percent_rank()", AthenaWindowKind.Ranking, window);

    /// <summary><c>cume_dist()</c>: the share of the groups that are not after this one.</summary>
    public AthenaAggregateBuilder<TSource, TResult> CumeDist<TTarget>(
        Expression<Func<TResult, TTarget>> target,
        Action<AthenaWindowBuilder<TResult>>? window = null)
        => Window(target, "cume_dist()", AthenaWindowKind.Ranking, window);

    /// <summary><c>ntile(n)</c>: splits the groups into <paramref name="buckets"/> parts of nearly the same size, numbered from 1.</summary>
    public AthenaAggregateBuilder<TSource, TResult> Ntile<TTarget>(
        Expression<Func<TResult, TTarget>> target,
        int buckets,
        Action<AthenaWindowBuilder<TResult>>? window = null)
        => buckets > 0
            ? Window(target, $"ntile({buckets})", AthenaWindowKind.Ranking, window)
            : throw new ArgumentOutOfRangeException(nameof(buckets), "The number of parts has to be positive.");

    /// <summary>
    /// <c>sum(value) OVER (...)</c>: with an order a running total up to the current group, without one the total
    /// of the whole window. <paramref name="value"/> is a key or an aggregate declared before.
    /// </summary>
    public AthenaAggregateBuilder<TSource, TResult> WindowSum<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TResult, TValue>> value,
        Action<AthenaWindowBuilder<TResult>>? window = null)
        => Window(target, $"sum({ItemSql(value)})", AthenaWindowKind.Aggregate, window);

    /// <summary><c>avg(value) OVER (...)</c>: with <see cref="AthenaWindowBuilder{TResult}.Rows"/> a moving average.</summary>
    public AthenaAggregateBuilder<TSource, TResult> WindowAvg<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TResult, TValue>> value,
        Action<AthenaWindowBuilder<TResult>>? window = null)
        => Window(target, $"avg({ItemSql(value)})", AthenaWindowKind.Aggregate, window);

    /// <summary><c>min(value) OVER (...)</c></summary>
    public AthenaAggregateBuilder<TSource, TResult> WindowMin<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TResult, TValue>> value,
        Action<AthenaWindowBuilder<TResult>>? window = null)
        => Window(target, $"min({ItemSql(value)})", AthenaWindowKind.Aggregate, window);

    /// <summary><c>max(value) OVER (...)</c></summary>
    public AthenaAggregateBuilder<TSource, TResult> WindowMax<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TResult, TValue>> value,
        Action<AthenaWindowBuilder<TResult>>? window = null)
        => Window(target, $"max({ItemSql(value)})", AthenaWindowKind.Aggregate, window);

    /// <summary><c>count(value) OVER (...)</c>: the groups with a value.</summary>
    public AthenaAggregateBuilder<TSource, TResult> WindowCount<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TResult, TValue>> value,
        Action<AthenaWindowBuilder<TResult>>? window = null)
        => Window(target, $"count({ItemSql(value)})", AthenaWindowKind.Aggregate, window);

    /// <summary><c>lag(value, offset)</c>: the value of the group <paramref name="offset"/> places before this one in the order of the window; <c>NULL</c> for the first. The window needs an order.</summary>
    public AthenaAggregateBuilder<TSource, TResult> Lag<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TResult, TValue>> value,
        Action<AthenaWindowBuilder<TResult>> window,
        int offset = 1)
        => offset >= 0
            ? Window(target, $"lag({ItemSql(value)}, {offset})", AthenaWindowKind.Offset, window)
            : throw new ArgumentOutOfRangeException(nameof(offset), "The offset must not be negative.");

    /// <summary><c>lead(value, offset)</c>: the value of the group <paramref name="offset"/> places after this one; <c>NULL</c> for the last. The window needs an order.</summary>
    public AthenaAggregateBuilder<TSource, TResult> Lead<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TResult, TValue>> value,
        Action<AthenaWindowBuilder<TResult>> window,
        int offset = 1)
        => offset >= 0
            ? Window(target, $"lead({ItemSql(value)}, {offset})", AthenaWindowKind.Offset, window)
            : throw new ArgumentOutOfRangeException(nameof(offset), "The offset must not be negative.");

    internal AthenaQueryDefinition Apply(AthenaQueryDefinition query)
        => _marksSubtotals && _groupingMode == AthenaGroupingMode.Default && _sets is null
            ? throw new InvalidOperationException("`RolledUp` marks the rows of subtotals: the description needs `Rollup`, `Cube` or `GroupingSets`.")
            : _predicates.Aggregate(query, (current, predicate) => predicate(current)) with
        {
            Having = [.. _having],
            GroupFilter = [.. _groupFilter],
            GroupingMode = _groupingMode,
            GroupingSets = GetSets(),
            // The array the entity unnests stays, the array of a key comes on top of nothing.
            Unnest = _unnest ?? query.Unnest
        };

    // The keys of each set as the select items write them.
    private IReadOnlyList<IReadOnlyList<string>>? GetSets()
    {
        if (_sets is null)
        {
            return null;
        }

        var keys = Items.Where(i => i.IsKey).ToArray();
        var named = _sets.SelectMany(set => set).Distinct().ToArray();

        foreach (var column in named)
        {
            if (keys.All(k => k.Target != column))
            {
                throw new InvalidOperationException($"`{column.Property.Name}` in `GroupingSets` is not a key declared with `Key`.");
            }
        }

        foreach (var key in keys.Where(k => !named.Contains(k.Target)))
        {
            throw new InvalidOperationException($"The key `{key.Target.Property.Name}` is in none of the sets of `GroupingSets`.");
        }

        return _sets
            .Select(set => (IReadOnlyList<string>)set.Select(column => keys.First(k => k.Target == column).Sql).ToArray())
            .DistinctBy(set => string.Join('\0', set.Order(StringComparer.Ordinal)))
            .ToArray();
    }

    private AthenaAggregateBuilder<TSource, TResult> Add(LambdaExpression target, string sql, bool isKey = false, bool isWindow = false)
    {
        Items.Add(new AthenaAggregateItem(_resultMap.GetColumn(target), sql, isKey, isWindow));
        return this;
    }

    private AthenaAggregateBuilder<TSource, TResult> CollectArray(
        LambdaExpression target,
        AthenaColumn value,
        AthenaColumn? orderBy,
        bool descending,
        int? limit,
        bool skipNulls)
    {
        if (limit is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "The limit has to be positive.");
        }

        var order = orderBy is null ? string.Empty : $" ORDER BY {orderBy.Sql} {(descending ? "DESC" : "ASC")}";
        var core = $"array_agg({value.ValueSql}{order})";
        var wrap = limit is null ? "{0}" : $"slice({{0}}, 1, {limit})";

        if (skipNulls)
        {
            core += $" FILTER (WHERE {value.Sql} IS NOT NULL)";
        }

        Items.Add(new AthenaAggregateItem(_resultMap.GetColumn(target), wrap.Replace("{0}", core), IsKey: false)
        {
            Core = core,
            Wrap = wrap,
            IsFiltered = skipNulls
        });

        return this;
    }

    /// <summary>
    /// A property computed from the others: <c>Compute(r => r.Share, r => r.Total / r.Count)</c>. The expression reads the
    /// properties of the result declared before it and may use numbers, arithmetic, comparisons, <c>&amp;&amp;</c>, <c>||</c>,
    /// <c>?:</c>, <c>??</c>, <c>== null</c> and <c>Math</c> (<c>Abs</c>, <c>Round</c>, <c>Floor</c>, <c>Ceiling</c>, <c>Sqrt</c>,
    /// <c>Pow</c>, <c>Max</c>, <c>Min</c>). A division is always a fraction, and <c>NULL</c> when the divisor is zero.
    /// </summary>
    /// <exception cref="NotSupportedException">A part of the expression has no translation into SQL.</exception>
    /// <exception cref="InvalidOperationException">The expression reads a property that was not declared before.</exception>
    public AthenaAggregateBuilder<TSource, TResult> Compute<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TResult, TValue>> expression)
    {
        var (sql, hasWindow) = AthenaAggregateExpressions.Translate(expression, ItemOf);

        return Add(target, sql, isWindow: hasWindow);
    }

    // The item a property of the result was declared as.
    private AthenaAggregateItem ItemOf(MemberInfo member)
    {
        var column = _resultMap.FindByMember(member)
            ?? throw new InvalidOperationException($"`{member.Name}` is not a mapped property of the result.");

        return Items.LastOrDefault(i => i.Target == column)
            ?? throw new InvalidOperationException(
                $"`{member.Name}` is not a key or an aggregate declared before the expression that uses it.");
    }

    private AthenaAggregateBuilder<TSource, TResult> Window(
        LambdaExpression target,
        string function,
        AthenaWindowKind kind,
        Action<AthenaWindowBuilder<TResult>>? configure)
    {
        var window = new AthenaWindowBuilder<TResult>(ItemSql);
        configure?.Invoke(window);

        return Add(target, window.Over(function, kind), isWindow: true);
    }

    // A window reads the groups of the result: its keys and aggregates, declared before it.
    private string ItemSql(LambdaExpression item)
    {
        var column = _resultMap.GetColumn(item);
        var declared = Items.LastOrDefault(i => i.Target == column)
            ?? throw new InvalidOperationException(
                $"`{column.Property.Name}` is not a key or an aggregate declared before the window that uses it.");

        return declared.IsWindow
            ? throw new InvalidOperationException($"`{column.Property.Name}` is a window function: another window cannot read it.")
            : declared.Sql;
    }
}

internal sealed record AthenaAggregateItem(AthenaColumn Target, string Sql, bool IsKey, bool IsWindow = false)
{
    /// <summary>The aggregate has a <c>FILTER (WHERE ...)</c> clause.</summary>
    public bool IsFiltered { get; init; }

    /// <summary>The aggregate call itself when <see cref="Sql"/> wraps it, e.g. in <c>slice</c>.</summary>
    public string? Core { get; init; }

    /// <summary>How <see cref="Sql"/> wraps <see cref="Core"/>; <c>{0}</c> stands for the call.</summary>
    public string? Wrap { get; init; }
}

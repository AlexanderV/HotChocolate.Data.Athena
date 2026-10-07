using System.Linq.Expressions;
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
    private AthenaGroupingMode _groupingMode;

    internal List<AthenaAggregateItem> Items { get; } = [];

    /// <summary>Groups by a column of the source.</summary>
    public AthenaAggregateBuilder<TSource, TResult> Key<TValue>(
        Expression<Func<TResult, TValue>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, _sourceMap.GetColumn(source).ValueSql, isKey: true);

    /// <summary><c>count(*)</c></summary>
    public AthenaAggregateBuilder<TSource, TResult> Count<TTarget>(Expression<Func<TResult, TTarget>> target)
        => Add(target, "count(*)");

    /// <summary><c>count(DISTINCT column)</c></summary>
    public AthenaAggregateBuilder<TSource, TResult> CountDistinct<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"count(DISTINCT {_sourceMap.GetColumn(source).Sql})");

    public AthenaAggregateBuilder<TSource, TResult> Sum<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"sum({_sourceMap.GetColumn(source).Sql})");

    public AthenaAggregateBuilder<TSource, TResult> Avg<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"avg({_sourceMap.GetColumn(source).Sql})");

    public AthenaAggregateBuilder<TSource, TResult> Min<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"min({_sourceMap.GetColumn(source).ValueSql})");

    public AthenaAggregateBuilder<TSource, TResult> Max<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"max({_sourceMap.GetColumn(source).ValueSql})");

    /// <summary><c>approx_distinct(column)</c>: much cheaper than an exact distinct count on big tables.</summary>
    public AthenaAggregateBuilder<TSource, TResult> ApproxDistinct<TTarget, TValue>(
        Expression<Func<TResult, TTarget>> target,
        Expression<Func<TSource, TValue>> source)
        => Add(target, $"approx_distinct({_sourceMap.GetColumn(source).Sql})");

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

        return Add(target, AthenaAggregateSchema.PercentileSql(_sourceMap.GetColumn(source), percentile));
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

    /// <summary>Adds subtotals for every prefix of the keys: <c>GROUP BY ROLLUP (...)</c>.</summary>
    public AthenaAggregateBuilder<TSource, TResult> Rollup()
    {
        _groupingMode = AthenaGroupingMode.Rollup;
        return this;
    }

    /// <summary>Adds subtotals for every combination of the keys: <c>GROUP BY CUBE (...)</c>.</summary>
    public AthenaAggregateBuilder<TSource, TResult> Cube()
    {
        _groupingMode = AthenaGroupingMode.Cube;
        return this;
    }

    /// <summary>
    /// Restricts the source rows with <c>column = value</c>. The client cannot weaken this predicate.
    /// </summary>
    public AthenaAggregateBuilder<TSource, TResult> Where<TValue>(Expression<Func<TSource, TValue>> property, TValue value)
    {
        var column = _sourceMap.GetColumn(property);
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
        var column = _sourceMap.GetColumn(property);
        var items = values.Cast<object?>().ToArray();
        _predicates.Add(query => query.WhereIn(column, items));
        return this;
    }

    internal AthenaQueryDefinition Apply(AthenaQueryDefinition query)
        => _predicates.Aggregate(query, (current, predicate) => predicate(current)) with
        {
            Having = [.. _having],
            GroupingMode = _groupingMode
        };

    private AthenaAggregateBuilder<TSource, TResult> Add(LambdaExpression target, string sql, bool isKey = false)
    {
        Items.Add(new AthenaAggregateItem(_resultMap.GetColumn(target), sql, isKey));
        return this;
    }
}

internal sealed record AthenaAggregateItem(AthenaColumn Target, string Sql, bool IsKey);

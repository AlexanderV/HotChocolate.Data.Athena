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
        => _predicates.Aggregate(query, (current, predicate) => predicate(current)) with
        {
            Having = [.. _having],
            GroupingMode = _groupingMode
        };

    private AthenaAggregateBuilder<TSource, TResult> Add(LambdaExpression target, string sql, bool isKey = false, bool isWindow = false)
    {
        Items.Add(new AthenaAggregateItem(_resultMap.GetColumn(target), sql, isKey, isWindow));
        return this;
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

internal sealed record AthenaAggregateItem(AthenaColumn Target, string Sql, bool IsKey, bool IsWindow = false);

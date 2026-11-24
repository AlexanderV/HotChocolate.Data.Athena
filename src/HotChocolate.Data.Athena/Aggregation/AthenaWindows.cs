using System.Linq.Expressions;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The window of a window function over the groups of an aggregation: what the groups are ranked within
/// (<see cref="PartitionBy{TValue}"/>), in which order (<see cref="OrderBy{TValue}"/>) and, for a sum or an
/// average, over how many neighbours (<see cref="Rows"/>). Keys and aggregates of the result are named by
/// the properties they were declared with.
/// </summary>
public sealed class AthenaWindowBuilder<TResult>
{
    private readonly Func<LambdaExpression, string> _resolve;
    private readonly List<string> _partition = [];
    private readonly List<string> _order = [];
    private (int Preceding, int Following)? _frame;

    internal AthenaWindowBuilder(Func<LambdaExpression, string> resolve) => _resolve = resolve;

    /// <summary>Restarts the window for every value of the key or aggregate, e.g. a rank within each zone.</summary>
    public AthenaWindowBuilder<TResult> PartitionBy<TValue>(Expression<Func<TResult, TValue>> item)
    {
        _partition.Add(_resolve(item));
        return this;
    }

    /// <summary>Orders the groups of the window ascending. Groups without a value go where the engine puts them unless <paramref name="nulls"/> says.</summary>
    public AthenaWindowBuilder<TResult> OrderBy<TValue>(Expression<Func<TResult, TValue>> item, AthenaNullOrder? nulls = null)
        => Order(item, descending: false, nulls);

    /// <summary>Orders the groups of the window descending.</summary>
    public AthenaWindowBuilder<TResult> OrderByDescending<TValue>(Expression<Func<TResult, TValue>> item, AthenaNullOrder? nulls = null)
        => Order(item, descending: true, nulls);

    /// <summary>
    /// A moving window for a sum, an average, a minimum, a maximum or a count: the group, <paramref name="preceding"/>
    /// groups before it and <paramref name="following"/> after it. Without it an ordered window runs from the first
    /// group to the current one.
    /// </summary>
    public AthenaWindowBuilder<TResult> Rows(int preceding, int following = 0)
    {
        if (preceding < 0 || following < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(preceding), "The number of groups must not be negative.");
        }

        _frame = (preceding, following);
        return this;
    }

    private AthenaWindowBuilder<TResult> Order<TValue>(Expression<Func<TResult, TValue>> item, bool descending, AthenaNullOrder? nulls)
    {
        var nullOrder = nulls switch
        {
            AthenaNullOrder.First => " NULLS FIRST",
            AthenaNullOrder.Last => " NULLS LAST",
            _ => string.Empty
        };

        _order.Add($"{_resolve(item)} {(descending ? "DESC" : "ASC")}{nullOrder}");
        return this;
    }

    /// <summary>The <c>OVER</c> clause of a function that has no frame, or the frame of one that has.</summary>
    internal string Over(string function, AthenaWindowKind kind)
    {
        if (kind == AthenaWindowKind.Offset && _order.Count == 0)
        {
            throw new InvalidOperationException($"`{function}` needs an order: add `OrderBy` to its window.");
        }

        if (_frame is not null && kind != AthenaWindowKind.Aggregate)
        {
            throw new InvalidOperationException($"`{function}` has no frame: `Rows` is for a sum, an average, a minimum, a maximum and a count.");
        }

        if (_frame is not null && _order.Count == 0)
        {
            throw new InvalidOperationException($"`Rows` of `{function}` needs an order: add `OrderBy` to its window.");
        }

        var parts = new List<string>();

        if (_partition.Count > 0)
        {
            parts.Add($"PARTITION BY {string.Join(", ", _partition)}");
        }

        if (_order.Count > 0)
        {
            parts.Add($"ORDER BY {string.Join(", ", _order)}");
        }

        if (kind == AthenaWindowKind.Aggregate && _order.Count > 0)
        {
            // An ordered window runs up to the current row; the engine would take every row that ties with it.
            var (preceding, following) = _frame ?? (-1, 0);

            parts.Add(
                $"ROWS BETWEEN {(preceding < 0 ? "UNBOUNDED" : preceding.ToString())} PRECEDING AND "
                + $"{(following == 0 ? "CURRENT ROW" : $"{following} FOLLOWING")}");
        }

        return $"{function} OVER ({string.Join(" ", parts)})";
    }
}

internal enum AthenaWindowKind
{
    /// <summary><c>rank()</c>, <c>row_number()</c>: numbers the groups.</summary>
    Ranking,

    /// <summary><c>lag</c>, <c>lead</c>: reads a neighbour, needs an order, has no frame.</summary>
    Offset,

    /// <summary><c>sum</c>, <c>avg</c>, ...: has a frame.</summary>
    Aggregate
}

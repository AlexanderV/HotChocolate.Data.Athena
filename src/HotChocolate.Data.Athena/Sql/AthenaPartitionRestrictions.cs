using System.Collections;
using HotChocolate.Data.Filters;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// What a condition narrows for every row it lets through, which the partition check and the estimate of the scan are
/// made of: the columns it restricts, those of them it restricts to single values and to how many, and the ends of the
/// ranges. Conditions joined with <c>and</c> add up (<see cref="And"/>); of the branches of an <c>or</c> only what every
/// one of them says holds for every row (<see cref="AnyOf"/>, COST-19).
/// </summary>
internal sealed class AthenaPartitionRestrictions
{
    // The values an equality narrows a column to, to count the values of the branches of an `or` together.
    private readonly Dictionary<string, HashSet<object?>> _values = new(StringComparer.OrdinalIgnoreCase);

    public AthenaPartitionRestrictions()
        : this(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, AthenaRangeBounds>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase))
    {
    }

    /// <summary>Writes into the collections of the caller: the ones of <see cref="PrestoSqlContext"/>.</summary>
    public AthenaPartitionRestrictions(
        HashSet<string> columns,
        HashSet<string> equalities,
        Dictionary<string, AthenaRangeBounds> bounds,
        Dictionary<string, int> valueCounts)
    {
        Columns = columns;
        Equalities = equalities;
        Bounds = bounds;
        ValueCounts = valueCounts;
    }

    /// <summary>The columns that are narrowed for every row.</summary>
    public HashSet<string> Columns { get; }

    /// <summary>The columns among <see cref="Columns"/> that are narrowed to single values: <c>=</c> or <c>IN</c>.</summary>
    public HashSet<string> Equalities { get; }

    /// <summary>The ends of the ranges the columns are narrowed to.</summary>
    public Dictionary<string, AthenaRangeBounds> Bounds { get; }

    /// <summary>At most how many values the columns of <see cref="Equalities"/> are narrowed to.</summary>
    public Dictionary<string, int> ValueCounts { get; }

    /// <summary>Narrows <paramref name="column"/> to the values of the condition: one for <c>eq</c>, the distinct ones of an <c>in</c>.</summary>
    public void AddEquality(string column, IFilterOperationInfo operation)
        => AddEquality(
            column,
            operation.Field.Id == DefaultFilterOperations.In && operation.Value is IFilterValue { Value: IEnumerable list }
                ? list.Cast<object?>()
                : [(operation.Value as IFilterValue)?.Value]);

    /// <summary>
    /// Narrows <paramref name="column"/> to <paramref name="values"/>. Two equalities of one column leave at most
    /// the values of the shorter one.
    /// </summary>
    public void AddEquality(string column, IEnumerable<object?> values)
    {
        var distinct = new HashSet<object?>(values);

        Equalities.Add(column);

        if (!_values.TryGetValue(column, out var existing) || distinct.Count < existing.Count)
        {
            _values[column] = distinct;
        }

        ValueCounts[column] = ValueCounts.TryGetValue(column, out var count) ? Math.Min(count, distinct.Count) : distinct.Count;
    }

    /// <summary>A bound that is known by itself, not through a condition.</summary>
    public void AddBound(string column, object value, bool lower)
        => Bounds[column] = (Bounds.GetValueOrDefault(column) ?? new AthenaRangeBounds(null, null)).Narrow(value, lower);

    /// <summary>Several conditions on one column narrow each other: the tightest bound stays.</summary>
    public void AddBound(string column, IFilterOperationInfo operation)
    {
        bool lower;

        switch (operation.Field.Id)
        {
            case DefaultFilterOperations.GreaterThan or DefaultFilterOperations.GreaterThanOrEquals:
                lower = true;
                break;
            case DefaultFilterOperations.LowerThan or DefaultFilterOperations.LowerThanOrEquals:
                lower = false;
                break;
            default:
                return;
        }

        Bounds[column] = (Bounds.GetValueOrDefault(column) ?? new AthenaRangeBounds(null, null))
            .Narrow((operation.Value as IFilterValue)?.Value, lower);
    }

    /// <summary>Adds what another condition narrows too: both hold for every row.</summary>
    public void And(AthenaPartitionRestrictions other)
    {
        Columns.UnionWith(other.Columns);

        foreach (var column in other.Equalities)
        {
            if (other._values.TryGetValue(column, out var values))
            {
                AddEquality(column, values);
            }
            else
            {
                Equalities.Add(column);
            }
        }

        foreach (var (column, bounds) in other.Bounds)
        {
            Bounds[column] = (Bounds.GetValueOrDefault(column) ?? new AthenaRangeBounds(null, null))
                .Narrow(bounds.Lower, lower: true)
                .Narrow(bounds.Upper, lower: false);
        }
    }

    /// <summary>
    /// What is narrowed for every row when one of the <paramref name="branches"/> holds: a column that every branch
    /// restricts, to the values of all the branches together if each of them restricts it to single values, else to the
    /// range from the lowest lower bound to the highest upper bound (an end that a branch leaves open stays open).
    /// A branch that restricts a column in no way leaves it out, and so does an empty one.
    /// </summary>
    public static AthenaPartitionRestrictions AnyOf(IReadOnlyList<AthenaPartitionRestrictions> branches)
    {
        var merged = new AthenaPartitionRestrictions();

        if (branches.Count == 0)
        {
            return merged;
        }

        foreach (var column in branches[0].Columns.Where(c => branches.All(b => b.Columns.Contains(c))))
        {
            merged.Columns.Add(column);

            if (branches.All(b => b.Equalities.Contains(column) && b._values.ContainsKey(column)))
            {
                merged.AddEquality(column, branches.SelectMany(b => b._values[column]));
                continue;
            }

            var extents = branches.Select(b => b.Extent(column)).ToArray();
            var lower = Outermost(extents.Select(e => e.Lower), lowest: true);
            var upper = Outermost(extents.Select(e => e.Upper), lowest: false);

            if (lower is not null || upper is not null)
            {
                merged.Bounds[column] = new AthenaRangeBounds(lower, upper);
            }
        }

        return merged;
    }

    // From where to where the condition leaves a column: the values of an equality, else its bounds.
    private (object? Lower, object? Upper) Extent(string column)
    {
        if (Equalities.Contains(column) && _values.TryGetValue(column, out var values))
        {
            return (Outermost(values, lowest: true), Outermost(values, lowest: false));
        }

        return Bounds.TryGetValue(column, out var bounds) ? (bounds.Lower, bounds.Upper) : (null, null);
    }

    // The lowest or the highest of values of one type; null when a value is missing or they cannot be put in order.
    private static object? Outermost(IEnumerable<object?> items, bool lowest)
    {
        object? best = null;

        foreach (var item in items)
        {
            if (item is not IComparable comparable)
            {
                return null;
            }

            if (best is null)
            {
                best = item;
                continue;
            }

            if (best.GetType() != item.GetType())
            {
                return null;
            }

            var order = comparable.CompareTo(best);

            if (lowest ? order < 0 : order > 0)
            {
                best = item;
            }
        }

        return best;
    }
}

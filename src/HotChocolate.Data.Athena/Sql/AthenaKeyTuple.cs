using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// The values of a composite key, compared by value: the key of a relation that is made of several columns
/// (SRC-12), and the key of the batch the rows of its parents are loaded by.
/// </summary>
internal sealed class AthenaKeyTuple(IReadOnlyList<object?> values) : IEquatable<AthenaKeyTuple>
{
    public IReadOnlyList<object?> Values { get; } = values;

    /// <summary>A part of the key is missing: no related row has a value that is equal to it.</summary>
    public bool HasNull => Values.Any(v => v is null);

    public bool Equals(AthenaKeyTuple? other)
        => other is not null && Values.Count == other.Values.Count && Values.Zip(other.Values).All(pair => Equals(pair.First, pair.Second));

    public override bool Equals(object? obj) => Equals(obj as AthenaKeyTuple);

    public override int GetHashCode()
    {
        var hash = new HashCode();

        foreach (var value in Values)
        {
            hash.Add(value);
        }

        return hash.ToHashCode();
    }

    /// <summary>
    /// <c>(a, b) IN ((1, 'x'), (2, 'y'))</c>, with a condition of their own for the partitions: the engine prunes by a column
    /// that is named alone. A column that is stored in another form (<see cref="AthenaColumn.Encoding"/>) has its own form of
    /// the condition too. The condition lets the rows through that the exact comparison of the caller then takes apart.
    /// </summary>
    public static string InSql(IReadOnlyList<AthenaColumn> columns, IReadOnlyCollection<object?> tuples)
    {
        var rows = tuples.Cast<AthenaKeyTuple>().Where(t => !t.HasNull).Distinct().ToArray();

        if (rows.Length == 0)
        {
            return "false";
        }

        var plain = columns.Select((c, i) => (Column: c, Index: i)).Where(x => x.Column.Encoding is null).ToArray();
        var parts = new List<string>();

        if (plain.Length >= 2)
        {
            var list = rows.Select(row => $"({string.Join(", ", plain.Select(x => PrestoSqlFormatter.FormatValue(row.Values[x.Index])))})");

            parts.Add($"({string.Join(", ", plain.Select(x => x.Column.Sql))}) IN ({string.Join(", ", list)})");
        }

        for (var i = 0; i < columns.Count; i++)
        {
            // A column of the tuple that the list does not cover, or whose narrowing the engine can use.
            if (columns[i].Encoding is not null || columns[i].IsPartition || plain.Length < 2)
            {
                var column = columns[i];

                parts.Add(column.InSql([.. rows.Select(row => row.Values[i]).Distinct()]));
            }
        }

        return string.Join(" AND ", parts);
    }
}

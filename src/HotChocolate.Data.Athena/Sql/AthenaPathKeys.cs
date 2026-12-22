using System.Runtime.CompilerServices;
using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// The values of the sort keys that are fields of a row (MIX-08), read from the select items that hold them: the cursor of a page
/// holds the values of the keys the rows were ordered by, and a field of a row is no property of the entity. The values stay with
/// the entity that was made of the row, until it is collected.
/// </summary>
internal static class AthenaPathKeys
{
    private static readonly ConditionalWeakTable<object, Dictionary<string, object?>> s_values = new();

    /// <summary>
    /// Reads the keys of <paramref name="order"/> that are fields of a row from the select items of the rows of <paramref name="result"/>
    /// and keeps them with the entities, which were made of those rows in their order.
    /// </summary>
    public static void Attach<T>(IReadOnlyList<T> items, AthenaResultSet result, IReadOnlyList<AthenaSortItem> order)
        where T : class
    {
        var keys = order.Where(item => item.Path is not null).DistinctBy(item => item.Column.Name).ToArray();

        if (keys.Length == 0 || items.Count != result.Rows.Count)
        {
            return;
        }

        var indexes = keys
            .Select(key => result.Columns.ToList().FindIndex(name => string.Equals(name, key.Column.Name, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        for (var row = 0; row < items.Count; row++)
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);

            for (var i = 0; i < keys.Length; i++)
            {
                if (indexes[i] >= 0)
                {
                    values[keys[i].Column.Name] = result.Rows[row][indexes[i]] is { } raw ? AthenaRowMapper.ConvertValue(raw, keys[i].Column) : null;
                }
            }

            s_values.AddOrUpdate(items[row], values);
        }
    }

    /// <summary>The value of the key <paramref name="name"/> that <see cref="Attach"/> read for <paramref name="row"/>, if it did.</summary>
    public static bool TryGet(object row, string name, out object? value)
    {
        if (s_values.TryGetValue(row, out var values) && values.TryGetValue(name, out value))
        {
            return true;
        }

        value = null;
        return false;
    }
}

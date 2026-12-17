using System.Collections;
using System.Globalization;
using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena;

/// <summary>
/// A row of a table that has no class of its own (HC-10): the values are read by the name of the column, as in a dictionary.
/// The classes of such rows are made at run time from the definition of the table (<see cref="AthenaTableDefinition"/>), one property
/// per column, so everything that works for a class of an entity works for them: queries, filters, masks, rights, the schema.
/// A row has the columns that were read: the ones the user may not read are not there, and the ones a query leaves out are not
/// there either.
/// </summary>
/// <remarks>
/// A row has no properties of its own but those of the columns, so that a column can have any name; what it can do, it does with
/// methods and the indexer. As a dictionary it is read-only.
/// </remarks>
public abstract class AthenaRow : IReadOnlyDictionary<string, object?>
{
    private string[]? _read;

    protected AthenaRow()
    {
    }

    /// <summary>The value of the column; <c>null</c> for <c>NULL</c>.</summary>
    /// <exception cref="KeyNotFoundException">The row has no such column: it is not in the table, or it was not read.</exception>
    [GraphQLIgnore]
    public object? this[string column]
        => TryGetValue(column, out var value)
            ? value
            : throw new KeyNotFoundException($"The row of `{GetTable().Name}` has no column `{column}`: it is not in the table or it was not read.");

    /// <summary>The table the row is read from.</summary>
    [GraphQLIgnore]
    public AthenaTable GetTable()
        => AthenaRowTypes.TableOf(GetType());

    /// <summary>The names of the columns the row has, in the order of the table.</summary>
    [GraphQLIgnore]
    public IReadOnlyList<string> GetColumns()
    {
        var map = AthenaEntityMap.For(GetType());

        return _read is null
            ? map.Columns.Select(c => c.Name).ToArray()
            : map.Columns.Where(c => _read.Contains(c.Name, StringComparer.OrdinalIgnoreCase)).Select(c => c.Name).ToArray();
    }

    /// <summary>The row has the column (names are not case sensitive).</summary>
    [GraphQLIgnore]
    public bool Contains(string column)
        => Find(column) is not null;

    /// <summary>Takes the value of the column when the row has it.</summary>
    [GraphQLIgnore]
    public bool TryGetValue(string column, out object? value)
    {
        if (Find(column) is { } found)
        {
            value = found.Property.GetValue(this);

            return true;
        }

        value = null;

        return false;
    }

    /// <summary>
    /// The value of the column as <typeparamref name="T"/>: the value itself when it is one, otherwise converted (<c>int</c> to <c>long</c>,
    /// anything to <c>string</c>); the default of <typeparamref name="T"/> for <c>NULL</c>.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The row has no such column.</exception>
    /// <exception cref="InvalidCastException">The value cannot be taken as <typeparamref name="T"/>.</exception>
    [GraphQLIgnore]
    public T? Get<T>(string column)
    {
        var value = this[column];

        if (value is null)
        {
            return default;
        }

        if (value is T typed)
        {
            return typed;
        }

        if (typeof(T) == typeof(string))
        {
            return (T)(object)Convert.ToString(value, CultureInfo.InvariantCulture)!;
        }

        try
        {
            return (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
        {
            throw new InvalidCastException($"The column `{column}` holds a {value.GetType().Name}, which cannot be taken as a {typeof(T).Name}.", ex);
        }
    }

    /// <summary>The columns and their values, as a dictionary to keep.</summary>
    [GraphQLIgnore]
    public IReadOnlyDictionary<string, object?> ToDictionary()
        => GetColumns().ToDictionary(name => name, name => this[name], StringComparer.OrdinalIgnoreCase);

    // The names the result had: the query decides which of the columns the row has.
    internal void MarkRead(string[] columns) => _read = columns;

    private AthenaColumn? Find(string column)
    {
        ArgumentNullException.ThrowIfNull(column);

        return AthenaEntityMap.For(GetType()).FindByColumn(column) is { } found
            && (_read is null || _read.Contains(found.Name, StringComparer.OrdinalIgnoreCase))
            ? found
            : null;
    }

    IEnumerable<string> IReadOnlyDictionary<string, object?>.Keys => GetColumns();

    IEnumerable<object?> IReadOnlyDictionary<string, object?>.Values => GetColumns().Select(name => this[name]);

    int IReadOnlyCollection<KeyValuePair<string, object?>>.Count => GetColumns().Count;

    bool IReadOnlyDictionary<string, object?>.ContainsKey(string key) => Contains(key);

    IEnumerator<KeyValuePair<string, object?>> IEnumerable<KeyValuePair<string, object?>>.GetEnumerator()
        => GetColumns().Select(name => new KeyValuePair<string, object?>(name, this[name])).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<KeyValuePair<string, object?>>)this).GetEnumerator();
}

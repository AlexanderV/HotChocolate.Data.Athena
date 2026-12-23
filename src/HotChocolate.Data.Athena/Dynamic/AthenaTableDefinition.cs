using Amazon.Athena.Model;

namespace HotChocolate.Data.Athena;

/// <summary>A column of a table as the catalog describes it (HC-10).</summary>
/// <param name="Name">The name of the column.</param>
/// <param name="Type">The type of the column.</param>
/// <param name="IsPartition">The column is a partition key: a query has to restrict it, see <see cref="AthenaPartitionAttribute"/>.</param>
/// <param name="Comment">The comment of the column in the catalog.</param>
public sealed record AthenaColumnDefinition(string Name, AthenaDataType Type, bool IsPartition = false, string? Comment = null);

/// <summary>
/// A table as the catalog describes it: its columns and their types. The class of a row (<see cref="AthenaRow"/>) is made from it, and the
/// classes of the entities that <c>AthenaEntityGenerator</c> writes (HC-10, HC-12).
/// </summary>
public sealed class AthenaTableDefinition
{
    /// <param name="table">The table.</param>
    /// <param name="columns">The columns, partition keys included.</param>
    /// <param name="comment">The comment of the table in the catalog.</param>
    /// <param name="key">The column that identifies a row, for cursor pagination and the field by key; without it the column <c>id</c> is the key, when there is one.</param>
    /// <param name="unsupported">The columns the library left out, because it does not read their type.</param>
    public AthenaTableDefinition(
        AthenaTable table,
        IEnumerable<AthenaColumnDefinition> columns,
        string? comment = null,
        string? key = null,
        IEnumerable<string>? unsupported = null)
    {
        ArgumentNullException.ThrowIfNull(columns);

        var list = columns.ToArray();

        if (list.Length == 0)
        {
            throw new ArgumentException($"The table `{table.Name}` has no column.", nameof(columns));
        }

        if (list.Any(c => string.IsNullOrWhiteSpace(c.Name)))
        {
            throw new ArgumentException("A column has a name.", nameof(columns));
        }

        if (list.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            throw new ArgumentException($"The column `{twice.Key}` is there twice.", nameof(columns));
        }

        if (key is not null && !list.Any(c => string.Equals(c.Name, key, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"The key `{key}` is not a column of `{table.Name}`.", nameof(key));
        }

        Table = table;
        Columns = list;
        Comment = comment;
        Key = key is null ? null : list.First(c => string.Equals(c.Name, key, StringComparison.OrdinalIgnoreCase)).Name;
        Unsupported = unsupported?.ToArray() ?? [];
    }

    public AthenaTable Table { get; }

    public IReadOnlyList<AthenaColumnDefinition> Columns { get; }

    public string? Comment { get; }

    /// <summary>The column that identifies a row, when the definition names one.</summary>
    public string? Key { get; }

    /// <summary>The columns the catalog has and the library left out: their type is none of those it reads (<c>interval year to month</c>, for one).</summary>
    public IReadOnlyList<string> Unsupported { get; }

    /// <summary>The same table with another key.</summary>
    public AthenaTableDefinition WithKey(string key) => new(Table, Columns, Comment, key, Unsupported);

    /// <summary>The columns and their types, which tell a table that changed from one that did not.</summary>
    internal string Signature
        => string.Join(
            "|",
            new[] { Table.ToText(), Key ?? "" }.Concat(Columns.Select(c => $"{c.Name}:{c.Type}:{(c.IsPartition ? "p" : "")}")));

    /// <summary>
    /// Makes the definition of what <c>GetTableMetadata</c> returned. A column whose type the library does not read is not in it:
    /// <see cref="Unsupported"/> names it.
    /// </summary>
    internal static AthenaTableDefinition FromMetadata(AthenaTable table, TableMetadata metadata)
    {
        var columns = new List<AthenaColumnDefinition>();
        var unsupported = new List<string>();

        void Add(Column column, bool partition)
        {
            if (AthenaDataType.TryParse(column.Type, out var type) && columns.All(c => !string.Equals(c.Name, column.Name, StringComparison.OrdinalIgnoreCase)))
            {
                columns.Add(new AthenaColumnDefinition(column.Name, type!, partition, column.Comment));
            }
            else
            {
                unsupported.Add(column.Name);
            }
        }

        foreach (var column in metadata.Columns ?? [])
        {
            Add(column, partition: false);
        }

        foreach (var column in metadata.PartitionKeys ?? [])
        {
            Add(column, partition: true);
        }

        var comment = metadata.Parameters is { } parameters && parameters.TryGetValue("comment", out var text) ? text : null;

        return new AthenaTableDefinition(table, columns, comment, key: null, unsupported);
    }
}

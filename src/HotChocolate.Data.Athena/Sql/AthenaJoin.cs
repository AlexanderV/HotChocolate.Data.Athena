using System.Reflection;
using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// A to-one relation that is read together with its parent: the statement of the parent <c>LEFT JOIN</c>s a derived table
/// of the related table, whose columns have names of their own (<c>athena_j1_name</c>), and the mapper hands the related
/// entity to the parent from these columns. The related table is not read by a query of its own (SRC-09).
/// </summary>
/// <param name="Property">The property of the parent that declares the relation.</param>
/// <param name="ChildType">The related entity.</param>
/// <param name="Clause">The <c>LEFT JOIN (…) AS … ON …</c> that goes after the table of the parent.</param>
/// <param name="Columns">The columns the join brings along, with the names they have in the result.</param>
/// <param name="Table">The related table, as SQL.</param>
internal sealed record AthenaJoin(
    PropertyInfo Property,
    Type ChildType,
    string Clause,
    IReadOnlyList<AthenaJoinColumn> Columns,
    string Table)
{
    /// <summary>The column of the key: a related row is there when it is not <c>NULL</c>.</summary>
    public required AthenaJoinColumn Key { get; init; }

    /// <summary>The select items that bring the columns into the result.</summary>
    public IEnumerable<string> Items => Columns.Select(c => c.Alias);
}

/// <summary>A column of the related table in the result of a join.</summary>
/// <param name="Column">The column of the related entity.</param>
/// <param name="Alias">Its name in the result, quoted.</param>
internal sealed record AthenaJoinColumn(AthenaColumn Column, string Alias)
{
    /// <summary>The name without quotes, which the result set has.</summary>
    public string Name => Alias.Trim('"');
}

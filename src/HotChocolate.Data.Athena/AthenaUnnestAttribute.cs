namespace HotChocolate.Data.Athena;

/// <summary>
/// Marks the property of an entity that holds an element of an array column: the rows of the entity are the rows of
/// the table, each repeated once for every element of the array (<c>CROSS JOIN UNNEST</c>), and the property is the
/// element (SRC-10). One property per entity: two arrays in one query multiply the rows by the product of their lengths.
/// </summary>
/// <example>
/// <code>
/// public class OrderTag
/// {
///     public string Id { get; set; } = "";
///
///     [AthenaUnnest("tags")]
///     public string? Tag { get; set; }
/// }
///
/// context.AthenaQuery&lt;OrderTag&gt;("orders");   // SELECT "id", "athena_e" AS "tag" FROM "orders" CROSS JOIN UNNEST ("tags") ...
/// </code>
/// </example>
/// <remarks>
/// The property filters and sorts like any other, a condition on it is a condition on the element. A row whose array is
/// empty or <c>NULL</c> has no element, so the row is left out; with <see cref="KeepEmpty"/> it stays, with the element
/// <c>NULL</c>. The server decides who may see the element with the permissions and masks of the property. The position of
/// the element in its array is a property of its own, <see cref="AthenaOrdinalityAttribute"/> (SRC-23).
/// </remarks>
/// <param name="column">The name of the array column in the table.</param>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaUnnestAttribute(string column) : Attribute
{
    /// <summary>The name of the array column in the table, not a property of the entity.</summary>
    public string Column { get; } = column;

    /// <summary>Keeps the rows whose array is empty or <c>NULL</c>, with the element <c>NULL</c> (<c>LEFT JOIN UNNEST … ON TRUE</c>).</summary>
    public bool KeepEmpty { get; set; }
}

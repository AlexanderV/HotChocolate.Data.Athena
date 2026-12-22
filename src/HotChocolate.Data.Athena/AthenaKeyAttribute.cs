namespace HotChocolate.Data.Athena;

/// <summary>
/// Marks a property that identifies a row of the entity: a unique column. Cursor pagination orders by it
/// to keep the pages apart, and rows of a relation are counted by it when the client sends no <c>order</c>.
/// Without the attribute the key is the property <c>Id</c>.
/// </summary>
/// <remarks>
/// Several properties with the attribute are one composite key: the columns together are unique, and the pages
/// follow them in the order of <see cref="Order"/>, then of the declaration. A key that is not unique makes pages
/// overlap or skip rows; the library cannot check it.
/// </remarks>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaKeyAttribute : Attribute
{
    /// <summary>The place of the column in a composite key; columns with the same number keep the order of the declaration.</summary>
    public int Order { get; set; }
}

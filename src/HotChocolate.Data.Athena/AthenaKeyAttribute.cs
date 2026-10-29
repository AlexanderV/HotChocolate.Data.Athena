namespace HotChocolate.Data.Athena;

/// <summary>
/// Marks the property that identifies a row of the entity: a unique column. Cursor pagination orders by it
/// to keep the pages apart, and rows of a relation are counted by it when the client sends no <c>order</c>.
/// Without the attribute the key is the property <c>Id</c>.
/// </summary>
/// <remarks>
/// One property per entity. A key that is not unique makes pages overlap or skip rows; the library cannot check it.
/// </remarks>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaKeyAttribute : Attribute;

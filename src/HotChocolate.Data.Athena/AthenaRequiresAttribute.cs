namespace HotChocolate.Data.Athena;

/// <summary>
/// Declares the properties of the entity a field with its own resolver reads, so that only their columns
/// are selected: <c>[AthenaRequires(nameof(Id), nameof(Zone))]</c>. Without the attribute such a field makes
/// the query select all columns. <c>[AthenaRequires]</c> without names says the field reads no column.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property)]
public sealed class AthenaRequiresAttribute(params string[] properties) : Attribute
{
    public IReadOnlyList<string> Properties { get; } = properties;
}

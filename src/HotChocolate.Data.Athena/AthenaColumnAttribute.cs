namespace HotChocolate.Data.Athena;

/// <summary>
/// Overrides the Athena column a property is mapped to.
/// By default the column is the lower cased property name.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaColumnAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

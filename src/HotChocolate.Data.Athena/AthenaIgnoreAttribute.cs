namespace HotChocolate.Data.Athena;

/// <summary>
/// Excludes a property from the mapping, it is neither selected nor filled.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaIgnoreAttribute : Attribute;

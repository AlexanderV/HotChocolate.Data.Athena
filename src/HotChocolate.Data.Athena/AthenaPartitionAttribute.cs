namespace HotChocolate.Data.Athena;

/// <summary>
/// Marks a property as a partition column. Queries have to restrict at least one
/// partition column unless <see cref="AthenaOptions.RequirePartitionFilter"/> is turned off.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaPartitionAttribute : Attribute;

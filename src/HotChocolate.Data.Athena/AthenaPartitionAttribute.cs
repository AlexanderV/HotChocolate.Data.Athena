namespace HotChocolate.Data.Athena;

/// <summary>
/// Marks a property as a partition column. Queries have to restrict at least one
/// partition column unless <see cref="AthenaOptions.RequirePartitionFilter"/> is turned off.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaPartitionAttribute : Attribute
{
    /// <summary>
    /// Every query has to restrict this column, whatever other partition columns it restricts.
    /// </summary>
    public bool Required { get; set; }

    /// <summary>
    /// Every query has to restrict this column with <c>eq</c> or <c>in</c>: a range is not enough.
    /// A partition with a projection of the type <c>injected</c> needs that, Athena fails the query otherwise.
    /// Implies <see cref="Required"/>.
    /// </summary>
    public bool Equality { get; set; }
}

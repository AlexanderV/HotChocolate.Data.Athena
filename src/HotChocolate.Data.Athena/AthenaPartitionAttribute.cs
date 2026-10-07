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

    /// <summary>
    /// A range counts as a filter by this column only when it has both ends: a lower bound
    /// (<c>gt</c> / <c>gte</c>) and an upper one (<c>lt</c> / <c>lte</c>). <c>startsWith</c> does not count then.
    /// </summary>
    public bool BoundedRange { get; set; }

    /// <summary>
    /// The widest range that counts as a filter by this column: days for dates and for text that holds dates,
    /// the difference of the bounds for numbers. Implies <see cref="BoundedRange"/>. Zero means no limit.
    /// </summary>
    public double MaxRange { get; set; }
}

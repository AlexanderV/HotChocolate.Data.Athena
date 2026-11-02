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

    /// <summary>
    /// The bytes a query scans for one value of this column: a query that narrows the column to some values is
    /// expected to scan that many times this much, and holds it of the scan budget of the request before it starts
    /// (<see cref="AthenaOptions.ScanEstimate"/>). For a range a value is a day of a date or a unit of a number;
    /// an hour, a month or a year with that <see cref="Transform"/>. Zero means no estimate.
    /// </summary>
    public long ScanEstimatePerValue { get; set; }

    /// <summary>
    /// The column is text that holds a date in this format, e.g. <c>yyyy/MM/dd</c> or <c>yyyyMMdd</c>, while the
    /// property is a <see cref="DateOnly"/> or a <see cref="DateTime"/>. Filters compare the text itself, so that
    /// partitions are still pruned. The format may consist of <c>yyyy</c>, <c>MM</c>, <c>dd</c>, <c>HH</c>,
    /// <c>mm</c>, <c>ss</c> and separators.
    /// </summary>
    public string? Format { get; set; }

    /// <summary>
    /// The column with the year of a date that is split into three partition columns. Set together with
    /// <see cref="Month"/> and <see cref="Day"/> on a <see cref="DateOnly"/> property: the property is one
    /// date, filters by it compare the three columns.
    /// </summary>
    public string? Year { get; set; }

    /// <inheritdoc cref="Year"/>
    public string? Month { get; set; }

    /// <inheritdoc cref="Year"/>
    public string? Day { get; set; }

    /// <summary>
    /// The columns of <see cref="Year"/>, <see cref="Month"/> and <see cref="Day"/> are text padded with zeros
    /// (<c>'2024'</c>, <c>'01'</c>, <c>'05'</c>), not numbers.
    /// </summary>
    public bool TextParts { get; set; }

    /// <summary>
    /// How an Iceberg table derives its partition from this column (hidden partitioning). The attribute goes
    /// on the source column, the one queries filter by. It decides which filters narrow the scan.
    /// </summary>
    public AthenaPartitionTransform Transform { get; set; }
}

/// <summary>
/// The partition transform of an Iceberg table: <c>PARTITIONED BY (day(ts), bucket(16, id))</c>.
/// </summary>
public enum AthenaPartitionTransform
{
    /// <summary>The partition is the value of the column itself.</summary>
    Identity,

    /// <summary><c>year(column)</c>: equalities and ranges narrow the scan.</summary>
    Year,

    /// <summary><c>month(column)</c>: equalities and ranges narrow the scan.</summary>
    Month,

    /// <summary><c>day(column)</c>: equalities and ranges narrow the scan.</summary>
    Day,

    /// <summary><c>hour(column)</c>: equalities and ranges narrow the scan.</summary>
    Hour,

    /// <summary><c>truncate(length, column)</c>: equalities, ranges and prefixes narrow the scan.</summary>
    Truncate,

    /// <summary>
    /// <c>bucket(count, column)</c>: the values are spread over the buckets by a hash, so only <c>eq</c> and
    /// <c>in</c> narrow the scan. A range reads every bucket and does not count as a partition filter.
    /// </summary>
    Bucket
}

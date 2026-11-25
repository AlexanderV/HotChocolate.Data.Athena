using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The bytes a query is expected to scan, from what the developer said about its table and the partitions of it:
/// Athena tells the number only once the query is running. The scan budget of the request is reserved by it
/// before the query starts, so that queries that run side by side do not each count on the same remainder.
/// </summary>
internal static class AthenaScanEstimate
{
    /// <summary>
    /// The fewest bytes one of the partition columns the query narrows lets it scan: the bytes of one value
    /// times the values the filter leaves. Without such a column it is <see cref="AthenaOptions.ScanEstimate"/>,
    /// <c>null</c> when nothing is known.
    /// </summary>
    public static long? For(AthenaQueryDefinition query, AthenaOptions options)
    {
        long? fewest = null;

        foreach (var (column, scan) in query.PartitionScans)
        {
            var perValue = options.PartitionScanEstimates.TryGetValue(column, out var configured) ? configured : scan.BytesPerValue;

            if (perValue is not > 0 || !query.RestrictedColumns.Contains(column))
            {
                continue;
            }

            long? values = query.EqualityColumns.Contains(column)
                ? query.EqualityValueCounts.GetValueOrDefault(column, 1)
                : query.RangeBounds.GetValueOrDefault(column)?.Partitions(scan.Transform);

            if (values is not { } count)
            {
                continue;
            }

            var bytes = count > long.MaxValue / perValue.Value ? long.MaxValue : count * perValue.Value;

            fewest = fewest is { } known && known <= bytes ? known : bytes;
        }

        var estimate = fewest ?? (options.ScanEstimate is > 0 ? options.ScanEstimate : null);

        // A subquery reads another table: its bytes come on top.
        if (query.SubqueryScanBytes <= 0)
        {
            return estimate;
        }

        var own = estimate ?? 0;

        return own > long.MaxValue - query.SubqueryScanBytes ? long.MaxValue : own + query.SubqueryScanBytes;
    }
}

/// <summary>
/// What a partition column tells about the bytes a query scans: the bytes of one of its values
/// (<see cref="AthenaPartitionAttribute.ScanEstimatePerValue"/>) and how the partition is derived from the column.
/// </summary>
public sealed record AthenaPartitionScan(long? BytesPerValue, AthenaPartitionTransform Transform);

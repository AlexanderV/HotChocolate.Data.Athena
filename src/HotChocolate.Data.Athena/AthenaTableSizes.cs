using System.Globalization;
using HotChocolate.Data.Athena.Sql;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Reads the size of a table (HC-04): from the properties the catalog keeps (<c>totalSize</c> or <c>sizeKey</c> for the bytes,
/// <c>numRows</c> or <c>recordCount</c> for the rows), which are there when a crawler or <c>ANALYZE</c> wrote them, and, for an
/// Iceberg table, from the sum over the hidden table <c>"table$files"</c>. The first reads the definition of the table and scans
/// nothing; the second is a query over metadata like <see cref="IAthenaPartitions.ListAsync"/>: the budget and the audit apply.
/// </summary>
internal sealed class AthenaTableSizes(IAthenaQueryRunner runner, IOptions<AthenaOptions> options) : IAthenaTableSizes
{
    private static readonly string[] s_byteKeys = ["totalSize", "sizeKey"];
    private static readonly string[] s_rowKeys = ["numRows", "recordCount"];

    private readonly AthenaOptions _options = options.Value;

    public async Task<AthenaTableSize> GetAsync(AthenaTable table, CancellationToken cancellationToken = default)
    {
        var tables = runner as IAthenaPartitionRunner
            ?? throw new NotSupportedException($"{runner.GetType().Name} cannot read tables: it does not implement {nameof(IAthenaPartitionRunner)}.");

        var metadata = await tables.GetPartitionTableAsync(table, null, cancellationToken);

        if (metadata.IsIceberg)
        {
            return await FilesAsync(table, cancellationToken);
        }

        var bytes = Read(metadata.Parameters, s_byteKeys);
        var rows = Read(metadata.Parameters, s_rowKeys);

        return new AthenaTableSize(table, bytes, rows, bytes is null && rows is null ? null : "catalog");
    }

    // The files of the current snapshot: what the table occupies now, not what its history holds.
    private async Task<AthenaTableSize> FilesAsync(AthenaTable table, CancellationToken cancellationToken)
    {
        var query = new AthenaQueryDefinition
        {
            Table = new AthenaTable($"{table.Name}$files", table.Database, table.Catalog).ToSql(),
            Columns = ["sum(\"file_size_in_bytes\")", "sum(\"record_count\")"]
        };

        var result = await new AthenaPrestoExecutable<AthenaPartitions.AthenaPartitionRow>(runner, _options, query, null)
            .Take(1)
            .ToResultSetAsync(cancellationToken);

        // A table without files is empty: the sums are NULL then.
        var row = result.Rows.FirstOrDefault();

        return new AthenaTableSize(table, Number(row, 0) ?? 0, Number(row, 1) ?? 0, "iceberg");
    }

    private static long? Read(IReadOnlyDictionary<string, string> parameters, string[] keys)
    {
        foreach (var key in keys)
        {
            if (parameters.TryGetValue(key, out var text) && Number(text) is { } value)
            {
                return value;
            }
        }

        return null;
    }

    private static long? Number(IReadOnlyList<string?>? row, int index)
        => row is not null && index < row.Count ? Number(row[index]) : null;

    private static long? Number(string? text)
        => string.IsNullOrWhiteSpace(text)
            ? null
            : long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole) && whole >= 0
                ? whole
                : decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction) && fraction >= 0 && fraction < long.MaxValue
                    ? (long)fraction
                    : null;
}

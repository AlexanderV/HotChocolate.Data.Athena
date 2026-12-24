using HotChocolate.Data.Athena.Sql;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// How Athena makes up the values of a partition column when the table uses partition projection
/// (<c>projection.&lt;column&gt;.*</c> properties): the values are computed, not read from the catalog.
/// </summary>
/// <param name="Type"><c>enum</c>, <c>integer</c>, <c>date</c> or <c>injected</c>.</param>
/// <param name="Range">The range of an <c>integer</c> or <c>date</c> column, like <c>1,100</c> or <c>2020-01-01,NOW</c>.</param>
/// <param name="Values">The values of an <c>enum</c> column.</param>
/// <param name="Format">The format of a <c>date</c>.</param>
/// <param name="Interval">The step between the values of a range.</param>
/// <param name="IntervalUnit">The unit of the step of a <c>date</c>: <c>DAYS</c>, <c>HOURS</c>, ...</param>
/// <param name="Digits">The number of digits an <c>integer</c> is padded to.</param>
public sealed record AthenaPartitionProjection(
    string Type,
    string? Range,
    IReadOnlyList<string>? Values,
    string? Format,
    string? Interval,
    string? IntervalUnit,
    int? Digits);

/// <summary>A partition column of a table.</summary>
/// <param name="Name">The name of the column.</param>
/// <param name="Type">The Athena type of the column.</param>
/// <param name="Projection">How its values are projected; <c>null</c> when the table does not use projection.</param>
public sealed record AthenaPartitionColumn(string Name, string? Type, AthenaPartitionProjection? Projection);

/// <summary>What the catalog says about the partitions of a table.</summary>
/// <param name="Columns">The partition columns, in the order of the table.</param>
/// <param name="IsIceberg">The table is an Iceberg table, whose partitions are hidden (<c>day(ts)</c>, <c>bucket(...)</c>).</param>
/// <param name="ProjectionEnabled">The table uses partition projection (<c>projection.enabled</c>).</param>
/// <param name="LocationTemplate"><c>storage.location.template</c> of a projected table.</param>
public sealed record AthenaPartitionTable(
    IReadOnlyList<AthenaPartitionColumn> Columns,
    bool IsIceberg,
    bool ProjectionEnabled,
    string? LocationTemplate)
{
    /// <summary>The properties of the table in the catalog (Glue <c>Parameters</c>): <c>totalSize</c>, <c>numRows</c>, ….</summary>
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();
}

/// <summary>The value of a partition column in a partition.</summary>
public sealed record AthenaPartitionValue(string Column, string? Value);

/// <summary>A partition that exists: the values of its columns.</summary>
public sealed record AthenaPartition(IReadOnlyList<AthenaPartitionValue> Values);

/// <summary>
/// The partitions of a table as data, for the people who run the gateway and for the clients the host lets read them:
/// which columns the table is partitioned by, how the values of a projected table are made up, and which partitions
/// exist. A client that knows them can choose a valid value for a required partition filter. The host decides who may
/// ask: the values show how data is split (tenants, regions, days), so a field is authorized like any other.
/// </summary>
public interface IAthenaPartitions
{
    /// <summary>
    /// Reads the partition columns and the projection of <paramref name="table"/> from the catalog
    /// (<c>GetTableMetadata</c>, which scans nothing).
    /// </summary>
    Task<AthenaPartitionTable> GetTableAsync(AthenaTable table, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the partitions that exist, the newest (by the order of the columns) first, from the hidden table
    /// <c>"table$partitions"</c>. It is a query like any other: the budget, the audit and the principal apply, and it
    /// reads metadata, not data. A table that uses partition projection lists only the partitions registered in the
    /// catalog, not the ones its projection makes up.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="maxResults">
    /// The partitions to read, at least 1; <see cref="AthenaOptions.DefaultLimit"/> when <c>null</c>, no more than
    /// <see cref="AthenaOptions.MaxLimit"/>.
    /// </param>
    /// <exception cref="GraphQLException"><see cref="AthenaErrorCodes.PartitionsUnsupported"/>: an Iceberg table.</exception>
    Task<IReadOnlyList<AthenaPartition>> ListAsync(AthenaTable table, int? maxResults = null, CancellationToken cancellationToken = default);
}

/// <summary>What a runner needs to answer <see cref="IAthenaPartitions"/>; <see cref="AthenaQueryRunner"/> implements it.</summary>
public interface IAthenaPartitionRunner
{
    /// <summary>Reads the partition columns and the projection of a table; <paramref name="principal"/> picks the client.</summary>
    Task<AthenaPartitionTable> GetPartitionTableAsync(AthenaTable table, string? principal, CancellationToken cancellationToken = default);
}

internal sealed class AthenaPartitions(IAthenaQueryRunner runner, IOptions<AthenaOptions> options, AthenaRequestScope? scope = null)
    : IAthenaPartitions
{
    private readonly AthenaOptions _options = options.Value;

    public Task<AthenaPartitionTable> GetTableAsync(AthenaTable table, CancellationToken cancellationToken = default)
        => Tables.GetPartitionTableAsync(table, scope?.Principal, cancellationToken);

    public async Task<IReadOnlyList<AthenaPartition>> ListAsync(AthenaTable table, int? maxResults = null, CancellationToken cancellationToken = default)
    {
        if (maxResults is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxResults), "A list has at least one partition.");
        }

        var metadata = await GetTableAsync(table, cancellationToken);

        if (metadata.IsIceberg)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The partitions of an Iceberg table are not listed: they are hidden, and the table has no partition columns to read.")
                .SetCode(AthenaErrorCodes.PartitionsUnsupported)
                .Build());
        }

        if (metadata.Columns.Count == 0)
        {
            return [];
        }

        var columns = metadata.Columns.Select(c => PrestoSqlFormatter.QuoteIdentifier(c.Name)).ToArray();
        var query = new AthenaQueryDefinition
        {
            Table = new AthenaTable($"{table.Name}$partitions", table.Database, table.Catalog).ToSql(),
            Columns = columns,
            OrderByExpressions = [.. columns.Select(c => $"{c} DESC")]
        };
        var take = Math.Min(maxResults ?? _options.DefaultLimit, _options.MaxLimit);
        var result = await new AthenaPrestoExecutable<AthenaPartitionRow>(runner, _options, query, scope)
            .Take(take)
            .ToResultSetAsync(cancellationToken);

        return [.. result.Rows.Select(row => new AthenaPartition(
            [.. metadata.Columns.Select((column, i) => new AthenaPartitionValue(column.Name, i < row.Count ? row[i] : null))]))];
    }

    private IAthenaPartitionRunner Tables
        => runner as IAthenaPartitionRunner
            ?? throw new NotSupportedException($"{runner.GetType().Name} cannot read tables: it does not implement {nameof(IAthenaPartitionRunner)}.");

    // The rows are read as Athena sends them: the entity only names the type of the executable.
    internal sealed class AthenaPartitionRow;
}

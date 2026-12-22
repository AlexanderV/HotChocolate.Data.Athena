using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

// MIX-06: the pages of one cursor are read from one snapshot of an Iceberg table.
public sealed partial class AthenaPrestoExecutable<T>
{
    /// <summary>
    /// Whether the cursors of this query hold the snapshot their pages are read from: the setting is on and the query reads a table
    /// at the version it is now. A query with a moment of its own (<c>asOf</c>, <c>asOfVersion</c>) keeps it, and the rows of a
    /// query of the server (SRC-11) are not a table.
    /// </summary>
    /// <exception cref="InvalidOperationException">The setting is on and there is no key that signs the cursors.</exception>
    internal bool PinsSnapshot()
    {
        if (!_options.SnapshotCursors || _query.IsDerived || (_query.TimeTravel is not null && !_query.IsRequestMoment))
        {
            return false;
        }

        // The snapshot is an id in the cursor: one that is not signed would let the client read any version of the table.
        return _options.CursorKeys is not null
            ? true
            : throw new InvalidOperationException(
                $"Snapshot cursors need {nameof(AthenaOptions)}.{nameof(AthenaOptions.CursorSigningKey)}: the snapshot is in the cursor, and a cursor that is not signed lets the client choose it.");
    }

    /// <summary>The same query reading the snapshot <paramref name="snapshot"/> of its table.</summary>
    internal AthenaPrestoExecutable<T> AtSnapshot(long snapshot) => With(AtSnapshot(_query, snapshot));

    private static AthenaQueryDefinition AtSnapshot(AthenaQueryDefinition query, long snapshot)
        => query with
        {
            TimeTravel = $"FOR VERSION AS OF {snapshot.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            IsRequestMoment = false
        };

    /// <summary>
    /// Whether the query is read at the current snapshot of its table so that its result can be cached (MIX-07): the setting is on
    /// and the query reads one Iceberg table as it is now. A table of metadata (<c>$history</c>), a query of the server, a query with
    /// a moment of its own and one that reads other tables too (a join, a filter by related rows) are not.
    /// </summary>
    private bool PinsForCache(AthenaQueryDefinition query)
        => _options.SnapshotCache
            && !query.IsDerived
            && !query.Table.Contains('$')
            // The tables of the joins are among the related ones.
            && query.RelatedTables.Count == 0
            && (query.TimeTravel is null || query.IsRequestMoment);

    /// <summary>The query at the current snapshot of its table when its result may be cached by it, else as it is (MIX-07).</summary>
    internal async Task<AthenaQueryDefinition> PinForCacheAsync(AthenaQueryDefinition query, CancellationToken cancellationToken)
        => PinsForCache(query) && await ReadCurrentSnapshotAsync(query.Table, cancellationToken) is { } snapshot
            ? AtSnapshot(query, snapshot)
            : query;

    /// <summary>This executable at the current snapshot of its table when its result may be cached by it, else this one (MIX-07).</summary>
    internal async Task<AthenaPrestoExecutable<T>> PinnedForCacheAsync(CancellationToken cancellationToken)
        => PinsForCache(_query) && await ReadCurrentSnapshotAsync(_query.Table, cancellationToken) is { } snapshot
            ? AtSnapshot(snapshot)
            : this;

    /// <summary>
    /// The id of the snapshot that is the current one of the table: the last entry of <c>"table$history"</c>. <c>null</c> when
    /// the table has none yet (nothing was written to it), or when nothing is read (a dry run).
    /// </summary>
    internal Task<long?> ReadCurrentSnapshotAsync(CancellationToken cancellationToken) => ReadCurrentSnapshotAsync(_query.Table, cancellationToken);

    private async Task<long?> ReadCurrentSnapshotAsync(string table, CancellationToken cancellationToken)
    {
        if (!table.EndsWith('"'))
        {
            throw new InvalidOperationException($"The history of the table {table} cannot be named: the table is not written as a quoted name.");
        }

        // `"db"."orders"` is `"db"."orders$history"`.
        var history = new AthenaPrestoExecutable<AthenaIcebergHistory>(
            _runner,
            _options,
            AthenaQueryDefinition.FromSource($"{table[..^1]}$history\"", AthenaEntityMap.For<AthenaIcebergHistory>()),
            _scope,
            _origin);

        var current = await history
            .OrderBy(entry => entry.MadeCurrentAt, descending: true)
            .Take(1)
            .ToListAsync(cancellationToken);

        return current.Count == 0 ? null : current[0].SnapshotId;
    }
}

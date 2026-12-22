using HotChocolate.Data.Athena.Sql;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena;

// MIX-04: a page of the groups of an aggregation.
public sealed partial class AthenaPrestoExecutable<T>
{
    /// <summary>
    /// Reads the groups of one page, one more than the page holds to tell whether another follows: the query is ordered by the
    /// items the cursors are made of, the groups after the cursor are the ones its condition leaves. The number of all the groups
    /// is a count of the query without that condition.
    /// </summary>
    internal Task<Connection<AthenaAggregateRow>> ReadGroupPageAsync(
        AthenaGroupPage page,
        bool includeItems,
        bool includeTotalCount,
        CancellationToken cancellationToken)
        => RecordingRefusals(() => ReadGroupsAsync(page, includeItems, includeTotalCount, cancellationToken));

    private async Task<Connection<AthenaAggregateRow>> ReadGroupsAsync(
        AthenaGroupPage page,
        bool includeItems,
        bool includeTotalCount,
        CancellationToken cancellationToken)
    {
        EnsurePartitionFilter();

        var size = PageSize(page.First, "first");

        // The pages of one cursor are read from one version of the table (MIX-06): the first page says which, the others obey the cursor.
        IReadOnlyList<string> following = _query.GroupFilter;
        long? snapshot = null;
        var pinned = PinsSnapshot();

        if (page.After is not null)
        {
            object?[] values;

            if (pinned)
            {
                (values, var id) = AthenaCursor.DecodePinned(page.After, page.Types, page.Signing, page.Binding);
                snapshot = id;
            }
            else
            {
                values = AthenaCursor.Decode(page.After, page.Types, page.Signing, page.Binding);
            }

            following = [AthenaCursor.CreatePredicate(page.Keys, values, backward: false)];
        }
        else if (pinned)
        {
            snapshot = await ReadCurrentSnapshotAsync(cancellationToken);
        }

        var source = snapshot is { } version ? AtSnapshot(version) : await PinnedForCacheAsync(cancellationToken);

        var rowsTask = includeItems
            ? source.RunAsync(source.BoundOffset(source._query with { GroupFilter = following, Take = size + 1, Skip = null }), count: false, cancellationToken)
            : Task.FromResult(new AthenaResultSet([], []));
        var countTask = includeTotalCount
            ? source.With(source._query with { GroupFilter = [], OrderByExpressions = [], Take = null, Skip = null }).ReadCountAsync(cancellationToken)
            : Task.FromResult((Count: 0, Capped: false));

        await Task.WhenAll(rowsTask, countTask);

        var rows = AthenaAggregateRow.From(rowsTask.Result, _options.NonFiniteNumberHandling);
        var hasMore = rows.Length > size;

        var edges = rows
            .Take(size)
            .Select(row =>
            {
                IEnumerable<object?> held = page.Aliases.Select((alias, i) => row.GetValue(alias.Trim('"'), page.Types[i]));

                return new Edge<AthenaAggregateRow>(
                    row,
                    AthenaCursor.Encode([.. snapshot is { } id ? held.Append(id) : held], page.Signing, page.Binding));
            })
            .ToArray();
        var pageInfo = new ConnectionPageInfo(hasMore, page.After is not null, edges.FirstOrDefault()?.Cursor, edges.LastOrDefault()?.Cursor);

        return AthenaTotalCounts.Mark(new Connection<AthenaAggregateRow>(edges, pageInfo, countTask.Result.Count), countTask.Result.Capped);
    }
}

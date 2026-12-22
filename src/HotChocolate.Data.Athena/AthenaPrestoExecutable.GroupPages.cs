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
        var after = _query.GroupFilter.Count > 0;

        var rowsTask = includeItems
            ? RunAsync(BoundOffset(_query with { Take = size + 1, Skip = null }), count: false, cancellationToken)
            : Task.FromResult(new AthenaResultSet([], []));
        var countTask = includeTotalCount
            ? With(_query with { GroupFilter = [], OrderByExpressions = [], Take = null, Skip = null }).ReadCountAsync(cancellationToken)
            : Task.FromResult((Count: 0, Capped: false));

        await Task.WhenAll(rowsTask, countTask);

        var rows = AthenaAggregateRow.From(rowsTask.Result, _options.NonFiniteNumberHandling);
        var hasMore = rows.Length > size;

        var edges = rows
            .Take(size)
            .Select(row => new Edge<AthenaAggregateRow>(
                row,
                AthenaCursor.Encode(page.Aliases.Select((alias, i) => row.GetValue(alias.Trim('"'), page.Types[i])).ToArray(), page.Signing, page.Binding)))
            .ToArray();
        var pageInfo = new ConnectionPageInfo(hasMore, after, edges.FirstOrDefault()?.Cursor, edges.LastOrDefault()?.Cursor);

        return AthenaTotalCounts.Mark(new Connection<AthenaAggregateRow>(edges, pageInfo, countTask.Result.Count), countTask.Result.Capped);
    }
}

using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What a connection of a related entity asks for (HC-06): the arguments of its field and what its selection set needs.
/// </summary>
/// <param name="MaxPageSize">The most rows a page may have, <c>null</c> for no limit besides <see cref="AthenaOptions.MaxLimit"/>.</param>
internal sealed record AthenaGroupPageRequest(
    int? First,
    string? After,
    int? Last,
    string? Before,
    bool IncludeItems,
    bool IncludeTotalCount,
    int? MaxPageSize);

// HC-06: a page for every parent of a batch.
public sealed partial class AthenaPrestoExecutable<T>
{
    /// <summary>
    /// Reads the arguments of the connection field being resolved: <c>first</c> / <c>after</c> or <c>last</c> / <c>before</c>
    /// and which of <c>edges</c>, <c>nodes</c>, <c>pageInfo</c> and <c>totalCount</c> the client selects.
    /// </summary>
    internal AthenaGroupPageRequest ReadGroupPageRequest(IResolverContext context, int? maxPageSize)
    {
        var (first, after, last, before, includeItems, includeTotalCount) = ReadPagingArguments(context);

        return new AthenaGroupPageRequest(first, after, last, before, includeItems, includeTotalCount, maxPageSize);
    }

    /// <summary>
    /// Reads a keyset page for every group of the rows with one query: the rows of each group are numbered in the order
    /// of the page (<c>row_number() OVER (PARTITION BY group ORDER BY …)</c>) and only the first page-size-plus-one of them
    /// are kept. The <c>totalCount</c> of the groups, when it is asked for, is one more query: <c>count(*) … GROUP BY group</c>.
    /// </summary>
    /// <param name="request">The arguments of the connection field, the same for every group.</param>
    /// <param name="forGroups">
    /// Narrows the query to the given groups of the batch. The cursors are bound to the query without it, so a cursor stays valid
    /// when the batch that serves it is another one.
    /// </param>
    /// <param name="groupKeys">The columns whose values tell which group a row belongs to.</param>
    /// <param name="groupOf">The group of a row as the groups are looked up, <c>null</c> for a row of no group.</param>
    /// <param name="groups">The groups of the batch: every one of them gets a connection, an empty one when it has no rows.</param>
    /// <param name="maxRows">
    /// The most rows the query of the batch may return: more would be a page cut off. A batch that has more is read in parts of
    /// as many groups as cannot (HC-18).
    /// </param>
    /// <exception cref="GraphQLException">The arguments are wrong.</exception>
    internal Task<Dictionary<object, Connection<T>>> ReadGroupedConnectionsAsync(
        AthenaGroupPageRequest request,
        Func<AthenaPrestoExecutable<T>, IReadOnlyCollection<object>, AthenaPrestoExecutable<T>> forGroups,
        IReadOnlyList<AthenaColumn> groupKeys,
        Func<T, object?> groupOf,
        IReadOnlyCollection<object> groups,
        int maxRows,
        CancellationToken cancellationToken)
        => RecordingRefusals(() => ReadGroupedPagesAsync(request, forGroups, groupKeys, groupOf, groups, maxRows, cancellationToken));

    private async Task<Dictionary<object, Connection<T>>> ReadGroupedPagesAsync(
        AthenaGroupPageRequest request,
        Func<AthenaPrestoExecutable<T>, IReadOnlyCollection<object>, AthenaPrestoExecutable<T>> forGroups,
        IReadOnlyList<AthenaColumn> groupKeys,
        Func<T, object?> groupOf,
        IReadOnlyCollection<object> groups,
        int maxRows,
        CancellationToken cancellationToken)
    {
        if (_query.IsAggregate)
        {
            throw new NotSupportedException("Cursor pagination is not supported for aggregated queries.");
        }

        if (_query.IsDistinct)
        {
            throw InvalidDistinct("A connection of related rows cannot be `distinct`: the rows of each parent are numbered and counted as they are.");
        }

        var backward = request.Last is not null || request.Before is not null;

        if (backward && (request.First is not null || request.After is not null))
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("Use either `first` / `after` or `last` / `before`.")
                .SetCode(AthenaErrorCodes.InvalidCursor)
                .Build());
        }

        var size = PageSize(Take(backward ? request.Last : request.First)._query.Take, backward ? "last" : "first");

        if (request.MaxPageSize is { } most)
        {
            size = Math.Min(size, most);
        }

        var cursor = backward ? request.Before : request.After;
        var (orderBy, pageOrder, signingKey, binding) = GetCursorOrder(EntityKeys(), backward);

        // The pages of every parent are read from the same rows: the keys of the batch are the only thing that differs.
        var batch = forGroups(this, groups);

        var rowsTask = request.IncludeItems
            ? ReadGroupRowsInPartsAsync(forGroups, groups, groupKeys, orderBy, pageOrder, size, cursor, backward, signingKey, binding, maxRows, cancellationToken)
            : Task.FromResult(new List<T>());
        var countsTask = request.IncludeTotalCount
            ? batch.ReadGroupCountsAsync(groupKeys, groupOf, cancellationToken)
            : Task.FromResult(new Dictionary<object, (int Count, bool Capped)>());

        await Task.WhenAll(rowsTask, countsTask);

        var byGroup = new Dictionary<object, List<T>>();

        foreach (var row in rowsTask.Result)
        {
            if (groupOf(row) is not { } group)
            {
                continue;
            }

            if (!byGroup.TryGetValue(group, out var rows))
            {
                byGroup.Add(group, rows = []);
            }

            rows.Add(row);
        }

        var connections = new Dictionary<object, Connection<T>>();

        foreach (var group in groups)
        {
            var items = byGroup.GetValueOrDefault(group) ?? [];
            var hasMore = items.Count > size;

            if (hasMore)
            {
                items.RemoveAt(size);
            }

            if (backward)
            {
                items.Reverse();
            }

            var edges = items
                .Select(item => new Edge<T>(item, AthenaCursor.Encode(item, orderBy, signingKey, binding)))
                .ToArray();
            var pageInfo = new ConnectionPageInfo(
                hasNextPage: backward ? cursor is not null : hasMore,
                hasPreviousPage: backward ? hasMore : cursor is not null,
                edges.FirstOrDefault()?.Cursor,
                edges.LastOrDefault()?.Cursor);
            var total = countsTask.Result.GetValueOrDefault(group);

            connections.Add(group, AthenaTotalCounts.Mark(new Connection<T>(edges, pageInfo, total.Count), total.Capped));
        }

        return connections;
    }

    // The batch in one statement; when its rows do not fit in the limit, in parts of as many groups as cannot overflow it (HC-18):
    // a group has at most `size + 1` rows. The groups are the keys of the batch, so a part is a smaller batch, not a smaller page.
    private async Task<List<T>> ReadGroupRowsInPartsAsync(
        Func<AthenaPrestoExecutable<T>, IReadOnlyCollection<object>, AthenaPrestoExecutable<T>> forGroups,
        IReadOnlyCollection<object> groups,
        IReadOnlyList<AthenaColumn> groupKeys,
        IReadOnlyList<AthenaSortItem> orderBy,
        IReadOnlyList<AthenaSortItem> pageOrder,
        int size,
        string? cursor,
        bool backward,
        AthenaCursorKeys? signingKey,
        string binding,
        int maxRows,
        CancellationToken cancellationToken)
    {
        // A page and the row that proves a next page are no cut-off result, whatever the limit is.
        var part = Math.Max(1, maxRows / (size + 1));

        if (groups.Count <= part)
        {
            return await forGroups(this, groups).ReadGroupRowsAsync(
                groupKeys, orderBy, pageOrder, size, cursor, backward, signingKey, binding, Math.Max(maxRows, size + 1), cancellationToken);
        }

        try
        {
            return await forGroups(this, groups).ReadGroupRowsAsync(
                groupKeys, orderBy, pageOrder, size, cursor, backward, signingKey, binding, maxRows, cancellationToken);
        }
        catch (GraphQLException error) when (error.Errors.Any(e => e.Code == AthenaErrorCodes.ResultTruncated))
        {
            var rows = new List<T>();

            foreach (var chunk in groups.Chunk(part))
            {
                rows.AddRange(await forGroups(this, chunk).ReadGroupRowsAsync(
                    groupKeys, orderBy, pageOrder, size, cursor, backward, signingKey, binding, Math.Max(maxRows, size + 1), cancellationToken));
            }

            return rows;
        }
    }

    // The first page-size-plus-one rows of every group after the cursor, in the order of the page.
    private async Task<List<T>> ReadGroupRowsAsync(
        IReadOnlyList<AthenaColumn> groupKeys,
        IReadOnlyList<AthenaSortItem> orderBy,
        IReadOnlyList<AthenaSortItem> pageOrder,
        int size,
        string? cursor,
        bool backward,
        AthenaCursorKeys? signingKey,
        string binding,
        int maxRows,
        CancellationToken cancellationToken)
    {
        var page = _query with
        {
            // The cursor is built from the sort columns, they have to be read.
            Columns = [.. _query.Columns.Union(orderBy.Select(o => o.Column.SelectSql))],
            OrderBy = pageOrder,
            ForcedOrderBy = [],
            DefaultOrderBy = [],
            Skip = null,
            // One row beyond the limit proves that the batch would have been cut off.
            Take = maxRows + 1,
            // The order only matters among the rows of one parent: a batch that is too long may be split by them.
            IsGroupedByInList = true,
            GroupLimit = new AthenaGroupLimit(groupKeys, null, size + 1, pageOrder)
        };

        if (cursor is not null)
        {
            page = page.AddPredicate(
                AthenaCursor.CreatePredicate(orderBy, AthenaCursor.Decode(cursor, orderBy, signingKey, binding), backward));
        }

        var rows = await ExecuteAsync(page, cancellationToken);

        if (rows.Count > maxRows)
        {
            throw Truncated(maxRows);
        }

        return rows;
    }

    // How many rows every group has, with the cap of `MaxTotalCount`; a group that is not in the result has none.
    private async Task<Dictionary<object, (int Count, bool Capped)>> ReadGroupCountsAsync(
        IReadOnlyList<AthenaColumn> groupKeys,
        Func<T, object?> groupOf,
        CancellationToken cancellationToken)
    {
        EnsurePartitionFilter();

        var counts = _query with
        {
            Columns = [.. groupKeys.Select(key => key.SelectSql), $"count(*) AS {PrestoSqlFormatter.QuoteIdentifier(AthenaQueryDefinition.TotalAlias)}"],
            GroupBy = [.. groupKeys.Select(key => key.Sql)],
            IsAggregate = true,
            // The joined rows of a to-one relation neither add nor remove a row: counting does without them.
            Joins = [],
            OrderBy = [],
            ForcedOrderBy = [],
            DefaultOrderBy = [],
            Skip = null,
            Take = null,
            GroupLimit = null,
            CountCap = null,
            CountInSelect = false,
            // The parts of a batch that is too long hold other groups: their counts are put together.
            IsGroupedByInList = true
        };

        var result = await RunAsync(counts, count: false, cancellationToken);
        var column = result.Columns.ToList().FindIndex(c => string.Equals(c, AthenaQueryDefinition.TotalAlias, StringComparison.OrdinalIgnoreCase));
        var totals = new Dictionary<object, (int Count, bool Capped)>();

        // A dry run has no rows; the rows carry the key columns, which is all the mapper needs of the entity.
        if (column < 0)
        {
            return totals;
        }

        var keys = AthenaRowMapper.Map<T>(result, _options, []);

        for (var i = 0; i < keys.Count; i++)
        {
            if (groupOf(keys[i]) is { } group)
            {
                totals[group] = ToCappedTotal(long.Parse(result.Rows[i][column]!, System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return totals;
    }
}

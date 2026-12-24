using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Text;
using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Projections.Context;
using HotChocolate.Resolvers;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena;

/// <summary>
/// A deferred Athena query. The SQL is generated, validated with the Presto grammar
/// and sent to Athena when the execution engine asks for the result.
/// </summary>
public sealed partial class AthenaPrestoExecutable<T> : Executable<T> where T : class
{
    private readonly IAthenaQueryRunner _runner;
    private readonly AthenaOptions _options;
    private readonly AthenaQueryDefinition _query;
    private readonly AthenaRequestScope? _scope;
    private readonly AthenaAuditOrigin? _origin;

    // What the user may use of the columns, for what the client says (HC-05); a query made by hand has none.
    private readonly AthenaColumnGuard? _guard;

    public AthenaPrestoExecutable(
        IAthenaQueryRunner runner,
        AthenaOptions options,
        AthenaQueryDefinition query,
        AthenaRequestScope? scope = null)
        : this(runner, options, query, scope, null)
    {
    }

    internal AthenaPrestoExecutable(
        IAthenaQueryRunner runner,
        AthenaOptions options,
        AthenaQueryDefinition query,
        AthenaRequestScope? scope,
        AthenaAuditOrigin? origin,
        AthenaColumnGuard? guard = null)
    {
        _runner = runner;
        _options = options;
        _query = query;
        _scope = scope;
        _origin = origin;
        _guard = guard;
    }

    public override object Source => _query;

    internal AthenaOptions Options => _options;

    /// <summary>The columns the current user sees masked, see <see cref="AthenaQueryDefinition.MaskedColumns"/>.</summary>
    internal IReadOnlyDictionary<string, AthenaColumn> MaskedColumns => _query.MaskedColumns;

    internal AthenaQueryDefinition Definition => _query;

    /// <summary>
    /// The statement of the query as it stands, which tells what two queries read apart from the key they are narrowed by:
    /// those with the same shape can be read with one statement (HC-08).
    /// </summary>
    internal string Shape => _query.ToSql();

    /// <summary>
    /// Skips the first <paramref name="count"/> rows. <c>null</c> keeps the current value.
    /// </summary>
    public AthenaPrestoExecutable<T> Skip(int? count)
    {
        if (count is < 0)
        {
            throw AthenaException.Create("`skip` must not be negative.");
        }

        return count is null ? this : With(_query with { Skip = count });
    }

    /// <summary>
    /// Limits the number of rows. <c>null</c> keeps the current value.
    /// </summary>
    public AthenaPrestoExecutable<T> Take(int? count)
    {
        if (count is < 0)
        {
            throw AthenaException.Create("`take` must not be negative.");
        }

        return count is null ? this : With(_query with { Take = count });
    }

    /// <summary>
    /// Sorts the rows by <paramref name="property"/> before whatever the client asks in <c>order</c>, which then only
    /// sorts the rows that are equal here. Replaces the forced order of the settings (<see cref="AthenaOptions.ForcedOrder"/>).
    /// </summary>
    public AthenaPrestoExecutable<T> OrderBy<TValue>(Expression<Func<T, TValue>> property, bool descending = false, bool nullsFirst = false, bool ignoreCase = false)
        => With(_query with { ForcedOrderBy = [ServerSortItem(property, descending, nullsFirst, ignoreCase)] });

    /// <summary>Adds <paramref name="property"/> to the end of the order the client cannot change, see <see cref="OrderBy"/>.</summary>
    public AthenaPrestoExecutable<T> ThenBy<TValue>(Expression<Func<T, TValue>> property, bool descending = false, bool nullsFirst = false, bool ignoreCase = false)
        => With(_query with { ForcedOrderBy = [.. _query.ForcedOrderBy, ServerSortItem(property, descending, nullsFirst, ignoreCase)] });

    /// <summary>
    /// Sorts the rows by <paramref name="property"/> when the client does not send <c>order</c>. Replaces the default
    /// order of the settings (<see cref="AthenaOptions.DefaultOrder"/>).
    /// </summary>
    public AthenaPrestoExecutable<T> OrderByDefault<TValue>(Expression<Func<T, TValue>> property, bool descending = false, bool nullsFirst = false, bool ignoreCase = false)
        => With(_query with { DefaultOrderBy = [ServerSortItem(property, descending, nullsFirst, ignoreCase)] });

    /// <summary>Adds <paramref name="property"/> to the end of the default order, see <see cref="OrderByDefault"/>.</summary>
    public AthenaPrestoExecutable<T> ThenByDefault<TValue>(Expression<Func<T, TValue>> property, bool descending = false, bool nullsFirst = false, bool ignoreCase = false)
        => With(_query with { DefaultOrderBy = [.. _query.DefaultOrderBy, ServerSortItem(property, descending, nullsFirst, ignoreCase)] });

    private AthenaSortItem ServerSortItem<TValue>(Expression<Func<T, TValue>> property, bool descending, bool nullsFirst, bool ignoreCase)
        => _query.ServerSortItem(AthenaEntityMap.For<T>().GetColumn(property), descending, nullsFirst, ignoreCase);

    /// <summary>
    /// Adds <c>column = value</c> (or <c>IS NULL</c>). The client cannot weaken this predicate.
    /// </summary>
    public AthenaPrestoExecutable<T> Where<TValue>(Expression<Func<T, TValue>> property, TValue value)
        => With(_query.WhereEquals(AthenaEntityMap.For<T>().GetColumn(property), value));

    // The column is known by its name only: rows without a class of their own (HC-10).
    internal AthenaPrestoExecutable<T> OrderByColumn(AthenaColumn column, bool descending, bool nullsFirst, bool first)
        => With(_query with { ForcedOrderBy = [.. first ? [] : _query.ForcedOrderBy, _query.ServerSortItem(column, descending, nullsFirst)] });

    /// <summary>Reads only the columns of <paramref name="names"/> of those the query reads; a row has at least one.</summary>
    internal AthenaPrestoExecutable<T> SelectOnly(IReadOnlySet<string> names)
    {
        var dropped = AthenaEntityMap.For<T>().RowColumns
            .Where(column => !names.Contains(column.Name))
            .Select(column => (_query.MaskedColumns.GetValueOrDefault(column.Name) ?? column).SelectSql)
            .ToHashSet(StringComparer.Ordinal);
        var columns = _query.Columns.Where(column => !dropped.Contains(column)).ToArray();

        return With(_query with { Columns = columns.Length == 0 ? _query.Columns.Take(1).ToArray() : columns });
    }

    // The column is known by its name only: the field by key of a generated entity.
    internal AthenaPrestoExecutable<T> WhereColumn(AthenaColumn column, object? value)
        => With(_query.WhereEquals(column, value));

    /// <summary>
    /// Adds a predicate with any operators: <c>e => e.Day >= from &amp;&amp; e.Region != "x"</c>.
    /// The client cannot weaken it. What does not read a property of the entity is computed here and now.
    /// </summary>
    /// <exception cref="NotSupportedException">A part of the predicate has no translation into SQL.</exception>
    public AthenaPrestoExecutable<T> Where(Expression<Func<T, bool>> predicate) => With(_query.Where(predicate));

    /// <summary>
    /// Adds <paramref name="predicate"/> unless the <c>where</c> of the client names one of the columns it reads (GQL-13), see
    /// <see cref="Sql.AthenaQueryDefinition.WhereByDefault{T}"/>.
    /// </summary>
    public AthenaPrestoExecutable<T> WhereByDefault(Expression<Func<T, bool>> predicate) => With(_query.WhereByDefault(predicate));

    /// <summary>
    /// Adds <c>column IN (values)</c>. The client cannot weaken this predicate.
    /// </summary>
    public AthenaPrestoExecutable<T> WhereIn<TValue>(Expression<Func<T, TValue>> property, IEnumerable<TValue> values)
        => With(_query.WhereIn(AthenaEntityMap.For<T>().GetColumn(property), values.Cast<object?>().ToArray()));

    /// <summary>
    /// Reads an Iceberg table as it was at <paramref name="timestamp"/>. Replaces <see cref="AsOfVersion"/>.
    /// </summary>
    public AthenaPrestoExecutable<T> AsOf(DateTimeOffset timestamp)
        => With(RequireTable(_query) with
        {
            TimeTravel = AthenaQueryDefinition.TimeTravelAt(timestamp)
        });

    /// <summary>
    /// Reads the snapshot <paramref name="snapshotId"/> of an Iceberg table. Replaces <see cref="AsOf"/>.
    /// </summary>
    public AthenaPrestoExecutable<T> AsOfVersion(long snapshotId)
        => With(RequireTable(_query) with { TimeTravel = $"FOR VERSION AS OF {snapshotId.ToString(CultureInfo.InvariantCulture)}" });

    /// <summary>
    /// Reads a random sample of about <paramref name="percent"/> percent of the table.
    /// </summary>
    public AthenaPrestoExecutable<T> Sample(double percent, AthenaSampleMethod method = AthenaSampleMethod.Bernoulli)
    {
        if (percent is not (> 0 and <= 100))
        {
            throw new ArgumentOutOfRangeException(nameof(percent), "The sample has to be within (0, 100] percent.");
        }

        var keyword = method == AthenaSampleMethod.System ? "SYSTEM" : "BERNOULLI";

        return With(RequireTable(_query) with
        {
            Sample = $"TABLESAMPLE {keyword} ({percent.ToString("R", CultureInfo.InvariantCulture)})"
        });
    }

    /// <summary>
    /// Runs the query in <paramref name="workGroup"/> instead of the configured workgroup.
    /// </summary>
    public AthenaPrestoExecutable<T> WithWorkGroup(string workGroup) => With(_query with { WorkGroup = workGroup });

    /// <summary>
    /// Runs the query in the class <paramref name="priority"/> of the queue of the gateway (<see cref="AthenaOptions.PriorityClasses"/>,
    /// PERF-14), instead of the one the layers give it: its workgroup and its place in the queue. A client that chooses a class with
    /// <c>@athena(priority:)</c> may only go less urgent than this.
    /// </summary>
    public AthenaPrestoExecutable<T> WithPriority(string priority) => With(_query with { Priority = priority });

    /// <summary>
    /// Limits the time the query may take altogether: waiting, retries, running and reading the result.
    /// The shorter of it and <see cref="AthenaOptions.TotalTimeout"/> applies.
    /// </summary>
    public AthenaPrestoExecutable<T> WithTimeout(TimeSpan timeout)
        => timeout > TimeSpan.Zero
            ? With(_query with { Timeout = timeout })
            : throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout has to be positive.");

    /// <summary>
    /// Limits the age of the result the query accepts (PERF-09): the result the gateway keeps in its cache
    /// (<see cref="AthenaOptions.CacheDuration"/>) and the one Athena reuses (<see cref="AthenaOptions.ResultReuseMaxAge"/>) are used only
    /// when they are not older than <paramref name="maxAge"/>. It only shortens: a cache or a reuse that is off stays off, and what
    /// the client asked for with <c>maxAge</c> or <c>@athena(maxAge:)</c> is kept when it is shorter. Zero asks for fresh data.
    /// </summary>
    public AthenaPrestoExecutable<T> WithMaxAge(TimeSpan maxAge)
        => maxAge >= TimeSpan.Zero
            ? With(_query with { MaxAge = _query.MaxAge is { } own && own < maxAge ? own : maxAge })
            : throw new ArgumentOutOfRangeException(nameof(maxAge), "The age must not be negative.");

    /// <summary>
    /// Sets the biggest <c>skip</c> this query accepts instead of <see cref="AthenaOptions.MaxOffset"/>.
    /// </summary>
    public AthenaPrestoExecutable<T> WithMaxOffset(int maxOffset)
        => maxOffset >= 0
            ? With(_query with { MaxOffset = maxOffset })
            : throw new ArgumentOutOfRangeException(nameof(maxOffset), "The limit must not be negative.");

    /// <summary>
    /// Changes the settings of this query: the last layer, after the settings of the entity and of the field.
    /// </summary>
    public AthenaPrestoExecutable<T> WithSettings(Action<AthenaSettings> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var settings = new AthenaSettings();
        configure(settings);

        if (_query.ClientArgumentsRead && settings.Arguments.IsSet)
        {
            // The arguments were read, and checked against the policy, when the query was created.
            throw new InvalidOperationException(
                "The argument policy cannot be changed after the client arguments of the field were read. "
                + "Set it in [AthenaSettings] on the field or the entity, or in AthenaOptions.Fields / Entities.");
        }

        var options = _options.Clone();
        settings.ApplyTo(options);

        // The order of the settings was read when the query was created.
        var query = _query.WithServerOrder(settings.DefaultOrder, settings.ForcedOrder, typeof(T));

        return new AthenaPrestoExecutable<T>(_runner, options, query, _scope, _origin, _guard);
    }

    /// <summary>
    /// Selects a column in addition to the selected ones. <see cref="IAthenaColumnAuthorizer"/> is not asked:
    /// the server reads the column for itself, e.g. the key a loader groups the rows by.
    /// </summary>
    public AthenaPrestoExecutable<T> Include<TValue>(Expression<Func<T, TValue>> property)
        => Include(AthenaEntityMap.For<T>().GetColumn(property));

    /// <summary>Selects <paramref name="column"/> in addition to the columns the selection set asks for.</summary>
    internal AthenaPrestoExecutable<T> Include(AthenaColumn column)
        => With(_query with { Columns = [.. _query.Columns.Union([column.SelectSql])] });

    internal AthenaPrestoExecutable<T> WhereIn(AthenaColumn column, IEnumerable<object> values)
        => With(_query.WhereIn(column, values.Cast<object?>().ToArray()));

    /// <summary>Marks the query as one whose client arguments have been read and checked.</summary>
    internal AthenaPrestoExecutable<T> ClientArgumentsRead() => With(_query with { ClientArgumentsRead = true });

    /// <summary>Replaces the query with what <paramref name="revise"/> makes of it.</summary>
    internal AthenaPrestoExecutable<T> Revise(Func<AthenaQueryDefinition, AthenaQueryDefinition> revise) => With(revise(_query));

    /// <summary>Adds <c>(a, b) IN ((1, 'x'), (2, 'y'))</c> for the composite key of a relation (SRC-12).</summary>
    internal AthenaPrestoExecutable<T> WhereInTuples(IReadOnlyList<AthenaColumn> columns, IReadOnlyCollection<AthenaKeyTuple> tuples)
        => With(_query.WhereInTuples(columns, tuples));

    /// <summary>The rows are grouped by the values of the <c>WhereIn</c> list, see <see cref="AthenaQueryDefinition.IsGroupedByInList"/>.</summary>
    internal AthenaPrestoExecutable<T> GroupedByInList() => With(_query with { IsGroupedByInList = true });

    /// <summary>
    /// The <c>skip</c> and <c>take</c> set so far apply to the rows of every group of <paramref name="keys"/>
    /// instead of the whole result; <paramref name="max"/> is the most rows a group may have in any case.
    /// The rows of a group are numbered in the order of the query, without one in the order of <paramref name="defaultOrder"/>.
    /// </summary>
    internal AthenaPrestoExecutable<T> LimitPerGroup(IReadOnlyList<AthenaColumn> keys, int? max, IReadOnlyList<AthenaColumn> defaultOrder)
    {
        var take = _query.Take is { } requested ? BoundTake(requested, "take") : (int?)null;

        if (max is not null)
        {
            take = take is null ? max : Math.Min(take.Value, max.Value);
        }

        var query = _query with { Skip = null, Take = null };

        if (_query.Skip is not > 0 && take is null)
        {
            return With(query);
        }

        // The rows the client does not see are numbered by what it may sort by: a masked column by its mask.
        var order = _query.SortOrder.Count > 0 || defaultOrder.Count == 0
            ? _query.SortOrder
            : [.. defaultOrder.Select(column => _query.ServerSortItem(column, descending: false))];

        return With(query with { GroupLimit = new AthenaGroupLimit(keys, _query.Skip, take, order) });
    }

    /// <summary>
    /// Makes <see cref="ToListAsync"/> fail when there are more rows than the limit, instead of dropping them silently.
    /// </summary>
    public AthenaPrestoExecutable<T> RequireComplete() => With(_query with { RequireComplete = true });

    /// <summary>
    /// Removes duplicate rows, compared by the selected columns.
    /// </summary>
    public AthenaPrestoExecutable<T> Distinct() => With(_query with { IsDistinct = true });

    /// <summary>
    /// Allows the query to run without a predicate on a partition column.
    /// </summary>
    public AthenaPrestoExecutable<T> AllowFullScan() => With(_query with { AllowFullScan = true });

    // A query of the server (SRC-11) has no snapshots to travel through and no table to sample.
    private static AthenaQueryDefinition RequireTable(AthenaQueryDefinition query)
        => query.IsDerived
            ? throw new InvalidOperationException("Time travel and sampling read a table: the rows come from a query of the server here.")
            : query;

    private AthenaPrestoExecutable<T> With(AthenaQueryDefinition query) => new(_runner, _options, query, _scope, _origin, _guard);

    private void EnsurePartitionFilter() => EnsurePartitionFilter(_query, _options);

    /// <summary>The partition check of a query, also for the subquery of a filter by a relation.</summary>
    internal static void EnsurePartitionFilter(AthenaQueryDefinition query, AthenaOptions options)
    {
        if (!options.RequirePartitionFilter || query.AllowFullScan)
        {
            return;
        }

        var partitions = query.PartitionColumns;

        // A range that is open at an end or too wide does not count as a filter by its column.
        var open = new List<string>();
        var restricted = new HashSet<string>(query.RestrictedColumns, StringComparer.OrdinalIgnoreCase);

        foreach (var column in partitions.Where(restricted.Contains).Where(column => !query.EqualityColumns.Contains(column)))
        {
            double? maxRange = null;

            // A range goes through every bucket of a hash.
            if (query.BucketPartitionColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
            {
                open.Add($"`{column}` is spread over buckets, only `eq` and `in` narrow it");
                restricted.Remove(column);
                continue;
            }

            if (!query.BoundedPartitionColumns.TryGetValue(column, out maxRange) && !options.RequireBoundedPartitionRanges)
            {
                continue;
            }

            var bounds = query.RangeBounds.GetValueOrDefault(column);

            if (bounds?.Lower is null || bounds.Upper is null)
            {
                open.Add($"`{column}` needs both a lower and an upper bound, or `eq` / `in`");
            }
            else if (maxRange is { } max && bounds.Width is not { } width)
            {
                open.Add($"the range of `{column}` cannot be measured");
            }
            else if (maxRange is { } widest && bounds.Width > widest)
            {
                open.Add($"the range of `{column}` must not be wider than {widest.ToString(CultureInfo.InvariantCulture)}");
            }
            else
            {
                continue;
            }

            restricted.Remove(column);
        }

        var hint = open.Count == 0 ? string.Empty : $" A filter does not count: {string.Join("; ", open)}.";

        // The field has `fullScan` and the client did not use it (GQL-26).
        var consent = query.FullScanOffered ? " Or pass `fullScan: true` to read the whole table." : string.Empty;

        // Every partition column, or those that are marked as required.
        var missing = (options.RequireAllPartitionFilters ? partitions : query.RequiredPartitionColumns)
            .Where(column => !restricted.Contains(column))
            .ToArray();

        if (missing.Length > 0)
        {
            throw PartitionFilterRequired(
                $"The query has to filter by {(missing.Length == 1 ? "the partition column" : "the partition columns")} {string.Join(", ", missing)}.{hint}{consent}");
        }

        var ranges = query.EqualityPartitionColumns.Where(column => !query.EqualityColumns.Contains(column)).ToArray();

        if (ranges.Length > 0)
        {
            throw PartitionFilterRequired(
                $"The partition column {string.Join(", ", ranges)} has to be compared with `eq` or `in`, a range is not enough.{consent}");
        }

        if (partitions.Count > 0 && !partitions.Any(restricted.Contains))
        {
            throw PartitionFilterRequired($"The query has to filter by a partition column: {string.Join(", ", partitions)}.{hint}{consent}");
        }
    }

    private static AthenaException PartitionFilterRequired(string message)
        => AthenaException.Create(ErrorBuilder.New().SetMessage(message).SetCode(AthenaErrorCodes.PartitionFilterRequired).Build());

    // A request with @athena(strict: true) wants an error rather than fewer or other rows.
    private bool Refuses(AthenaLimitHandling handling) => handling == AthenaLimitHandling.Refuse || _scope?.Strict == true;

    // OFFSET reads the rows it skips.
    private AthenaQueryDefinition BoundOffset(AthenaQueryDefinition query)
    {
        if ((query.MaxOffset ?? _options.MaxOffset) is not { } max || query.Skip is not { } skip || skip <= max)
        {
            return query;
        }

        if (!Refuses(_options.SkipOverLimit))
        {
            return query with { Skip = max };
        }

        throw AthenaException.Create(ErrorBuilder.New()
            .SetMessage(
                $"`skip` must not exceed {max}: the rows that are skipped are still read and paid for. "
                + "Use cursor paging or a narrower filter to reach rows this deep.")
            .SetCode(AthenaErrorCodes.OffsetTooLarge)
            .Build());
    }

    // The number of rows a query may return; `argument` is what the client calls it.
    private int BoundTake(int requested, string argument)
    {
        if (requested <= _options.MaxLimit || !Refuses(_options.TakeOverLimit))
        {
            return Math.Min(requested, _options.MaxLimit);
        }

        throw AthenaException.Create(ErrorBuilder.New()
            .SetMessage(
                $"`{argument}` must not exceed {_options.MaxLimit}: the server returns at most {_options.MaxLimit} rows "
                + "per query. Read the rest page by page.")
            .SetCode(AthenaErrorCodes.LimitTooLarge)
            .Build());
    }

    // The size of a page or list: what was asked for, else DefaultLimit, which is never refused.
    private int PageSize(int? requested, string argument)
        => requested is { } take ? BoundTake(take, argument) : Math.Min(_options.DefaultLimit, _options.MaxLimit);

    // DISTINCT compares the selected columns: what is selected has to be exactly what the client asked for.
    private static void EnsureDistinct(AthenaQueryDefinition query)
    {
        if (!query.IsDistinct)
        {
            return;
        }

        if (query.UndeclaredField is { } field)
        {
            throw InvalidDistinct(
                $"With `distinct` the field `{field}` cannot be selected: it is computed on the server and the "
                + "columns it reads are not declared, so the rows cannot be compared by the selected fields.");
        }

        if (query.SortOrder.FirstOrDefault(o => !query.Columns.Contains(o.SelectSql)) is { } item)
        {
            if (query.ForcedOrderBy.Contains(item))
            {
                throw InvalidDistinct($"The server sorts the rows by `{item.Column.Property.Name}`: with `distinct` select it.");
            }

            // A field of a row (MIX-01) is not a column: selecting the row does not make it one.
            if (item.Path is not null)
            {
                throw InvalidDistinct($"With `distinct` the rows cannot be sorted by `{item.Column.Name}`, a field of a row: remove it from `order`.");
            }

            throw InvalidDistinct(
                $"With `distinct` the rows can only be sorted by selected fields: select `{item.Column.Property.Name}` "
                + "or remove it from `order`.");
        }
    }

    private static AthenaException InvalidDistinct(string message)
        => AthenaException.Create(ErrorBuilder.New().SetMessage(message).SetCode(AthenaErrorCodes.InvalidDistinct).Build());

    public override async ValueTask<List<T>> ToListAsync(CancellationToken cancellationToken = default)
        => await RecordingRefusals(() => ListAsync(cancellationToken));

    private async Task<List<T>> ListAsync(CancellationToken cancellationToken)
    {
        var query = InPageOrder(Limit(PageSize(_query.Take, "take")), paged: _query.Skip is not null);

        if (!_query.RequireComplete)
        {
            return await ExecuteAsync(query, cancellationToken);
        }

        // One row beyond the limit proves that the result would have been cut off.
        var limit = query.Take!.Value;
        var items = await ExecuteAsync(query with { Take = limit + 1 }, cancellationToken);

        if (items.Count > limit)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The query returns more than {limit} rows, the result would be incomplete.")
                .SetCode(AthenaErrorCodes.ResultTruncated)
                .Build());
        }

        return items;
    }

    /// <summary>
    /// Runs the query and returns its rows as they are read from the result Athena keeps, page by page, without
    /// holding the whole result in memory: a page is read when the consumer asks for the row after the last of the
    /// one before. <see cref="ToAsyncEnumerable"/> reads the result whole first.
    /// </summary>
    /// <remarks>
    /// The checks, the row limit and the scan budget are those of <see cref="ToListAsync"/> and apply before the first
    /// row; <see cref="AthenaOptions.MaxResultBytes"/> does not, because nothing is kept; the timeouts of
    /// the gateway end when the query has finished, the consumer sets the pace after that and cancels with the token.
    /// With <see cref="RequireComplete"/> a result cut off by the limit is reported when the consumer has
    /// read the rows up to it: the enumeration then ends with <see cref="AthenaErrorCodes.ResultTruncated"/>.
    /// </remarks>
    public async IAsyncEnumerable<T> StreamAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        RefuseDryRun();
        var (statement, queryExecutionId, limit, reader) = await RecordingRefusals(() => BeginStreamAsync(cancellationToken));

        var audited = _scope is { IsAudited: true } && _options.AuditDetail != AthenaAuditDetail.Off;
        var started = audited ? _scope!.Time.GetUtcNow() : default;
        var tick = audited ? _scope!.Time.GetTimestamp() : 0;
        IReadOnlyList<string> columns = [];
        IReadOnlyList<AthenaColumnInfo>? columnInfo = null;
        string? token = null;
        var read = 0;
        var completed = false;
        Exception? failure = null;

        try
        {
            while (true)
            {
                AthenaResultPage page;

                try
                {
                    page = await ReadPageAsync(reader, statement, queryExecutionId, token, AthenaResultPage.MaxRows, cancellationToken);
                }
                catch (Exception ex)
                {
                    failure = ex;
                    throw;
                }

                // A page may come without the names of the columns: those of the first one stay.
                columns = page.Result.Columns.Count > 0 ? page.Result.Columns : columns;
                columnInfo = page.Result.ColumnInfo ?? columnInfo;
                var rows = page.Result.Rows;

                // One row beyond the limit proves that the result was cut off.
                if (_query.RequireComplete && read + rows.Count > limit.GetValueOrDefault())
                {
                    rows = [.. rows.Take(limit!.Value - read)];
                    failure = Truncated(limit.Value);
                }

                foreach (var item in AthenaRowMapper.Map<T>(new AthenaResultSet(columns, rows) { ColumnInfo = columnInfo }, _options, _query.Joins))
                {
                    read++;
                    yield return item;
                }

                if (failure is not null)
                {
                    throw failure;
                }

                if (page.NextToken is null)
                {
                    completed = true;
                    yield break;
                }

                token = page.NextToken;
            }
        }
        finally
        {
            if (audited)
            {
                // The consumer that stops reading is not an error of the query.
                var entry = failure is not null
                    ? FailedEntry(statement, failure, handedOver: true, started, tick)
                    : CreateEntry(statement, started, tick) with { Outcome = completed ? AthenaAuditOutcome.Succeeded : AthenaAuditOutcome.Cancelled };

                if (failure is not null)
                {
                    _scope!.MarkRecorded(failure);
                }

                await _scope!.WriteAuditAsync(
                    entry with { Kind = AthenaAuditKind.ResultPage, QueryExecutionId = queryExecutionId, Rows = read, Columns = columns },
                    mayFail: failure is null);
            }
        }
    }

    private async Task<(AthenaStatement Statement, string QueryExecutionId, int? Limit, IAthenaStoredResultRunner Reader)> BeginStreamAsync(
        CancellationToken cancellationToken)
    {
        if (_runner is not IAthenaStoredResultRunner reader)
        {
            throw new NotSupportedException(
                $"{_runner.GetType().Name} cannot read stored results: it does not implement {nameof(IAthenaStoredResultRunner)}.");
        }

        var query = BoundOffset(InPageOrder(Limit(PageSize(_query.Take, "take")), paged: _query.Skip is not null));
        var limit = _query.RequireComplete ? query.Take : null;

        EnsurePartitionFilter();
        EnsureDistinct(query);

        // One row beyond the limit proves that the result would have been cut off.
        var statement = Prepare((limit is { } take ? query with { Take = take + 1 } : query).ToSql());

        var result = await GuardAsync(
            statement,
            async guarded => new AthenaResultSet([], [], await reader.StartAsync(guarded, cancellationToken)),
            cancellationToken,
            rowsKnown: false);

        return (statement, result.Statistics!.QueryExecutionId, limit, reader);
    }

    private static AthenaException Truncated(int limit)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage($"The query returns more than {limit} rows, the result would be incomplete.")
            .SetCode(AthenaErrorCodes.ResultTruncated)
            .Build());

    /// <summary>
    /// Starts the query in Athena and returns at once with a handle for <see cref="IAthenaJobs"/>, which asks about
    /// the query, stops it and reads its rows later, perhaps from another request. All the checks of an ordinary
    /// read apply; the rows are limited as <c>ToListAsync</c> limits them. Needs
    /// <see cref="AthenaOptions.CursorSigningKey"/>. The handle is issued for the principal of the request.
    /// </summary>
    /// <remarks>
    /// The gateway does not follow the query afterwards: the scan budget of the request is not charged with what it
    /// scans and the per-query limit is not enforced. Use the limit of the workgroup for that.
    /// </remarks>
    public Task<string> StartJobAsync(CancellationToken cancellationToken = default)
        => RecordingRefusals(() => BeginJobAsync(cancellationToken));

    private async Task<string> BeginJobAsync(CancellationToken cancellationToken)
    {
        RefuseDryRun();

        if (_runner is not IAthenaJobRunner jobs)
        {
            throw new NotSupportedException(
                $"{_runner.GetType().Name} cannot run queries in the background: it does not implement {nameof(IAthenaJobRunner)}.");
        }

        // The handle names a query of Athena: an unsigned one would let a client ask about any query.
        var signingKey = _options.CursorKeys
            ?? throw new InvalidOperationException(
                $"Long-running queries need {nameof(AthenaOptions)}.{nameof(AthenaOptions.CursorSigningKey)}.");

        var query = BoundOffset(InPageOrder(Limit(PageSize(_query.Take, "take")), paged: _query.Skip is not null));

        EnsurePartitionFilter();
        EnsureDistinct(query);

        var statement = Prepare(query.ToSql());

        var result = await GuardAsync(
            statement,
            async guarded => new AthenaResultSet(
                [],
                [],
                new AthenaQueryStatistics(await jobs.BeginAsync(guarded, cancellationToken), 0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false)),
            cancellationToken,
            rowsKnown: false);

        return AthenaJobHandle.Encode(result.Statistics!.QueryExecutionId, signingKey, statement.Principal);
    }

    /// <summary>
    /// Runs the query and returns the rows as Athena sent them.
    /// </summary>
    internal Task<AthenaResultSet> ToResultSetAsync(CancellationToken cancellationToken)
        => RecordingRefusals(async () =>
        {
            EnsurePartitionFilter();
            EnsureDistinct(_query);

            var query = BoundOffset(Limit(PageSize(_query.Take, "take")));

            if (!_query.RequireComplete)
            {
                return await RunAsync(query, count: false, cancellationToken);
            }

            // One row beyond the limit proves that the result would have been cut off (the groups of a relation, MIX-03).
            var limit = query.Take!.Value;
            var result = await RunAsync(query with { Take = limit + 1 }, count: false, cancellationToken);

            return result.Rows.Count > limit ? throw Truncated(limit) : result;
        });

    // A check that refuses the query before its statement runs leaves an audit entry too; an error the statement
    // ended with has one already.
    private async Task<TResult> RecordingRefusals<TResult>(Func<Task<TResult>> run)
    {
        try
        {
            return await run();
        }
        catch (GraphQLException ex)
        {
            _scope?.RecordRefusal(ex, _options.AuditDetail, _origin, _query.Table);
            throw;
        }
    }

    public override async IAsyncEnumerable<T> ToAsyncEnumerable(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var item in await ToListAsync(cancellationToken))
        {
            yield return item;
        }
    }

    public override async ValueTask<T?> FirstOrDefaultAsync(CancellationToken cancellationToken = default)
        => (await RecordingRefusals(() => ExecuteAsync(Limit(1), cancellationToken))).FirstOrDefault();

    public override async ValueTask<T?> SingleOrDefaultAsync(CancellationToken cancellationToken = default)
        => (await RecordingRefusals(() => ExecuteAsync(Limit(2), cancellationToken))).SingleOrDefault();

    /// <summary>
    /// Reads the page that the <c>skip</c> / <c>take</c> arguments of an <c>[UseOffsetPaging]</c> field ask for.
    /// The total count is only queried when the request selects it.
    /// </summary>
    public Task<CollectionSegment<T>> ToCollectionSegmentAsync(
        IResolverContext context,
        CancellationToken cancellationToken = default)
    {
        var selection = context.GetSelectedField();

        // The arguments are in the query already when they were read with the others, and the interceptors saw them.
        var read = _query.ClientArgumentsRead;

        var take = read ? null : context.ArgumentValue<int?>("take");

        // Without `take` the page has the size Hot Chocolate has for the field, not DefaultLimit.
        if (take is null && _query.Take is null)
        {
            take = DefaultPageSize(context);
        }

        var skip = read ? null : context.ArgumentValue<int?>("skip");
        var includeItems = selection.IsSelected("items") || selection.IsSelected("pageInfo");
        var includeTotalCount = selection.IsSelected("totalCount");
        var deferred = IsCountDeferred(context);

        return RecordingRefusals(() => ReadSegmentAsync(skip, take, includeItems, includeTotalCount, deferred, cancellationToken));
    }

    // The client asked for the count with `@defer` and the server lets it wait (GQL-11).
    private bool IsCountDeferred(IResolverContext context) => _options.DeferTotalCount && AthenaDeferredCounts.IsDeferred(context);

    // The page as it is, or one that counts its rows when `totalCount` is read.
    private TPage Counted<TPage>(TPage page, bool capped, bool deferred)
        where TPage : class
        => deferred
            ? AthenaDeferredCounts.Later(page, token => ReadTotalAsync(include: true, token))
            : AthenaTotalCounts.Mark(page, capped);

    public Task<CollectionSegment<T>> ToCollectionSegmentAsync(
        int? skip,
        int? take,
        bool includeItems = true,
        bool includeTotalCount = false,
        CancellationToken cancellationToken = default)
        => RecordingRefusals(() => ReadSegmentAsync(skip, take, includeItems, includeTotalCount, deferred: false, cancellationToken));

    private async Task<CollectionSegment<T>> ReadSegmentAsync(
        int? skip,
        int? take,
        bool includeItems,
        bool includeTotalCount,
        bool deferred,
        CancellationToken cancellationToken)
    {
        // A count that waits is neither read now nor together with the page.
        includeTotalCount &= !deferred;

        var offset = Skip(skip)._query.Skip ?? 0;

        if (includeItems)
        {
            // The count starts together with the page.
            offset = BoundOffset(_query with { Skip = offset }).Skip ?? 0;
        }

        var size = PageSize(Take(take)._query.Take, "take");

        if (includeItems && includeTotalCount && !deferred && CountsWithPage())
        {
            return await ReadSegmentWithCountAsync(offset, size, cancellationToken);
        }

        // One row more than the page tells whether there is a next page.
        var itemsTask = includeItems
            ? ExecuteAsync(InPageOrder(_query with { Skip = offset, Take = size + 1 }, paged: true), cancellationToken)
            : Task.FromResult(new List<T>());
        var countTask = ReadTotalAsync(includeTotalCount, cancellationToken);

        await Task.WhenAll(itemsTask, countTask);

        var items = itemsTask.Result;
        var hasNextPage = items.Count > size;

        if (hasNextPage)
        {
            items.RemoveAt(size);
        }

        return Counted(
            new CollectionSegment<T>(items, new CollectionSegmentInfo(hasNextPage, offset > 0), countTask.Result.Count),
            countTask.Result.Capped,
            deferred);
    }

    // The page and its count in one statement fit a query whose rows are the rows of the table one by one.
    private bool CountsWithPage()
        => _options.TotalCountWithPage
            && _options.MaxTotalCount is null
            && !_query.IsDistinct
            && !_query.IsAggregate
            && _query.GroupLimit is null
            && _query.InLists.Count == 0;

    private async Task<CollectionSegment<T>> ReadSegmentWithCountAsync(int offset, int size, CancellationToken cancellationToken)
    {
        EnsurePartitionFilter();

        var query = InPageOrder(_query with { Skip = offset, Take = size + 1, CountInSelect = true }, paged: true);
        EnsureDistinct(query);

        var result = await RunAsync(BoundOffset(query), count: false, cancellationToken);
        var items = AthenaRowMapper.Map<T>(result, _options, _query.Joins);
        var column = result.Columns.ToList().FindIndex(c => string.Equals(c, AthenaQueryDefinition.TotalAlias, StringComparison.OrdinalIgnoreCase));
        (int Count, bool Capped) total;

        if (result.Rows.Count > 0 && column >= 0)
        {
            total = (ToTotal(long.Parse(result.Rows[0][column]!, CultureInfo.InvariantCulture)), false);
        }
        else if (offset == 0)
        {
            // A first page without rows is a table without rows.
            total = (0, false);
        }
        else
        {
            // A page after the last row does not know how many rows there are before it.
            total = await RecordingRefusals(() => ReadCountAsync(cancellationToken));
        }

        var hasNextPage = items.Count > size;

        if (hasNextPage)
        {
            items.RemoveAt(size);
        }

        return new CollectionSegment<T>(items, new CollectionSegmentInfo(hasNextPage, offset > 0), total.Count);
    }

    /// <summary>
    /// Reads the page that the <c>first</c> / <c>after</c> or <c>last</c> / <c>before</c> arguments of an
    /// <c>[UsePaging]</c> field ask for, using keyset pagination.
    /// <paramref name="key"/> is a unique column that makes the order deterministic, or several that are unique together:
    /// <c>e => e.Id</c>, <c>e => new { e.Tenant, e.Id }</c>. The rows are ordered as the query says and then by the key, in the order it names the columns.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="key"/> selects something that is not a mapped property, or one property twice.</exception>
    public Task<Connection<T>> ToConnectionAsync<TKey>(
        IResolverContext context,
        Expression<Func<T, TKey>> key,
        CancellationToken cancellationToken = default)
        => ReadConnectionAsync(context, () => AthenaEntityMap.For<T>().GetColumns(key), cancellationToken);

    /// <summary>
    /// Reads the page that the <c>first</c> / <c>after</c> or <c>last</c> / <c>before</c> arguments of an
    /// <c>[UsePaging]</c> field ask for, ordering by the key of the entity: the property with
    /// <see cref="AthenaKeyAttribute"/> (all of them, when the key is composite), or <c>Id</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The entity has no key.</exception>
    public Task<Connection<T>> ToConnectionAsync(IResolverContext context, CancellationToken cancellationToken = default)
        => ReadConnectionAsync(context, EntityKeys, cancellationToken);

    /// <summary>
    /// Reads a page ordering by the key of the entity: the properties with <see cref="AthenaKeyAttribute"/>, or <c>Id</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The entity has no key.</exception>
    public Task<Connection<T>> ToConnectionAsync(
        int? first,
        string? after,
        int? last = null,
        string? before = null,
        bool includeItems = true,
        bool includeTotalCount = false,
        CancellationToken cancellationToken = default)
        => ReadConnectionAsync(EntityKeys, first, after, last, before, includeItems, includeTotalCount, deferred: false, cancellationToken);

    // The DefaultPageSize of the field being resolved; `null` for a field without pages. The client did not ask for
    // it, so it is lowered to MaxLimit and never refused.
    private int? DefaultPageSize(IResolverContext context)
        => context.Selection.Field.Features.Get<HotChocolate.Types.Pagination.PagingOptions>()?.DefaultPageSize is { } size
            ? Math.Min(size, _options.MaxLimit)
            : null;

    private static IReadOnlyList<AthenaColumn> EntityKeys()
    {
        var map = AthenaEntityMap.For<T>();

        // The rows of an unnested entity share the key of their table row: the position of the element in the array tells them apart (SRC-23).
        if (map.Unnest is not null && map.OrdinalityColumn is null)
        {
            throw new InvalidOperationException(
                $"`{typeof(T).Name}` unnests an array: its rows share a key, so cursor pages cannot follow one another. "
                + "Use offset pages ([UseOffsetPaging]), or mark a property with [AthenaOrdinality] to number the elements.");
        }

        if (map.Keys is not { Count: > 0 } keys)
        {
            throw new InvalidOperationException(
                $"`{typeof(T).Name}` has no key for the pages: mark a property with [AthenaKey] or name it `Id`.");
        }

        return map.OrdinalityColumn is { } position ? [.. keys, position] : keys;
    }

    private Task<Connection<T>> ReadConnectionAsync(IResolverContext context, Func<IReadOnlyList<AthenaColumn>> key, CancellationToken cancellationToken)
    {
        // A cursor holds the values of the sorted columns of a row, and the row does not have the columns of its relation.
        if (_query.SortOrder.Any(item => item.IsJoined))
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("Cursor pages cannot follow an order by a column of a related row: use offset pages (`skip`, `take`).")
                .SetCode(AthenaErrorCodes.ArgumentNotAllowed)
                .Build());
        }

        var (first, after, last, before, includeItems, includeTotalCount) = ReadPagingArguments(context);

        return ReadConnectionAsync(key, first, after, last, before, includeItems, includeTotalCount, deferred: IsCountDeferred(context), cancellationToken);
    }

    // The arguments of the connection field being resolved and what its selection set asks of the page.
    private (int? First, string? After, int? Last, string? Before, bool IncludeItems, bool IncludeTotalCount) ReadPagingArguments(IResolverContext context)
    {
        var selection = context.GetSelectedField();
        var arguments = context.Selection.Field.Arguments;

        var first = context.ArgumentValue<int?>("first");
        var last = arguments.ContainsField("last") ? context.ArgumentValue<int?>("last") : null;

        // Without `first` and `last` the page has the size Hot Chocolate has for the field, not DefaultLimit.
        if (first is null && last is null && _query.Take is null)
        {
            first = DefaultPageSize(context);
        }

        return (
            first,
            context.ArgumentValue<string?>("after"),
            last,
            arguments.ContainsField("before") ? context.ArgumentValue<string?>("before") : null,
            selection.IsSelected("edges") || selection.IsSelected("nodes") || selection.IsSelected("pageInfo"),
            selection.IsSelected("totalCount"));
    }

    public Task<Connection<T>> ToConnectionAsync<TKey>(
        Expression<Func<T, TKey>> key,
        int? first,
        string? after,
        bool includeItems = true,
        bool includeTotalCount = false,
        CancellationToken cancellationToken = default)
        => ToConnectionAsync(key, first, after, null, null, includeItems, includeTotalCount, cancellationToken);

    public Task<Connection<T>> ToConnectionAsync<TKey>(
        Expression<Func<T, TKey>> key,
        int? first,
        string? after,
        int? last,
        string? before,
        bool includeItems = true,
        bool includeTotalCount = false,
        CancellationToken cancellationToken = default)
        => ReadConnectionAsync(
            () => AthenaEntityMap.For<T>().GetColumns(key),
            first,
            after,
            last,
            before,
            includeItems,
            includeTotalCount,
            deferred: false,
            cancellationToken);

    private Task<Connection<T>> ReadConnectionAsync(
        Func<IReadOnlyList<AthenaColumn>> key,
        int? first,
        string? after,
        int? last,
        string? before,
        bool includeItems,
        bool includeTotalCount,
        bool deferred,
        CancellationToken cancellationToken)
        => RecordingRefusals(() => ReadPageAsync(key, first, after, last, before, includeItems, includeTotalCount, deferred, cancellationToken));

    // The key is asked for only when the pages need it: distinct rows are identified by all their columns.
    private async Task<Connection<T>> ReadPageAsync(
        Func<IReadOnlyList<AthenaColumn>> key,
        int? first,
        string? after,
        int? last,
        string? before,
        bool includeItems,
        bool includeTotalCount,
        bool deferred,
        CancellationToken cancellationToken)
    {
        if (_query.IsAggregate)
        {
            throw new NotSupportedException("Cursor pagination is not supported for aggregated queries.");
        }

        EnsureDistinct(_query);

        var backward = last is not null || before is not null;

        if (backward && (first is not null || after is not null))
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("Use either `first` / `after` or `last` / `before`.")
                .SetCode(AthenaErrorCodes.InvalidCursor)
                .Build());
        }

        var size = PageSize(Take(backward ? last : first)._query.Take, backward ? "last" : "first");
        var cursor = backward ? before : after;

        // Distinct rows are identified by all their columns; the key would make every row unique again.
        var (orderBy, pageOrder, signingKey, binding) = GetCursorOrder(_query.IsDistinct ? GetDistinctKey() : key(), backward);

        // The pages of one cursor are read from one version of the table (MIX-06): the first page says which, the others obey the cursor.
        object?[]? position = null;
        long? snapshot = null;
        var pinned = PinsSnapshot();

        if (cursor is not null)
        {
            if (pinned)
            {
                var (values, id) = AthenaCursor.DecodePinned(cursor, orderBy.Select(o => o.ValueType).ToArray(), signingKey, binding);
                (position, snapshot) = (values, id);
            }
            else
            {
                position = AthenaCursor.Decode(cursor, orderBy, signingKey, binding);
            }
        }
        else if (pinned)
        {
            snapshot = await ReadCurrentSnapshotAsync(cancellationToken);
        }

        // The rows and their count are read from the same snapshot; with no snapshot in the cursor the cache may still ask for one (MIX-07).
        var source = snapshot is { } version ? AtSnapshot(version) : await PinnedForCacheAsync(cancellationToken);

        var page = source._query with
        {
            // The cursor is built from the sort columns, they have to be read.
            // Distinct rows have to be distinct in what is read, and the engine wants their sort keys selected.
            Columns =
            [
                .. source._query.Columns
                    .Union(orderBy.Select(o => o.Column.SelectSql))
                    .Select(c => source._query.IsDistinct && orderBy.FirstOrDefault(o => o.Column.SelectSql == c) is { } key ? key.SelectSql : c),
                .. pageOrder.Select(o => o.NullRankSelectSql).OfType<string>()
            ],
            OrderBy = pageOrder,
            ForcedOrderBy = [],
            DefaultOrderBy = [],
            Skip = null,
            Take = size + 1
        };

        if (position is not null)
        {
            page = page.AddPredicate(AthenaCursor.CreatePredicate(orderBy, position, backward));
        }

        var itemsTask = includeItems ? source.ExecuteAsync(page, cancellationToken) : Task.FromResult(new List<T>());
        var countTask = source.ReadTotalAsync(includeTotalCount && !deferred, cancellationToken);

        await Task.WhenAll(itemsTask, countTask);

        var items = itemsTask.Result;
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
            .Select(item => new Edge<T>(
                item,
                snapshot is { } id
                    ? AthenaCursor.Encode(item, orderBy, signingKey, binding, id)
                    : AthenaCursor.Encode(item, orderBy, signingKey, binding)))
            .ToArray();
        var pageInfo = new ConnectionPageInfo(
            hasNextPage: backward ? cursor is not null : hasMore,
            hasPreviousPage: backward ? hasMore : cursor is not null,
            edges.FirstOrDefault()?.Cursor,
            edges.LastOrDefault()?.Cursor);

        return source.Counted(new Connection<T>(edges, pageInfo, countTask.Result.Count), countTask.Result.Capped, deferred);
    }

    // What the cursors of a page are made of: the sort order with the key behind it, the order the rows are read in
    // (a backward page is read from its end and turned around afterwards), the key that signs them and what the signature is bound to.
    private (IReadOnlyList<AthenaSortItem> OrderBy, IReadOnlyList<AthenaSortItem> PageOrder, AthenaCursorKeys? SigningKey, string Binding) GetCursorOrder(
        IReadOnlyList<AthenaColumn> keyColumns,
        bool backward)
    {
        if (keyColumns.FirstOrDefault(column => !column.IsMasked && _query.MaskedColumns.ContainsKey(column.Name)) is { } maskedKey)
        {
            // The pages continue after the key of the last row, and the client must not get the real one.
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The pages cannot be read: `{maskedKey.Property.Name}`, the key they are ordered by, is masked.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());
        }

        IReadOnlyList<AthenaSortItem> orderBy =
        [
            .. _query.SortOrder.Select(ToCursorKey),
            .. keyColumns
                // Text sorted ignoring case is no key: `a` and `A` tie (FLT-20).
                .Where(column => _query.SortOrder.All(o => o.Column != column || o.IgnoreCase))
                .Select(column => ToCursorKey(new AthenaSortItem(column, Descending: false)))
        ];

        // A signed cursor is only valid for the sort order and the filter it was created for.
        var binding = string.Join('|', orderBy.Select(o => o.Sql).Concat(_query.BoundPredicates));

        return (orderBy, backward ? [.. orderBy.Select(o => o.Reverse())] : orderBy, _options.CursorKeys, binding);
    }

    /// <summary>
    /// Reads the page that the <c>first</c> / <c>after</c> arguments of an <c>[UsePaging]</c> field ask for
    /// from the stored result of one query: the first page runs the query, the pages after it are read from
    /// what Athena kept, without a new query and without scanning the table again.
    /// Needs <see cref="AthenaOptions.CursorSigningKey"/>.
    /// </summary>
    public Task<Connection<T>> ToStoredResultConnectionAsync(
        IResolverContext context,
        CancellationToken cancellationToken = default)
        => RecordingRefusals(() => ReadStoredResultAsync(context, cancellationToken));

    private Task<Connection<T>> ReadStoredResultAsync(IResolverContext context, CancellationToken cancellationToken)
    {
        var selection = context.GetSelectedField();
        var arguments = context.Selection.Field.Arguments;

        if ((arguments.ContainsField("last") && context.ArgumentValue<int?>("last") is not null)
            || (arguments.ContainsField("before") && context.ArgumentValue<string?>("before") is not null))
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The pages of this field are read forward only: use `first` / `after`.")
                .SetCode(AthenaErrorCodes.InvalidCursor)
                .Build());
        }

        var first = context.ArgumentValue<int?>("first");
        var after = context.ArgumentValue<string?>("after");
        var includeItems = selection.IsSelected("edges") || selection.IsSelected("nodes") || selection.IsSelected("pageInfo");
        var includeTotalCount = selection.IsSelected("totalCount");
        var deferred = IsCountDeferred(context);

        return RecordingRefusals(() => ReadStoredResultAsync(first, after, includeItems, includeTotalCount, deferred, cancellationToken));
    }

    /// <inheritdoc cref="ToStoredResultConnectionAsync(IResolverContext, CancellationToken)"/>
    public Task<Connection<T>> ToStoredResultConnectionAsync(
        int? first,
        string? after,
        bool includeItems = true,
        bool includeTotalCount = false,
        CancellationToken cancellationToken = default)
        => RecordingRefusals(() => ReadStoredResultAsync(first, after, includeItems, includeTotalCount, deferred: false, cancellationToken));

    private async Task<Connection<T>> ReadStoredResultAsync(
        int? first,
        string? after,
        bool includeItems,
        bool includeTotalCount,
        bool deferred,
        CancellationToken cancellationToken)
    {
        if (_runner is not IAthenaStoredResultRunner reader)
        {
            throw new NotSupportedException(
                $"{_runner.GetType().Name} cannot read stored results: it does not implement {nameof(IAthenaStoredResultRunner)}.");
        }

        RefuseDryRun();

        // The cursor names a query of Athena: an unsigned one would let a client read the result of any query.
        var signingKey = _options.CursorKeys
            ?? throw new InvalidOperationException(
                $"Stored-result paging needs {nameof(AthenaOptions)}.{nameof(AthenaOptions.CursorSigningKey)}.");

        if (first is < 0)
        {
            throw AthenaException.Create("`first` must not be negative.");
        }

        var size = PageSize(first, "first");

        // The query runs once for all pages.
        var query = BoundOffset(_query with { Take = Math.Min(_query.Take ?? _options.StoredResultMaxRows, _options.StoredResultMaxRows) });

        EnsurePartitionFilter();
        EnsureDistinct(query);

        // A cursor is valid for the statement it was issued for: the same columns, filter, row filters and order.
        var statement = Prepare(query.ToSql());
        // The values of a default may have changed since the first page (GQL-13): the cursor does not depend on them.
        var issuedFor = query.DefaultPredicates.Count == 0
            ? statement
            : Prepare((query with { Predicates = [.. query.BoundPredicates.Select(p => p.StartsWith("default:", StringComparison.Ordinal) ? "true" : p)], InLists = [] }).ToSql());
        // ... and for the principal it was issued to: with access by IAM two principals send the same text.
        var binding = string.Join(
            '\u001f',
            [
                issuedFor.Sql,
                .. issuedFor.Parameters,
                .. query.DefaultPredicates.Select(d => $"default:{d.Columns}"),
                statement.WorkGroup ?? string.Empty,
                .. Owner(statement.Principal)
            ]);

        var position = after is null ? null : AthenaStoredResultCursor.Decode(after, signingKey, binding);

        if (position is not null
            && _options.StoredResultLifetime is { } lifetime
            && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(position.Created) > lifetime)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The cursor has expired. Request the first page again.")
                .SetCode(AthenaErrorCodes.InvalidCursor)
                .Build());
        }

        var countTask = ReadTotalAsync(includeTotalCount && !deferred, cancellationToken);
        var rows = new List<IReadOnlyList<string?>>();
        var cursors = new List<AthenaStoredResultCursor>();
        IReadOnlyList<string> columns = [];
        IReadOnlyList<AthenaColumnInfo>? columnInfo = null;
        var hasNextPage = false;

        if (includeItems)
        {
            if (position is null)
            {
                var statistics = (await GuardAsync(
                    statement,
                    async guarded => new AthenaResultSet([], [], await reader.StartAsync(guarded, cancellationToken)),
                    cancellationToken,
                    rowsKnown: false)).Statistics!;

                position = new AthenaStoredResultCursor(
                    statistics.QueryExecutionId,
                    Token: null,
                    Math.Clamp(size, 1, AthenaResultPage.MaxRows),
                    Index: 0,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }

            // The rows the client gets are read here, page by page: each call that reads some is an entry of its own.
            var audited = _scope is { IsAudited: true } && _options.AuditDetail != AthenaAuditDetail.Off;
            var started = audited ? _scope!.Time.GetUtcNow() : default;
            var tick = audited ? _scope!.Time.GetTimestamp() : 0;
            var queryExecutionId = position.QueryExecutionId;

            try
            {
                while (true)
                {
                    var page = await ReadPageAsync(
                        reader,
                        statement,
                        position.QueryExecutionId,
                        position.Token,
                        position.MaxRows,
                        cancellationToken);
                    var pageRows = page.Result.Rows;
                    var index = position.Index;

                    columns = page.Result.Columns;
                    columnInfo = page.Result.ColumnInfo;

                    for (; index < pageRows.Count && rows.Count < size; index++)
                    {
                        rows.Add(pageRows[index]);

                        // The cursor of a row is the place right after it. After the last row of a call that is
                        // the next call, so that continuing there does not read this one again.
                        cursors.Add(index == pageRows.Count - 1 && page.NextToken is not null
                            ? Next(position, page.NextToken, size)
                            : position with { Index = index + 1 });
                    }

                    if (rows.Count >= size)
                    {
                        // After a call that ended exactly here Athena may still have nothing: the next page is empty then.
                        hasNextPage = index < pageRows.Count || page.NextToken is not null;
                        break;
                    }

                    if (page.NextToken is null)
                    {
                        break;
                    }

                    position = Next(position, page.NextToken, size - rows.Count);
                }
            }
            catch (Exception ex) when (audited)
            {
                _scope!.MarkRecorded(ex);
                await _scope.WriteAuditAsync(
                    FailedEntry(statement, ex, handedOver: true, started, tick) with { Kind = AthenaAuditKind.ResultPage, QueryExecutionId = queryExecutionId },
                    mayFail: false);
                throw;
            }

            if (audited)
            {
                await _scope!.WriteAuditAsync(
                    CreateEntry(statement, started, tick) with
                    {
                        Kind = AthenaAuditKind.ResultPage,
                        Outcome = AthenaAuditOutcome.Succeeded,
                        QueryExecutionId = queryExecutionId,
                        Rows = rows.Count,
                        Columns = columns
                    },
                    mayFail: true);
            }
        }

        var items = AthenaRowMapper.Map<T>(new AthenaResultSet(columns, rows) { ColumnInfo = columnInfo }, _options, _query.Joins);
        var edges = items
            .Select((item, i) => new Edge<T>(item, cursors[i].Encode(signingKey, binding)))
            .ToArray();

        var total = await countTask;

        return Counted(
            new Connection<T>(
                edges,
                new ConnectionPageInfo(hasNextPage, hasPreviousPage: after is not null, edges.FirstOrDefault()?.Cursor, edges.LastOrDefault()?.Cursor),
                total.Count),
            total.Capped,
            deferred);
    }

    private static AthenaStoredResultCursor Next(AthenaStoredResultCursor position, string token, int rows)
        => position with { Token = token, MaxRows = Math.Clamp(rows, 1, AthenaResultPage.MaxRows), Index = 0 };

    // The cursor holds the values the rows were read with, so the rows are sorted by the same values.
    private AthenaSortItem ToCursorKey(AthenaSortItem item)
    {
        item = item with { IsDistinct = _query.IsDistinct };

        if (!item.MayBeNan
            || (item.Column.NonFiniteNumberHandling ?? _options.NonFiniteNumberHandling) != AthenaNonFiniteHandling.UseNull)
        {
            return item;
        }

        if (!item.Column.IsNullable
            && (item.Column.NullHandling ?? _options.NullHandling) == AthenaNullHandling.UseDefault)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage(
                    $"Pages cannot be ordered by `{item.Column.Property.Name}`: NaN and infinity in it are replaced "
                    + "with the default value of the property, which the order of the rows does not follow. "
                    + "Make the property nullable or order by another field.")
                .SetCode(AthenaErrorCodes.InvalidCursor)
                .Build());
        }

        return item with { NonFiniteAsNull = true };
    }

    private AthenaColumn[] GetDistinctKey()
    {
        var selected = AthenaEntityMap.For<T>().RowColumns
            .Select(c => _query.MaskedColumns.GetValueOrDefault(c.Name) ?? c)
            // The item of an array that is cut, or of a row of which some fields are read, differs from the plain one (TYPE-03).
            .Where(c => _query.Columns.Contains(c.SelectSql)
                || (c.Kind == AthenaColumnKind.Json && _query.Columns.Any(item => item.EndsWith($" AS {c.Alias}", StringComparison.Ordinal))))
            .ToArray();

        if (selected.FirstOrDefault(c => c.Kind != AthenaColumnKind.Scalar) is { } complex)
        {
            throw InvalidDistinct(
                $"Pages of distinct rows are ordered by all selected fields, and `{complex.Property.Name}` "
                + "is an array, an object or a binary value that cannot be part of a cursor.");
        }

        // A cursor holds the value of each of them, and a row of one subtype has none of a column of another (GQL-10).
        if (selected.FirstOrDefault(c => !c.Property.DeclaringType!.IsAssignableFrom(typeof(T))) is { } narrow)
        {
            throw InvalidDistinct(
                $"Pages of distinct rows are ordered by all selected fields, and `{narrow.Property.Name}` "
                + "is a field of a subtype only, which cannot be part of a cursor.");
        }

        return selected;
    }

    /// <summary>
    /// Counts the rows; with <see cref="AthenaOptions.MaxTotalCount"/> no more than that many.
    /// </summary>
    public override async ValueTask<int> CountAsync(CancellationToken cancellationToken = default)
        => (await RecordingRefusals(() => ReadCountAsync(cancellationToken))).Count;

    // Capped: there are more rows than the limit, and the count is the limit.
    private async Task<(int Count, bool Capped)> ReadCountAsync(CancellationToken cancellationToken)
    {
        EnsurePartitionFilter();
        EnsureDistinct(_query);

        var cap = _options.MaxTotalCount;
        var result = await RunAsync(cap is { } n ? _query with { CountCap = n } : _query, count: true, cancellationToken);
        // A dry run has no rows to count.
        var count = result.Rows.Count == 0 && _scope is { DryRun: true } ? 0 : long.Parse(result.Rows[0][0]!, CultureInfo.InvariantCulture);

        return ToCappedTotal(count);
    }

    // The count of rows as `totalCount` holds it: with `MaxTotalCount` no more than that many, and then it says so.
    private (int Count, bool Capped) ToCappedTotal(long count)
        => _options.MaxTotalCount is { } limit && count > limit ? (limit, true) : (ToTotal(count), false);

    private static int ToTotal(long count)
    {
        if (count > int.MaxValue)
        {
            // Hot Chocolate declares counts and totalCount as Int.
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage(
                    $"The query has more rows than `totalCount` can hold ({int.MaxValue}). "
                    + "Narrow the filter or read the count through an aggregation, which returns a Long.")
                .SetCode(AthenaErrorCodes.ValueOutOfRange)
                .Build());
        }

        return (int)count;
    }

    // The count of a page: a failure of the statement is an audit entry like any other.
    private Task<(int Count, bool Capped)> ReadTotalAsync(bool include, CancellationToken cancellationToken)
        => include ? RecordingRefusals(() => ReadCountAsync(cancellationToken)) : Task.FromResult((0, false));

    /// <summary>
    /// Returns the SQL that <see cref="ToListAsync"/> sends to Athena.
    /// </summary>
    public override string Print()
        => PrestoSqlAntlrProcessor.ValidateAndOptimize(
            InPageOrder(Limit(Math.Min(_query.Take ?? _options.DefaultLimit, _options.MaxLimit)), paged: _query.Skip is not null).ToSql(),
            inspect: CheckSources);

    // The statement may read the table of the query and call what the server allows, nothing else.
    private void CheckSources(Antlr4.Runtime.Tree.IParseTree statement)
        => new AthenaSqlSourcePolicy(_query.Table, _options.SqlSources, _query.RelatedTables).Check(statement);

    // query is the one the statement was written from, when it is not the query of the executable.
    private AthenaStatement Prepare(string rawSql, bool ensureLength = true, AthenaQueryDefinition? query = null)
    {
        AthenaStatement statement;

        // Only a statement that may be cached or reused is looked at for what changes from run to run.
        var mayKeep = _options.CacheDuration > TimeSpan.Zero || _options.ResultReuseMaxAge > TimeSpan.Zero || _options.SnapshotCache;
        string? changing = null;
        var fixedSnapshots = false;
        IReadOnlyList<string>? tables = null;

        void Inspect(Antlr4.Runtime.Tree.IParseTree tree)
        {
            CheckSources(tree);

            if (mayKeep)
            {
                var sources = AthenaSqlSources.Read(tree);

                changing = sources.Functions.FirstOrDefault(_options.NondeterministicFunctions.Contains);
                fixedSnapshots = sources.ReadsFixedSnapshots;
                tables = [.. sources.Tables.Order(StringComparer.Ordinal)];
            }
        }

        try
        {
            statement = _options.UseExecutionParameters
                ? PrestoSqlAntlrProcessor.ValidateAndParameterize(rawSql, Inspect, _options.ParameterizeTypedLiterals)
                : PrestoSqlAntlrProcessor.ValidateAndOptimize(rawSql, inspect: Inspect);
        }
        catch (GraphQLException ex) when (!_options.IncludeErrorDetails && ex.Errors is [{ Code: AthenaErrorCodes.InvalidSql } refused])
        {
            // Why the statement was refused quotes parts of it: names of tables, columns and functions.
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The generated SQL was refused before it reached Athena.")
                .SetCode(AthenaErrorCodes.InvalidSql)
                .SetException(new AthenaQueryException(refused.Message))
                .Build());
        }

        if (ensureLength && !Fits(statement))
        {
            throw TooLarge(statement);
        }

        var total = _query.Timeout is { } timeout && !(_options.TotalTimeout is { } own && own != Timeout.InfiniteTimeSpan && own < timeout)
            ? timeout
            : _options.TotalTimeout;

        // A principal with a prefix of its own: Athena would hand back a result that lies under the prefix of another one.
        var principal = _scope?.Principal;
        var prefixed = principal is not null && _options.PrincipalOutputLocation is not null;

        // A result of now() or rand() is right for its own run only.
        var cacheDuration = changing is not null ? TimeSpan.Zero
            : AthenaMaxAge.Age(_scope is null ? _options.CacheDuration : _scope.NarrowAge(_options.CacheDuration), _query.MaxAge);

        // An expired result is served only as long as the shortest age the client accepts, whoever it was asked by. A statement that
        // is not cached (a changing function, a term of zero) has no window.
        var stale = AthenaMaxAge.Stale(_options.StaleWhileRevalidate, cacheDuration, AthenaMaxAge.Shortest(_scope?.MaxAge, _query.MaxAge));

        // The class the server gave the query, or a less urgent one the client chose (PERF-14); the workgroup of the class comes
        // after the one that was named for the query and before the one of the options.
        var (priority, priorityClass) = AthenaPriorities.Resolve(_options, _query.Priority ?? _options.Priority, _scope?.Priority);

        // The runner has the global options only: what the layers of this query say travels with the statement.
        return statement with
        {
            // The engine binds no parameters inside of EXPLAIN: the plan is asked for with the values in their places.
            Explainable = statement.Parameters.Count > 0 && _scope is { ExplainRequested: true }
                ? PrestoSqlAntlrProcessor.ValidateAndOptimize(rawSql)
                : null,
            WorkGroup = _query.WorkGroup ?? priorityClass?.WorkGroup ?? _options.WorkGroup,
            Priority = priority,
            OutputLocation = prefixed ? AthenaOutputLocation.Expand(_options.PrincipalOutputLocation!, principal!) : _options.OutputLocation,
            Timeout = _scope is null ? total : _scope.NarrowTimeout(total),
            QueryTimeout = _options.QueryTimeout,
            MaxRetries = _options.MaxRetries,
            ResultReuseMaxAge = changing is not null || prefixed ? TimeSpan.Zero
                : AthenaMaxAge.Reuse(_scope is null ? _options.ResultReuseMaxAge : _scope.NarrowReuse(_options.ResultReuseMaxAge), _query.MaxAge),
            CacheDuration = cacheDuration,
            StaleWhileRevalidate = stale,
            // The cache warmer asked for fresh results: they replace what the cache has (PERF-13).
            Revalidating = _scope is { WarmupRefresh: true },
            // Every table is read at a snapshot that was named: the result is the same whenever the statement runs (MIX-07).
            Immutable = changing is null && fixedSnapshots && (_options.SnapshotCache || cacheDuration > TimeSpan.Zero),
            Tables = tables,
            MaxScannedBytes = Smaller(_options.MaxScannedBytesPerQuery, _scope?.RemainingScanBudget),
            ScanEstimate = AthenaScanEstimate.For(query ?? _query, _options),
            // A layer may have lifted the limit.
            MaxResultBytes = _options.MaxResultBytes ?? long.MaxValue,
            ResultReader = _options.ResultReader,
            Attribution = Attribution(),
            // The path tells the fields of one request apart; a repeat of the request has the same ones.
            IdempotencyKey = _scope?.IdempotencyKey is { } idempotencyKey ? $"{idempotencyKey}\n{_origin?.Path}" : null,
            Principal = principal,
            Table = AthenaTableNames.Normalize(_query.Table),
            Field = _origin?.Field,
            Operation = _origin?.Operation,
            // The thresholds of the slow query log and the detail of the audit are those of this query, not of the global options (OBS-08).
            Watch = new AthenaQueryWatch(_options.SlowQueries, _options.AuditDetail, _origin, _query.Table)
        };
    }

    // Without a principal the binding of a cursor stays what it was.
    private static string[] Owner(string? principal) => principal is null ? [] : [principal];

    private static long? Smaller(long? first, long? second)
        => first is null ? second : second is null || first <= second ? first : second;

    private bool Fits(AthenaStatement statement)
        => Encoding.UTF8.GetByteCount(statement.Sql) + (statement.Attribution is { } comment ? Encoding.UTF8.GetByteCount(comment) + 1 : 0) <= _options.MaxQueryLength;

    // Who asked, for the history of queries of Athena; the runner writes it in front of the SQL.
    private string? Attribution()
        => _options.Attribution == AthenaAttribution.None
            ? null
            : AthenaAttributionComment.Create(
                _options.Attribution,
                _options.AttributionApplication,
                _origin?.Operation,
                _origin?.Field,
                _scope?.Principal,
                _origin?.User?.Identity?.Name,
                Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.TraceId.ToString() : null);

    private AthenaException TooLarge(AthenaStatement statement)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage(
                $"The query is {Encoding.UTF8.GetByteCount(statement.Sql)} bytes long, Athena accepts {_options.MaxQueryLength}. "
                + "Narrow the filter or pass fewer values.")
            .SetCode(AthenaErrorCodes.QueryTooLarge)
            .Build());

    // Runs the query, or the queries it has to be split into to fit the statement length of Athena.
    private async Task<AthenaResultSet> RunAsync(AthenaQueryDefinition query, bool count, CancellationToken cancellationToken)
    {
        // The result is kept by the snapshot it was read from (MIX-07).
        query = await PinForCacheAsync(query, cancellationToken);

        var statement = Prepare(count ? query.ToCountSql() : query.ToSql(), ensureLength: false, query);

        if (Fits(statement))
        {
            return await RunAsync(statement, cancellationToken);
        }

        var results = await Task.WhenAll(Split(query, count, statement).Select(part => RunAsync(part, cancellationToken)));

        if (count)
        {
            var total = results.Where(r => r.Rows.Count > 0 || _scope is not { DryRun: true }).Sum(r => long.Parse(r.Rows[0][0]!, CultureInfo.InvariantCulture));
            return new AthenaResultSet(results[0].Columns, [[total.ToString(CultureInfo.InvariantCulture)]]) { ColumnInfo = results[0].ColumnInfo };
        }

        // Every part was limited on its own.
        var rows = results.SelectMany(r => r.Rows);

        return new AthenaResultSet(results[0].Columns, [.. query.Take is { } take ? rows.Take(take) : rows]) { ColumnInfo = results[0].ColumnInfo };
    }

    /// <exception cref="GraphQLException">The query cannot be split, or a part with a single value is still too long.</exception>
    private AthenaStatement[] Split(AthenaQueryDefinition query, bool count, AthenaStatement statement)
    {
        var list = query.InLists.MaxBy(l => l.Values.Count);

        // The parts read different rows only when their values differ.
        var values = list?.Values.Distinct().ToArray() ?? [];

        if (list is null || values.Length < 2 || !CanSplit(query, count, list))
        {
            throw TooLarge(statement);
        }

        var parts = Math.Min(values.Length, Encoding.UTF8.GetByteCount(statement.Sql) / Math.Max(1, _options.MaxQueryLength) + 1);

        while (true)
        {
            var size = (values.Length + parts - 1) / parts;
            var statements = values
                .Chunk(size)
                .Select(chunk => query.WithValues(list, chunk))
                .Select(part => Prepare(count ? part.ToCountSql() : part.ToSql(), ensureLength: false, part))
                .ToArray();

            if (statements.All(Fits))
            {
                return statements;
            }

            if (size == 1)
            {
                throw TooLarge(statement);
            }

            parts = Math.Min(values.Length, parts * 2);
        }
    }

    // The rows of the parts are put together one after another: that has to be the result of the whole query.
    private static bool CanSplit(AthenaQueryDefinition query, bool count, AthenaInList list)
        => (!query.IsAggregate && query.GroupBy.Count == 0
                // A count by the groups the caller reads the rows by: a group is in one part only (HC-06).
                || query is { IsAggregate: true, IsGroupedByInList: true } && !count && GroupsBy(query, list))
            // Rows of different parts differ when the column of the list is among the compared ones.
            && (!query.IsDistinct || query.Columns.Contains(list.Column.SelectSql))
            && (count
                || (query.Skip is null or 0
                    && (query.IsGroupedByInList || query.SortOrder.Count + query.OrderByExpressions.Count == 0)));

    private static bool GroupsBy(AthenaQueryDefinition query, AthenaInList list)
        => (list.Columns ?? [list.Column]).All(column => query.GroupBy.Contains(column.Sql));

    private AthenaQueryDefinition Limit(int take) => _query with { Take = take };

    // Pages read by `skip` follow one another only in a fixed order. Without one of the client or the server the rows
    // are sorted by the key, distinct rows by what is selected; the engine picks the order for an entity without a key.
    // A list is a page when it has a `skip`, 0 included: a sort costs, and most lists are read whole or as a sample.
    private static AthenaQueryDefinition InPageOrder(AthenaQueryDefinition query, bool paged)
    {
        if (!paged || query.GroupLimit is not null)
        {
            return query;
        }

        if (query.IsAggregate)
        {
            return query.WithGroupKeysInOrder();
        }

        if (query.SortOrder.Count + query.OrderByExpressions.Count > 0)
        {
            return query;
        }

        var map = AthenaEntityMap.For<T>();
        IEnumerable<AthenaColumn> keys = query.IsDistinct
            ? map.RowColumns
                .Where(c => c.Kind == AthenaColumnKind.Scalar)
                .Where(c => query.Columns.Contains((query.MaskedColumns.GetValueOrDefault(c.Name) ?? c).SelectSql))
            // The rows of an unnested entity share a key: the position of the element in the array, or the element, tells them apart.
            : map.Keys.Append(map.OrdinalityColumn ?? map.ElementColumn).OfType<AthenaColumn>().Distinct();

        return query with { DefaultOrderBy = [.. keys.Select(column => query.ServerSortItem(column, descending: false))] };
    }

    private async Task<List<T>> ExecuteAsync(AthenaQueryDefinition query, CancellationToken cancellationToken)
    {
        EnsurePartitionFilter();
        EnsureDistinct(query);

        var result = await RunAsync(BoundOffset(query), count: false, cancellationToken);
        var items = AthenaRowMapper.Map<T>(result, _options, query.Joins);

        // The cursors of a page ordered by a field of a row hold the values the rows were ordered by (MIX-08).
        AthenaPathKeys.Attach(items, result, query.OrderBy);

        return items;
    }

    private Task<AthenaResultSet> RunAsync(AthenaStatement statement, CancellationToken cancellationToken)
        => GuardAsync(statement, guarded => _runner.ExecuteAsync(guarded, cancellationToken), cancellationToken);

    // Every statement of the executable runs through here. A request that asked for its statements (GQL-14) gets them, with
    // the plan where it may; a dry run stops here.
    private async Task<AthenaResultSet> GuardAsync(
        AthenaStatement statement,
        Func<AthenaStatement, Task<AthenaResultSet>> run,
        CancellationToken cancellationToken,
        bool rowsKnown = true)
    {
        // The lines written below this, by the runner and the cache too, say whose statement it is (OBS-09). The run of the cache
        // that is started below belongs to the caller that started it, and so does the refresh of an expired result.
        using var logScope = BeginLogScope(statement);

        var result = await GuardOnceAsync(statement, run, cancellationToken, rowsKnown);

        Refresh(statement, result);

        return result;
    }

    // The scope of the log lines of a statement: where it came from, the workgroup it runs in and, if the server wants it, the principal.
    private IDisposable? BeginLogScope(AthenaStatement statement)
        => _scope?.BeginLogScope(_origin, statement.WorkGroup, statement.Principal);

    // The call that reads a page of a stored result has no statement of its own below it: it gets the scope here.
    private async Task<AthenaResultPage> ReadPageAsync(
        IAthenaStoredResultRunner reader,
        AthenaStatement statement,
        string queryExecutionId,
        string? token,
        int maxRows,
        CancellationToken cancellationToken)
    {
        using var logScope = BeginLogScope(statement);

        return await reader.ReadAsync(queryExecutionId, token, maxRows, statement.Principal, cancellationToken);
    }

    // An expired result was served and the cache asks for a fresh one (PERF-12): the statement runs again outside of what the caller
    // waits for. It goes through the same guard as any statement of the request, so the budget, the quota of the principal and the audit
    // see it; what happens to it is not the business of the caller, the cache tells the listeners.
    private void Refresh(AthenaStatement statement, AthenaResultSet result)
    {
        if (!result.RefreshWanted)
        {
            return;
        }

        var refresh = statement with
        {
            Revalidating = true,
            IdempotencyKey = statement.IdempotencyKey is { } key ? $"{key}\nrefresh" : null
        };

        _ = Task.Run(async () =>
        {
            try
            {
                await AuditedAsync(refresh, guarded => _runner.ExecuteAsync(guarded, CancellationToken.None), CancellationToken.None, rowsKnown: true);
            }
            catch (Exception)
            {
                // The expired result stays until its window ends or the next refresh succeeds.
            }
        });
    }

    private async Task<AthenaResultSet> GuardOnceAsync(
        AthenaStatement statement,
        Func<AthenaStatement, Task<AthenaResultSet>> run,
        CancellationToken cancellationToken,
        bool rowsKnown)
    {
        if (_scope is not { ExplainAsked: true } scope)
        {
            return await AuditedAsync(statement, run, cancellationToken, rowsKnown);
        }

        scope.EnsureExplainAllowed();

        var full = scope.ExplainAccess == AthenaExplainAccess.Plan;
        var explanation = new Dictionary<string, object?>
        {
            ["field"] = _origin?.Path,
            ["sql"] = full ? statement.Sql : Redacted(statement.Sql),
            ["workGroup"] = statement.WorkGroup,
            ["executed"] = false
        };

        if (full && statement.Parameters.Count > 0)
        {
            explanation["parameters"] = statement.Parameters;
        }

        scope.AddExplanation(explanation);

        // The manifest of the statements (SEC-16) keeps what the reviewer needs of the statement and checks what the request alone decides:
        // how many statements it starts and whether the estimate of one fits the budget of the request. The statement is not sent.
        if (scope.Manifest is { } manifest)
        {
            manifest.Add(ManifestRecord(statement, explanation));
            scope.EnsureBudget();
            using var reservation = await scope.ReserveAsync(statement.ScanEstimate, cancellationToken);
        }

        if (full && scope.ExplainRequested)
        {
            await ExplainAsync(statement, explanation, cancellationToken);
        }

        if (scope.DryRun)
        {
            return new AthenaResultSet([], []);
        }

        var result = await AuditedAsync(statement, run, cancellationToken, rowsKnown);

        explanation["executed"] = true;
        explanation["queryExecutionId"] = result.Statistics?.QueryExecutionId;

        return result;
    }

    // The plan is a query of Athena of its own: it counts as one, and leaves an audit entry. It scans no data.
    private async Task ExplainAsync(AthenaStatement statement, Dictionary<string, object?> explanation, CancellationToken cancellationToken)
    {
        var plan = statement with
        {
            Sql = $"EXPLAIN {statement.Explainable ?? statement.Sql}",
            Parameters = [],
            CacheDuration = TimeSpan.Zero,
            ResultReuseMaxAge = TimeSpan.Zero,
            IdempotencyKey = null
        };

        try
        {
            var result = await AuditedAsync(plan, guarded => _runner.ExecuteAsync(guarded, cancellationToken), cancellationToken, rowsKnown: true);

            explanation["plan"] = string.Join(
                '\n',
                result.Rows
                    .Select(row => row[0])
                    // A first row that repeats the name of the column is a header.
                    .Where((line, i) => i > 0 || line != result.Columns.FirstOrDefault()));
        }
        catch (GraphQLException ex)
        {
            explanation["planError"] = ex.Errors[0].Exception?.Message ?? ex.Errors[0].Message;
        }
    }

    // What the manifest keeps of a statement: the text as the access of the request shows it, and the facts about its cost that are known
    // before it runs. `explanation` has the SQL and the parameters in the form the access allows.
    private AthenaManifestStatementRecord ManifestRecord(AthenaStatement statement, Dictionary<string, object?> explanation)
        => new(
            _origin?.Path,
            (string)explanation["sql"]!,
            explanation.TryGetValue("parameters", out var parameters) ? [.. (IReadOnlyList<string>)parameters!] : [],
            statement.WorkGroup,
            ManifestTables(statement),
            [.. _query.PartitionColumns.Order(StringComparer.Ordinal)],
            [.. _query.PartitionColumns.Where(_query.RestrictedColumns.Contains).Order(StringComparer.Ordinal)],
            _query.AllowFullScan,
            statement.ScanEstimate);

    private static IReadOnlyList<string> ManifestTables(AthenaStatement statement)
    {
        if (statement.Tables is { } known)
        {
            return known;
        }

        try
        {
            return [.. AthenaSqlSources.Read(statement.Sql).Tables.Order(StringComparer.Ordinal)];
        }
        catch (Exception)
        {
            return [];
        }
    }

    private void RefuseDryRun()
    {
        if (_scope is { DryRun: true })
        {
            _scope.EnsureExplainAllowed();

            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("A dry run is not available for results that are read later: streams, jobs and pages of stored results.")
                .SetCode(AthenaErrorCodes.ArgumentNotAllowed)
                .Build());
        }
    }

    // Leaves an audit entry for the statement: the one that ran, the one that failed and the one the gateway refused.
    private async Task<AthenaResultSet> AuditedAsync(
        AthenaStatement statement,
        Func<AthenaStatement, Task<AthenaResultSet>> run,
        CancellationToken cancellationToken,
        bool rowsKnown)
    {
        if (_scope is not { IsAudited: true } || _options.AuditDetail == AthenaAuditDetail.Off)
        {
            return await GuardCoreAsync(statement, run, null, cancellationToken);
        }

        var started = _scope.Time.GetUtcNow();
        var tick = _scope.Time.GetTimestamp();
        var handedOver = false;
        AthenaResultSet result;

        try
        {
            result = await GuardCoreAsync(statement, run, () => handedOver = true, cancellationToken);
        }
        catch (Exception ex)
        {
            // The error of the statement is the one to report, whatever happens to its entry.
            _scope.MarkRecorded(ex);
            await _scope.WriteAuditAsync(FailedEntry(statement, ex, handedOver, started, tick), mayFail: false);
            throw;
        }

        await _scope.WriteAuditAsync(SucceededEntry(statement, result, rowsKnown, started, tick), mayFail: true);

        return result;
    }

    private AthenaAuditEntry SucceededEntry(AthenaStatement statement, AthenaResultSet result, bool rowsKnown, DateTimeOffset started, long tick)
    {
        var statistics = result.Statistics;

        return CreateEntry(statement, started, tick) with
        {
            Outcome = AthenaAuditOutcome.Succeeded,
            QueryExecutionId = statistics?.QueryExecutionId,
            // A cached result did not touch Athena, a reused one did not scan anything.
            DataScannedInBytes = result is { FromCache: false, Statistics: { ReusedPreviousResult: false } fresh } ? fresh.DataScannedInBytes : 0,
            FromCache = result.FromCache,
            ReusedPreviousResult = statistics?.ReusedPreviousResult ?? false,
            Rows = rowsKnown ? result.Rows.Count : null,
            Columns = result.Columns,
            Statistics = result.FromCache ? null : statistics
        };
    }

    private AthenaAuditEntry FailedEntry(AthenaStatement statement, Exception exception, bool handedOver, DateTimeOffset started, long tick)
    {
        var entry = CreateEntry(statement, started, tick) with
        {
            // Before the hand-over it was the budget of the request or the quota that said no.
            Outcome = exception is OperationCanceledException ? AthenaAuditOutcome.Cancelled
                : handedOver ? AthenaAuditOutcome.Failed
                : AthenaAuditOutcome.Refused
        };

        if (exception is not GraphQLException { Errors: [{ } error, ..] })
        {
            return entry;
        }

        // The runner names the query it stopped or that failed in the extensions of its error.
        var extensions = error.Extensions;

        return entry with
        {
            ErrorCode = error.Code,
            Message = error.Message,
            QueryExecutionId = extensions is not null && extensions.TryGetValue("queryExecutionId", out var id) ? id as string : null,
            DataScannedInBytes = extensions is not null && extensions.TryGetValue("dataScannedInBytes", out var scanned) && scanned is long bytes ? bytes : 0
        };
    }

    // What every entry has in common: who asked, where the query came from and what the settings let it hold.
    private AthenaAuditEntry CreateEntry(AthenaStatement statement, DateTimeOffset started, long tick)
        => new()
        {
            Timestamp = started,
            Elapsed = _scope!.Time.GetElapsedTime(tick),
            Principal = statement.Principal,
            Revalidation = statement.Revalidating,
            Warmup = _scope.Warmup,
            User = _origin?.User,
            Operation = _origin?.Operation,
            OperationType = _origin?.OperationType,
            Field = _origin?.Field,
            Path = _origin?.Path,
            TraceId = Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.TraceId.ToString() : null,
            Table = _query.Table,
            WorkGroup = statement.WorkGroup,
            Priority = statement.Priority,
            SqlFactory = _options.AuditDetail switch
            {
                AthenaAuditDetail.Full => () => statement.Sql,
                AthenaAuditDetail.Redacted => () => Redacted(statement.Sql),
                _ => () => null
            },
            Parameters = _options.AuditDetail == AthenaAuditDetail.Full ? statement.Parameters : []
        };

    // A sink reads the statement when it likes, possibly on another thread: it never throws.
    private static string Redacted(string sql)
    {
        try
        {
            return PrestoSqlAntlrProcessor.Redact(sql);
        }
        catch (Exception)
        {
            return "<statement hidden: it could not be redacted>";
        }
    }

    // Checks the budget of the request and the quota of the principal before the statement starts
    // and counts what it has scanned against both. `starting` is called when the statement is handed over.
    private async Task<AthenaResultSet> GuardCoreAsync(
        AthenaStatement statement,
        Func<AthenaStatement, Task<AthenaResultSet>> run,
        Action? starting,
        CancellationToken cancellationToken)
    {
        if (_scope is null)
        {
            return await run(statement);
        }

        _scope.EnsureBudget();

        // Queries that run side by side divide what is left of the budget: each holds its estimate until it has
        // finished and may scan what the others do not hold.
        using var reservation = await _scope.ReserveAsync(statement.ScanEstimate, cancellationToken);

        if (reservation.Limit is { } limit)
        {
            statement = statement with { MaxScannedBytes = Smaller(_options.MaxScannedBytesPerQuery, limit) };
        }

        var quota = await _scope.EnsureQuotaAsync(cancellationToken);

        // The running query is stopped when it has scanned what is left of the quota.
        var stoppedByQuota = quota is not null && !(statement.MaxScannedBytes <= quota.RemainingBytes);

        if (stoppedByQuota)
        {
            statement = statement with { MaxScannedBytes = quota!.RemainingBytes };
        }

        AthenaResultSet result;

        try
        {
            starting?.Invoke();
            result = await run(statement);
        }
        catch (GraphQLException ex) when (ex.Errors is [{ Code: AthenaErrorCodes.ScanBudgetExceeded or AthenaErrorCodes.ResultTooLarge, Extensions: { } extensions }]
            && extensions.TryGetValue("dataScannedInBytes", out var scanned)
            && scanned is long bytes)
        {
            // What the stopped query, or the one with a result too large to read, has scanned is paid for and
            // counts against the request and the quota.
            _scope.RecordScanned(bytes);
            await _scope.ChargeAsync(bytes, extensions.TryGetValue("queryExecutionId", out var id) ? id as string : null);

            if (stoppedByQuota)
            {
                throw AthenaScanQuotaTracker.Exceeded(quota! with { UsedBytes = quota.UsedBytes + bytes });
            }

            throw;
        }

        _scope.Record(result, _origin?.Path);

        // A cached result did not touch Athena, a reused one did not scan anything.
        if (result is { FromCache: false, Statistics: { ReusedPreviousResult: false } statistics })
        {
            await _scope.ChargeAsync(statistics.DataScannedInBytes, statistics.QueryExecutionId);
        }

        return result;
    }
}

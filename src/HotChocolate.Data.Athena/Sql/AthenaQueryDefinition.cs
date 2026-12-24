using System.Text.RegularExpressions;
using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// The parts of a <c>SELECT</c> statement, already rendered as SQL fragments.
/// </summary>
public sealed partial record AthenaQueryDefinition
{
    /// <summary>The quoted table name.</summary>
    public required string Table { get; init; }

    /// <summary>The time travel clause of an Iceberg table: <c>FOR TIMESTAMP AS OF ...</c> or <c>FOR VERSION AS OF ...</c>.</summary>
    public string? TimeTravel { get; init; }

    /// <summary>
    /// <see cref="TimeTravel"/> is the moment of the request (<see cref="AthenaOptions.ConsistentRead"/>), not one the query asked
    /// for: the pages of a cursor read their own snapshot instead of it (MIX-06).
    /// </summary>
    internal bool IsRequestMoment { get; init; }

    /// <summary>The sampling clause: <c>TABLESAMPLE BERNOULLI (10)</c>. The engine wants it after <see cref="TimeTravel"/>.</summary>
    public string? Sample { get; init; }

    /// <summary>The workgroup to run in instead of the configured one.</summary>
    public string? WorkGroup { get; init; }

    /// <summary>The class of the query in the queue of the gateway (PERF-14), instead of the one the layers give.</summary>
    public string? Priority { get; init; }

    /// <summary>The time the query may take altogether, see <see cref="AthenaOptions.TotalTimeout"/>.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// The age of a result the query accepts (PERF-09), <c>null</c> for no say. It only shortens how long the gateway keeps
    /// the result (<see cref="AthenaOptions.CacheDuration"/>) and how old a result Athena may reuse
    /// (<see cref="AthenaOptions.ResultReuseMaxAge"/>); zero asks for fresh data.
    /// </summary>
    public TimeSpan? MaxAge { get; init; }

    /// <summary>The select items.</summary>
    public required IReadOnlyList<string> Columns { get; init; }

    /// <summary>The predicates of the <c>WHERE</c> clause, combined with <c>AND</c>.</summary>
    public IReadOnlyList<string> Predicates { get; init; } = [];

    /// <summary>The partition columns of the table, at least one of them has to be restricted.</summary>
    public IReadOnlyList<string> PartitionColumns { get; init; } = [];

    /// <summary>The partition columns every query has to restrict.</summary>
    public IReadOnlyList<string> RequiredPartitionColumns { get; init; } = [];

    /// <summary>The partition columns every query has to restrict with an equality or a list.</summary>
    public IReadOnlyList<string> EqualityPartitionColumns { get; init; } = [];

    /// <summary>
    /// The partition columns a range restricts only when it has both ends, with the widest range that counts
    /// (<c>null</c>: any width).
    /// </summary>
    public IReadOnlyDictionary<string, double?> BoundedPartitionColumns { get; init; } = new Dictionary<string, double?>();

    /// <summary>The bounds the filter gives the columns of <see cref="RestrictedColumns"/> it restricts by a range.</summary>
    public IReadOnlyDictionary<string, AthenaRangeBounds> RangeBounds { get; init; } = new Dictionary<string, AthenaRangeBounds>();

    /// <summary>The partition columns that are hashed into buckets: only an equality or a list restricts them.</summary>
    public IReadOnlyList<string> BucketPartitionColumns { get; init; } = [];

    /// <summary>The columns that are narrowed for every row of the result.</summary>
    public IReadOnlySet<string> RestrictedColumns { get; init; } = new HashSet<string>();

    /// <summary>The columns among <see cref="RestrictedColumns"/> that are narrowed to single values: <c>=</c> or <c>IN</c>.</summary>
    public IReadOnlySet<string> EqualityColumns { get; init; } = new HashSet<string>();

    /// <summary>
    /// How many values the columns of <see cref="EqualityColumns"/> are narrowed to: one for <c>=</c>, the distinct
    /// values of a list for <c>IN</c>, the fewest when several conditions narrow one column.
    /// </summary>
    public IReadOnlyDictionary<string, int> EqualityValueCounts { get; init; } = new Dictionary<string, int>();

    /// <summary>What the partition columns tell about the bytes a query scans, see <see cref="AthenaScanEstimate"/>.</summary>
    public IReadOnlyDictionary<string, AthenaPartitionScan> PartitionScans { get; init; } = new Dictionary<string, AthenaPartitionScan>();

    /// <summary>
    /// The columns the current user sees masked, by the name of the column: whatever the client asks of them
    /// is done with the masked value. The predicates of the server compare the real values.
    /// </summary>
    public IReadOnlyDictionary<string, AthenaColumn> MaskedColumns { get; init; } = new Dictionary<string, AthenaColumn>();

    /// <summary>Skips the partition check.</summary>
    public bool AllowFullScan { get; init; }

    /// <summary>The client could consent to a full scan with <c>fullScan: true</c> and did not: the partition check says so.</summary>
    internal bool FullScanOffered { get; init; }

    /// <summary>
    /// The client gave that consent (MIX-12): a default condition on a partition column (GQL-13) is not added, because the client
    /// asked for the rows without the filter by partition.
    /// </summary>
    internal bool FullScanConsented { get; init; }

    /// <summary>
    /// The bytes the subqueries of the filter by relations are expected to scan (SRC-08), added to the estimate of
    /// the query; <c>0</c> when nothing is known of them.
    /// </summary>
    internal long SubqueryScanBytes { get; init; }

    /// <summary>
    /// The tables the subqueries of the filter by relations read (SRC-08), as SQL. The check of the sources lets the
    /// statement read them, and only them, besides the table of the query.
    /// </summary>
    internal IReadOnlyList<string> RelatedTables { get; init; } = [];

    /// <summary>
    /// The to-one relations that the statement reads together with the row (SRC-09): each is a <c>LEFT JOIN</c> after the
    /// table, and its columns are select items. The count of the rows does not need them.
    /// </summary>
    internal IReadOnlyList<AthenaJoin> Joins { get; init; } = [];

    /// <summary>The grouping expressions.</summary>
    public IReadOnlyList<string> GroupBy { get; init; } = [];

    public AthenaGroupingMode GroupingMode { get; init; }

    /// <summary>
    /// The sets of keys the rows are grouped by at once, e.g. <c>(a, b), (a), ()</c>; each key is one of <see cref="GroupBy"/>.
    /// Instead of <see cref="GroupingMode"/>.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<string>>? GroupingSets { get; init; }

    /// <summary>The predicates of the <c>HAVING</c> clause, combined with <c>AND</c>.</summary>
    public IReadOnlyList<string> Having { get; init; } = [];

    /// <summary>
    /// Conditions over the select items of an aggregation, combined with <c>AND</c>. They are checked in an outer query,
    /// where the window functions of the items are computed already: <c>HAVING</c> cannot read them.
    /// </summary>
    public IReadOnlyList<string> GroupFilter { get; init; } = [];

    /// <summary>
    /// Reads only the newest row of every key: all predicates choose the rows to pick from, <see cref="AthenaLatestRows.Conditions"/>
    /// are checked on the row that was picked.
    /// </summary>
    public AthenaLatestRows? Latest { get; init; }

    /// <summary>
    /// The array whose elements are read as rows: every row of the table is read once for each element, and the elements are
    /// grouped by <see cref="ElementAlias"/>.
    /// </summary>
    public AthenaUnnest? Unnest { get; init; }

    /// <summary>The clause that reads a table as it was at <paramref name="moment"/>.</summary>
    internal static string TimeTravelAt(DateTimeOffset moment)
        => "FOR TIMESTAMP AS OF TIMESTAMP "
            + $"'{moment.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)} UTC'";

    /// <summary>The rows come from a query of the server, not from a table (SRC-11).</summary>
    internal bool IsDerived => Table.StartsWith('(');

    /// <summary>The name the elements of <see cref="Unnest"/> are known by.</summary>
    public const string ElementAlias = "\"athena_e\"";

    /// <summary>The name the positions of the elements of <see cref="Unnest"/> are known by, see <see cref="AthenaUnnest.Ordinality"/> (SRC-23).</summary>
    public const string OrdinalityAlias = "\"athena_o\"";

    /// <summary>The name of the number of a row among the rows of its key, see <see cref="Latest"/>.</summary>
    public const string LatestRank = "\"athena_latest\"";

    /// <summary>The select items are aggregate functions, even without <see cref="GroupBy"/>.</summary>
    public bool IsAggregate { get; init; }

    /// <summary>Fails when the result has more rows than the limit instead of cutting it off.</summary>
    public bool RequireComplete { get; init; }

    /// <summary>Removes duplicate rows.</summary>
    public bool IsDistinct { get; init; }

    /// <summary>
    /// The count stops after this many rows: <see cref="ToCountSql"/> reads one row more and no further.
    /// <c>null</c> counts them all.
    /// </summary>
    public int? CountCap { get; init; }

    /// <summary>The name of the select item that carries the number of all rows, see <see cref="CountInSelect"/>.</summary>
    public const string TotalAlias = "athena_total";

    /// <summary>
    /// Selects <c>count(*) OVER ()</c> as <see cref="TotalAlias"/> beside the columns: the number of the rows the
    /// filter leaves, before the page is cut out of them.
    /// </summary>
    public bool CountInSelect { get; init; }

    /// <summary>
    /// The selected field with a resolver of its own that does not declare the columns it reads
    /// (<see cref="AthenaRequiresAttribute"/>): because of it all columns are selected.
    /// </summary>
    public string? UndeclaredField { get; init; }

    /// <summary>The sort items the client asked for in <c>order</c>, e.g. <c>"age" DESC</c>.</summary>
    public IReadOnlyList<AthenaSortItem> OrderBy { get; init; } = [];

    /// <summary>
    /// The sort items of the server that come first whatever the client asks: <see cref="OrderBy"/> only sorts the
    /// rows they leave in a tie. See <see cref="AthenaOptions.ForcedOrder"/>.
    /// </summary>
    public IReadOnlyList<AthenaSortItem> ForcedOrderBy { get; init; } = [];

    /// <summary>
    /// The sort items of the server for a client that does not sort: they stand in for an empty <see cref="OrderBy"/>.
    /// See <see cref="AthenaOptions.DefaultOrder"/>.
    /// </summary>
    public IReadOnlyList<AthenaSortItem> DefaultOrderBy { get; init; } = [];

    /// <summary>
    /// The order the rows are read in: <see cref="ForcedOrderBy"/>, then <see cref="OrderBy"/> or, without it,
    /// <see cref="DefaultOrderBy"/>. A column is sorted by once, where it comes first. Distinct rows can only be
    /// sorted by selected columns: a default item that is not selected is left out.
    /// </summary>
    public IReadOnlyList<AthenaSortItem> SortOrder
    {
        get
        {
            if (ForcedOrderBy.Count == 0 && DefaultOrderBy.Count == 0)
            {
                return OrderBy;
            }

            var rest = OrderBy.Count > 0
                ? OrderBy
                : DefaultOrderBy.Where(o => !IsDistinct || Columns.Contains(o.SelectSql));
            var items = new List<AthenaSortItem>();

            foreach (var item in ForcedOrderBy.Concat(rest))
            {
                // The lower case of a column and the column itself are two keys: the second tells the ties of the first apart (FLT-20).
                if (items.All(o => o.Column.Name != item.Column.Name || o.IgnoreCase != item.IgnoreCase))
                {
                    items.Add(item);
                }
            }

            return items;
        }
    }


    /// <summary>Sort items that are not columns of the entity, e.g. <c>count(*) DESC</c>. They follow <see cref="OrderBy"/>.</summary>
    public IReadOnlyList<string> OrderByExpressions { get; init; } = [];

    public int? Skip { get; init; }

    /// <summary>The upper bound for <see cref="Skip"/> instead of <see cref="AthenaOptions.MaxOffset"/>.</summary>
    public int? MaxOffset { get; init; }

    public int? Take { get; init; }

    /// <summary>The client arguments of the field have been read, so the argument policy has been applied.</summary>
    internal bool ClientArgumentsRead { get; init; }

    /// <summary>The columns of the entity that the filter of the client names, in any condition (GQL-13).</summary>
    internal IReadOnlySet<string> ClientFilterColumns { get; init; } = new HashSet<string>();

    /// <summary>
    /// The predicates among <see cref="Predicates"/> that are defaults: their values may change from one request to the next
    /// (the last day), so what a cursor is bound to names their columns instead of them.
    /// </summary>
    internal IReadOnlyList<(string Predicate, string Columns)> DefaultPredicates { get; init; } = [];

    /// <summary>The predicates as a cursor is bound to them, see <see cref="DefaultPredicates"/>.</summary>
    internal IEnumerable<string> BoundPredicates
        => Predicates.Select(p => DefaultPredicates.FirstOrDefault(d => d.Predicate == p).Columns is { } columns ? $"default:{columns}" : p);

    /// <summary>
    /// The lists of the server-side <c>WhereIn</c> predicates. A statement that is too long for Athena is split
    /// into several ones by the values of the longest list.
    /// </summary>
    public IReadOnlyList<AthenaInList> InLists { get; init; } = [];

    /// <summary>
    /// The caller groups the rows by the values of <see cref="InLists"/>: the order of the rows only matters
    /// among the rows of one value, so the query may be split although it is sorted.
    /// </summary>
    public bool IsGroupedByInList { get; init; }

    /// <summary>
    /// Limits the rows of every group instead of the rows of the whole result, see <see cref="AthenaGroupLimit"/>.
    /// <see cref="Skip"/> and <see cref="Take"/> still limit the whole result.
    /// </summary>
    public AthenaGroupLimit? GroupLimit { get; init; }

    /// <summary>
    /// Creates a query that selects all columns of <paramref name="map"/>.
    /// </summary>
    public static AthenaQueryDefinition Create(AthenaTable table, AthenaEntityMap map) => FromSource(table.ToSql(), map);

    /// <summary>
    /// Creates a query that selects all columns of <paramref name="map"/> from <paramref name="source"/>: a table as SQL,
    /// or a query of the server in parentheses (<see cref="AthenaSqlSource"/>).
    /// </summary>
    internal static AthenaQueryDefinition FromSource(string source, AthenaEntityMap map)
        => OfType(
            new()
            {
                Table = source,
                Columns = map.RowColumns.Select(c => c.SelectSql).ToArray(),
                PartitionColumns = map.RowColumns.Where(c => c.IsPartition).Select(c => c.Name).ToArray(),
                RequiredPartitionColumns = map.RowColumns.Where(c => c.IsRequiredPartition).Select(c => c.Name).ToArray(),
                EqualityPartitionColumns = map.RowColumns.Where(c => c.IsEqualityPartition).Select(c => c.Name).ToArray(),
                BucketPartitionColumns = map.RowColumns.Where(c => c.IsBucketPartition).Select(c => c.Name).ToArray(),
                // The rows of an entity that unnests an array are the rows of the table repeated for every element.
                Unnest = map.Unnest,
                BoundedPartitionColumns = map.RowColumns
                    .Where(c => c.IsBoundedPartition)
                    .ToDictionary(c => c.Name, c => c.MaxPartitionRange, StringComparer.OrdinalIgnoreCase),
                PartitionScans = map.RowColumns
                    .Where(c => c.IsPartition)
                    .ToDictionary(c => c.Name, c => new AthenaPartitionScan(c.PartitionScanEstimate, c.PartitionTransform), StringComparer.OrdinalIgnoreCase)
            },
            map);

    // The rows of a type of a hierarchy over one table are those whose discriminator says so (GQL-10).
    private static AthenaQueryDefinition OfType(AthenaQueryDefinition query, AthenaEntityMap map)
    {
        if (map.Hierarchy is not { } hierarchy || map.Discriminator is not { } column)
        {
            return query;
        }

        object?[] Stored(IEnumerable<object> values) => [.. values.Select(column.ToStored)];

        string Among(object?[] values) => values.Length == 1 ? column.EqualsSql(values[0]!) : column.InSql(values);

        // One subtype takes the rows of no other: what is left out are the values of the types that are not queried.
        if (hierarchy.Fallback is not null)
        {
            return hierarchy.Excluded.Count == 0
                ? query
                : query.AddPredicate($"({column.Sql} IS NULL OR NOT ({Among(Stored(hierarchy.Excluded))}))");
        }

        var values = Stored(hierarchy.Subtypes.SelectMany(s => s.Values));

        // All the types together are the whole table as far as its partitions go: only a narrower type restricts them.
        return hierarchy.Type == hierarchy.Root
            ? query.AddPredicate(Among(values))
            : query.AddPredicate(
                Among(values),
                [column.Name],
                [column.Name],
                equalityValueCounts: new Dictionary<string, int> { [column.Name] = values.Length });
    }

    /// <summary>
    /// Adds a predicate. <paramref name="restrictedColumns"/> are the columns it narrows for the whole query,
    /// <paramref name="equalityColumns"/> those of them it narrows to single values: as many as
    /// <paramref name="equalityValueCounts"/> says, one when it does not name the column.
    /// </summary>
    public AthenaQueryDefinition AddPredicate(
        string predicate,
        IEnumerable<string>? restrictedColumns = null,
        IEnumerable<string>? equalityColumns = null,
        IReadOnlyDictionary<string, AthenaRangeBounds>? rangeBounds = null,
        IReadOnlyDictionary<string, int>? equalityValueCounts = null)
        => this with
        {
            EqualityValueCounts = equalityColumns is null
                ? EqualityValueCounts
                : Fewest(EqualityValueCounts, equalityColumns.Select(c => (c, equalityValueCounts?.GetValueOrDefault(c) is > 0 and var n ? n : 1))),
            RangeBounds = rangeBounds is null or { Count: 0 } ? RangeBounds : Merge(RangeBounds, rangeBounds),
            Predicates = [.. Predicates, predicate],
            RestrictedColumns = restrictedColumns is null
                ? RestrictedColumns
                : new HashSet<string>(RestrictedColumns.Concat(restrictedColumns), StringComparer.OrdinalIgnoreCase),
            EqualityColumns = equalityColumns is null
                ? EqualityColumns
                : new HashSet<string>(EqualityColumns.Concat(equalityColumns), StringComparer.OrdinalIgnoreCase)
        };

    /// <summary>
    /// Picks the row with the newest <paramref name="order"/> for every value of <paramref name="key"/>, e.g. the current
    /// state of every record of a table that stores each of its changes.
    /// </summary>
    /// <exception cref="InvalidOperationException">The rows are picked already.</exception>
    public AthenaQueryDefinition LatestBy(AthenaColumn key, AthenaColumn order, bool descending)
        => Latest is null
            ? this with { Latest = new AthenaLatestRows([key.Sql], [$"{order.Sql} {(descending ? "DESC" : "ASC")}"], []) }
            : throw new InvalidOperationException("The rows are picked by `LatestBy` already.");

    /// <summary>Adds a column to the key of <see cref="LatestBy"/>: the rows of a composite key.</summary>
    public AthenaQueryDefinition LatestKey(AthenaColumn key)
        => Latest is { } latest
            ? this with { Latest = latest with { Keys = [.. latest.Keys, key.Sql] } }
            : throw new InvalidOperationException("`LatestKey` follows `LatestBy`.");

    /// <summary>Adds a column that orders the rows of a key when the ones before it are equal.</summary>
    public AthenaQueryDefinition LatestThenBy(AthenaColumn order, bool descending)
        => Latest is { } latest
            ? this with { Latest = latest with { Order = [.. latest.Order, $"{order.Sql} {(descending ? "DESC" : "ASC")}"] } }
            : throw new InvalidOperationException("`LatestThenBy` follows `LatestBy`.");

    /// <summary>Keeps the picked rows that satisfy <paramref name="condition"/>, e.g. the ones that are not deleted.</summary>
    public AthenaQueryDefinition WhereLatest(string condition)
        => Latest is { } latest
            ? this with { Latest = latest with { Conditions = [.. latest.Conditions, condition] } }
            : throw new InvalidOperationException("`WhereLatest` follows `LatestBy`.");

    /// <summary>Adds <c>column = value</c>, or <c>column IS NULL</c>.</summary>
    public AthenaQueryDefinition WhereEquals(AthenaColumn column, object? value)
        => column.ToStored(value) is not { } stored
            ? AddPredicate($"{column.Sql} IS NULL")
            : AddPredicate(column.EqualsSql(stored), [column.Name], [column.Name]);

    /// <summary>
    /// Adds <c>column IN (values)</c>. Nothing is in an empty list, <c>null</c> in the list matches a missing value.
    /// </summary>
    public AthenaQueryDefinition WhereIn(AthenaColumn column, IReadOnlyCollection<object?> values)
        => WhereInStored(column, column.Converter is null ? values : [.. values.Select(column.ToStored)]);

    // The values are the ones the column holds.
    private AthenaQueryDefinition WhereInStored(AthenaColumn column, IReadOnlyCollection<object?> values)
        => AddPredicate(
            column.InSql(values),
            [column.Name],
            IsValueList(values) ? [column.Name] : null,
            equalityValueCounts: new Dictionary<string, int> { [column.Name] = values.Distinct().Count() }) with
        {
            InLists = [.. InLists, new AthenaInList(column, [.. values], Predicates.Count)]
        };

    /// <summary>
    /// Adds <c>(a, b) IN ((1, 'x'), (2, 'y'))</c>, the rows whose columns equal the values of one of the <paramref name="tuples"/>
    /// together (SRC-12). A tuple with a missing value matches nothing. A partition column of the tuple is narrowed by a
    /// condition of its own as well, which the engine can prune by.
    /// </summary>
    internal AthenaQueryDefinition WhereInTuples(IReadOnlyList<AthenaColumn> columns, IReadOnlyCollection<AthenaKeyTuple> tuples)
    {
        var rows = tuples.Where(t => !t.HasNull).ToArray();

        return AddPredicate(
            AthenaKeyTuple.InSql(columns, rows),
            columns.Select(c => c.Name),
            rows.Length > 0 ? columns.Select(c => c.Name) : null,
            equalityValueCounts: columns.Select((c, i) => (c.Name, rows.Select(r => r.Values[i]).Distinct().Count())).ToDictionary()) with
        {
            InLists = [.. InLists, new AthenaInList(columns[0], [.. tuples], Predicates.Count) { Columns = columns }]
        };
    }

    /// <summary>
    /// Adds a predicate written as an expression: <c>e => e.Day >= from &amp;&amp; e.Region != "x"</c>.
    /// The conditions joined with <c>&amp;&amp;</c> at the top restrict their columns for the partition check.
    /// </summary>
    /// <exception cref="NotSupportedException">A part of the predicate has no translation into SQL.</exception>
    public AthenaQueryDefinition Where<T>(System.Linq.Expressions.Expression<Func<T, bool>> predicate)
        => AthenaPredicateTranslator.Apply(this, predicate, AthenaEntityMap.For<T>());

    /// <summary>
    /// Adds <paramref name="predicate"/> unless the filter of the client names one of the columns it reads (GQL-13): the
    /// default for what the client says nothing about, the last day of a table partitioned by days. Like any server predicate
    /// it counts for the partition check.
    /// </summary>
    /// <exception cref="ArgumentException">The predicate reads no column of the entity.</exception>
    /// <exception cref="NotSupportedException">A part of the predicate has no translation into SQL.</exception>
    public AthenaQueryDefinition WhereByDefault<T>(System.Linq.Expressions.Expression<Func<T, bool>> predicate)
    {
        var columns = AthenaDefaultFilters.ColumnsOf(predicate, AthenaEntityMap.For<T>());

        if (columns.Count == 0)
        {
            throw new ArgumentException(
                $"`{predicate}` reads no column of {typeof(T).Name}: a default stands for the columns the client says nothing about.",
                nameof(predicate));
        }

        if (ClientFilterColumns.Overlaps(columns))
        {
            return this;
        }

        // The default stands for the partition the client did not name; the client who consented to read them all named none.
        if (FullScanConsented && columns.Any(column => PartitionColumns.Contains(column, StringComparer.OrdinalIgnoreCase)))
        {
            return this;
        }

        var filtered = Where(predicate);
        var named = string.Join(',', columns.Order(StringComparer.OrdinalIgnoreCase));

        return filtered with
        {
            DefaultPredicates = [.. DefaultPredicates, .. filtered.Predicates.Skip(Predicates.Count).Select(p => (p, named))]
        };
    }

    // Two lists of one column narrow it to the values both have: at most as many as the shorter one.
    private static Dictionary<string, int> Fewest(IReadOnlyDictionary<string, int> counts, IEnumerable<(string Column, int Count)> added)
    {
        var merged = new Dictionary<string, int>(counts, StringComparer.OrdinalIgnoreCase);

        foreach (var (column, count) in added)
        {
            merged[column] = merged.TryGetValue(column, out var existing) ? Math.Min(existing, count) : count;
        }

        return merged;
    }

    private static Dictionary<string, AthenaRangeBounds> Merge(
        IReadOnlyDictionary<string, AthenaRangeBounds> first,
        IReadOnlyDictionary<string, AthenaRangeBounds> second)
    {
        var merged = new Dictionary<string, AthenaRangeBounds>(first, StringComparer.OrdinalIgnoreCase);

        foreach (var (column, bounds) in second)
        {
            merged[column] = merged.TryGetValue(column, out var existing)
                ? existing.Narrow(bounds.Lower, lower: true).Narrow(bounds.Upper, lower: false)
                : bounds;
        }

        return merged;
    }

    // A list with a missing value also matches the rows without a partition value, an empty one matches nothing.
    private static bool IsValueList(IReadOnlyCollection<object?> values) => values.Count > 0 && values.All(v => v is not null);

    /// <summary>
    /// A sort item of the server: a masked column is sorted by its mask, like one the client sorts by.
    /// </summary>
    /// <exception cref="InvalidOperationException">The column cannot be sorted.</exception>
    public AthenaSortItem ServerSortItem(AthenaColumn column, bool descending, bool nullsFirst = false, bool ignoreCase = false)
    {
        if (column.Kind != AthenaColumnKind.Scalar)
        {
            throw new InvalidOperationException(
                $"`{column.Property.Name}` in the order of the server is an array, an object or a binary value, which cannot be sorted.");
        }

        // The server sorts by what it names: the policy for the client (SortIgnoreCase) does not bind it, the type of the column does.
        if (ignoreCase && !AthenaSortOperations.IsText(column))
        {
            throw new InvalidOperationException(
                $"`{column.Property.Name}` in the order of the server is not text: only text can be sorted ignoring case.");
        }

        return new AthenaSortItem(MaskedColumns.GetValueOrDefault(column.Name) ?? column, descending) { NullsFirst = nullsFirst, IgnoreCase = ignoreCase };
    }

    /// <summary>
    /// The groups of a page follow one another by what the client orders them by and then by their keys, which tell two groups apart: without
    /// them the engine may pick another order for every page, and the pages would overlap and skip groups. A key that the order has is kept
    /// where it is, with its own direction.
    /// </summary>
    internal AthenaQueryDefinition WithGroupKeysInOrder()
    {
        var keys = GroupBy
            .Where(key => OrderByExpressions.All(item => item != key && !item.StartsWith($"{key} ", StringComparison.Ordinal)))
            .Select(key => $"{key} ASC");

        return this with { OrderByExpressions = [.. OrderByExpressions, .. keys] };
    }

    /// <summary>Takes the order of the server from <see cref="AthenaOptions.DefaultOrder"/> and <see cref="AthenaOptions.ForcedOrder"/>.</summary>
    /// <exception cref="InvalidOperationException">The order names what is not a column of <paramref name="entityType"/>.</exception>
    internal AthenaQueryDefinition WithServerOrder(string? defaultOrder, string? forcedOrder, Type entityType)
        => this with
        {
            DefaultOrderBy = defaultOrder is null ? DefaultOrderBy : ParseOrder(defaultOrder, entityType),
            ForcedOrderBy = forcedOrder is null ? ForcedOrderBy : ParseOrder(forcedOrder, entityType)
        };

    // "Created DESC NULLS FIRST, Id": properties of the entity, each with an optional direction and place of NULL.
    private AthenaSortItem[] ParseOrder(string order, Type entityType)
    {
        if (string.IsNullOrWhiteSpace(order))
        {
            return [];
        }

        return order.Split(',').Select(text =>
        {
            var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 0)
            {
                throw new InvalidOperationException($"The order of the server `{order}` has an empty item.");
            }

            var words = parts.Skip(1).Select(word => word.ToUpperInvariant()).ToList();
            var descending = words is ["DESC", ..];

            if (words is ["ASC" or "DESC", ..])
            {
                words.RemoveAt(0);
            }

            var nullsFirst = words is ["NULLS", "FIRST", ..];

            if (words is ["NULLS", "FIRST" or "LAST", ..])
            {
                words.RemoveRange(0, 2);
            }

            var ignoreCase = words is ["IGNORE", "CASE"];

            if (ignoreCase)
            {
                words.RemoveRange(0, 2);
            }

            if (words.Count > 0)
            {
                throw new InvalidOperationException(
                    $"`{text.Trim()}` in the order of the server is not `Property`, then `ASC` or `DESC`, then `NULLS FIRST` or `NULLS LAST`, then `IGNORE CASE`.");
            }

            var column = AthenaEntityMap.For(entityType).Columns.FirstOrDefault(c => c.Property.Name.Equals(parts[0], StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"`{parts[0]}` in the order of the server is not a column of `{entityType.Name}`.");

            return ServerSortItem(column, descending, nullsFirst, ignoreCase);
        }).ToArray();
    }

    /// <summary>Renders <paramref name="list"/> with <paramref name="values"/> instead of its own values.</summary>
    public AthenaQueryDefinition WithValues(AthenaInList list, IReadOnlyCollection<object?> values)
        => this with
        {
            Predicates =
            [
                .. Predicates.Select((predicate, i) => i == list.Predicate ? list.Sql(values) : predicate)
            ],
            EqualityValueCounts = Fewest(
                EqualityValueCounts,
                list.Counts(values).Where(count => EqualityValueCounts.ContainsKey(count.Column)))
        };

    public string ToSql()
    {
        var sql = new PrestoSqlContext();

        if (GroupLimit is not null && !IsAggregate)
        {
            AppendLimitedGroups(sql);

            // The rows of each group in their order; the groups are put together by the caller.
            sql.Append($" ORDER BY {AthenaGroupLimit.RowNumber}");
            AppendSkipTake(sql);

            return sql.GetSql();
        }

        var order = SortOrder;
        var sortKeys = GetSortKeys(order);

        if (FiltersGroups)
        {
            sql.Append("SELECT * FROM (");
            AppendSelect(sql, sortKeys.Values.Select(key => $"{key.Sql} AS {key.Alias}"));
            sql.Append($") WHERE {string.Join(" AND ", GroupFilter)}");
        }
        else
        {
            AppendSelect(sql, sortKeys.Values.Select(key => $"{key.Sql} AS {key.Alias}"));
        }

        if (order.Count + OrderByExpressions.Count > 0)
        {
            // A select item hides the column of its name in ORDER BY: the expression of a partition date or of
            // a mask that is selected would read its own result there, so the item is sorted by instead.
            var items = order.Select((o, i)
                => sortKeys.TryGetValue(i, out var key) ? (o with { KeyAlias = key.Alias }).Sql
                    : (o.Column.Encoding is not null || o.Column.IsMasked || ReadsHidden(o.Column)) && Columns.Contains(o.SelectSql) ? (o with { UseAlias = true }).Sql
                    : o.Sql);

            var derived = GetDerivedKeys();

            sql.Append($" ORDER BY {string.Join(", ", items.Concat(OrderByExpressions.Select(o => UseDerivedKey(FiltersGroups ? UseSelectedName(o) : o, derived))))}");
        }

        AppendSkipTake(sql);

        return sql.GetSql();
    }

    private bool FiltersGroups => IsAggregate && GroupFilter.Count > 0;

    /// <summary>
    /// The condition on the groups makes the select an inner query, so what follows it sees the names the items are selected as and not the
    /// columns of the table: the key <c>"zone" AS "area"</c> is <c>"area"</c> there.
    /// </summary>
    private string UseSelectedName(string item)
    {
        foreach (var key in GroupBy)
        {
            if (item != key && !item.StartsWith(key + " ", StringComparison.Ordinal))
            {
                continue;
            }

            var selected = Columns.FirstOrDefault(column => column.StartsWith(key + " AS ", StringComparison.Ordinal));

            return selected is null ? item : selected[(key.Length + " AS ".Length)..] + item[key.Length..];
        }

        return item;
    }

    private void AppendSkipTake(PrestoSqlContext sql)
    {
        if (Skip is > 0)
        {
            sql.Append($" OFFSET {Skip}");
        }

        if (Take is not null)
        {
            sql.Append($" LIMIT {Take}");
        }
    }

    /// <summary>
    /// <c>SELECT * FROM (SELECT ..., row_number() OVER (PARTITION BY key ORDER BY ...) AS "athena_rn" FROM ...)
    /// WHERE "athena_rn" &lt;= n</c>. The number is not a property of the entity: the rows are mapped without it.
    /// </summary>
    private void AppendLimitedGroups(PrestoSqlContext sql, bool joins = true)
    {
        var limit = GroupLimit!;

        sql.Append("SELECT * FROM (");

        if (IsDistinct)
        {
            // Rows are numbered after they are made distinct, otherwise the number would make every row unique.
            // Over the distinct rows the columns are known by the names of their select items.
            var order = limit.Order
                .Where(o => Columns.Contains(o.SelectSql))
                .Select(o => (o with { KeyAlias = o.AliasKey }).Sql);

            sql.Append($"SELECT *, {RowNumber(limit.Keys.Select(k => k.Alias), order)} FROM (");
            AppendSelect(sql, joins: joins);
            sql.Append(")");
        }
        else
        {
            // In the window the names mean the columns of the table, whatever the select items are called.
            AppendSelect(sql, [RowNumber(limit.Keys.Select(k => k.Sql), limit.Order.Select(o => o.Sql))], joins);
        }

        var bounds = new List<string>();

        if (limit.Skip is > 0)
        {
            bounds.Add($"{AthenaGroupLimit.RowNumber} > {limit.Skip}");
        }

        if (limit.Take is not null)
        {
            bounds.Add($"{AthenaGroupLimit.RowNumber} <= {(long)(limit.Skip ?? 0) + limit.Take}");
        }

        sql.Append($"){(bounds.Count > 0 ? $" WHERE {string.Join(" AND ", bounds)}" : "")}");
    }

    private static string RowNumber(IEnumerable<string> keys, IEnumerable<string> order)
    {
        var items = order.ToArray();

        return $"row_number() OVER (PARTITION BY {string.Join(", ", keys)}"
            + $"{(items.Length > 0 ? $" ORDER BY {string.Join(", ", items)}" : "")}) AS {AthenaGroupLimit.RowNumber}";
    }

    /// <summary>
    /// Counts the rows <see cref="ToSql"/> returns without paging, for an aggregation these are the groups.
    /// </summary>
    public string ToCountSql()
    {
        var sql = new PrestoSqlContext();

        // One row more than the cap tells that there are more.
        var cap = CountCap is { } limit ? $" LIMIT {(long)limit + 1}" : string.Empty;

        if (GroupLimit is not null && !IsAggregate)
        {
            sql.Append("SELECT count(*) FROM (");
            AppendLimitedGroups(sql, joins: false);
            sql.Append(")");
        }
        else if (IsDistinct)
        {
            sql.Append("SELECT count(*) FROM (");
            AppendSelect(sql, joins: false);
            sql.Append($"{cap})");
        }
        else if (FiltersGroups)
        {
            // The condition reads the items of the groups, so they have to be computed.
            sql.Append("SELECT count(*) FROM (SELECT * FROM (");
            AppendSelect(sql, joins: false);
            sql.Append($") WHERE {string.Join(" AND ", GroupFilter)}{cap})");
        }
        else if (IsAggregate)
        {
            sql.Append($"SELECT count(*) FROM (SELECT {(GroupBy.Count > 0 ? "1" : "count(*)")}");
            AppendFromWhereGroupBy(sql, joins: false);
            sql.Append($"{cap})");
        }
        else if (CountCap is not null)
        {
            sql.Append("SELECT count(*) FROM (SELECT 1");
            AppendFromWhereGroupBy(sql, joins: false);
            sql.Append($"{cap})");
        }
        else
        {
            sql.Append("SELECT count(*)");
            AppendFromWhereGroupBy(sql, joins: false);
        }

        return sql.GetSql();
    }

    private void AppendSelect(PrestoSqlContext sql, IEnumerable<string>? sortKeys = null, bool joins = true)
    {
        var derived = GetDerivedKeys();
        var items = Columns.Select(c => UseDerivedKey(c, derived))
            .Concat(joins ? Joins.SelectMany(j => j.Items) : [])
            .Concat(sortKeys ?? [])
            .Concat(CountInSelect ? [$"count(*) OVER () AS {PrestoSqlFormatter.QuoteIdentifier(TotalAlias)}"] : []);

        sql.Append($"SELECT {(IsDistinct ? "DISTINCT " : "")}{string.Join(", ", items)}");
        AppendFromWhereGroupBy(sql, joins);
    }

    /// <summary>
    /// A computed column reads other columns by their names, and in <c>ORDER BY</c> the name of a column that is
    /// selected as an expression - a partition date, a mask, a value read as JSON - means that select item. Such
    /// a sort key is computed as a select item of its own, which no property is mapped to, and sorted by its name.
    /// </summary>
    private Dictionary<int, (string Sql, string Alias)> GetSortKeys(IReadOnlyList<AthenaSortItem> order)
    {
        var keys = new Dictionary<int, (string Sql, string Alias)>();

        // An aggregation is sorted by its own items.
        if (IsAggregate)
        {
            return keys;
        }

        for (var i = 0; i < order.Count; i++)
        {
            // The sort keys of distinct rows are select items already, but the lower case of one is not (FLT-20): DISTINCT wants
            // whatever the rows are sorted by in the select list, and the value that is read has to stay the plain one.
            var needed = IsDistinct ? order[i].IgnoreCase : ReadsHidden(order[i].Column) && !Columns.Contains(order[i].SelectSql);

            if (needed)
            {
                keys.Add(i, (order[i].KeySql, PrestoSqlFormatter.QuoteIdentifier($"athena_s{keys.Count + 1}")));
            }
        }

        return keys;
    }

    // A row is selected as JSON, and cut to the fields the request reads (TYPE-03): its select item is not the plain one.
    private bool ReadsHidden(AthenaColumn column)
        => column.Reads
            .Select(read => MaskedColumns.GetValueOrDefault(read.Column.Name) ?? read.Column)
            .Any(source => source.SelectSql != source.Alias
                && (Columns.Contains(source.SelectSql)
                    || (source.Kind == AthenaColumnKind.Json && Columns.Any(item => item.EndsWith($" AS {source.Alias}", StringComparison.Ordinal)))));

    /// <summary>
    /// <c>ROLLUP</c> and <c>CUBE</c> take nothing but column references. A key that is an expression - a time
    /// bucket, a computed or a masked column - is computed in a derived table and grouped by its name there.
    /// </summary>
    private (string Sql, string Alias)[] GetDerivedKeys()
        => GroupingMode == AthenaGroupingMode.Default && GroupingSets is null
            ? []
            : GroupBy
                .Where(key => !ColumnReference().IsMatch(key))
                .Distinct()
                .Select((key, i) => (key, PrestoSqlFormatter.QuoteIdentifier($"athena_g{i + 1}")))
                .ToArray();

    // A select item `key AS alias` and a sort item `key ASC` are written with the key first.
    private static string UseDerivedKey(string item, (string Sql, string Alias)[] derived)
    {
        foreach (var (key, alias) in derived)
        {
            if (item == key || item.StartsWith(key + " ", StringComparison.Ordinal))
            {
                return alias + item[key.Length..];
            }
        }

        // A window function and an expression over aggregates name the keys inside of themselves.
        if (derived.Length > 0)
        {
            return derived.Aggregate(item, (text, d) => text.Replace(d.Sql, d.Alias, StringComparison.Ordinal));
        }

        return item;
    }

    [GeneratedRegex("^\"(?:[^\"]|\"\")*\"$")]
    private static partial Regex ColumnReference();

    private void AppendFromWhereGroupBy(PrestoSqlContext sql, bool joins = true)
    {
        var derived = GetDerivedKeys();

        var from = Table;

        if (TimeTravel is not null)
        {
            from += $" {TimeTravel}";
        }

        if (Sample is not null)
        {
            from += $" {Sample}";
        }

        // A join of a to-one relation: it neither adds nor removes a row, so counting does without it.
        if (joins)
        {
            foreach (var join in Joins)
            {
                from += $" {join.Clause}";
            }
        }

        var where = Predicates.Count > 0 ? $" WHERE {string.Join(" AND ", Predicates)}" : string.Empty;

        if (Latest is { } latest)
        {
            // The rows are numbered within their key among the rows that satisfy the predicates, the first one is kept.
            var conditions = latest.Conditions.Select(c => $" AND {c}");
            var ranked = $"SELECT *, row_number() OVER (PARTITION BY {string.Join(", ", latest.Keys)} ORDER BY {string.Join(", ", latest.Order)}) AS {LatestRank} FROM {from}{where}";

            from = $"(SELECT * FROM ({ranked}) WHERE {LatestRank} = 1{string.Concat(conditions)})";
            where = string.Empty;
        }

        if (Unnest is { } unnest)
        {
            // The predicates read the columns of the row, the element only joins it.
            // With the position the engine numbers the elements from 1 in the order of the array (SRC-23).
            var (ordinality, names) = unnest.Ordinality
                ? (" WITH ORDINALITY", $"{ElementAlias}, {OrdinalityAlias}")
                : (string.Empty, ElementAlias);

            from += unnest.KeepEmpty
                ? $" LEFT JOIN UNNEST({unnest.Array}){ordinality} AS \"athena_u\"({names}) ON TRUE"
                : $" CROSS JOIN UNNEST({unnest.Array}){ordinality} AS \"athena_u\"({names})";
        }

        sql.Append(derived.Length > 0
            ? $" FROM (SELECT *, {string.Join(", ", derived.Select(d => $"{d.Sql} AS {d.Alias}"))} FROM {from}{where})"
            : $" FROM {from}{where}");

        if (GroupBy.Count > 0)
        {
            var keys = string.Join(", ", GroupBy.Select(key => UseDerivedKey(key, derived)));

            if (GroupingSets is { } sets)
            {
                var items = sets.Select(set => $"({string.Join(", ", set.Select(key => UseDerivedKey(key, derived)))})");

                sql.Append($" GROUP BY GROUPING SETS ({string.Join(", ", items)})");
            }
            else
            {
                sql.Append(GroupingMode switch
                {
                    AthenaGroupingMode.Rollup => $" GROUP BY ROLLUP ({keys})",
                    AthenaGroupingMode.Cube => $" GROUP BY CUBE ({keys})",
                    _ => $" GROUP BY {keys}"
                });
            }
        }

        if (Having.Count > 0)
        {
            sql.Append($" HAVING {string.Join(" AND ", Having)}");
        }
    }
}

/// <summary>An array read as rows, see <see cref="AthenaQueryDefinition.Unnest"/>.</summary>
/// <param name="Array">The expression of the array.</param>
/// <param name="KeepEmpty">A row whose array is empty or <c>NULL</c> is read once, with a <c>NULL</c> element.</param>
/// <param name="Ordinality">The elements are numbered from 1 (<c>WITH ORDINALITY</c>), the number is known by <see cref="AthenaQueryDefinition.OrdinalityAlias"/> (SRC-23).</param>
public sealed record AthenaUnnest(string Array, bool KeepEmpty, bool Ordinality = false);

/// <summary>
/// The rows that are read: the newest one of every key, see <see cref="AthenaQueryDefinition.Latest"/>.
/// </summary>
/// <param name="Keys">The expressions that make the key.</param>
/// <param name="Order">The sort items that put the newest row first.</param>
/// <param name="Conditions">The conditions the picked row has to satisfy.</param>
public sealed record AthenaLatestRows(IReadOnlyList<string> Keys, IReadOnlyList<string> Order, IReadOnlyList<string> Conditions);

/// <summary>
/// The ends of the range a filter restricts a column to; an end is <c>null</c> when the filter leaves it open.
/// </summary>
public sealed record AthenaRangeBounds(object? Lower, object? Upper)
{
    /// <summary>Takes <paramref name="value"/> as a bound when it is tighter than the one there is.</summary>
    public AthenaRangeBounds Narrow(object? value, bool lower)
    {
        if (value is null)
        {
            return this;
        }

        var current = lower ? Lower : Upper;

        if (current is IComparable comparable && current.GetType() == value.GetType())
        {
            var order = comparable.CompareTo(value);

            if (lower ? order >= 0 : order <= 0)
            {
                return this;
            }
        }

        return lower ? this with { Lower = value } : this with { Upper = value };
    }

    /// <summary>
    /// The width of the range: days for dates and for text that holds dates, the difference for numbers.
    /// <c>null</c> when an end is open or the width cannot be measured.
    /// </summary>
    public double? Width
        => (Lower, Upper) switch
        {
            (DateOnly from, DateOnly to) => to.DayNumber - from.DayNumber,
            (DateTime from, DateTime to) => (to - from).TotalDays,
            (DateTimeOffset from, DateTimeOffset to) => (to - from).TotalDays,
            (string from, string to) => ParseDate(from) is { } start && ParseDate(to) is { } end ? (end - start).TotalDays : null,
            (IConvertible from, IConvertible to) when IsNumber(from) && IsNumber(to)
                => to.ToDouble(System.Globalization.CultureInfo.InvariantCulture) - from.ToDouble(System.Globalization.CultureInfo.InvariantCulture),
            _ => null
        };

    /// <summary>
    /// The partitions the range reaches: days of a date or units of a number, both ends counted; hours, months or
    /// years with that transform of an Iceberg table. <c>null</c> when an end is open, the width cannot be
    /// measured, or the partition is a hash or a truncation, which a range does not narrow in a known way.
    /// </summary>
    internal long? Partitions(AthenaPartitionTransform transform)
    {
        if (transform is AthenaPartitionTransform.Month or AthenaPartitionTransform.Year)
        {
            if (AsDate(Lower) is not { } from || AsDate(Upper) is not { } to)
            {
                return null;
            }

            var months = (to.Year - from.Year) * 12 + to.Month - from.Month;

            return Math.Max(0, transform == AthenaPartitionTransform.Month ? months : to.Year - from.Year) + 1;
        }

        if (transform is AthenaPartitionTransform.Bucket or AthenaPartitionTransform.Truncate || Width is not { } width)
        {
            return null;
        }

        var units = Math.Max(0, transform == AthenaPartitionTransform.Hour ? width * 24 : width);

        // Hours are measured in days: five of them may come back as 4.999… hours.
        return units >= long.MaxValue / 2 ? long.MaxValue : (long)Math.Floor(units + 1e-9) + 1;
    }

    private static DateTime? AsDate(object? value)
        => value switch
        {
            DateOnly date => date.ToDateTime(TimeOnly.MinValue),
            DateTime time => time,
            DateTimeOffset time => time.UtcDateTime,
            string text => ParseDate(text),
            _ => null
        };

    private static bool IsNumber(IConvertible value)
        => value.GetTypeCode() is >= TypeCode.SByte and <= TypeCode.Decimal;

    private static DateTime? ParseDate(string text)
        => DateTime.TryParse(
            text,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var date)
                ? date
                : null;
}

/// <summary>
/// At most <paramref name="Take"/> rows, after the first <paramref name="Skip"/>, for every value of
/// <paramref name="Keys"/>: the rows of a group are numbered in the order of <paramref name="Order"/>.
/// </summary>
/// <param name="Keys">The columns that make a group, e.g. the key a relation is loaded by.</param>
/// <param name="Skip">The rows of each group to skip, <c>null</c> for none.</param>
/// <param name="Take">The rows of each group to return, <c>null</c> for all.</param>
/// <param name="Order">The order the rows of a group are numbered in; without it the engine picks the rows.</param>
public sealed record AthenaGroupLimit(IReadOnlyList<AthenaColumn> Keys, int? Skip, int? Take, IReadOnlyList<AthenaSortItem> Order)
{
    /// <summary>The name of the number of a row within its group.</summary>
    public const string RowNumber = "\"athena_rn\"";
}

/// <summary>
/// A <c>column IN (values)</c> predicate of the server.
/// </summary>
/// <param name="Column">The column.</param>
/// <param name="Values">The values, <c>null</c> stands for a missing value.</param>
/// <param name="Predicate">The index of the predicate in <see cref="AthenaQueryDefinition.Predicates"/>.</param>
public sealed record AthenaInList(AthenaColumn Column, IReadOnlyList<object?> Values, int Predicate)
{
    /// <summary>The columns of a list of tuples (<see cref="AthenaKeyTuple"/>), <c>null</c> for a list of values of <see cref="Column"/>.</summary>
    internal IReadOnlyList<AthenaColumn>? Columns { get; init; }

    internal string Sql(IReadOnlyCollection<object?> values)
        => Columns is null ? Column.InSql(values) : AthenaKeyTuple.InSql(Columns, values);

    /// <summary>How many values each column of the list is narrowed to by <paramref name="values"/>.</summary>
    internal IEnumerable<(string Column, int Count)> Counts(IReadOnlyCollection<object?> values)
        => Columns is null
            ? [(Column.Name, values.Distinct().Count())]
            : Columns.Select((c, i) => (c.Name, values.Cast<AthenaKeyTuple>().Where(t => !t.HasNull).Select(t => t.Values[i]).Distinct().Count()));
}

/// <summary>
/// An item of the <c>ORDER BY</c> clause.
/// </summary>
public sealed record AthenaSortItem(AthenaColumn Column, bool Descending)
{
    /// <summary>Puts <c>NULL</c> first. Athena puts it last in both directions by default.</summary>
    public bool NullsFirst { get; init; }

    /// <summary>
    /// Sorts <c>NaN</c> and infinity as <c>NULL</c>. Set for keyset pages over a column whose non-finite
    /// values are read as <c>null</c>: the cursor is built from the values that were read.
    /// </summary>
    public bool NonFiniteAsNull { get; init; }

    /// <summary>Sorts by a column of a relation that is joined to the rows (SRC-13): <see cref="Column"/> stands for its name in the join.</summary>
    internal bool IsJoined { get; init; }

    /// <summary>
    /// Sorts by a field of a row (MIX-01): the properties from the column of the entity down to the field, the column first.
    /// <see cref="Column"/> is the key that reads it. <c>null</c> for a column of the entity.
    /// </summary>
    internal IReadOnlyList<System.Reflection.PropertyInfo>? Path { get; init; }

    /// <summary>
    /// The column is one of a subtype of the queried type (MIX-11): the rows of the other types have no property for it and
    /// <c>NULL</c> in it, so the key of a cursor may be <c>null</c> and is read from the row only where its type has the property.
    /// </summary>
    internal bool IsOfSubtype { get; init; }

    /// <summary>
    /// Sorts text without regard to case, by <c>lower(column)</c> (FLT-20). The value of the column and the one a cursor holds stay as they
    /// are: the comparison of a cursor lowers both sides.
    /// </summary>
    public bool IgnoreCase { get; init; }

    /// <summary>Sorts by the select item of the column instead of its expression.</summary>
    internal bool UseAlias { get; init; }

    /// <summary>Sorts by the select item of this name, which holds <see cref="KeySql"/>.</summary>
    internal string? KeyAlias { get; init; }

    /// <summary>The expression the rows are sorted by.</summary>
    public string KeySql => IgnoreCase ? Lower(Column.Sql) : NonFiniteAsNull ? $"IF(is_finite({Column.Sql}), {Column.Sql})" : Column.Sql;

    /// <summary>The expression over the select item of the column, which holds the value as it is read.</summary>
    internal string AliasKey => IgnoreCase ? Lower(Column.Alias) : Column.Alias;

    internal static string Lower(string expression) => $"lower({expression})";

    /// <summary>The select item whose value equals <see cref="KeySql"/>.</summary>
    public string SelectSql => NonFiniteAsNull ? $"{KeySql} AS {Column.Alias}" : Column.SelectSql;

    /// <summary>
    /// The query is <c>SELECT DISTINCT</c>: whatever the rows are sorted by has to be a select item,
    /// see <see cref="SelectSql"/> and <see cref="NullRankSelectSql"/>.
    /// </summary>
    public bool IsDistinct { get; init; }

    public bool IsNullable => Column.IsNullable || NonFiniteAsNull || IsOfSubtype;

    /// <summary>
    /// The type the value of the key has in a cursor: the type of the property, and for a field of a row (MIX-08) one that may be
    /// <c>null</c>, because the row may be.
    /// </summary>
    internal Type ValueType
        => (Path is null && !IsOfSubtype) || Column.Property.PropertyType is not { IsValueType: true } type || Nullable.GetUnderlyingType(type) is not null
            ? Column.Property.PropertyType
            : typeof(Nullable<>).MakeGenericType(type);

    /// <summary>
    /// The value of the key of <paramref name="row"/>, the entity a cursor points at. A field of a row (MIX-08) is the one read from
    /// the select item of the query (<see cref="AthenaPathKeys"/>), else the one the properties from the column down to the field lead to.
    /// </summary>
    internal object? ReadValue(object row)
    {
        if (Path is null)
        {
            // A column of a subtype (MIX-11): the row is of a type that has the property, or has no value there.
            return IsOfSubtype && Column.Property.DeclaringType?.IsInstanceOfType(row) != true ? null : Column.Property.GetValue(row);
        }

        if (AthenaPathKeys.TryGet(row, Column.Name, out var value))
        {
            return value;
        }

        object? current = row;

        foreach (var property in Path)
        {
            if (current is null)
            {
                return null;
            }

            current = property.GetValue(current);
        }

        return current;
    }

    /// <summary>The key may be <c>NaN</c>, which the engine sorts after every number and compares to nothing.</summary>
    public bool MayBeNan
        => !NonFiniteAsNull
            && (Nullable.GetUnderlyingType(Column.StoredType) ?? Column.StoredType) is var type
            && (type == typeof(double) || type == typeof(float));

    // With NULLS FIRST the engine moves NaN to the other end of the numbers (Trino 435), which is not the
    // reverse of the default order. NULL is ranked by an expression of its own instead.
    private bool HasNullRank => NullsFirst && IsNullable && MayBeNan;

    /// <summary>The select item a distinct query needs to sort <c>NULL</c> first, or <c>null</c>.</summary>
    public string? NullRankSelectSql => IsDistinct && HasNullRank ? $"{KeySql} IS NULL AS {NullRankAlias}" : null;

    private string NullRankAlias => PrestoSqlFormatter.QuoteIdentifier(Column.Name + "$null");

    public string Sql
    {
        get
        {
            var direction = Descending ? "DESC" : "ASC";

            if (HasNullRank)
            {
                return $"{(IsDistinct ? NullRankAlias : $"{KeyAlias ?? KeySql} IS NULL")} DESC, {KeyAlias ?? KeySql} {direction}";
            }

            // Inside of ORDER BY the name of the column means the select item that replaced it.
            var key = KeyAlias ?? (UseAlias || (IsDistinct && NonFiniteAsNull) ? AliasKey : KeySql);

            return $"{key} {direction}{(NullsFirst && IsNullable ? " NULLS FIRST" : "")}";
        }
    }

    /// <summary>The item that sorts the same rows in the opposite order.</summary>
    public AthenaSortItem Reverse() => this with { Descending = !Descending, NullsFirst = !NullsFirst };
}

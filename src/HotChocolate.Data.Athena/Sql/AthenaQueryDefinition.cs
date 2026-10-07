using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// The parts of a <c>SELECT</c> statement, already rendered as SQL fragments.
/// </summary>
public sealed record AthenaQueryDefinition
{
    /// <summary>The quoted table name.</summary>
    public required string Table { get; init; }

    /// <summary>The time travel clause of an Iceberg table: <c>FOR TIMESTAMP AS OF ...</c> or <c>FOR VERSION AS OF ...</c>.</summary>
    public string? TimeTravel { get; init; }

    /// <summary>The sampling clause: <c>TABLESAMPLE BERNOULLI (10)</c>. The engine wants it after <see cref="TimeTravel"/>.</summary>
    public string? Sample { get; init; }

    /// <summary>The workgroup to run in instead of the configured one.</summary>
    public string? WorkGroup { get; init; }

    /// <summary>The time the query may take altogether, see <see cref="AthenaOptions.TotalTimeout"/>.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>The select items.</summary>
    public required IReadOnlyList<string> Columns { get; init; }

    /// <summary>The predicates of the <c>WHERE</c> clause, combined with <c>AND</c>.</summary>
    public IReadOnlyList<string> Predicates { get; init; } = [];

    /// <summary>The partition columns of the table, at least one of them has to be restricted.</summary>
    public IReadOnlyList<string> PartitionColumns { get; init; } = [];

    /// <summary>The columns that are narrowed for every row of the result.</summary>
    public IReadOnlySet<string> RestrictedColumns { get; init; } = new HashSet<string>();

    /// <summary>Skips the partition check.</summary>
    public bool AllowFullScan { get; init; }

    /// <summary>The grouping expressions.</summary>
    public IReadOnlyList<string> GroupBy { get; init; } = [];

    public AthenaGroupingMode GroupingMode { get; init; }

    /// <summary>The predicates of the <c>HAVING</c> clause, combined with <c>AND</c>.</summary>
    public IReadOnlyList<string> Having { get; init; } = [];

    /// <summary>The select items are aggregate functions, even without <see cref="GroupBy"/>.</summary>
    public bool IsAggregate { get; init; }

    /// <summary>Fails when the result has more rows than the limit instead of cutting it off.</summary>
    public bool RequireComplete { get; init; }

    /// <summary>Removes duplicate rows.</summary>
    public bool IsDistinct { get; init; }

    /// <summary>
    /// The selected field with a resolver of its own that does not declare the columns it reads
    /// (<see cref="AthenaRequiresAttribute"/>): because of it all columns are selected.
    /// </summary>
    public string? UndeclaredField { get; init; }

    /// <summary>The sort items, e.g. <c>"age" DESC</c>.</summary>
    public IReadOnlyList<AthenaSortItem> OrderBy { get; init; } = [];

    /// <summary>Sort items that are not columns of the entity, e.g. <c>count(*) DESC</c>. They follow <see cref="OrderBy"/>.</summary>
    public IReadOnlyList<string> OrderByExpressions { get; init; } = [];

    public int? Skip { get; init; }

    public int? Take { get; init; }

    /// <summary>
    /// Creates a query that selects all columns of <paramref name="map"/>.
    /// </summary>
    public static AthenaQueryDefinition Create(AthenaTable table, AthenaEntityMap map)
        => new()
        {
            Table = table.ToSql(),
            Columns = map.Columns.Select(c => c.SelectSql).ToArray(),
            PartitionColumns = map.Columns.Where(c => c.IsPartition).Select(c => c.Name).ToArray()
        };

    /// <summary>
    /// Adds a predicate. <paramref name="restrictedColumns"/> are the columns it narrows for the whole query.
    /// </summary>
    public AthenaQueryDefinition AddPredicate(string predicate, IEnumerable<string>? restrictedColumns = null)
        => this with
        {
            Predicates = [.. Predicates, predicate],
            RestrictedColumns = restrictedColumns is null
                ? RestrictedColumns
                : new HashSet<string>(RestrictedColumns.Concat(restrictedColumns), StringComparer.OrdinalIgnoreCase)
        };

    /// <summary>Adds <c>column = value</c>, or <c>column IS NULL</c>.</summary>
    public AthenaQueryDefinition WhereEquals(AthenaColumn column, object? value)
        => value is null
            ? AddPredicate($"{column.Sql} IS NULL")
            : AddPredicate(PrestoSqlFormatter.FormatEquals(column.Sql, value), [column.Name]);

    /// <summary>
    /// Adds <c>column IN (values)</c>. Nothing is in an empty list, <c>null</c> in the list matches a missing value.
    /// </summary>
    public AthenaQueryDefinition WhereIn(AthenaColumn column, IReadOnlyCollection<object?> values)
        => AddPredicate(PrestoSqlFormatter.FormatIn(column.Sql, values), [column.Name]);

    public string ToSql()
    {
        var sql = new PrestoSqlContext();
        AppendSelect(sql);

        if (OrderBy.Count + OrderByExpressions.Count > 0)
        {
            sql.Append($" ORDER BY {string.Join(", ", OrderBy.Select(o => o.Sql).Concat(OrderByExpressions))}");
        }

        if (Skip is > 0)
        {
            sql.Append($" OFFSET {Skip}");
        }

        if (Take is not null)
        {
            sql.Append($" LIMIT {Take}");
        }

        return sql.GetSql();
    }

    /// <summary>
    /// Counts the rows <see cref="ToSql"/> returns without paging, for an aggregation these are the groups.
    /// </summary>
    public string ToCountSql()
    {
        var sql = new PrestoSqlContext();

        if (IsDistinct)
        {
            sql.Append("SELECT count(*) FROM (");
            AppendSelect(sql);
            sql.Append(")");
        }
        else if (IsAggregate)
        {
            sql.Append($"SELECT count(*) FROM (SELECT {(GroupBy.Count > 0 ? "1" : "count(*)")}");
            AppendFromWhereGroupBy(sql);
            sql.Append(")");
        }
        else
        {
            sql.Append("SELECT count(*)");
            AppendFromWhereGroupBy(sql);
        }

        return sql.GetSql();
    }

    private void AppendSelect(PrestoSqlContext sql)
    {
        sql.Append($"SELECT {(IsDistinct ? "DISTINCT " : "")}{string.Join(", ", Columns)}");
        AppendFromWhereGroupBy(sql);
    }

    private void AppendFromWhereGroupBy(PrestoSqlContext sql)
    {
        sql.Append($" FROM {Table}");

        if (TimeTravel is not null)
        {
            sql.Append($" {TimeTravel}");
        }

        if (Sample is not null)
        {
            sql.Append($" {Sample}");
        }

        if (Predicates.Count > 0)
        {
            sql.Append($" WHERE {string.Join(" AND ", Predicates)}");
        }

        if (GroupBy.Count > 0)
        {
            var keys = string.Join(", ", GroupBy);

            sql.Append(GroupingMode switch
            {
                AthenaGroupingMode.Rollup => $" GROUP BY ROLLUP ({keys})",
                AthenaGroupingMode.Cube => $" GROUP BY CUBE ({keys})",
                _ => $" GROUP BY {keys}"
            });
        }

        if (Having.Count > 0)
        {
            sql.Append($" HAVING {string.Join(" AND ", Having)}");
        }
    }
}

/// <summary>
/// An item of the <c>ORDER BY</c> clause.
/// </summary>
public sealed record AthenaSortItem(AthenaColumn Column, bool Descending)
{
    /// <summary>Puts <c>NULL</c> first. Athena puts it last in both directions by default.</summary>
    public bool NullsFirst { get; init; }

    public string Sql
        => $"{Column.Sql} {(Descending ? "DESC" : "ASC")}{(NullsFirst && Column.IsNullable ? " NULLS FIRST" : "")}";

    /// <summary>The item that sorts the same rows in the opposite order.</summary>
    public AthenaSortItem Reverse() => this with { Descending = !Descending, NullsFirst = !NullsFirst };
}

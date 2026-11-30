using System.Text;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// Accumulates the fragments of the SQL statement that is being generated.
/// </summary>
public class PrestoSqlContext
{
    private readonly StringBuilder _queryBuilder = new();

    /// <summary>
    /// The columns every row of the result is restricted by, used for the partition check.
    /// </summary>
    public HashSet<string> RestrictedColumns { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The columns among <see cref="RestrictedColumns"/> that are restricted to single values: <c>eq</c> or <c>in</c>.
    /// </summary>
    public HashSet<string> EqualityColumns { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many values the columns of <see cref="EqualityColumns"/> are narrowed to.</summary>
    public Dictionary<string, int> EqualityValueCounts { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The ends of the ranges the columns among <see cref="RestrictedColumns"/> are restricted to.</summary>
    public Dictionary<string, AthenaRangeBounds> RangeBounds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Called for every column of the entity the filter refers to, e.g. to check whether it may be used.
    /// </summary>
    public Action<Metadata.AthenaColumn>? ColumnUsed { get; init; }

    /// <summary>The columns of the entity that the filter names, for the defaults of the server (GQL-13).</summary>
    internal HashSet<string> MentionedColumns { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Replaces a column of the entity the filter refers to with the form the conditions are written against,
    /// e.g. the masked value the current user sees.
    /// </summary>
    public Func<Metadata.AthenaColumn, Metadata.AthenaColumn>? ColumnMapper { get; init; }

    /// <summary>The size the filter may have, not limited when <c>null</c>.</summary>
    public AthenaFilterLimits? Limits { get; init; }

    /// <summary>The operators the server switched off (<c>false</c>) or on, see <see cref="AthenaOptions.FilterOperators"/>.</summary>
    public IReadOnlyDictionary<string, bool>? FilterOperators { get; init; }

    /// <summary><c>neq</c> and <c>nin</c> also match the rows without a value, see <see cref="AthenaOptions.NegationMatchesNull"/>.</summary>
    public bool NegationMatchesNull { get; init; }

    /// <summary>
    /// Builds the condition of a filter by a relation (<c>logs: { some: … }</c>) as a subquery. Without it the filter
    /// has no relations: a client that names one gets an error.
    /// </summary>
    internal Func<AthenaRelationFilterRequest, string>? RelationFilter { get; set; }

    /// <summary>The bytes the subqueries of <see cref="RelationFilter"/> are expected to scan.</summary>
    internal long SubqueryScanBytes { get; set; }

    /// <summary>The tables the subqueries of <see cref="RelationFilter"/> read, as SQL.</summary>
    internal List<string> SubqueryTables { get; } = [];

    public bool IsEmpty => _queryBuilder.Length == 0;

    public PrestoSqlContext Append(string text)
    {
        _queryBuilder.Append(text);
        return this;
    }

    public string GetSql() => _queryBuilder.ToString();

    public override string ToString() => GetSql();
}

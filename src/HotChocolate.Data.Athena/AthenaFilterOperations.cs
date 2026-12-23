namespace HotChocolate.Data.Athena;

/// <summary>
/// The ids of the filter operations <c>AddAthenaFiltering</c> adds to the defaults of Hot Chocolate.
/// </summary>
public static class AthenaFilterOperations
{
    /// <summary>
    /// Operations with this id or a higher one are left to <c>PrestoFilterVisitor</c>. Use ids from 2000 for your own.
    /// </summary>
    public const int FirstCustomId = 1000;

    /// <summary><c>regexp_like(column, pattern)</c></summary>
    public const int Matches = 1001;

    /// <summary>Case insensitive <c>eq</c>.</summary>
    public const int IEquals = 1002;

    /// <summary>Case insensitive <c>contains</c>.</summary>
    public const int IContains = 1003;

    /// <summary>Case insensitive <c>startsWith</c>.</summary>
    public const int IStartsWith = 1004;

    /// <summary>Case insensitive <c>endsWith</c>.</summary>
    public const int IEndsWith = 1005;

    /// <summary><c>is_nan(column)</c> for <c>double</c> and <c>real</c>.</summary>
    public const int IsNaN = 1006;

    /// <summary><c>is_finite(column)</c>: neither NaN nor ±Infinity.</summary>
    public const int IsFinite = 1007;

    /// <summary><c>neq</c> that also matches the rows without a value: <c>(column IS NULL OR column &lt;&gt; value)</c>.</summary>
    public const int NotEqualsOrNull = 1008;

    /// <summary>
    /// <c>nin</c> that also matches the rows without a value, unless the list has <c>null</c>:
    /// <c>(column IS NULL OR column NOT IN (...))</c>.
    /// </summary>
    public const int NotInOrNull = 1009;

    /// <summary><c>contains(map_keys(column), key)</c>: a <c>map</c> column has the key.</summary>
    public const int HasKey = 1010;

    /// <summary>A date or time within a span before now: <c>col &gt;= now - span AND col &lt;= now</c>.</summary>
    public const int InLast = 1011;

    /// <summary>A date or time within a span after now: <c>col &gt;= now AND col &lt;= now + span</c>.</summary>
    public const int InNext = 1012;

    /// <summary><c>year(column) IN (...)</c></summary>
    public const int Year = 1013;

    /// <summary><c>quarter(column) IN (...)</c></summary>
    public const int Quarter = 1014;

    /// <summary><c>month(column) IN (...)</c></summary>
    public const int Month = 1015;

    /// <summary><c>day(column) IN (...)</c>: the day of the month.</summary>
    public const int DayOfMonth = 1016;

    /// <summary><c>day_of_week(column) IN (...)</c>: 1 is Monday, 7 is Sunday.</summary>
    public const int DayOfWeek = 1017;

    /// <summary><c>hour(column) IN (...)</c></summary>
    public const int Hour = 1018;

    /// <summary><c>date_trunc('year', column) = date_trunc('year', value)</c></summary>
    public const int SameYearAs = 1019;

    /// <summary>As <see cref="SameYearAs"/> for the quarter.</summary>
    public const int SameQuarterAs = 1020;

    /// <summary>As <see cref="SameYearAs"/> for the month.</summary>
    public const int SameMonthAs = 1021;

    /// <summary>As <see cref="SameYearAs"/> for the week.</summary>
    public const int SameWeekAs = 1022;

    /// <summary>As <see cref="SameYearAs"/> for the day.</summary>
    public const int SameDayAs = 1023;

    /// <summary>As <see cref="SameYearAs"/> for the hour.</summary>
    public const int SameHourAs = 1024;

    /// <summary>
    /// <c>column LIKE pattern ESCAPE '\'</c> (FLT-13): the client writes <c>%</c> and <c>_</c> itself, and takes one of them or the
    /// backslash literally by putting a backslash in front of it.
    /// </summary>
    public const int Like = 1025;

    /// <summary><c>column NOT LIKE pattern ESCAPE '\'</c>: <see cref="Like"/> that is not true. The rows without a value are not there.</summary>
    public const int NotLike = 1026;

    /// <summary>Case insensitive <see cref="Like"/>: <c>lower(column) LIKE lower(pattern) ESCAPE '\'</c>.</summary>
    public const int ILike = 1027;

    /// <summary>Case insensitive <see cref="NotLike"/>.</summary>
    public const int NotILike = 1028;

    /// <summary><c>and</c> of a filter with required fields (GQL-12): it takes conditions that require nothing.</summary>
    internal const int BranchAnd = 1100;

    /// <summary><c>or</c> of a filter with required fields (GQL-12).</summary>
    internal const int BranchOr = 1101;
}

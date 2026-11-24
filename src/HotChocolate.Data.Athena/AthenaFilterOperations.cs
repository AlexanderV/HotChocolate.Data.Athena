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
}

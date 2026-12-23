using System.Collections;
using System.Globalization;
using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// Renders identifiers and literals of the Presto / Trino SQL dialect.
/// </summary>
public static class PrestoSqlFormatter
{
    public const string LikeEscape = "\\";

    public static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("The identifier must not be empty.", nameof(identifier));
        }

        return $"\"{identifier.Replace("\"", "\"\"")}\"";
    }

    /// <summary>
    /// Quotes every part of a dotted name, <c>zoo_db.analytics_logs</c> becomes <c>"zoo_db"."analytics_logs"</c>.
    /// Dots inside of double quotes belong to the name, see <see cref="AthenaTable.Parse"/>.
    /// </summary>
    public static string QuoteQualifiedName(string qualifiedName) => AthenaTable.Parse(qualifiedName).ToSql();

    public static string FormatString(string value) => $"'{value.Replace("'", "''")}'";

    /// <summary>
    /// Renders a pattern for <c>LIKE ... ESCAPE '\'</c> where the wildcards of the value are taken literally.
    /// </summary>
    public static string FormatLikePattern(string value, bool anyPrefix, bool anySuffix)
    {
        var escaped = value
            .Replace(LikeEscape, LikeEscape + LikeEscape)
            .Replace("%", LikeEscape + "%")
            .Replace("_", LikeEscape + "_");

        return FormatString($"{(anyPrefix ? "%" : "")}{escaped}{(anySuffix ? "%" : "")}");
    }

    public static string FormatValue(object? value)
    {
        var culture = CultureInfo.InvariantCulture;

        switch (value)
        {
            case null:
                return "NULL";
            case string s:
                return FormatString(s);
            case bool b:
                return b ? "true" : "false";
            case sbyte or byte or short or ushort or int or uint or long or ulong or decimal:
                return ((IFormattable)value).ToString(null, culture);
            case AthenaDecimal number:
                // A plain number of more than 18 digits is not a valid literal without the type.
                return $"DECIMAL '{number}'";
            case float f when float.IsFinite(f):
                return f.ToString("R", culture);
            case double d when double.IsFinite(d):
                return d.ToString("R", culture);
            case float f:
                return FormatValue((double)f);
            case double d:
                return double.IsNaN(d) ? "nan()" : d > 0 ? "infinity()" : "-infinity()";
            case DateTimeOffset dto:
                return FormatTimestamp(dto.UtcDateTime, zoned: true);
            case DateTime dt:
                // A DateTime property stands for a timestamp without a zone, read as UTC.
                return FormatTimestamp(dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt, zoned: false);
            case DateOnly date:
                return $"DATE '{date.ToString("yyyy-MM-dd", culture)}'";
            case TimeOnly time:
                return $"TIME '{time.ToString("HH:mm:ss.fff", culture)}'";
            case TimeSpan span:
                // interval day to second, in whole milliseconds (TYPE-12)
                return AthenaInterval.Literal(span);
            case Enum member:
                // A name, the value of [EnumMember] or a number, as the enum declares.
                return FormatValue(AthenaEnumMap.For(member.GetType()).ToStored(member));
            case System.Net.IPAddress address:
                // ipaddress (TYPE-13): the engine compares it with an address, not with text
                return AthenaIpAddress.Literal(address);
            case Guid:
                return FormatString(value.ToString()!);
            case AthenaUuidLiteral uuid:
                return $"UUID '{uuid.Value:D}'";
            default:
                throw new NotSupportedException($"Values of type {value.GetType().Name} cannot be used in an Athena query.");
        }
    }

    // A typed literal keeps every fractional digit; from_iso8601_timestamp would cut them to milliseconds.
    // The literal has the type of the column it is compared with, so that the engine does not convert the column.
    private static string FormatTimestamp(DateTime utc, bool zoned)
        => $"TIMESTAMP '{utc.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)}{(zoned ? " UTC" : "")}'";

    public static string FormatList(IEnumerable values)
        => $"({string.Join(", ", values.Cast<object?>().Select(FormatValue))})";

    /// <summary>
    /// Renders <c>expression IN (values)</c> or <c>expression NOT IN (values)</c>.
    /// <c>NULL</c> in the list stands for a missing value and becomes <c>IS NULL</c> / <c>IS NOT NULL</c>,
    /// because the engine never finds it in a list. Nothing is in an empty list.
    /// </summary>
    public static string FormatIn(string expression, IEnumerable values, bool negate = false)
    {
        var items = values.Cast<object?>().ToArray();

        if (items.Length == 0)
        {
            // IN () is not valid SQL.
            return negate ? "true" : "false";
        }

        var present = items.Where(item => item is not null && !IsNaN(item)).ToArray();
        var hasNull = items.Any(item => item is null);
        var hasNaN = items.Any(IsNaN);

        // NaN is not equal to anything, itself included: the engine never finds it in a list either.
        var tests = new List<string>();

        if (present.Length > 0)
        {
            tests.Add($"{expression} {(negate ? "NOT IN" : "IN")} {FormatList(present)}");
        }

        if (hasNaN)
        {
            tests.Add($"{(negate ? "NOT " : "")}is_nan({expression})");
        }

        // NOT IN is never true for NULL, so the rows without a value are excluded already.
        if (hasNull && (!negate || tests.Count == 0))
        {
            tests.Add($"{expression} {(negate ? "IS NOT NULL" : "IS NULL")}");
        }

        return tests.Count == 1 ? tests[0] : $"({string.Join(negate ? " AND " : " OR ", tests)})";
    }

    /// <summary>
    /// Renders <c>expression = value</c> in the form that is true for the value: <c>IS NULL</c> for
    /// <c>null</c> and <c>is_nan(...)</c> for NaN, which the engine does not find with <c>=</c>.
    /// </summary>
    public static string FormatEquals(string expression, object? value)
        => value is null ? $"{expression} IS NULL"
            : IsNaN(value) ? $"is_nan({expression})"
            : $"{expression} = {FormatValue(value)}";

    private static bool IsNaN(object? value) => value is double.NaN or float.NaN;
}

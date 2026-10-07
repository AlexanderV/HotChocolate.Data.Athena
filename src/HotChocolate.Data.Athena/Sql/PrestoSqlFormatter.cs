using System.Collections;
using System.Globalization;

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
    /// </summary>
    public static string QuoteQualifiedName(string qualifiedName)
        => string.Join(".", qualifiedName.Split('.').Select(part => QuoteIdentifier(part.Trim().Trim('"'))));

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
            case float f when float.IsFinite(f):
                return f.ToString("R", culture);
            case double d when double.IsFinite(d):
                return d.ToString("R", culture);
            case DateTimeOffset dto:
                return FormatTimestamp(dto.UtcDateTime);
            case DateTime dt:
                return FormatTimestamp(dt.ToUniversalTime());
            case DateOnly date:
                return $"DATE '{date.ToString("yyyy-MM-dd", culture)}'";
            case TimeOnly time:
                return $"TIME '{time.ToString("HH:mm:ss.fff", culture)}'";
            case Guid or Enum:
                return FormatString(value.ToString()!);
            default:
                throw new NotSupportedException($"Values of type {value.GetType().Name} cannot be used in an Athena query.");
        }
    }

    // A typed literal keeps every fractional digit; from_iso8601_timestamp would cut them to milliseconds.
    private static string FormatTimestamp(DateTime utc)
        => $"TIMESTAMP '{utc.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)} UTC'";

    public static string FormatList(IEnumerable values)
        => $"({string.Join(", ", values.Cast<object?>().Select(FormatValue))})";
}

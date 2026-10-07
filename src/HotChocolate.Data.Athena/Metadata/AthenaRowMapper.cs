using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// Converts the textual values Athena returns into entities.
/// </summary>
public static class AthenaRowMapper
{
    private static readonly HashSet<Type> s_supported =
    [
        typeof(string), typeof(bool), typeof(byte), typeof(short), typeof(int), typeof(long),
        typeof(float), typeof(double), typeof(decimal), typeof(Guid),
        typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly)
    ];

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AthenaColumnKind GetKind(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type.IsEnum || s_supported.Contains(type))
        {
            return AthenaColumnKind.Scalar;
        }

        return type == typeof(byte[]) ? AthenaColumnKind.Binary : AthenaColumnKind.Json;
    }

    public static List<T> Map<T>(AthenaResultSet resultSet) where T : class, new()
    {
        var map = AthenaEntityMap.For<T>();
        var columns = resultSet.Columns.Select(map.FindByColumn).ToArray();
        var list = new List<T>(resultSet.Rows.Count);

        foreach (var row in resultSet.Rows)
        {
            var item = new T();

            for (var i = 0; i < row.Count && i < columns.Length; i++)
            {
                if (columns[i] is { } column && row[i] is { } rawValue)
                {
                    column.Property.SetValue(item, ConvertValue(rawValue, column));
                }
            }

            list.Add(item);
        }

        return list;
    }

    public static object? ConvertValue(string rawValue, AthenaColumn column)
        => column.Kind switch
        {
            AthenaColumnKind.Json => JsonSerializer.Deserialize(rawValue, column.Property.PropertyType, s_jsonOptions),
            AthenaColumnKind.Binary => Convert.FromHexString(rawValue.Replace(" ", string.Empty)),
            _ => ConvertValue(rawValue, column.Property.PropertyType)
        };

    public static object ConvertValue(string rawValue, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        var culture = CultureInfo.InvariantCulture;

        if (type == typeof(string))
        {
            return rawValue;
        }

        if (type.IsEnum)
        {
            return Enum.Parse(type, rawValue, ignoreCase: true);
        }

        if (type == typeof(Guid))
        {
            return Guid.Parse(rawValue);
        }

        if (type == typeof(DateTimeOffset))
        {
            return ParseTimestamp(rawValue);
        }

        if (type == typeof(DateTime))
        {
            return ParseTimestamp(rawValue).UtcDateTime;
        }

        if (type == typeof(DateOnly))
        {
            return DateOnly.Parse(rawValue, culture);
        }

        if (type == typeof(TimeOnly))
        {
            return TimeOnly.Parse(rawValue, culture);
        }

        return Convert.ChangeType(rawValue, type, culture);
    }

    // Athena prints "2024-01-15 10:30:00.000" for timestamp and
    // "2024-01-15 10:30:00.000 UTC" for timestamp with time zone.
    private static DateTimeOffset ParseTimestamp(string rawValue)
    {
        if (rawValue.EndsWith(" UTC", StringComparison.Ordinal))
        {
            rawValue = rawValue[..^4];
        }

        return DateTimeOffset.Parse(
            rawValue,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    }
}

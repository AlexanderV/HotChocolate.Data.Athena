using System.Text.Json;
using System.Text.Json.Nodes;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// Builds the expression that turns a complex column into JSON. The engine cannot cast <c>time</c>,
/// <c>timestamp with time zone</c>, <c>varbinary</c> and <c>uuid</c> to JSON, so values of these types
/// are turned into text first, wherever they are nested. The same goes for <c>char(n)</c>, which also loses its padding.
/// </summary>
internal static class AthenaJsonProjection
{
    // Stops at types that contain themselves.
    private const int MaxDepth = 8;

    /// <param name="type">The type of the property the column is mapped to.</param>
    /// <param name="value">The column or the expression it is computed with.</param>
    /// <param name="operand">The same value in a form that can be dereferenced.</param>
    /// <param name="fixedLength">The strings of the value, or of its elements, are <c>char(n)</c>.</param>
    public static string Build(Type type, string value, string operand, bool fixedLength = false)
        => NeedsConversion(type, 0, fixedLength)
            ? $"CAST({Convert(type, operand, 0, fixedLength)} AS JSON)"
            : $"CAST({value} AS JSON)";

    private static bool NeedsConversion(Type type, int depth, bool fixedLength)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (depth > MaxDepth)
        {
            return false;
        }

        if (type == typeof(string))
        {
            return fixedLength;
        }

        if (IsText(type) || type == typeof(byte[]))
        {
            return true;
        }

        if (GetValueType(type) is { } valueType)
        {
            return NeedsConversion(valueType, depth + 1, fixedLength);
        }

        if (GetElementType(type) is { } elementType)
        {
            return NeedsConversion(elementType, depth + 1, fixedLength);
        }

        // A row without field names is printed with empty keys, it is always rebuilt with the names of the properties.
        return IsRow(type)
            && (AthenaEntityMap.For(type).IsPositional
                || AthenaEntityMap.For(type).Columns.Any(c => NeedsConversion(c.Property.PropertyType, depth + 1, c.IsFixedLength)));
    }

    private static string Convert(Type type, string value, int depth, bool fixedLength)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (!NeedsConversion(type, depth, fixedLength))
        {
            return value;
        }

        if (type == typeof(string))
        {
            // rtrim returns varchar, which the engine can cast to JSON.
            return $"rtrim({value})";
        }

        if (IsText(type))
        {
            return $"CAST({value} AS varchar)";
        }

        if (type == typeof(byte[]))
        {
            return $"to_hex({value})";
        }

        if (GetValueType(type) is { } valueType)
        {
            return $"transform_values({value}, (k{depth}, v{depth}) -> {Convert(valueType, $"v{depth}", depth + 1, fixedLength)})";
        }

        if (GetElementType(type) is { } elementType)
        {
            return $"transform({value}, x{depth} -> {Convert(elementType, $"x{depth}", depth + 1, fixedLength)})";
        }

        // A row with named fields is rebuilt as a map of JSON values, which is printed as the same object.
        var map = AthenaEntityMap.For(type);
        var entries = map.Columns.Select(c =>
            $"ROW({PrestoSqlFormatter.FormatString(c.Name)}, "
            + $"CAST({Convert(c.Property.PropertyType, map.FieldSql(value, c), depth + 1, c.IsFixedLength)} AS JSON))");

        return $"IF({value} IS NULL, NULL, map_from_entries(ARRAY[{string.Join(", ", entries)}]))";
    }

    // DateTime is taken as timestamp without a zone, which the engine casts itself.
    private static bool IsText(Type type)
        => type == typeof(TimeOnly) || type == typeof(Guid) || type == typeof(DateTimeOffset);

    private static bool IsRow(Type type)
        => AthenaRowMapper.GetKind(type) == AthenaColumnKind.Json
            && type != typeof(object)
            && type != typeof(JsonElement)
            && type != typeof(JsonDocument)
            && !typeof(JsonNode).IsAssignableFrom(type)
            && GetElementType(type) is null;

    private static Type? GetValueType(Type type)
        => GetInterface(type, typeof(IDictionary<,>))?.GetGenericArguments()[1]
            ?? GetInterface(type, typeof(IReadOnlyDictionary<,>))?.GetGenericArguments()[1];

    private static Type? GetElementType(Type type)
        => type == typeof(string) || type == typeof(byte[]) || GetValueType(type) is not null
            ? null
            : GetInterface(type, typeof(IEnumerable<>))?.GetGenericArguments()[0];

    private static Type? GetInterface(Type type, Type definition)
        => type.GetInterfaces().Append(type)
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == definition);
}

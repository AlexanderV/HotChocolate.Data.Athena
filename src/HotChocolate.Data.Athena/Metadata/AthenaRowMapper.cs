using System.Buffers;
using System.Globalization;
using System.Net;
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
        typeof(float), typeof(double), typeof(decimal), typeof(AthenaDecimal), typeof(Guid),
        typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly), typeof(TimeSpan), typeof(IPAddress)
    ];

    // One set of converters per way of handling NaN and Infinity.
    private static readonly JsonSerializerOptions[] s_jsonOptions =
        Enum.GetValues<AthenaNonFiniteHandling>().Select(CreateJsonOptions).ToArray();

    private static JsonSerializerOptions CreateJsonOptions(AthenaNonFiniteHandling nonFinite)
        => new()
        {
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver
            {
                Modifiers = { UseColumnNames }
            },
            Converters =
            {
                new EnumConverterFactory(),
                new TextConverter<DateTime>(),
                new TextConverter<DateTimeOffset>(),
                new TextConverter<DateOnly>(),
                new TextConverter<TimeOnly>(),
                new TextConverter<TimeSpan>(),
                new TextConverter<IPAddress>(),
                new TextConverter<byte[]>(),
                new DecimalConverter(),
                new FloatConverter<double>(nonFinite),
                new FloatConverter<float>(nonFinite),
                new NullableFloatConverter<double>(nonFinite),
                new NullableFloatConverter<float>(nonFinite)
            }
        };

    // The fields of a row are found by the names its class maps them to, like the columns of a table.
    private static void UseColumnNames(System.Text.Json.Serialization.Metadata.JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != System.Text.Json.Serialization.Metadata.JsonTypeInfoKind.Object)
        {
            return;
        }

        var map = AthenaEntityMap.For(typeInfo.Type);

        for (var i = typeInfo.Properties.Count - 1; i >= 0; i--)
        {
            var property = typeInfo.Properties[i];
            var member = property.AttributeProvider as System.Reflection.MemberInfo;

            if (map.FindByMember(member) is { } column)
            {
                // The fields of a row are read by the serializer, which does not know the converters (TYPE-05).
                if (column.Converter is not null)
                {
                    throw new InvalidOperationException(
                        $"`{typeInfo.Type.Name}.{column.Property.Name}` is a field of a row and has a converter, which does not work there: a converter belongs to a column.");
                }

                property.Name = column.Name;

                // A field the query did not ask for is not in the value (TYPE-03): it keeps what the type gives it.
                property.IsRequired = false;
            }
            else if (member is not null
                && (member.IsDefined(typeof(AthenaIgnoreAttribute), false) || member.IsDefined(typeof(AthenaRelationAttribute), false)))
            {
                typeInfo.Properties.RemoveAt(i);
            }
        }
    }

    public static AthenaColumnKind GetKind(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type.IsEnum || s_supported.Contains(type))
        {
            return AthenaColumnKind.Scalar;
        }

        return type == typeof(byte[]) ? AthenaColumnKind.Binary : AthenaColumnKind.Json;
    }

    /// <summary>
    /// Creates an entity per row. <paramref name="options"/> say what happens to <c>NULL</c> in a property
    /// that does not accept it and to values that cannot be converted.
    /// </summary>
    public static List<T> Map<T>(AthenaResultSet resultSet, AthenaOptions? options = null) where T : class
        => Map<T>(resultSet, options, []);

    /// <summary>
    /// Creates an entity per row, and from the columns of the <paramref name="joins"/> the related entities that the
    /// statement read together with the row: they are set to the parent, and the parent is marked so that the relation
    /// does not read them again.
    /// </summary>
    internal static List<T> Map<T>(AthenaResultSet resultSet, AthenaOptions? options, IReadOnlyList<Sql.AthenaJoin> joins)
        where T : class
    {
        var map = AthenaEntityMap.For<T>();

        // A row of a hierarchy over one table (GQL-10) is made as the type its discriminator says, a type of its own as it is.
        var polymorphic = map.Hierarchy is { IsPolymorphic: true } ? map.Hierarchy : null;
        var discriminator = polymorphic is null ? -1 : IndexOf(resultSet.Columns, map.Discriminator!.Name);

        if (polymorphic is not null && discriminator < 0 && resultSet.Rows.Count > 0)
        {
            throw new InvalidOperationException(
                $"The rows of `{typeof(T).Name}` are of several types, and the result has no column `{map.Discriminator!.Name}` that says which.");
        }

        // A row without a class of its own has the columns the result had (HC-10).
        var readColumns = typeof(AthenaRow).IsAssignableFrom(typeof(T))
            ? resultSet.Columns.Select(map.FindByColumn).OfType<AthenaColumn>().Select(c => c.Name).ToArray()
            : null;

        var shapes = new Dictionary<Type, Shape>();
        Shape ShapeOf(Type type)
        {
            if (!shapes.TryGetValue(type, out var shape))
            {
                var own = AthenaEntityMap.For(type);
                var made = AthenaEntityFactory.For(type);
                var found = resultSet.Columns.Select(own.FindByColumn).ToArray();

                shapes.Add(type, shape = new Shape(made, found, found.Select(c => c is null ? -1 : made.SlotOf(c)).ToArray()));
            }

            return shape;
        }

        var columns = resultSet.Columns.Select(map.FindByColumn).ToArray();
        var list = new List<T>(resultSet.Rows.Count);
        var cells = new Cells(
            resultSet.ColumnInfo,
            options?.NullHandling ?? AthenaNullHandling.Error,
            options?.InvalidValueHandling ?? AthenaInvalidValueHandling.Error,
            options?.NonFiniteNumberHandling ?? AthenaNonFiniteHandling.Error,
            options?.LocalTimestamps ?? false);

        // The columns of a join are in the result under names of their own: they belong to the related entity.
        var joinColumns = new (int Join, AthenaColumn Column)?[columns.Length];
        var keys = new int[joins.Count];

        for (var j = 0; j < joins.Count; j++)
        {
            keys[j] = -1;

            foreach (var column in joins[j].Columns)
            {
                var index = IndexOf(resultSet.Columns, column.Name);

                if (index >= 0)
                {
                    joinColumns[index] = (j, column.Column);
                }

                if (column == joins[j].Key)
                {
                    keys[j] = index;
                }
            }
        }

        // How each related entity is made, and which parameter of its constructor takes a cell of the result.
        var childFactories = joins.Select(join => AthenaEntityFactory.For(join.ChildType)).ToArray();
        var childSlots = new int[columns.Length];

        for (var i = 0; i < columns.Length; i++)
        {
            childSlots[i] = joinColumns[i] is { } joined ? childFactories[joined.Join].SlotOf(joined.Column) : -1;
        }

        foreach (var row in resultSet.Rows)
        {
            var shape = ShapeOf(polymorphic is null
                ? typeof(T)
                : TypeOfRow(polymorphic, map.Discriminator!, discriminator < row.Count ? row[discriminator] : null, list.Count + 1, cells));
            var target = new Target(shape.Factory);

            for (var i = 0; i < row.Count && i < columns.Length; i++)
            {
                if (joinColumns[i] is null && shape.Columns[i] is { } column)
                {
                    target.Set(column.Property, shape.Slots[i], ReadCell(column, row[i], i, list.Count + 1, cells));
                }
            }

            var item = (T)target.Instance;

            if (readColumns is not null)
            {
                ((AthenaRow)(object)item).MarkRead(readColumns);
            }

            for (var j = 0; j < joins.Count; j++)
            {
                var join = joins[j];

                // The row of the related table is not there when its key is not.
                if (keys[j] >= 0 && keys[j] < row.Count && row[keys[j]] is not null)
                {
                    var child = new Target(childFactories[j]);

                    for (var i = 0; i < row.Count && i < columns.Length; i++)
                    {
                        if (joinColumns[i] is { } joined && joined.Join == j)
                        {
                            child.Set(joined.Column.Property, childSlots[i], ReadCell(joined.Column, row[i], i, list.Count + 1, cells));
                        }
                    }

                    join.Property.SetValue(item, child.Instance);
                }

                AthenaJoinedRelations.Mark(item, join.Property);
            }

            list.Add(item);
        }

        return list;
    }

    // How the entities of one type are made of the cells of a result: its column of each cell, and the parameter of its constructor.
    private sealed record Shape(AthenaEntityFactory Factory, AthenaColumn?[] Columns, int[] Slots);

    // The type of a row of a hierarchy over one table.
    private static Type TypeOfRow(AthenaHierarchy hierarchy, AthenaColumn discriminator, string? raw, int row, Cells cells)
    {
        object? value = null;

        if (raw is not null)
        {
            try
            {
                value = Convert(raw, discriminator, AthenaNonFiniteHandling.Keep, cells.LocalTimestamps);
            }
            catch (Exception ex) when (IsConversionError(ex))
            {
                if (hierarchy.Fallback is null)
                {
                    throw InvalidValue(discriminator.Name, discriminator.Property.PropertyType, ex, row);
                }
            }
        }

        return hierarchy.Of(value)?.Type
            ?? throw InvalidValue(
                discriminator.Name,
                discriminator.Property.PropertyType,
                new FormatException($"No type of `{hierarchy.Root.Name}` takes the value."),
                row);
    }

    // An entity that is made while its row is read: by a constructor without parameters, and then each property is set, or by a
    // constructor whose parameters the cells fill (TYPE-08), and what it does not ask for is set once the entity is there.
    private sealed class Target(AthenaEntityFactory factory)
    {
        private readonly object?[]? _arguments = factory.HasParameters ? factory.NewArguments() : null;
        private object? _instance = factory.HasParameters ? null : factory.CreateEmpty();
        private List<(System.Reflection.PropertyInfo Property, object Value)>? _late;

        public object Instance
        {
            get
            {
                if (_instance is null)
                {
                    _instance = factory.Create(_arguments!);

                    foreach (var (property, value) in _late ?? [])
                    {
                        property.SetValue(_instance, value);
                    }
                }

                return _instance;
            }
        }

        public void Set(System.Reflection.PropertyInfo property, int slot, object? value)
        {
            // A NULL leaves what the entity has: the default of the type, or what its constructor gave.
            if (value is null)
            {
                return;
            }

            if (_instance is not null)
            {
                property.SetValue(_instance, value);
            }
            else if (slot >= 0)
            {
                _arguments![slot] = value;
            }
            else
            {
                (_late ??= []).Add((property, value));
            }
        }
    }

    private static int IndexOf(IReadOnlyList<string> names, string name)
    {
        for (var i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    // What the mapping of a result does with a value that cannot be taken as it is.
    private sealed record Cells(
        IReadOnlyList<AthenaColumnInfo>? Info,
        AthenaNullHandling NullHandling,
        AthenaInvalidValueHandling InvalidValueHandling,
        AthenaNonFiniteHandling NonFiniteHandling,
        bool LocalTimestamps = false);

    // The value of a cell, or null where the entity keeps what it has.
    private static object? ReadCell(AthenaColumn column, string? raw, int index, int row, Cells cells)
    {
        object? value = null;

        if (raw is { } rawValue)
        {
            var nonFinite = column.NonFiniteNumberHandling ?? cells.NonFiniteHandling;

            try
            {
                value = Convert(rawValue, column, nonFinite, cells.LocalTimestamps);
            }
            catch (NonFiniteException ex) when (nonFinite == AthenaNonFiniteHandling.Error)
            {
                throw InvalidValue(column.Name, column.Property.PropertyType, ex, row);
            }
            catch (Exception ex) when (IsConversionError(ex))
            {
                if ((column.InvalidValueHandling ?? cells.InvalidValueHandling) == AthenaInvalidValueHandling.Error)
                {
                    throw InvalidValue(column.Name, column.Property.PropertyType, ex, row, cells.Info is { } known && index < known.Count ? known[index].Describe() : null);
                }

                AthenaDiagnostics.ValuesReplaced.Add(1);
            }

            if (IsNonFinite(value) && nonFinite != AthenaNonFiniteHandling.Keep)
            {
                if (nonFinite == AthenaNonFiniteHandling.Error)
                {
                    throw InvalidValue(column.Name, column.Property.PropertyType, new NonFiniteException(), row);
                }

                value = null;
                AthenaDiagnostics.ValuesReplaced.Add(1);
            }
        }

        if (value is null && !column.IsNullable)
        {
            if ((column.NullHandling ?? cells.NullHandling) == AthenaNullHandling.Error)
            {
                throw NullValue(column, row);
            }

            // The property keeps the value it got in the constructor.
            AthenaDiagnostics.ValuesReplaced.Add(1);
        }

        return value;
    }

    /// <summary>
    /// Converts <paramref name="rawValue"/> to the type of the property of <paramref name="column"/>.
    /// </summary>
    /// <exception cref="GraphQLException">The value cannot be converted.</exception>
    public static object? ConvertValue(string rawValue, AthenaColumn column)
    {
        try
        {
            return Convert(rawValue, column, AthenaNonFiniteHandling.Keep);
        }
        catch (Exception ex) when (IsConversionError(ex))
        {
            throw InvalidValue(column.Name, column.Property.PropertyType, ex);
        }
    }

    private static object? Convert(string rawValue, AthenaColumn column, AthenaNonFiniteHandling nonFinite, bool localTimestamps = false)
    {
        var stored = column.Kind switch
        {
            AthenaColumnKind.Json => JsonSerializer.Deserialize(rawValue, column.Property.PropertyType, s_jsonOptions[(int)nonFinite]),
            AthenaColumnKind.Binary => ParseBinary(rawValue),
            // A timestamp without a zone is the wall clock, not a moment of UTC (TYPE-07).
            _ when localTimestamps && (Nullable.GetUnderlyingType(column.StoredType) ?? column.StoredType) == typeof(DateTime) => ParseLocalTimestamp(rawValue),
            _ => ConvertValue(rawValue, column.StoredType)
        };

        // The property holds what the converter makes of the value of the column (TYPE-05).
        return column.Converter is { } converter && stored is not null ? converter.FromStored(stored) : stored;
    }

    /// <summary>Reads <paramref name="rawValue"/>, a JSON array or object that a statement selected, as <paramref name="type"/>.</summary>
    internal static object? ConvertJson(string rawValue, Type type, AthenaNonFiniteHandling nonFinite)
        => JsonSerializer.Deserialize(rawValue, type, s_jsonOptions[(int)nonFinite]);

    internal static bool IsNonFinite(object? value)
        => value is double d && !double.IsFinite(d) || value is float f && !float.IsFinite(f);

    internal static bool IsConversionError(Exception exception)
        => exception is FormatException or OverflowException or ArgumentException or InvalidCastException or JsonException;

    /// <summary>
    /// The error for a value that cannot be read into its property. The value itself is not part of the
    /// message: it may be personal data.
    /// </summary>
    internal static AthenaException InvalidValue(string name, Type type, Exception exception, int? row = null, string? athenaType = null)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        var where = row is null ? string.Empty : $" in row {row}";
        var overflow = exception as OverflowException ?? exception.InnerException as OverflowException;

        // Only the path is taken from the exception, its message may quote the value.
        var path = exception is JsonException { Path: { Length: > 1 } jsonPath } ? $" at `{jsonPath}`" : string.Empty;

        var message = exception is NonFiniteException
            ? $"The value of `{name}`{where}{path} is NaN or Infinity, which the GraphQL type Float cannot carry. "
                + $"Filter such rows out or allow {nameof(AthenaNonFiniteHandling)}.{nameof(AthenaNonFiniteHandling.UseNull)}."
            : overflow is null
                ? $"The value of `{name}`{where}{path} cannot be read as {type.Name}."
                : $"The value of `{name}`{where}{path} does not fit into {type.Name}.";

        if (athenaType is not null && exception is not NonFiniteException)
        {
            message += $" The column is {athenaType} in Athena.";
        }

        if (overflow is not null && type == typeof(decimal))
        {
            message += $" Declare the property as {nameof(AthenaDecimal)} to read decimals of more than 28 digits.";
        }

        return AthenaException.Create(
            ErrorBuilder.New()
                .SetMessage(message)
                .SetCode(overflow is null ? AthenaErrorCodes.InvalidValue : AthenaErrorCodes.ValueOutOfRange)
                .SetException(exception)
                .Build());
    }

    private static AthenaException NullValue(AthenaColumn column, int row)
        => AthenaException.Create(
            ErrorBuilder.New()
                .SetMessage(
                    $"The column `{column.Name}` is NULL in row {row}, but the property "
                    + $"`{column.Property.DeclaringType?.Name}.{column.Property.Name}` does not accept null. "
                    + $"Declare the property as nullable or allow {nameof(AthenaNullHandling)}.{nameof(AthenaNullHandling.UseDefault)}.")
                .SetCode(AthenaErrorCodes.NullValue)
                .Build());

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
            return AthenaEnumMap.For(type).Parse(rawValue);
        }

        if (type == typeof(Guid))
        {
            return Guid.Parse(rawValue);
        }

        if (type == typeof(AthenaDecimal))
        {
            return AthenaDecimal.Parse(rawValue);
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

        // interval day to second (TYPE-12)
        if (type == typeof(TimeSpan))
        {
            return AthenaInterval.Parse(rawValue);
        }

        // ipaddress (TYPE-13)
        if (type == typeof(IPAddress))
        {
            return AthenaIpAddress.Parse(rawValue);
        }

        if (type == typeof(byte[]))
        {
            return ParseBinary(rawValue);
        }

        return System.Convert.ChangeType(rawValue, type, culture);
    }

    // Athena prints space separated hex bytes, to_hex() prints them without spaces.
    private static byte[] ParseBinary(string rawValue) => System.Convert.FromHexString(rawValue.Replace(" ", string.Empty));

    // Without a zone the wall clock is taken as it is; with one, the moment is turned into UTC as it always was.
    private static DateTime ParseLocalTimestamp(string rawValue)
    {
        var parsed = ParseTimestamp(rawValue);
        var hasZone = rawValue.IndexOf(' ', rawValue.IndexOf(' ') + 1) >= 0;

        return hasZone ? parsed.UtcDateTime : DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified);
    }

    // Athena prints "2024-01-15 10:30:00.000" for timestamp; timestamp with time zone has the zone
    // after it: "... UTC", "... +02:00" or "... Europe/Kyiv". Values without a zone are taken as UTC.
    private static DateTimeOffset ParseTimestamp(string rawValue)
    {
        var zoneStart = rawValue.IndexOf(' ', rawValue.IndexOf(' ') + 1);
        var zone = zoneStart < 0 ? null : rawValue[(zoneStart + 1)..];
        var local = DateTime.Parse(
            zoneStart < 0 ? rawValue : rawValue[..zoneStart],
            CultureInfo.InvariantCulture,
            DateTimeStyles.None);

        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), GetOffset(zone, local));
    }

    private static TimeSpan GetOffset(string? zone, DateTime local)
    {
        if (zone is null or "UTC" or "Z")
        {
            return TimeSpan.Zero;
        }

        if (zone[0] is '+' or '-')
        {
            return TimeSpan.Parse(zone.TrimStart('+'), CultureInfo.InvariantCulture);
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(zone).GetUtcOffset(local);
        }
        catch (TimeZoneNotFoundException ex)
        {
            throw new FormatException($"The time zone `{zone}` of an Athena timestamp is not known to this system.", ex);
        }
    }

    /// <summary>
    /// Reads enums inside of complex values the way plain columns are read.
    /// </summary>
    private sealed class EnumConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
            => (JsonConverter)Activator.CreateInstance(typeof(EnumConverter<>).MakeGenericType(typeToConvert))!;
    }

    private sealed class EnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => (T)AthenaEnumMap.For(typeof(T)).Parse(
                reader.TokenType == JsonTokenType.String
                    ? reader.GetString()!
                    : System.Text.Encoding.UTF8.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan));

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            if (AthenaEnumMap.For(typeof(T)).ToStored(value) is string text)
            {
                writer.WriteStringValue(text);
            }
            else
            {
                writer.WriteNumberValue(System.Convert.ToInt64(value, CultureInfo.InvariantCulture));
            }
        }
    }

    /// <summary>A number inside of a complex value is NaN or Infinity and the settings do not accept it.</summary>
    internal sealed class NonFiniteException() : JsonException("The number is not finite.");

    // CAST(... AS JSON) prints NaN and Infinity as strings.
    private static T ReadFloat<T>(ref Utf8JsonReader reader) where T : struct, System.Numerics.IFloatingPointIeee754<T>
        => T.Parse(
            reader.TokenType == JsonTokenType.String
                ? reader.GetString()!
                : System.Text.Encoding.UTF8.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan),
            NumberStyles.Float,
            CultureInfo.InvariantCulture);

    private sealed class FloatConverter<T>(AthenaNonFiniteHandling nonFinite) : JsonConverter<T>
        where T : struct, System.Numerics.IFloatingPointIeee754<T>
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var value = ReadFloat<T>(ref reader);

            // A value that cannot be null has nothing to be replaced with.
            return T.IsFinite(value) || nonFinite == AthenaNonFiniteHandling.Keep ? value : throw new NonFiniteException();
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
            => writer.WriteRawValue(value.ToString(null, CultureInfo.InvariantCulture));
    }

    private sealed class NullableFloatConverter<T>(AthenaNonFiniteHandling nonFinite) : JsonConverter<T?>
        where T : struct, System.Numerics.IFloatingPointIeee754<T>
    {
        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var value = ReadFloat<T>(ref reader);

            if (T.IsFinite(value) || nonFinite == AthenaNonFiniteHandling.Keep)
            {
                return value;
            }

            if (nonFinite == AthenaNonFiniteHandling.Error)
            {
                throw new NonFiniteException();
            }

            AthenaDiagnostics.ValuesReplaced.Add(1);
            return null;
        }

        public override void Write(Utf8JsonWriter writer, T? value, JsonSerializerOptions options)
        {
            if (value is { } number)
            {
                writer.WriteRawValue(number.ToString(null, CultureInfo.InvariantCulture));
            }
            else
            {
                writer.WriteNullValue();
            }
        }
    }

    /// <summary>
    /// Reads a JSON number with all its digits.
    /// </summary>
    private sealed class DecimalConverter : JsonConverter<AthenaDecimal>
    {
        public override AthenaDecimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => AthenaDecimal.Parse(
                reader.TokenType == JsonTokenType.String
                    ? reader.GetString()!
                    : System.Text.Encoding.UTF8.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan));

        public override void Write(Utf8JsonWriter writer, AthenaDecimal value, JsonSerializerOptions options)
            => writer.WriteRawValue(value.ToString());
    }

    /// <summary>
    /// Reads the values that <c>CAST(... AS JSON)</c> prints as text the same way as the values of plain columns.
    /// </summary>
    private sealed class TextConverter<T> : JsonConverter<T>
    {
        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString() is { } text ? (T)ConvertValue(text, typeof(T)) : default;

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
            => writer.WriteStringValue(System.Convert.ToString(value, CultureInfo.InvariantCulture));
    }
}

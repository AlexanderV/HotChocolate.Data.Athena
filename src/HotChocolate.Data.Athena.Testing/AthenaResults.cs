using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena.Testing;

/// <summary>
/// Builds the results a <see cref="FakeAthenaRunner"/> answers with: from values (<see cref="Of"/>) or from entities
/// (<see cref="From{T}"/>). The values are written in the text Athena returns them in, so the mapper of the library reads them
/// back as it reads a real result.
/// </summary>
public static class AthenaResults
{
    private static readonly JsonSerializerOptions s_json = CreateJsonOptions();

    /// <summary>A result without columns and rows.</summary>
    public static AthenaResultSet Empty => new([], []);

    /// <summary>
    /// A result of the columns and rows given: <c>AthenaResults.Of(["id", "age"], ["a-1", 7], ["a-2", null])</c>.
    /// </summary>
    /// <param name="columns">The names of the columns, as the statement selects them (the name of the column, not of the property).</param>
    /// <param name="rows">
    /// The rows, each with a value for every column. A value is a string, a number, a <see cref="bool"/>, a <see cref="decimal"/>, a
    /// <see cref="AthenaDecimal"/>, a <see cref="Guid"/>, an <see cref="System.Net.IPAddress"/>, a date, a time, a moment, <c>byte[]</c>, an enum or <c>null</c>; it is written the way
    /// Athena prints it. What the library selects as JSON (arrays, rows, maps) is a string of JSON.
    /// </param>
    /// <exception cref="ArgumentException">A row has not as many values as there are columns, or a value is of a type that has no text.</exception>
    public static AthenaResultSet Of(IReadOnlyList<string> columns, params object?[][] rows)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);

        var text = new List<IReadOnlyList<string?>>(rows.Length);

        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row);

            if (row.Length != columns.Count)
            {
                throw new ArgumentException($"A row has {row.Length} values and the result has {columns.Count} columns: {string.Join(", ", columns)}.", nameof(rows));
            }

            text.Add([.. row.Select(Text)]);
        }

        return new AthenaResultSet([.. columns], text);
    }

    /// <summary>
    /// A result of one row and one column, what <c>SELECT count(*) AS "count"</c> gives.
    /// </summary>
    /// <param name="count">The number.</param>
    /// <param name="column">The name of the column.</param>
    public static AthenaResultSet Count(long count, string column = "count")
        => Of([column], [count]);

    /// <summary>
    /// A result of the entities: a column for every property that is a column of the entity (the names and the converters of the
    /// library apply), a row for every entity.
    /// </summary>
    /// <remarks>
    /// Arrays, nested rows and maps are written as JSON, with the names of the columns of the nested types, which is how the library reads
    /// them. Every column is in the result: a statement that selects fewer columns gets a result with more, which the library accepts.
    /// </remarks>
    /// <typeparam name="T">The entity.</typeparam>
    /// <param name="rows">The entities; none gives a result with the columns and no rows.</param>
    /// <exception cref="ArgumentException">An entity is <c>null</c>.</exception>
    public static AthenaResultSet From<T>(IEnumerable<T> rows)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(rows);

        var columns = AthenaEntityMap.For<T>().Columns;
        var text = new List<IReadOnlyList<string?>>();

        foreach (var row in rows)
        {
            if (row is null)
            {
                throw new ArgumentException("A row of entities is null.", nameof(rows));
            }

            text.Add([.. columns.Select(c => Value(c, row))]);
        }

        return new AthenaResultSet([.. columns.Select(c => c.Name)], text);
    }

    /// <summary>
    /// The result with the statistics of a query that scanned <paramref name="dataScannedInBytes"/>: the gateway counts them against its
    /// budgets and quotas and shows them in the response when it is asked to. A result that has statistics gets these instead.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="dataScannedInBytes">What the query scanned.</param>
    /// <param name="queryExecutionId">The id of the query; the fake makes one up when this is <c>null</c>.</param>
    public static AthenaResultSet WithScannedBytes(this AthenaResultSet result, long dataScannedInBytes, string? queryExecutionId = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        var id = queryExecutionId ?? result.Statistics?.QueryExecutionId ?? $"fake-query-{Guid.NewGuid():N}";

        return result with
        {
            Statistics = (result.Statistics ?? new AthenaQueryStatistics(id, 0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false))
                with { QueryExecutionId = id, DataScannedInBytes = dataScannedInBytes }
        };
    }

    /// <summary>The value as the text Athena returns it; <c>null</c> for <c>null</c>.</summary>
    internal static string? Text(object? value)
    {
        var culture = CultureInfo.InvariantCulture;

        return value switch
        {
            null => null,
            string text => text,
            bool flag => flag ? "true" : "false",
            double number => number.ToString("R", culture),
            float number => number.ToString("R", culture),
            Guid id => id.ToString("D", culture),
            DateOnly date => date.ToString("yyyy-MM-dd", culture),
            TimeOnly time => time.Ticks % TimeSpan.TicksPerMillisecond == 0
                ? time.ToString("HH:mm:ss.fff", culture)
                : time.ToString("HH:mm:ss.fffffff", culture),
            DateTime moment => Wall(moment.Kind == DateTimeKind.Local ? moment.ToUniversalTime() : moment),
            DateTimeOffset moment => Wall(moment.DateTime) + (moment.Offset == TimeSpan.Zero ? " UTC" : " " + moment.ToString("zzz", culture)),
            byte[] bytes => string.Join(' ', bytes.Select(b => b.ToString("x2", culture))),
            Enum member => EnumText(member),
            AthenaDecimal number => number.ToString(),
            // The engine prints an address of ::ffff:0:0/96 as IPv4 and keeps no scope.
            System.Net.IPAddress address => (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : new System.Net.IPAddress(address.GetAddressBytes())).ToString(),
            IFormattable number => number.ToString(null, culture),
            _ => throw new ArgumentException($"A value of {value.GetType().Name} has no text Athena would return: write it as a string.", nameof(value))
        };
    }

    private static string Wall(DateTime moment)
        => moment.Ticks % TimeSpan.TicksPerMillisecond == 0
            ? moment.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
            : moment.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture);

    // How the library stores an enum: by name or by the value of EnumMember, or by number.
    private static string EnumText(Enum member)
    {
        var type = member.GetType();

        if (type.GetCustomAttribute<AthenaEnumAttribute>() is { Storage: AthenaEnumStorage.Number })
        {
            return Convert.ChangeType(member, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture)!.ToString()!;
        }

        return type.GetField(member.ToString())?.GetCustomAttribute<EnumMemberAttribute>()?.Value ?? member.ToString();
    }

    private static string? Value(AthenaColumn column, object row)
    {
        var value = column.Property.GetValue(row);

        if (value is null)
        {
            return null;
        }

        // The column holds what the converter makes of the value of the property.
        if (column.Property.GetCustomAttribute<AthenaConverterAttribute>() is { } converter)
        {
            return Text(StoredBy(converter.Converter, value));
        }

        return column.Kind == AthenaColumnKind.Json
            ? JsonSerializer.Serialize(value, column.Property.PropertyType, s_json)
            : Text(value);
    }

    private static object StoredBy(Type converter, object model)
    {
        var instance = Activator.CreateInstance(converter)
            ?? throw new InvalidOperationException($"The converter {converter.Name} could not be created.");

        return converter.GetMethod(nameof(AthenaValueConverter<int, int>.ToStored))!.Invoke(instance, [model])!;
    }

    private static JsonSerializerOptions CreateJsonOptions()
        => new()
        {
            Converters = { new JsonStringEnumConverter() },
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { UseColumnNames } }
        };

    // The fields of a nested row are named as the library reads them: by the name of the column of the property.
    private static void UseColumnNames(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        var map = AthenaEntityMap.For(typeInfo.Type);

        for (var i = typeInfo.Properties.Count - 1; i >= 0; i--)
        {
            var property = typeInfo.Properties[i];
            var member = property.AttributeProvider as MemberInfo;

            if (map.FindByMember(member) is { } column)
            {
                property.Name = column.Name;
            }
            else if (member is not null && (member.IsDefined(typeof(AthenaIgnoreAttribute), false) || member.IsDefined(typeof(AthenaRelationAttribute), false)))
            {
                typeInfo.Properties.RemoveAt(i);
            }
        }
    }
}

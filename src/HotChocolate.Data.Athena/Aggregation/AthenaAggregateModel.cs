using System.Text;
using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena;

public enum AthenaAggregateFunction
{
    Count,
    CountDistinct,
    ApproxDistinct,
    Sum,
    Avg,
    Min,
    Max
}

public enum AthenaSortDirection
{
    Asc,
    Desc
}

/// <summary>
/// A group of an aggregation that was requested through GraphQL: its keys and aggregate values.
/// </summary>
public sealed class AthenaAggregateRow
{
    private readonly IReadOnlyDictionary<string, string?> _values;

    public AthenaAggregateRow()
        : this(new Dictionary<string, string?>())
    {
    }

    private readonly AthenaNonFiniteHandling _nonFinite;

    internal AthenaAggregateRow(IReadOnlyDictionary<string, string?> values, AthenaNonFiniteHandling nonFinite = default)
    {
        _values = values;
        _nonFinite = nonFinite;
    }

    /// <summary>
    /// Returns the value of the result column <paramref name="alias"/>, or <c>null</c> when it was not computed.
    /// </summary>
    public object? GetValue(string alias, Type type)
    {
        if (!_values.TryGetValue(alias, out var raw) || raw is null)
        {
            return null;
        }

        object value;

        try
        {
            value = AthenaRowMapper.ConvertValue(raw, type);
        }
        catch (Exception ex) when (AthenaRowMapper.IsConversionError(ex))
        {
            throw AthenaRowMapper.InvalidValue(alias, type, ex);
        }

        if (!AthenaRowMapper.IsNonFinite(value) || _nonFinite == AthenaNonFiniteHandling.Keep)
        {
            return value;
        }

        if (_nonFinite == AthenaNonFiniteHandling.Error)
        {
            throw AthenaRowMapper.InvalidValue(alias, type, new AthenaRowMapper.NonFiniteException());
        }

        AthenaDiagnostics.ValuesReplaced.Add(1);
        return null;
    }
}

/// <summary>
/// A condition on an aggregate, an item of the <c>having</c> argument.
/// </summary>
public sealed class AthenaAggregateCondition
{
    public AthenaAggregateFunction Function { get; set; }

    /// <summary>The property the function is applied to, not needed for <see cref="AthenaAggregateFunction.Count"/>.</summary>
    public string? Field { get; set; }

    public double? Eq { get; set; }

    public double? Neq { get; set; }

    public double? Gt { get; set; }

    public double? Gte { get; set; }

    public double? Lt { get; set; }

    public double? Lte { get; set; }
}

/// <summary>
/// An item of the <c>order</c> argument: a group key, or a function applied to a field.
/// </summary>
public sealed class AthenaAggregateOrder
{
    public string? Key { get; set; }

    public AthenaAggregateFunction? Function { get; set; }

    public string? Field { get; set; }

    public AthenaSortDirection Direction { get; set; }
}

/// <summary>
/// The naming and typing rules shared by the generated schema and the SQL generator.
/// </summary>
internal static class AthenaAggregateSchema
{
    private static readonly HashSet<Type> s_integers = [typeof(byte), typeof(short), typeof(int), typeof(long)];
    private static readonly HashSet<Type> s_fractions = [typeof(float), typeof(double), typeof(decimal), typeof(AthenaDecimal)];

    /// <summary>Only plain values can be grouped and aggregated.</summary>
    public static IEnumerable<AthenaColumn> Columns(Type entityType)
        => AthenaEntityMap.For(entityType).Columns.Where(c => c.Kind == AthenaColumnKind.Scalar);

    public static string FieldName(AthenaColumn column)
        => char.ToLowerInvariant(column.Property.Name[0]) + column.Property.Name[1..];

    /// <summary><c>CustomerUpper</c> becomes <c>CUSTOMER_UPPER</c>.</summary>
    public static string EnumName(AthenaColumn column)
    {
        var name = column.Property.Name;
        var builder = new StringBuilder();

        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1]))
            {
                builder.Append('_');
            }

            builder.Append(char.ToUpperInvariant(name[i]));
        }

        return builder.ToString();
    }

    public static string KeyAlias(AthenaColumn column) => $"k_{column.Name}";

    public static string Alias(AthenaAggregateFunction function, AthenaColumn? column)
        => column is null ? "count" : $"{function.ToString().ToLowerInvariant()}_{column.Name}";

    public static string Sql(AthenaAggregateFunction function, AthenaColumn? column)
        => function switch
        {
            AthenaAggregateFunction.Count => "count(*)",
            AthenaAggregateFunction.CountDistinct => $"count(DISTINCT {column!.Sql})",
            AthenaAggregateFunction.ApproxDistinct => $"approx_distinct({column!.Sql})",
            AthenaAggregateFunction.Sum => $"sum({column!.Sql})",
            AthenaAggregateFunction.Avg => $"avg({column!.Sql})",
            AthenaAggregateFunction.Min => $"min({column!.ValueSql})",
            AthenaAggregateFunction.Max => $"max({column!.ValueSql})",
            _ => throw new ArgumentOutOfRangeException(nameof(function))
        };

    public static bool Supports(AthenaAggregateFunction function, AthenaColumn column)
        => function is not (AthenaAggregateFunction.Sum or AthenaAggregateFunction.Avg) || IsNumeric(column);

    /// <summary>The nullable .NET type of the result of <paramref name="function"/>.</summary>
    public static Type ResultType(AthenaAggregateFunction function, AthenaColumn column)
    {
        var type = Unwrap(column);

        switch (function)
        {
            case AthenaAggregateFunction.Sum:
                return s_integers.Contains(type) ? typeof(long?)
                    : type == typeof(decimal) ? typeof(decimal?)
                    : type == typeof(AthenaDecimal) ? typeof(AthenaDecimal?)
                    : typeof(double?);
            case AthenaAggregateFunction.Avg:
                return typeof(double?);
            case AthenaAggregateFunction.Min or AthenaAggregateFunction.Max:
                return KeyType(column);
            default:
                return typeof(long?);
        }
    }

    public static Type KeyType(AthenaColumn column)
    {
        var type = Unwrap(column);
        return type.IsValueType ? typeof(Nullable<>).MakeGenericType(type) : type;
    }

    private static bool IsNumeric(AthenaColumn column)
        => s_integers.Contains(Unwrap(column)) || s_fractions.Contains(Unwrap(column));

    private static Type Unwrap(AthenaColumn column)
        => Nullable.GetUnderlyingType(column.Property.PropertyType) ?? column.Property.PropertyType;
}

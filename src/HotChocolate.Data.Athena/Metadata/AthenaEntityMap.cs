using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// The mapping between the properties of an entity and the columns of an Athena table.
/// </summary>
public sealed class AthenaEntityMap
{
    private static readonly ConcurrentDictionary<Type, AthenaEntityMap> s_maps = new();

    private readonly Dictionary<string, AthenaColumn> _byProperty;
    private readonly Dictionary<string, AthenaColumn> _byColumn;

    private AthenaEntityMap(Type type)
    {
        var nullability = new NullabilityInfoContext();

        Columns = type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite
                && p.GetIndexParameters().Length == 0
                && !p.IsDefined(typeof(AthenaIgnoreAttribute))
                && !p.IsDefined(typeof(AthenaRelationAttribute)))
            // The fields of a row without names are matched by the order of the properties in the class.
            .OrderBy(p => p.MetadataToken)
            .Select(p => (p, a: p.GetCustomAttribute<AthenaColumnAttribute>(), partition: p.GetCustomAttribute<AthenaPartitionAttribute>()))
            .Select(x => (x.p, x.a, x.partition, encoding: AthenaPartitionEncoding.Create(x.p, x.partition, x.a?.Name ?? x.p.Name.ToLowerInvariant())))
            .Select(x => new AthenaColumn(
                x.p,
                x.a?.Name ?? x.p.Name.ToLowerInvariant(),
                x.partition is not null,
                AthenaRowMapper.GetKind(x.p.PropertyType))
            {
                IsRequiredPartition = x.partition is { Required: true } or { Equality: true },
                IsEqualityPartition = x.partition is { Equality: true },
                PartitionTransform = x.partition?.Transform ?? AthenaPartitionTransform.Identity,
                IsBoundedPartition = x.partition is { BoundedRange: true } or { MaxRange: > 0 },
                MaxPartitionRange = x.partition is { MaxRange: > 0 and var maxRange } ? maxRange : null,
                IsFixedLength = x.a?.FixedLength == true,
                NullHandling = x.a?.NullHandlingOverride,
                InvalidValueHandling = x.a?.InvalidValueHandlingOverride,
                NonFiniteNumberHandling = x.a?.NonFiniteNumberHandlingOverride,
                Encoding = x.encoding,
                Expression = x.encoding?.ValueExpression ?? x.p.GetCustomAttribute<AthenaExpressionAttribute>()?.Sql,
                IsNullable = Nullable.GetUnderlyingType(x.p.PropertyType) is not null
                    || (!x.p.PropertyType.IsValueType && nullability.Create(x.p).WriteState != NullabilityState.NotNull)
            })
            .ToArray();

        IsPositional = type.GetCustomAttribute<AthenaRowAttribute>()?.Positional == true;

        _byProperty = Columns.ToDictionary(c => c.Property.Name);
        _byColumn = Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<AthenaColumn> Columns { get; }

    public bool HasPartitions => Columns.Any(c => c.IsPartition);

    /// <summary>The type stands for a <c>row</c> whose fields have no names.</summary>
    public bool IsPositional { get; }

    /// <summary>
    /// The expression of the field <paramref name="column"/> of the row <paramref name="row"/>:
    /// <c>row."name"</c>, or <c>row[2]</c> when the fields have no names.
    /// </summary>
    public string FieldSql(string row, AthenaColumn column)
        => IsPositional ? $"{row}[{Columns.ToList().IndexOf(column) + 1}]" : $"{row}.{column.Sql}";

    public static AthenaEntityMap For<T>() => For(typeof(T));

    public static AthenaEntityMap For(Type type) => s_maps.GetOrAdd(type, static t => new AthenaEntityMap(t));

    public AthenaColumn? FindByMember(MemberInfo? member)
        => member is not null && _byProperty.TryGetValue(member.Name, out var column) ? column : null;

    /// <summary>
    /// Returns the column of the property that <paramref name="property"/> selects: <c>x => x.Zone</c>.
    /// </summary>
    public AthenaColumn GetColumn(LambdaExpression property)
    {
        var body = property.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert
            ? convert.Operand
            : property.Body;

        return FindByMember((body as MemberExpression)?.Member)
            ?? throw new ArgumentException($"`{property}` does not select a mapped property.", nameof(property));
    }

    public AthenaColumn? FindByColumn(string name)
        => _byColumn.TryGetValue(name, out var column) ? column : null;
}

public sealed record AthenaColumn(PropertyInfo Property, string Name, bool IsPartition, AthenaColumnKind Kind)
{
    /// <summary>Every query has to restrict this partition column.</summary>
    public bool IsRequiredPartition { get; init; }

    /// <summary>Every query has to restrict this partition column with an equality or a list.</summary>
    public bool IsEqualityPartition { get; init; }

    /// <summary>How an Iceberg table derives its partition from this column.</summary>
    public AthenaPartitionTransform PartitionTransform { get; init; }

    /// <summary>The partition is a hash bucket of this column: only equalities restrict it.</summary>
    public bool IsBucketPartition => PartitionTransform == AthenaPartitionTransform.Bucket;

    /// <summary>A range restricts this partition column only when it has both ends.</summary>
    public bool IsBoundedPartition { get; init; }

    /// <summary>The widest range that restricts this partition column, see <see cref="AthenaPartitionAttribute.MaxRange"/>.</summary>
    public double? MaxPartitionRange { get; init; }

    /// <summary>The column may contain <c>NULL</c>. Reference types without annotations count as nullable.</summary>
    public bool IsNullable { get; init; }

    /// <summary>Overrides <see cref="AthenaOptions.NullHandling"/>.</summary>
    public AthenaNullHandling? NullHandling { get; init; }

    /// <summary>Overrides <see cref="AthenaOptions.InvalidValueHandling"/>.</summary>
    public AthenaInvalidValueHandling? InvalidValueHandling { get; init; }

    /// <summary>Overrides <see cref="AthenaOptions.NonFiniteNumberHandling"/>.</summary>
    public AthenaNonFiniteHandling? NonFiniteNumberHandling { get; init; }

    /// <summary>The SQL expression the value is computed with, <c>null</c> for a plain column.</summary>
    public string? Expression { get; init; }

    /// <summary>
    /// The partition holds the date of this column in another form; <see cref="Expression"/> turns it into the date.
    /// </summary>
    internal AthenaPartitionEncoding? Encoding { get; init; }

    /// <summary><c>column = value</c>, written against the stored form of a partition when it has one.</summary>
    internal string EqualsSql(object value) => Encoding?.Compare("=", value) ?? PrestoSqlFormatter.FormatEquals(Sql, value);

    /// <summary><c>column IN (values)</c>, written against the stored form of a partition when it has one.</summary>
    internal string InSql(IReadOnlyCollection<object?> values) => Encoding?.In(values) ?? PrestoSqlFormatter.FormatIn(Sql, values);

    /// <summary>
    /// The current user sees the column masked (<see cref="AthenaColumnMask"/>): <see cref="Expression"/> is
    /// the masked value, and every use of the column works with it.
    /// </summary>
    public bool IsMasked { get; init; }

    /// <summary>The quoted name of the column in the result.</summary>
    public string Alias { get; } = PrestoSqlFormatter.QuoteIdentifier(Name);

    /// <summary>The column is <c>char(n)</c>, or a collection of such values.</summary>
    public bool IsFixedLength { get; init; }

    /// <summary>The expression to compare and sort by.</summary>
    public string Sql => Expression is null ? Alias : $"({Expression})";

    /// <summary>
    /// The expression whose value is returned or matched against a pattern: without the padding of <c>char(n)</c>.
    /// </summary>
    public string ValueSql => IsFixedLength && Kind == AthenaColumnKind.Scalar ? $"rtrim({Sql})" : Sql;

    /// <summary>The select item. Complex values are read as JSON, their textual form cannot be parsed reliably.</summary>
    public string SelectSql
    {
        get
        {
            var value = Expression ?? Alias;

            if (IsMasked)
            {
                // The mask is the whole value: there is nothing left to convert to JSON or to trim.
                return $"{value} AS {Alias}";
            }

            if (Kind == AthenaColumnKind.Json)
            {
                return $"{AthenaJsonProjection.Build(Property.PropertyType, value, Sql, IsFixedLength)} AS {Alias}";
            }

            if (IsFixedLength)
            {
                return $"{ValueSql} AS {Alias}";
            }

            return Expression is null ? Alias : $"{value} AS {Alias}";
        }
    }
}

public enum AthenaColumnKind
{
    /// <summary>A value that is converted from its textual form.</summary>
    Scalar,

    /// <summary><c>varbinary</c>, printed by Athena as space separated hex bytes.</summary>
    Binary,

    /// <summary><c>array</c>, <c>map</c>, <c>row</c> or <c>json</c>.</summary>
    Json
}

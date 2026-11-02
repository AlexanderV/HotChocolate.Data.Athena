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

        var columns = type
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
                PartitionScanEstimate = x.partition is { ScanEstimatePerValue: > 0 and var perValue } ? perValue : null,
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

        // What a computed column reads decides who may use it and what they see of it.
        var stored = columns
            .Where(c => c.Encoding is not null || !c.Property.IsDefined(typeof(AthenaExpressionAttribute)))
            .ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        Columns = columns
            .Select(c => GetReads(type, c, stored) is { Count: > 0 } reads
                ? c with { Reads = reads, InheritsAccess = c.Property.GetCustomAttribute<AthenaExpressionAttribute>()!.InheritAccess }
                : c)
            .ToArray();

        IsPositional = type.GetCustomAttribute<AthenaRowAttribute>()?.Positional == true;
        Key = FindKey(type, Columns);

        _byProperty = Columns.ToDictionary(c => c.Property.Name);
        _byColumn = Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<AthenaColumn> Columns { get; }

    /// <summary>
    /// The column that identifies a row: the property with <see cref="AthenaKeyAttribute"/>, else <c>Id</c>;
    /// <c>null</c> when the entity has neither.
    /// </summary>
    internal AthenaColumn? Key { get; }

    private static AthenaColumn? FindKey(Type type, IReadOnlyList<AthenaColumn> columns)
    {
        var marked = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.IsDefined(typeof(AthenaKeyAttribute)))
            .ToArray();

        if (marked.Length > 1)
        {
            throw new InvalidOperationException(
                $"`{type.Name}` has {marked.Length} properties with [AthenaKey] ({string.Join(", ", marked.Select(p => p.Name))}); the key is one property.");
        }

        if (marked.Length == 1)
        {
            return columns.FirstOrDefault(c => c.Property == marked[0])
                ?? throw new InvalidOperationException(
                    $"`{type.Name}.{marked[0].Name}` has [AthenaKey] but is not a column of the entity: it is ignored, read-only or a relation.");
        }

        return columns.FirstOrDefault(c => c.Property.Name == "Id");
    }

    private static IReadOnlyList<AthenaColumnRead> GetReads(Type type, AthenaColumn column, Dictionary<string, AthenaColumn> stored)
    {
        var expression = column.Property.GetCustomAttribute<AthenaExpressionAttribute>();

        if (expression is null || column.Encoding is not null)
        {
            return [];
        }

        try
        {
            return AthenaExpressionReads.Find(expression.Sql, stored.GetValueOrDefault);
        }
        catch (GraphQLException) when (!expression.InheritAccess)
        {
            // Nothing depends on what such a column reads but the way it is sorted by.
            return [];
        }
        catch (GraphQLException error)
        {
            throw new InvalidOperationException(
                $"The expression of `{type.Name}.{column.Property.Name}` is not a single SQL expression, so the columns "
                + $"it reads cannot be found: {error.Message} Correct it, or set "
                + $"{nameof(AthenaExpressionAttribute.InheritAccess)} = false when the value needs no protection of its columns.");
        }
    }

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

    /// <summary>The bytes a query scans for one value of this partition column, see <see cref="AthenaPartitionAttribute.ScanEstimatePerValue"/>.</summary>
    public long? PartitionScanEstimate { get; init; }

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

    /// <summary>Where the expression of a computed column reads the columns of the table.</summary>
    internal IReadOnlyList<AthenaColumnRead> Reads { get; init; } = [];

    /// <summary>The computed column is as protected as the columns it reads, see <see cref="AthenaExpressionAttribute.InheritAccess"/>.</summary>
    internal bool InheritsAccess { get; init; }

    /// <summary>The reads whose permissions and masks the column takes over.</summary>
    internal IReadOnlyList<AthenaColumnRead> ProtectedReads => InheritsAccess ? Reads : [];

    /// <summary>
    /// The computed column reads masked columns, and <see cref="Expression"/> reads their masked values.
    /// <c>null</c> when it reads none, or when the column has a mask of its own on top.
    /// </summary>
    internal AthenaMaskedReads? MaskedReads { get; init; }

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

            if (IsMasked && MaskedReads is null)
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

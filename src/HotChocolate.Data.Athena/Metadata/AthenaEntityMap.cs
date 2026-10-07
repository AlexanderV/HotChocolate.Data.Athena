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
            .Select(p => new AthenaColumn(
                p,
                p.GetCustomAttribute<AthenaColumnAttribute>()?.Name ?? p.Name.ToLowerInvariant(),
                p.IsDefined(typeof(AthenaPartitionAttribute)),
                AthenaRowMapper.GetKind(p.PropertyType))
            {
                Expression = p.GetCustomAttribute<AthenaExpressionAttribute>()?.Sql,
                IsNullable = Nullable.GetUnderlyingType(p.PropertyType) is not null
                    || (!p.PropertyType.IsValueType && nullability.Create(p).WriteState != NullabilityState.NotNull)
            })
            .ToArray();

        _byProperty = Columns.ToDictionary(c => c.Property.Name);
        _byColumn = Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<AthenaColumn> Columns { get; }

    public bool HasPartitions => Columns.Any(c => c.IsPartition);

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
    /// <summary>The column may contain <c>NULL</c>. Reference types without annotations count as nullable.</summary>
    public bool IsNullable { get; init; }

    /// <summary>The SQL expression the value is computed with, <c>null</c> for a plain column.</summary>
    public string? Expression { get; init; }

    /// <summary>The quoted name of the column in the result.</summary>
    public string Alias { get; } = PrestoSqlFormatter.QuoteIdentifier(Name);

    /// <summary>The expression to filter, sort and group by.</summary>
    public string Sql => Expression is null ? Alias : $"({Expression})";

    /// <summary>The select item. Complex values are read as JSON, their textual form cannot be parsed reliably.</summary>
    public string SelectSql
    {
        get
        {
            var value = Expression ?? Alias;

            if (Kind == AthenaColumnKind.Json)
            {
                return $"CAST({value} AS JSON) AS {Alias}";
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

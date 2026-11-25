using System.Reflection;
using HotChocolate.Data.Projections.Context;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// The fields of a <c>row</c> (or of the rows of an <c>array</c>) that a query selects. The select item of such a column
/// rebuilds the row from these fields only, so the rest of it never leaves the engine (TYPE-03).
/// A field whose value is <c>null</c> is read whole.
/// </summary>
internal sealed class AthenaNestedSelection
{
    private AthenaNestedSelection(IReadOnlyDictionary<AthenaColumn, AthenaNestedSelection?> fields) => Fields = fields;

    public IReadOnlyDictionary<AthenaColumn, AthenaNestedSelection?> Fields { get; }

    /// <summary>
    /// What the selection of <paramref name="selected"/> asks of the value of <paramref name="type"/>:
    /// <c>null</c> when it needs all of it, or when the selection says nothing about its fields.
    /// </summary>
    public static AthenaNestedSelection? Of(ISelectedField selected, Type type)
    {
        if (AthenaJsonProjection.RowOf(type) is not { } row
            || selected.Type.NamedType() is not ObjectType objectType
            || objectType.RuntimeType != row)
        {
            return null;
        }

        var map = AthenaEntityMap.For(row);
        var fields = new Dictionary<AthenaColumn, AthenaNestedSelection?>();

        foreach (var child in selected.GetFields())
        {
            if (child.Field.IsIntrospectionField)
            {
                continue;
            }

            // A field with a resolver of its own may read any property of the row.
            if (child.Field is not ObjectField { Member: PropertyInfo member } || map.FindByMember(member) is not { } column)
            {
                return null;
            }

            var inner = Of(child, column.Property.PropertyType);

            fields[column] = fields.TryGetValue(column, out var before) ? Union(before, inner) : inner;
        }

        // Nothing but `__typename`: there is no field to rebuild the row from.
        if (fields.Count == 0)
        {
            return null;
        }

        // Every field, and every one of them whole: the row is read as it is.
        return map.Columns.All(c => fields.TryGetValue(c, out var inner) && inner is null)
            ? null
            : new AthenaNestedSelection(fields);
    }

    /// <summary>
    /// The fields two selections of the same value ask for together. <c>null</c> stands for the whole value:
    /// it is what the union is when either of them is.
    /// </summary>
    public static AthenaNestedSelection? Union(AthenaNestedSelection? first, AthenaNestedSelection? second)
    {
        if (first is null || second is null)
        {
            return null;
        }

        var fields = new Dictionary<AthenaColumn, AthenaNestedSelection?>(first.Fields);

        foreach (var (column, inner) in second.Fields)
        {
            fields[column] = fields.TryGetValue(column, out var before) ? Union(before, inner) : inner;
        }

        return new AthenaNestedSelection(fields);
    }

    /// <summary>
    /// The parts of the columns that the fields ask for, by the column. A column that is read in full for any reason is not in it:
    /// when another selection of it needs it whole, or when a resolver reads it (<see cref="AthenaRequiresAttribute"/>).
    /// </summary>
    public static Dictionary<AthenaColumn, AthenaNestedSelection> Read(AthenaEntityMap map, IEnumerable<ISelectedField> fields)
    {
        var parts = new Dictionary<AthenaColumn, AthenaNestedSelection?>();
        var whole = new HashSet<string>();

        foreach (var selected in fields)
        {
            if (selected.Field is ObjectField { Member: PropertyInfo member } && map.FindByMember(member) is { } column)
            {
                if (column.Kind != AthenaColumnKind.Json || column.Arguments is not null)
                {
                    continue;
                }

                var part = Of(selected, column.Property.PropertyType);

                parts[column] = parts.TryGetValue(column, out var before) ? Union(before, part) : part;
            }
            else if (selected.Field is ObjectField resolverField
                && (resolverField.ResolverMember ?? resolverField.Member)?.GetCustomAttribute<AthenaRequiresAttribute>() is { } requires)
            {
                whole.UnionWith(requires.Properties);
            }
        }

        return parts
            .Where(p => p.Value is not null && !whole.Contains(p.Key.Property.Name))
            .ToDictionary(p => p.Key, p => p.Value!);
    }
}

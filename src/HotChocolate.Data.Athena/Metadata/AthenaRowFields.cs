using System.Linq.Expressions;
using System.Reflection;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// A field of a column that holds a row (MIX-01, MIX-02): <paramref name="Root"/> is the column of the entity, as it is declared,
/// <paramref name="Fields"/> are the columns of the fields down to this one, the last of them is the value.
/// </summary>
internal sealed record AthenaRowField(AthenaColumn Root, IReadOnlyList<AthenaColumn> Fields)
{
    /// <summary>The names of the properties from the entity down to the field: <c>Origin.Geo.Lat</c>.</summary>
    public string Id => string.Join('.', Fields.Select(field => field.Property.Name).Prepend(Root.Property.Name));
}

/// <summary>
/// The fields of a row as columns that are read from the column that holds it: <c>("address"."city")</c>. They are no columns of
/// the table, but the engine orders, groups and aggregates them as it does the columns, so the rest of the library can too.
/// Rights and masks are those of the column that holds the row, as in the filter (FLT-02).
/// </summary>
internal static class AthenaRowFields
{
    /// <summary>
    /// The column of the field that <paramref name="fields"/> leads to below the row of <paramref name="root"/>.
    /// </summary>
    /// <param name="root">The column of the entity, as it is declared.</param>
    /// <param name="masked">The column as the current user sees it: masked or as it is. The field is read from this one.</param>
    /// <param name="fields">The columns of the fields, each a field of the row the one before it holds.</param>
    public static AthenaColumn Column(AthenaColumn root, AthenaColumn masked, IReadOnlyList<AthenaColumn> fields)
    {
        var sql = masked.Sql;
        var current = root;

        foreach (var field in fields)
        {
            sql = RowMap(current).FieldSql(sql, field);
            current = field;
        }

        // The name is that of a field of an alias in the result: it is not the name of a property, nor of a column.
        return new AthenaColumn(current.Property, string.Join('.', fields.Select(field => field.Name).Prepend(root.Name)), false, current.Kind)
        {
            Expression = sql,
            // A row may be null, and so is every field of it.
            IsNullable = true,
            IsFixedLength = current.IsFixedLength,
            IsMasked = masked.IsMasked,
            // When the root is selected as something else than itself (as JSON, masked), its name in ORDER BY means that select item.
            Reads = [new AthenaColumnRead(root, 0, 0)],
            RowField = new AthenaRowField(root, fields)
        };
    }

    /// <summary>
    /// Follows <paramref name="members"/> below the row of <paramref name="root"/>.
    /// </summary>
    /// <param name="names">The names of the fields as they are called to the user, the root first, for <paramref name="error"/>.</param>
    /// <returns>The columns of the fields, or <c>null</c> when a member is no field of a row (<paramref name="error"/> says why).</returns>
    public static AthenaColumn[]? Follow(AthenaColumn root, IReadOnlyList<MemberInfo> members, IReadOnlyList<string> names, out string? error)
    {
        var current = root;
        var fields = new AthenaColumn[members.Count];

        for (var i = 0; i < members.Count; i++)
        {
            var path = string.Join('.', names.Take(i + 2));

            if (!AthenaTranslatable.IsRowColumn(current))
            {
                error = $"`{names[i]}` is not a row, `{path}` has no meaning.";
                return null;
            }

            var column = RowMap(current).FindByMember(members[i]);

            if (column is null)
            {
                error = $"The field `{path}` is not mapped to an Athena column.";
                return null;
            }

            if (column.Converter is not null)
            {
                error = $"`{path}` has a converter, which does not work on the field of a row.";
                return null;
            }

            // The engine has no such field in the row: an expression is computed from the columns of the table.
            if (column.Expression is not null)
            {
                error = $"`{path}` is computed by an expression, which does not work on the field of a row.";
                return null;
            }

            fields[i] = current = column;
        }

        error = null;
        return fields;
    }

    /// <summary>
    /// The column that <paramref name="property"/> selects: <c>x => x.Zone</c>, or the field of a row, <c>x => x.Address.City</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The expression selects no column and no field of a row.</exception>
    public static AthenaColumn FromExpression(AthenaEntityMap map, LambdaExpression property)
    {
        var members = new List<MemberInfo>();
        var expression = property.Body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert
            ? convert.Operand
            : property.Body;

        while (expression is MemberExpression member)
        {
            members.Insert(0, member.Member);
            expression = member.Expression;
        }

        // One member is the column of the entity, as it always was.
        if (members.Count < 2 || expression != property.Parameters[0])
        {
            return map.GetColumn(property);
        }

        var root = map.FindByMember(members[0])
            ?? throw new ArgumentException($"`{property}` does not select a mapped property.", nameof(property));
        var fields = Follow(root, members.Skip(1).ToArray(), members.Select(member => member.Name).ToArray(), out var error)
            ?? throw new ArgumentException($"`{property}` does not select a field of a row: {error}", nameof(property));

        return Column(root, root, fields);
    }

    /// <summary>
    /// The value fields of every row of the entity, on every level: what the engine can order, group by and aggregate. A row that
    /// contains itself is followed once.
    /// </summary>
    public static IEnumerable<AthenaColumn> Of(AthenaEntityMap map)
    {
        foreach (var root in map.Columns.Where(AthenaTranslatable.IsRowColumn))
        {
            AthenaColumn[][] values;

            try
            {
                values = Values(root, [], [Unwrap(root)]).ToArray();
            }
            catch (InvalidOperationException)
            {
                // Not a type the library can map: it has no fields to read.
                continue;
            }

            foreach (var fields in values)
            {
                yield return Column(root, root, fields);
            }
        }
    }

    private static IEnumerable<AthenaColumn[]> Values(AthenaColumn row, AthenaColumn[] path, HashSet<Type> visiting)
    {
        foreach (var field in RowMap(row).Columns)
        {
            if (field.Converter is not null || field.Expression is not null)
            {
                continue;
            }

            AthenaColumn[] fields = [.. path, field];

            if (field.Kind == AthenaColumnKind.Scalar)
            {
                yield return fields;
            }
            else if (AthenaTranslatable.IsRowColumn(field) && visiting.Add(Unwrap(field)))
            {
                foreach (var nested in Values(field, fields, visiting))
                {
                    yield return nested;
                }

                visiting.Remove(Unwrap(field));
            }
        }
    }

    private static AthenaEntityMap RowMap(AthenaColumn row) => AthenaEntityMap.For(Unwrap(row));

    private static Type Unwrap(AthenaColumn column) => Nullable.GetUnderlyingType(column.Property.PropertyType) ?? column.Property.PropertyType;
}

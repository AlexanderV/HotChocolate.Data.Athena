using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Sorting;

namespace HotChocolate.Data.Athena;

/// <summary>
/// <c>order</c> by the fields of a column that holds a <c>row</c> (MIX-01): <c>ORDER BY "address"."city"</c>. A field belongs
/// to its root column, which is the column the rights and the masks of the user apply to, as in the filter (FLT-02).
/// </summary>
internal static class AthenaNestedSort
{
    /// <summary>
    /// The sort items of what <paramref name="nested"/> names below the column <paramref name="root"/>, in the order the client
    /// wrote them.
    /// </summary>
    /// <param name="root">The column of the entity, as it is declared.</param>
    /// <param name="masked">The column as the current user sees it: masked or as it is.</param>
    /// <param name="field">The name of the column in <c>order</c>, for the messages.</param>
    /// <param name="nested">The sort of the row: its fields, which may be rows themselves.</param>
    public static IEnumerable<AthenaSortItem> Items(AthenaColumn root, AthenaColumn masked, string field, ISortingInfo nested)
    {
        var leaves = new List<(List<MemberInfo> Members, List<string> Names, ISortingValueNode Value)>();

        Collect(nested, [], [field], leaves);

        foreach (var (members, names, value) in leaves)
        {
            var (descending, nullsFirst) = AthenaSortOperations.Read(value, names[^1]);

            yield return Item(root, masked, members, names, descending, nullsFirst);
        }
    }

    /// <summary>
    /// The item that sorts by the field the chain of <paramref name="members"/> leads to, starting below the row of
    /// <paramref name="root"/>: <c>"address"."geo"."lat"</c> for <c>Geo</c> and <c>Lat</c> of <c>Address</c>.
    /// </summary>
    /// <param name="names">The names of the fields as the client knows them, the root column first, for the messages.</param>
    public static AthenaSortItem Item(
        AthenaColumn root,
        AthenaColumn masked,
        IReadOnlyList<MemberInfo> members,
        IReadOnlyList<string> names,
        bool descending,
        bool nullsFirst)
    {
        var current = root;
        var sql = masked.Sql;
        var path = new List<PropertyInfo> { root.Property };
        var columnNames = new List<string> { root.Name };

        for (var i = 0; i < members.Count; i++)
        {
            var field = string.Join('.', names.Take(i + 2));

            if (!AthenaTranslatable.IsRowColumn(current))
            {
                throw new GraphQLException($"Sorting by `{field}` is not supported for Athena: `{names[i]}` is not a row.");
            }

            var rowMap = AthenaEntityMap.For(Nullable.GetUnderlyingType(current.Property.PropertyType) ?? current.Property.PropertyType);
            var column = rowMap.FindByMember(members[i])
                ?? throw new GraphQLException($"The field `{field}` is not mapped to an Athena column.");

            if (column.Converter is not null)
            {
                throw new GraphQLException($"`{field}` has a converter, which does not work on the field of a row.");
            }

            sql = rowMap.FieldSql(sql, column);
            current = column;
            path.Add(column.Property);
            columnNames.Add(column.Name);
        }

        if (current.Kind == AthenaColumnKind.Json)
        {
            throw new GraphQLException($"Sorting by `{string.Join('.', names)}` is not supported for Athena: the engine does not order json, arrays and maps.");
        }

        // The sort key is a select item of its own, no property is mapped to it. It reads the root column: when that is selected as
        // something else than itself (as JSON, masked), the name means the select item in ORDER BY, see AthenaQueryDefinition.
        var key = new AthenaColumn(current.Property, string.Join('.', columnNames), false, current.Kind)
        {
            Expression = sql,
            // A row may be null, and so is every field of it.
            IsNullable = true,
            Reads = [new AthenaColumnRead(root, 0, 0)]
        };

        return new AthenaSortItem(key, descending) { NullsFirst = nullsFirst, Path = path };
    }

    // The fields below a row, depth first, in the order they were written: one leaf is one value of ASC or DESC.
    private static void Collect(
        ISortingInfo info,
        List<MemberInfo> members,
        List<string> names,
        List<(List<MemberInfo> Members, List<string> Names, ISortingValueNode Value)> leaves)
    {
        foreach (var field in info.GetFields())
        {
            var member = field.Field.Member
                ?? throw new GraphQLException($"The field `{string.Join('.', names.Append(field.Field.Name))}` is not mapped to an Athena column.");
            var path = new List<MemberInfo>(members) { member };
            var fieldNames = new List<string>(names) { field.Field.Name };

            switch (field.Value)
            {
                case ISortingInfo row:
                    Collect(row, path, fieldNames, leaves);
                    break;

                case null:
                    throw new GraphQLException($"Sorting by the nested object `{string.Join('.', fieldNames)}` is not supported for Athena.");

                default:
                    leaves.Add((path, fieldNames, field.Value));
                    break;
            }
        }
    }
}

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
    /// <param name="allowIgnoreCase">The server lets the client sort text without regard to case (FLT-20).</param>
    public static IEnumerable<AthenaSortItem> Items(AthenaColumn root, AthenaColumn masked, string field, ISortingInfo nested, bool allowIgnoreCase = true)
    {
        var leaves = new List<(List<MemberInfo> Members, List<string> Names, ISortingValueNode Value)>();

        Collect(nested, [], [field], leaves);

        foreach (var (members, names, value) in leaves)
        {
            var choice = AthenaSortOperations.Read(value, names[^1]);

            yield return Item(root, masked, members, names, choice.Descending, choice.NullsFirst, choice.IgnoreCase, allowIgnoreCase);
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
        bool nullsFirst,
        bool ignoreCase = false,
        bool allowIgnoreCase = true)
    {
        var fields = AthenaRowFields.Follow(root, members, names, out var error)
            ?? throw AthenaException.Create($"Sorting by `{string.Join('.', names.Take(members.Count + 1))}` is not supported for Athena: {error}");

        if (fields[^1].Kind == AthenaColumnKind.Json)
        {
            throw AthenaException.Create($"Sorting by `{string.Join('.', names)}` is not supported for Athena: the engine does not order json, arrays and maps.");
        }

        AthenaSortOperations.Check(ignoreCase, fields[^1], string.Join('.', names), allowIgnoreCase);

        // The sort key is a select item of its own, no property is mapped to it.
        var key = AthenaRowFields.Column(root, masked, fields);

        return new AthenaSortItem(key, descending) { NullsFirst = nullsFirst, IgnoreCase = ignoreCase, Path = [root.Property, .. fields.Select(field => field.Property)] };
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
                ?? throw AthenaException.Create($"The field `{string.Join('.', names.Append(field.Field.Name))}` is not mapped to an Athena column.");
            var path = new List<MemberInfo>(members) { member };
            var fieldNames = new List<string>(names) { field.Field.Name };

            switch (field.Value)
            {
                case ISortingInfo row:
                    Collect(row, path, fieldNames, leaves);
                    break;

                case null:
                    throw AthenaException.Create($"Sorting by the nested object `{string.Join('.', fieldNames)}` is not supported for Athena.");

                default:
                    leaves.Add((path, fieldNames, field.Value));
                    break;
            }
        }
    }
}

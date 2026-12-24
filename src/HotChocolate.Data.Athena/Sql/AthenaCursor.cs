using System.Text.Json;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// Keyset cursors: the values of the sort columns of a row, as base64 encoded JSON array.
/// </summary>
public static class AthenaCursor
{
    // JSON has no NaN and no infinity, they are written as strings.
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
        // An address is its text; the class has no form of its own that survives (TYPE-13).
        Converters = { new Metadata.AthenaIpAddressJsonConverter() }
    };

    /// <param name="row">The entity the cursor points at.</param>
    /// <param name="orderBy">The sort order, its columns are stored in the cursor.</param>
    /// <param name="keys">Signs the cursor, and hides its values when <see cref="AthenaCursorKeys.Encrypt"/> is set.</param>
    /// <param name="binding">What the signature is bound to besides the values: the sort order and the filter.</param>
    public static string Encode(
        object row,
        IReadOnlyList<AthenaSortItem> orderBy,
        AthenaCursorKeys? keys = null,
        string binding = "")
        => Encode(orderBy.Select(o => o.ReadValue(row)).ToArray(), keys, binding);

    /// <summary>A cursor that also holds the snapshot of the table its pages are read from, as its last value (MIX-06).</summary>
    internal static string Encode(
        object row,
        IReadOnlyList<AthenaSortItem> orderBy,
        AthenaCursorKeys? keys,
        string binding,
        long snapshot)
        => Encode([.. orderBy.Select(o => o.ReadValue(row)), snapshot], keys, binding);

    /// <summary>A cursor of the values the order is made of, in its order (the groups of an aggregation, MIX-04).</summary>
    internal static string Encode(IReadOnlyList<object?> values, AthenaCursorKeys? keys, string binding)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(values, s_jsonOptions);

        return keys is null ? Convert.ToBase64String(content) : keys.Protect(content, Purpose, binding);
    }

    /// <exception cref="GraphQLException">The cursor does not fit the query or its signature is wrong.</exception>
    public static object?[] Decode(
        string cursor,
        IReadOnlyList<AthenaSortItem> orderBy,
        AthenaCursorKeys? keys = null,
        string binding = "")
        => Decode(cursor, orderBy.Select(o => o.ValueType).ToArray(), keys, binding);

    /// <summary>The values of a cursor with a snapshot (MIX-06): the values of the order and the id of the snapshot behind them.</summary>
    /// <exception cref="GraphQLException">The cursor does not fit the query, has no snapshot, or its signature is wrong.</exception>
    internal static (object?[] Values, long Snapshot) DecodePinned(string cursor, IReadOnlyList<Type> types, AthenaCursorKeys? keys, string binding)
    {
        var values = Decode(cursor, [.. types, typeof(long)], keys, binding);

        return (values[..^1], (long)values[^1]!);
    }

    /// <summary>The values of a cursor of the given types, in the order they were written (MIX-04).</summary>
    /// <exception cref="GraphQLException">The cursor does not fit the query or its signature is wrong.</exception>
    internal static object?[] Decode(string cursor, IReadOnlyList<Type> types, AthenaCursorKeys? keys, string binding)
    {
        try
        {
            using var document = JsonDocument.Parse(keys is null ? Convert.FromBase64String(cursor) : keys.Unprotect(cursor, Purpose, binding));
            var elements = document.RootElement.EnumerateArray().ToArray();

            if (elements.Length != types.Count)
            {
                throw new FormatException("The cursor does not match the sort order.");
            }

            return elements
                .Select((element, i) => element.Deserialize(types[i], s_jsonOptions))
                .ToArray();
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The cursor is not valid for this query.")
                .SetCode(AthenaErrorCodes.InvalidCursor)
                .Build());
        }
    }

    // Empty, as it was before the cursors had a purpose: the cursors that were issued stay valid.
    private const string Purpose = "";

    // What the expression is compared with: a value of the cursor, lowered by the engine when the expression is the lower case of the column.
    private static string Literal(AthenaCursorKey key, object value)
        => key.IgnoreCase ? AthenaSortItem.Lower(PrestoSqlFormatter.FormatValue(value)) : PrestoSqlFormatter.FormatValue(value);

    /// <summary>
    /// Renders the predicate for the rows that follow the row with <paramref name="values"/>,
    /// or precede it when <paramref name="backward"/> is set:
    /// <c>(k1 > v1) OR (k1 = v1 AND k2 > v2) OR ...</c>
    /// </summary>
    /// <remarks>
    /// The order of the engine is: numbers, <c>NaN</c>, <c>NULL</c>; descending: <c>NaN</c>, numbers, <c>NULL</c>.
    /// A backward page is sorted by <see cref="AthenaSortItem.Reverse"/>, the exact reverse of that.
    /// </remarks>
    public static string CreatePredicate(
        IReadOnlyList<AthenaSortItem> orderBy,
        IReadOnlyList<object?> values,
        bool backward = false)
        => CreatePredicate(
            orderBy.Select(item => new AthenaCursorKey(item.KeySql, item.Descending, item.NullsFirst, item.IsNullable, item.MayBeNan, item.Column.ToStored, item.IgnoreCase)).ToArray(),
            values,
            backward);

    /// <summary>The same for the items of any order: the groups of an aggregation are ordered by what they compute (MIX-04).</summary>
    internal static string CreatePredicate(
        IReadOnlyList<AthenaCursorKey> orderBy,
        IReadOnlyList<object?> values,
        bool backward)
    {
        // A branch is a single comparison or a composite that needs parentheses next to other branches.
        var branches = new List<(string Sql, bool IsComposite)>();
        var equalities = new List<string>();

        for (var i = 0; i < orderBy.Count; i++)
        {
            var item = orderBy[i];
            var key = item.Sql;
            // The column is compared with what it holds, not with the value of the property (TYPE-05).
            var value = item.ToStored(values[i]);
            var isNan = item.MayBeNan && value is double.NaN or float.NaN;

            // Whether NULL comes after the values in the direction the page is read: it stands last in the order (the default of
            // Athena) and the page reads forward, or first and the page reads backward.
            var nullsAfter = item.NullsFirst == backward;
            var alternatives = new List<string>();

            if (value is null)
            {
                // The values that follow a NULL, when they come after it.
                if (!nullsAfter && item.IsNullable)
                {
                    alternatives.Add($"{key} IS NOT NULL");
                }
            }
            else
            {
                var greater = item.Descending == backward;

                // NaN is the greatest value, and no comparison is true for it.
                if (isNan)
                {
                    if (!greater)
                    {
                        alternatives.Add($"NOT is_nan({key})");
                    }
                }
                else
                {
                    alternatives.Add($"{key} {(greater ? ">" : "<")} {Literal(item, value)}");

                    if (greater && item.MayBeNan)
                    {
                        alternatives.Add($"is_nan({key})");
                    }
                }

                if (nullsAfter && item.IsNullable)
                {
                    alternatives.Add($"{key} IS NULL");
                }
            }

            if (alternatives.Count > 0)
            {
                var comparison = string.Join(" OR ", alternatives);
                var isComposite = alternatives.Count > 1;

                if (equalities.Count > 0)
                {
                    comparison = $"{string.Join(" AND ", equalities)} AND {(isComposite ? $"({comparison})" : comparison)}";
                    isComposite = true;
                }

                branches.Add((comparison, isComposite));
            }

            equalities.Add(value is null
                ? $"{key} IS NULL"
                : isNan
                    ? $"is_nan({key})"
                    : $"{key} = {Literal(item, value)}");
        }

        return branches.Count switch
        {
            0 => "false",
            1 => $"({branches[0].Sql})",
            _ => $"({string.Join(" OR ", branches.Select(b => b.IsComposite ? $"({b.Sql})" : b.Sql))})"
        };
    }
}

/// <summary>
/// What a cursor needs to know of an item of the order: the expression that is compared, the direction, where <c>NULL</c> stands
/// and which values the engine cannot compare, see <see cref="AthenaCursor.CreatePredicate(IReadOnlyList{AthenaCursorKey}, IReadOnlyList{object?}, bool)"/>.
/// </summary>
/// <param name="Sql">The expression the rows are ordered by.</param>
/// <param name="ToStored">Turns the value of the cursor into what the expression holds.</param>
/// <param name="IgnoreCase">
/// The expression is the lower case of the column (FLT-20): the value of the cursor is compared as its lower case, by the same
/// function of the engine, and keeps its case in the cursor.
/// </param>
internal readonly record struct AthenaCursorKey(
    string Sql,
    bool Descending,
    bool NullsFirst,
    bool IsNullable,
    bool MayBeNan,
    Func<object?, object?> ToStored,
    bool IgnoreCase = false);

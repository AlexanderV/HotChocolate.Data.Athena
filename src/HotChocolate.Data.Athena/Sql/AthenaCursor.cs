using System.Security.Cryptography;
using System.Text;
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
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    /// <param name="row">The entity the cursor points at.</param>
    /// <param name="orderBy">The sort order, its columns are stored in the cursor.</param>
    /// <param name="signingKey">Signs the cursor when set.</param>
    /// <param name="binding">What the signature is bound to besides the values: the sort order and the filter.</param>
    public static string Encode(
        object row,
        IReadOnlyList<AthenaSortItem> orderBy,
        byte[]? signingKey = null,
        string binding = "")
    {
        var values = orderBy.Select(o => o.Column.Property.GetValue(row)).ToArray();
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(values, s_jsonOptions));

        return signingKey is null ? payload : $"{payload}.{Sign(payload, signingKey, binding)}";
    }

    /// <exception cref="GraphQLException">The cursor does not fit the query or its signature is wrong.</exception>
    public static object?[] Decode(
        string cursor,
        IReadOnlyList<AthenaSortItem> orderBy,
        byte[]? signingKey = null,
        string binding = "")
    {
        try
        {
            if (signingKey is not null)
            {
                var separator = cursor.IndexOf('.');

                if (separator < 0
                    || !CryptographicOperations.FixedTimeEquals(
                        Encoding.ASCII.GetBytes(cursor[(separator + 1)..]),
                        Encoding.ASCII.GetBytes(Sign(cursor[..separator], signingKey, binding))))
                {
                    throw new FormatException("The signature of the cursor is not valid.");
                }

                cursor = cursor[..separator];
            }

            using var document = JsonDocument.Parse(Convert.FromBase64String(cursor));
            var elements = document.RootElement.EnumerateArray().ToArray();

            if (elements.Length != orderBy.Count)
            {
                throw new FormatException("The cursor does not match the sort order.");
            }

            return elements
                .Select((element, i) => element.Deserialize(orderBy[i].Column.Property.PropertyType, s_jsonOptions))
                .ToArray();
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage("The cursor is not valid for this query.")
                .SetCode(AthenaErrorCodes.InvalidCursor)
                .Build());
        }
    }

    private static string Sign(string payload, byte[] key, string binding)
        => Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{payload}\n{binding}")));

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
    {
        // A branch is a single comparison or a composite that needs parentheses next to other branches.
        var branches = new List<(string Sql, bool IsComposite)>();
        var equalities = new List<string>();

        for (var i = 0; i < orderBy.Count; i++)
        {
            var item = orderBy[i];
            var key = item.KeySql;
            var value = values[i];
            var isNan = item.MayBeNan && value is double.NaN or float.NaN;

            // Athena sorts NULL last in both directions: nothing follows a NULL but other NULLs,
            // every non-NULL value precedes it.
            var alternatives = new List<string>();

            if (value is null)
            {
                if (backward && item.IsNullable)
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
                    alternatives.Add($"{key} {(greater ? ">" : "<")} {PrestoSqlFormatter.FormatValue(value)}");

                    if (greater && item.MayBeNan)
                    {
                        alternatives.Add($"is_nan({key})");
                    }
                }

                if (!backward && item.IsNullable)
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
                    : $"{key} = {PrestoSqlFormatter.FormatValue(value)}");
        }

        return branches.Count switch
        {
            0 => "false",
            1 => $"({branches[0].Sql})",
            _ => $"({string.Join(" OR ", branches.Select(b => b.IsComposite ? $"({b.Sql})" : b.Sql))})"
        };
    }
}

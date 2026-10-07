using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// Keyset cursors: the values of the sort columns of a row, as base64 encoded JSON array.
/// </summary>
public static class AthenaCursor
{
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
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(values));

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
                .Select((element, i) => element.Deserialize(orderBy[i].Column.Property.PropertyType))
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
            var (column, descending) = orderBy[i];
            var value = values[i];

            // Athena sorts NULL last in both directions: nothing follows a NULL but other NULLs,
            // every non-NULL value precedes it.
            string? comparison;
            var isComposite = false;

            if (value is null)
            {
                comparison = backward && column.IsNullable ? $"{column.Sql} IS NOT NULL" : null;
            }
            else
            {
                var greater = descending == backward;
                comparison = $"{column.Sql} {(greater ? ">" : "<")} {PrestoSqlFormatter.FormatValue(value)}";

                if (!backward && column.IsNullable)
                {
                    comparison += $" OR {column.Sql} IS NULL";
                    isComposite = true;
                }
            }

            if (comparison is not null)
            {
                if (equalities.Count > 0)
                {
                    comparison = $"{string.Join(" AND ", equalities)} AND {(isComposite ? $"({comparison})" : comparison)}";
                    isComposite = true;
                }

                branches.Add((comparison, isComposite));
            }

            equalities.Add(value is null
                ? $"{column.Sql} IS NULL"
                : $"{column.Sql} = {PrestoSqlFormatter.FormatValue(value)}");
        }

        return branches.Count switch
        {
            0 => "false",
            1 => $"({branches[0].Sql})",
            _ => $"({string.Join(" OR ", branches.Select(b => b.IsComposite ? $"({b.Sql})" : b.Sql))})"
        };
    }
}

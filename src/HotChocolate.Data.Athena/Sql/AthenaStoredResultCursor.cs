using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// A place in the stored result of a query: the call that returns the rows and the row to begin with.
/// </summary>
/// <param name="QueryExecutionId">The query whose result is read.</param>
/// <param name="Token">The page token of the call, <c>null</c> for the first one.</param>
/// <param name="MaxRows">The number of rows the call asks for. A token is used again with the number it was used with.</param>
/// <param name="Index">The first row to take from the rows of the call.</param>
/// <param name="Created">When the query ran, in Unix seconds.</param>
internal sealed record AthenaStoredResultCursor(string QueryExecutionId, string? Token, int MaxRows, int Index, long Created)
{
    /// <summary>
    /// The cursor names a query of Athena, so it is always signed: a client must not be able to make one up.
    /// </summary>
    /// <param name="signingKey">The key of <see cref="AthenaOptions.CursorSigningKey"/>.</param>
    /// <param name="binding">The statement the result belongs to.</param>
    public string Encode(byte[] signingKey, string binding)
    {
        var payload = Convert.ToBase64String(
            JsonSerializer.SerializeToUtf8Bytes(new object?[] { QueryExecutionId, Token, MaxRows, Index, Created }));

        return $"{payload}.{Sign(payload, signingKey, binding)}";
    }

    /// <exception cref="GraphQLException">The cursor was not issued for this statement or its signature is wrong.</exception>
    public static AthenaStoredResultCursor Decode(string cursor, byte[] signingKey, string binding)
    {
        try
        {
            var separator = cursor.IndexOf('.');

            if (separator < 0
                || !CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(cursor[(separator + 1)..]),
                    Encoding.ASCII.GetBytes(Sign(cursor[..separator], signingKey, binding))))
            {
                throw new FormatException("The signature of the cursor is not valid.");
            }

            using var document = JsonDocument.Parse(Convert.FromBase64String(cursor[..separator]));
            var values = document.RootElement;

            return new AthenaStoredResultCursor(
                values[0].GetString()!,
                values[1].GetString(),
                values[2].GetInt32(),
                values[3].GetInt32(),
                values[4].GetInt64());
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage("The cursor is not valid for this query.")
                .SetCode(AthenaErrorCodes.InvalidCursor)
                .Build());
        }
    }

    // The prefix keeps a keyset cursor signed with the same key from being accepted here, and the other way round.
    private static string Sign(string payload, byte[] key, string binding)
        => Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"stored-result\n{payload}\n{binding}")));
}

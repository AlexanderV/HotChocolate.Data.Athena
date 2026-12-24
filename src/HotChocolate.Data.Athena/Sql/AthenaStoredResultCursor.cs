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
    /// <param name="keys">The keys of <see cref="AthenaOptions.CursorSigningKey"/>.</param>
    /// <param name="binding">The statement the result belongs to.</param>
    public string Encode(AthenaCursorKeys keys, string binding)
        => keys.Protect(
            JsonSerializer.SerializeToUtf8Bytes(new object?[] { QueryExecutionId, Token, MaxRows, Index, Created }),
            Purpose,
            binding);

    /// <exception cref="GraphQLException">The cursor was not issued for this statement or its signature is wrong.</exception>
    public static AthenaStoredResultCursor Decode(string cursor, AthenaCursorKeys keys, string binding)
    {
        try
        {
            using var document = JsonDocument.Parse(keys.Unprotect(cursor, Purpose, binding));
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
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The cursor is not valid for this query.")
                .SetCode(AthenaErrorCodes.InvalidCursor)
                .Build());
        }
    }

    // The prefix keeps a keyset cursor signed with the same key from being accepted here, and the other way round.
    private const string Purpose = "stored-result\n";
}

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// The pattern of the operators <c>like</c>, <c>nlike</c>, <c>ilike</c> and <c>nilike</c> (FLT-13): the client writes <c>%</c>
/// (any number of characters) and <c>_</c> (one character) itself, and takes one of them, or the escape character, literally
/// by putting the escape character <see cref="PrestoSqlFormatter.LikeEscape"/> in front of it.
/// </summary>
internal static class AthenaLikePattern
{
    private const char Escape = '\\';

    private const string Syntax =
        "`%` stands for any number of characters, none included, `_` for exactly one character. "
        + "A backslash makes the next character literal: `\\%` is a percent sign, `\\_` an underscore and `\\\\` a backslash "
        + "(a GraphQL string needs every backslash twice). A backslash before any other character, or at the end, is refused.";

    // What the client reads in the schema, the same for every filter of text.
    public const string LikeDescription = "The text matches the pattern, the case counts. " + Syntax;

    public const string NotLikeDescription = "The text does not match the pattern, the case counts; the rows without a value are not returned. " + Syntax;

    public const string ILikeDescription = "The text matches the pattern, the case does not count. " + Syntax;

    public const string NotILikeDescription = "The text does not match the pattern, the case does not count; the rows without a value are not returned. " + Syntax;

    /// <summary>
    /// The engine fails a query whose pattern has the escape character before anything but <c>%</c>, <c>_</c> or the escape
    /// character, or at its end, and it does so for the whole query: the pattern is refused here, before a statement is sent.
    /// </summary>
    public static void Check(string pattern, string operatorName)
    {
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] != Escape)
            {
                continue;
            }

            if (i + 1 == pattern.Length || pattern[i + 1] is not ('%' or '_' or Escape))
            {
                throw AthenaException.Create(
                    $"The pattern of `{operatorName}` has the escape character `\\` at position {i + 1} that is not followed by `%`, `_` or `\\`: "
                    + "write `\\\\` for a backslash, `\\%` for a percent sign and `\\_` for an underscore.");
            }

            i++;
        }
    }

    /// <summary>
    /// The pattern starts with a character that must be there, as the text of <c>startsWith</c> does, so the partition check
    /// counts it like <c>startsWith</c>. A pattern that starts with <c>%</c> or <c>_</c> narrows nothing.
    /// </summary>
    public static bool HasLiteralPrefix(string pattern) => pattern.Length > 0 && pattern[0] is not ('%' or '_');
}

using Antlr4.Runtime;

namespace HotChocolate.Data.Athena.Antlr;

/// <summary>
/// Turns every lexer or parser error into a <see cref="GraphQLException"/>, so that
/// a statement that violates the grammar never reaches AWS.
/// </summary>
public sealed class AthenaAntlrErrorListener : BaseErrorListener, IAntlrErrorListener<int>
{
    public static readonly AthenaAntlrErrorListener Instance = new();

    public override void SyntaxError(
        TextWriter output,
        IRecognizer recognizer,
        IToken offendingSymbol,
        int line,
        int charPositionInLine,
        string msg,
        RecognitionException e)
        => throw CreateError(line, charPositionInLine, msg);

    public void SyntaxError(
        TextWriter output,
        IRecognizer recognizer,
        int offendingSymbol,
        int line,
        int charPositionInLine,
        string msg,
        RecognitionException e)
        => throw CreateError(line, charPositionInLine, msg);

    private static AthenaException CreateError(int line, int charPositionInLine, string msg)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage($"The generated Presto SQL is not valid ({line}:{charPositionInLine}): {msg}")
            .SetCode(AthenaErrorCodes.InvalidSql)
            .Build());
}

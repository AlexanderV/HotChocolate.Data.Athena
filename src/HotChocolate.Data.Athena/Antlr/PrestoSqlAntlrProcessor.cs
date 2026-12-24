using Antlr4.Runtime;
using HotChocolate.Data.Athena.Grammar;

namespace HotChocolate.Data.Athena.Antlr;

/// <summary>
/// The guard in front of Athena: the SQL has to be exactly one read-only query of
/// the Presto / Trino grammar, otherwise it is rejected before it is sent to AWS.
/// </summary>
public static class PrestoSqlAntlrProcessor
{
    /// <summary>
    /// Validates <paramref name="rawSql"/> and returns the SQL rendered by <paramref name="optimizer"/>.
    /// </summary>
    /// <param name="rawSql">The statement.</param>
    /// <param name="optimizer">Renders the statement; the default renders it as it is.</param>
    /// <param name="inspect">Looks at the parsed statement before it is rendered and throws when it must not run.</param>
    /// <exception cref="GraphQLException">The SQL is not a single valid query.</exception>
    public static string ValidateAndOptimize(
        string rawSql,
        PrestoOptimizationVisitor? optimizer = null,
        Action<Antlr4.Runtime.Tree.IParseTree>? inspect = null)
    {
        var lexer = new TrinoLexer(new AntlrInputStream(rawSql));
        lexer.RemoveErrorListeners();
        lexer.AddErrorListener(AthenaAntlrErrorListener.Instance);

        var tokens = new CommonTokenStream(lexer);
        var parser = new TrinoParser(tokens);
        parser.RemoveErrorListeners();
        parser.AddErrorListener(AthenaAntlrErrorListener.Instance);

        var statement = parser.statement();

        if (tokens.LA(1) != TokenConstants.EOF)
        {
            var token = tokens.LT(1);
            throw Invalid($"Unexpected `{token.Text}` at {token.Line}:{token.Column}, only a single statement is allowed.");
        }

        if (statement is not TrinoParser.StatementDefaultContext)
        {
            throw Invalid("Only queries are allowed.");
        }

        inspect?.Invoke(statement);

        return (optimizer ?? new PrestoOptimizationVisitor()).Visit(statement);
    }

    /// <summary>
    /// Validates <paramref name="rawSql"/> and moves its literals into execution parameters.
    /// </summary>
    /// <exception cref="GraphQLException">The SQL is not a single valid query.</exception>
    public static AthenaStatement ValidateAndParameterize(
        string rawSql,
        Action<Antlr4.Runtime.Tree.IParseTree>? inspect = null,
        bool parameterizeTypedLiterals = false)
    {
        var visitor = new PrestoParameterizingVisitor(parameterizeTypedLiterals);
        var sql = ValidateAndOptimize(rawSql, visitor, inspect);

        return new AthenaStatement(sql, visitor.Parameters);
    }

    /// <summary>
    /// Returns <paramref name="sql"/> with its values replaced by <c>?</c>, for logs and traces.
    /// </summary>
    public static string Redact(string sql)
    {
        try
        {
            return ValidateAndOptimize(sql, new PrestoRedactingVisitor());
        }
        catch (GraphQLException)
        {
            // Nothing of a statement that cannot be parsed is safe to show.
            return "<statement hidden: not a single query>";
        }
    }

    private static AthenaException Invalid(string message)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage($"The generated Presto SQL is not valid: {message}")
            .SetCode(AthenaErrorCodes.InvalidSql)
            .Build());
}

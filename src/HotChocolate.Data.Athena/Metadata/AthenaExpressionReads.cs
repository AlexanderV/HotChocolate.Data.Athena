using Antlr4.Runtime;
using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Data.Athena.Grammar;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// A place in the expression of a computed column where it reads <paramref name="Column"/>:
/// the characters from <paramref name="Start"/> to <paramref name="Stop"/>, both included.
/// </summary>
internal sealed record AthenaColumnRead(AthenaColumn Column, int Start, int Stop);

/// <summary>
/// A computed column that reads masked columns: the column as it is declared and the masked columns by name.
/// </summary>
internal sealed record AthenaMaskedReads(AthenaColumn Declared, IReadOnlyDictionary<string, AthenaColumn> Columns)
{
    /// <summary>The expression with the masked columns in place of the real ones.</summary>
    public string Render()
    {
        var sql = new System.Text.StringBuilder(Declared.Expression);

        // From the end, so that the positions of the reads before stay valid.
        foreach (var read in Declared.Reads.Reverse())
        {
            if (Columns.TryGetValue(read.Column.Name, out var masked))
            {
                sql.Remove(read.Start, read.Stop - read.Start + 1).Insert(read.Start, masked.Sql);
            }
        }

        return sql.ToString();
    }
}

/// <summary>
/// Finds the columns an expression of <see cref="AthenaExpressionAttribute"/> reads.
/// </summary>
internal static class AthenaExpressionReads
{
    /// <param name="sql">The expression.</param>
    /// <param name="find">Returns the column of a name, <c>null</c> when the entity has no such column.</param>
    /// <returns>The reads in the order they are written.</returns>
    /// <exception cref="GraphQLException"><paramref name="sql"/> is not a single SQL expression.</exception>
    public static IReadOnlyList<AthenaColumnRead> Find(string sql, Func<string, AthenaColumn?> find)
    {
        var lexer = new TrinoLexer(new AntlrInputStream(sql));
        lexer.RemoveErrorListeners();
        lexer.AddErrorListener(AthenaAntlrErrorListener.Instance);

        var tokens = new CommonTokenStream(lexer);
        var parser = new TrinoParser(tokens);
        parser.RemoveErrorListeners();
        parser.AddErrorListener(AthenaAntlrErrorListener.Instance);

        var expression = parser.expression();

        if (tokens.LA(1) != TokenConstants.EOF)
        {
            var token = tokens.LT(1);

            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"Unexpected `{token.Text}` at {token.Line}:{token.Column}.")
                .SetCode(AthenaErrorCodes.InvalidSql)
                .Build());
        }

        var collector = new Collector(find);
        collector.Visit(expression);

        return collector.Reads.OrderBy(read => read.Start).ToArray();
    }

    private sealed class Collector(Func<string, AthenaColumn?> find) : TrinoParserBaseVisitor<object?>
    {
        // The parameters of the lambdas the visitor is inside of: they hide the columns of their names.
        private readonly List<string> _parameters = [];

        public List<AthenaColumnRead> Reads { get; } = [];

        public override object? VisitColumnReference(TrinoParser.ColumnReferenceContext context)
        {
            var name = AthenaSqlSources.Normalize(context.identifier());

            if (!_parameters.Contains(name) && find(name) is { } column)
            {
                Reads.Add(new AthenaColumnRead(column, context.Start.StartIndex, context.Stop.StopIndex));
            }

            return null;
        }

        public override object? VisitDereference(TrinoParser.DereferenceContext context)
        {
            var fields = new List<TrinoParser.IdentifierContext>();
            TrinoParser.PrimaryExpressionContext root = context;

            while (root is TrinoParser.DereferenceContext dereference)
            {
                fields.Insert(0, dereference.fieldName);
                root = dereference.base_;
            }

            if (root is TrinoParser.ColumnReferenceContext reference)
            {
                var name = AthenaSqlSources.Normalize(reference.identifier());

                if (!_parameters.Contains(name) && find(name) is null)
                {
                    // A name the entity does not have is a table or its alias: "t"."email".
                    foreach (var field in fields)
                    {
                        if (find(AthenaSqlSources.Normalize(field)) is { } column)
                        {
                            Reads.Add(new AthenaColumnRead(column, reference.Start.StartIndex, field.Stop.StopIndex));
                            break;
                        }
                    }

                    return null;
                }
            }

            // The fields of a row are not columns: only what they are taken from is read.
            return Visit(root);
        }

        public override object? VisitLambda(TrinoParser.LambdaContext context)
        {
            var names = context.identifier().Select(AthenaSqlSources.Normalize).ToArray();

            _parameters.AddRange(names);
            Visit(context.expression());
            _parameters.RemoveRange(_parameters.Count - names.Length, names.Length);

            return null;
        }
    }
}

using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using HotChocolate.Data.Athena.Grammar;

namespace HotChocolate.Data.Athena.Antlr;

/// <summary>
/// Renders the parse tree back to SQL. The output is built from the tokens of the tree only,
/// so comments and anything else the parser did not accept cannot survive.
/// Override the <c>Visit*</c> methods to rewrite parts of the statement,
/// e.g. to replace table names or to add partition predicates.
/// </summary>
public class PrestoOptimizationVisitor : TrinoParserBaseVisitor<string>
{
    protected override string DefaultResult => string.Empty;

    protected override string AggregateResult(string aggregate, string nextResult)
    {
        if (aggregate.Length == 0)
        {
            return nextResult;
        }

        if (nextResult.Length == 0)
        {
            return aggregate;
        }

        var glue = aggregate[^1] is '(' or '.' or '[' || nextResult[0] is ')' or ',' or '.' or ']'
            ? string.Empty
            : " ";

        return aggregate + glue + nextResult;
    }

    public override string VisitTerminal(ITerminalNode node)
        => node.Symbol.Type == TokenConstants.EOF ? string.Empty : node.GetText();

    public override string VisitFunctionCall(TrinoParser.FunctionCallContext context)
    {
        // The name and the opening parenthesis of a call stay together: count(*)
        var name = Visit(context.qualifiedName());
        var call = base.VisitFunctionCall(context);
        var index = call.IndexOf(name + " (", StringComparison.Ordinal);

        return index < 0 ? call : call.Remove(index + name.Length, 1);
    }

    public override string VisitCast(TrinoParser.CastContext context)
    {
        // CAST(x AS type)
        var cast = base.VisitCast(context);
        return cast.Remove(cast.IndexOf(" (", StringComparison.Ordinal), 1);
    }

    public override string VisitArrayConstructor(TrinoParser.ArrayConstructorContext context)
    {
        // ARRAY[1, 2]
        var array = base.VisitArrayConstructor(context);
        return array.Remove(array.IndexOf(" [", StringComparison.Ordinal), 1);
    }

    public override string VisitRowConstructor(TrinoParser.RowConstructorContext context)
    {
        // ROW(1, 'a'); the form without the keyword starts with the parenthesis.
        var row = base.VisitRowConstructor(context);
        return context.ROW_() is null ? row : row.Remove(row.IndexOf(" (", StringComparison.Ordinal), 1);
    }

    public override string VisitSubscript(TrinoParser.SubscriptContext context)
        // The element of an array or the field of a row: x[1]
        => $"{Visit(context.value)}[{Visit(context.index)}]";

    public override string VisitIntegerLiteral(TrinoParser.IntegerLiteralContext context) => context.GetText();

    public override string VisitDecimalLiteral(TrinoParser.DecimalLiteralContext context) => context.GetText();

    public override string VisitDoubleLiteral(TrinoParser.DoubleLiteralContext context) => context.GetText();
}

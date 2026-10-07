using Antlr4.Runtime;
using HotChocolate.Data.Athena.Grammar;

namespace HotChocolate.Data.Athena.Antlr;

/// <summary>
/// Replaces the string and numeric literals of a statement with <c>?</c> and collects them
/// as execution parameters, in the order of their appearance.
/// </summary>
public class PrestoParameterizingVisitor : PrestoOptimizationVisitor
{
    private readonly List<string> _parameters = [];

    public IReadOnlyList<string> Parameters => _parameters;

    private int _literalScopes;

    public override string VisitStringLiteral(TrinoParser.StringLiteralContext context)
        => _literalScopes > 0 || IsLikeEscape(context)
            ? base.VisitStringLiteral(context)
            : AddParameter(context.GetText());

    public override string VisitNumericLiteral(TrinoParser.NumericLiteralContext context)
        => _literalScopes > 0 ? base.VisitNumericLiteral(context) : AddParameter(context.GetText());

    // Time travel and sampling describe the table, their values stay in the statement.
    public override string VisitQueryPeriod(TrinoParser.QueryPeriodContext context)
    {
        _literalScopes++;

        try
        {
            return base.VisitQueryPeriod(context);
        }
        finally
        {
            _literalScopes--;
        }
    }

    public override string VisitSampledRelation(TrinoParser.SampledRelationContext context)
    {
        if (context.percentage is null)
        {
            return base.VisitSampledRelation(context);
        }

        // Only the percentage is kept, the relation itself may contain values.
        var relation = Visit(context.GetChild(0));
        _literalScopes++;

        try
        {
            return $"{relation} TABLESAMPLE {Visit(context.sampleType())} ({Visit(context.percentage)})";
        }
        finally
        {
            _literalScopes--;
        }
    }

    private string AddParameter(string literal)
    {
        _parameters.Add(literal);
        return "?";
    }

    // The escape character of LIKE is a constant of the generator, not a value.
    private static bool IsLikeEscape(ParserRuleContext context)
    {
        for (RuleContext? current = context; current is not null; current = current.Parent)
        {
            if (current is TrinoParser.LikeContext { escape: { } escape })
            {
                return escape.SourceInterval.ProperlyContains(context.SourceInterval)
                    || escape.SourceInterval.Equals(context.SourceInterval);
            }
        }

        return false;
    }
}

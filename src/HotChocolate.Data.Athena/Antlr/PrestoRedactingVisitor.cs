using HotChocolate.Data.Athena.Grammar;

namespace HotChocolate.Data.Athena.Antlr;

/// <summary>
/// Replaces every value of a statement with <c>?</c>, including typed literals such as
/// <c>TIMESTAMP '...'</c>: the result shows the shape of the query and none of its data.
/// </summary>
public class PrestoRedactingVisitor : PrestoOptimizationVisitor
{
    public override string VisitStringLiteral(TrinoParser.StringLiteralContext context) => "?";

    public override string VisitNumericLiteral(TrinoParser.NumericLiteralContext context) => "?";

    public override string VisitTypeConstructor(TrinoParser.TypeConstructorContext context) => "?";

    public override string VisitBinaryLiteral(TrinoParser.BinaryLiteralContext context) => "?";

    public override string VisitIntervalLiteral(TrinoParser.IntervalLiteralContext context) => "?";
}

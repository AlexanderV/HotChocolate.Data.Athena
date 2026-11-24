using System.Text.RegularExpressions;
using Antlr4.Runtime;
using HotChocolate.Data.Athena.Grammar;

namespace HotChocolate.Data.Athena.Antlr;

/// <summary>
/// Replaces the string and numeric literals of a statement with <c>?</c> and collects them
/// as execution parameters, in the order of their appearance.
/// </summary>
public partial class PrestoParameterizingVisitor(bool parameterizeTypedLiterals = false) : PrestoOptimizationVisitor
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

    // DATE '2024-01-15' is CAST('2024-01-15' AS DATE); only the shapes the generator writes are rewritten.
    public override string VisitTypeConstructor(TrinoParser.TypeConstructorContext context)
    {
        if (parameterizeTypedLiterals
            && _literalScopes == 0
            && context.identifier() is { } name
            && context.string_() is { } text
            && TypedCast(name.GetText(), text.GetText()) is { } cast)
        {
            return AddParameter(text.GetText(), cast);
        }

        return base.VisitTypeConstructor(context);
    }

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

    private string AddParameter(string literal, string? cast = null)
    {
        _parameters.Add(literal);
        return cast is null ? "?" : $"CAST(? AS {cast})";
    }

    // The type a literal like TIMESTAMP '2024-01-15 10:30:00.123456' has: the digits of the fraction are its precision.
    private static string? TypedCast(string type, string quoted)
    {
        var value = quoted[1..^1];

        if (type.Equals("DATE", StringComparison.OrdinalIgnoreCase))
        {
            return DateShape().IsMatch(value) ? "DATE" : null;
        }

        if (type.Equals("TIMESTAMP", StringComparison.OrdinalIgnoreCase) && TimestampShape().Match(value) is { Success: true } timestamp)
        {
            return $"{WithPrecision("TIMESTAMP", timestamp.Groups["fraction"].Value)}{(timestamp.Groups["zone"].Success ? " WITH TIME ZONE" : string.Empty)}";
        }

        if (type.Equals("TIME", StringComparison.OrdinalIgnoreCase) && TimeShape().Match(value) is { Success: true } time)
        {
            return WithPrecision("TIME", time.Groups["fraction"].Value);
        }

        return null;
    }

    // Three digits are what the type has without a precision.
    private static string WithPrecision(string type, string fraction)
        => fraction.Length > 3 ? $"{type}({fraction.Length})" : type;

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex DateShape();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(\.(?<fraction>\d{1,12}))?(?<zone> (UTC|[+-]\d{2}:\d{2}))?$")]
    private static partial Regex TimestampShape();

    [GeneratedRegex(@"^\d{2}:\d{2}:\d{2}(\.(?<fraction>\d{1,12}))?$")]
    private static partial Regex TimeShape();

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

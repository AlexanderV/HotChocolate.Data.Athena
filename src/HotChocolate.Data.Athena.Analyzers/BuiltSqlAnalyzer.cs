using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace HotChocolate.Data.Athena.Analyzers;

/// <summary>
/// ATHENA002: the library puts SQL text written by the developer into the statement as it is — the <c>sql</c> of
/// <c>AthenaSql&lt;T&gt;</c> and <c>IAthenaQueryFactory.Sql&lt;T&gt;</c>, the text of <c>[AthenaExpression]</c> and the
/// <c>Predicate</c> of <c>[AthenaRelation]</c>. A value that is joined to the text by interpolation, concatenation or
/// <c>string.Format</c> becomes part of the statement.
/// <para>
/// What is statically decidable: an attribute argument is a constant of the compiler, so a value of a request cannot get into the
/// text of an attribute whatever the code says; there only an interpolated string is reported (the C# compiler fills its holes,
/// the library's own <c>{name}</c> places are plain text), except one that holds only <c>nameof</c>. A call is checked for every
/// operand that is not a constant, a <c>static readonly</c> field or a <c>nameof</c>; a local variable is followed to its
/// initializer, one step. Nothing else is followed (a field, a parameter, the result of a method).
/// </para>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class BuiltSqlAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(AthenaDiagnostics.BuiltSql);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
        context.RegisterSyntaxNodeAction(AnalyzeAttribute, SyntaxKind.Attribute);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;

        if (method.Name is not ("AthenaSql" or "Sql") || !AthenaSymbols.InAthena(method.ContainingType))
        {
            return;
        }

        var argument = invocation.Arguments.FirstOrDefault(a => a.Parameter?.Name == "sql");

        // The syntax of an argument is the argument, or the expression of it (the compiler leaves the parentheses out).
        var expression = argument?.Syntax switch
        {
            ArgumentSyntax syntax => syntax.Expression,
            ExpressionSyntax syntax => syntax,
            _ => null
        };

        var model = context.Operation.SemanticModel;

        if (expression is null || model is null || How(expression, model, followVariable: true) is not { } how)
        {
            return;
        }

        var message = $"The SQL text of '{method.Name}' is built by {how}: whatever the values hold becomes part of the statement. "
            + "Pass the values as the {0}, {1} places of the call, the library writes them as escaped literals of their types";

        context.ReportDiagnostic(Diagnostic.Create(AthenaDiagnostics.BuiltSql, expression.GetLocation(), message));
    }

    private static void AnalyzeAttribute(SyntaxNodeAnalysisContext context)
    {
        var attribute = (AttributeSyntax)context.Node;

        if (attribute.ArgumentList is null)
        {
            return;
        }

        if (context.SemanticModel.GetSymbolInfo(attribute, context.CancellationToken).Symbol is not IMethodSymbol constructor)
        {
            return;
        }

        ExpressionSyntax? text;
        string name;

        if (AthenaSymbols.IsAthenaType(constructor.ContainingType, "AthenaExpressionAttribute"))
        {
            text = attribute.ArgumentList.Arguments.FirstOrDefault(a => a.NameEquals is null)?.Expression;
            name = "AthenaExpression";
        }
        else if (AthenaSymbols.IsAthenaType(constructor.ContainingType, "AthenaRelationAttribute"))
        {
            text = attribute.ArgumentList.Arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "Predicate")?.Expression;
            name = "AthenaRelation.Predicate";
        }
        else
        {
            return;
        }

        if (text is not InterpolatedStringExpressionSyntax interpolated)
        {
            return;
        }

        var holes = interpolated.Contents.OfType<InterpolationSyntax>().ToArray();

        if (holes.All(hole => IsNameOf(hole.Expression)))
        {
            return;
        }

        var message = $"The text of [{name}] is an interpolated string: the C# compiler fills its holes, so a {{name}} in it is not an argument of the expression (SRC-14). "
            + "The holes are constants and no value of a request can get in, but the library's own places are plain text: write the SQL as a plain string";

        context.ReportDiagnostic(Diagnostic.Create(AthenaDiagnostics.BuiltSql, text.GetLocation(), message));
    }

    // How the text is built, or null when it is not built from anything that can change.
    private static string? How(ExpressionSyntax expression, SemanticModel model, bool followVariable)
    {
        expression = Unwrap(expression);

        switch (expression)
        {
            case InterpolatedStringExpressionSyntax interpolated:
                return interpolated.Contents.OfType<InterpolationSyntax>().Any(hole => !IsFixed(hole.Expression, model))
                    ? "interpolation"
                    : null;

            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
                return IsFixed(binary, model) ? null : "concatenation";

            case InvocationExpressionSyntax invocation
                when model.GetSymbolInfo(invocation).Symbol is IMethodSymbol { ContainingType.SpecialType: SpecialType.System_String, Name: "Format" or "Concat" or "Join" } text:
                return invocation.ArgumentList.Arguments.Any(argument => !IsFixed(argument.Expression, model))
                    ? "string." + text.Name
                    : null;

            case IdentifierNameSyntax name
                when followVariable
                    && model.GetSymbolInfo(name).Symbol is ILocalSymbol local
                    && local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: { } initializer }:
                return How(initializer, model, followVariable: false) is { } how ? how + " (in the variable '" + local.Name + "')" : null;

            default:
                return null;
        }
    }

    // Nothing in the expression can change between builds: a constant, a static readonly field, nameof, and text made of those.
    private static bool IsFixed(ExpressionSyntax expression, SemanticModel model)
    {
        expression = Unwrap(expression);

        if (model.GetConstantValue(expression).HasValue)
        {
            return true;
        }

        switch (expression)
        {
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
                return IsFixed(binary.Left, model) && IsFixed(binary.Right, model);

            case InterpolatedStringExpressionSyntax interpolated:
                return interpolated.Contents.OfType<InterpolationSyntax>().All(hole => IsFixed(hole.Expression, model));

            case IdentifierNameSyntax or MemberAccessExpressionSyntax:
                return model.GetSymbolInfo(expression).Symbol is IFieldSymbol { IsStatic: true, IsReadOnly: true };

            default:
                return false;
        }
    }

    private static bool IsNameOf(ExpressionSyntax expression)
        => expression is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } };

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression;
    }
}

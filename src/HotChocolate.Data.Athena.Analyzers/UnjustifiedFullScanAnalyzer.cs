using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace HotChocolate.Data.Athena.Analyzers;

/// <summary>
/// ATHENA004: <c>AllowFullScan()</c> of a query, and <c>AllowFullScan = true</c> of <c>[AthenaRelation]</c>, lift the partition check
/// (COST-02) for good. The call has no parameter for a reason, so the reason is a comment next to it, see <see cref="AthenaReasons"/>.
/// <c>[AthenaSettings(AllowFullScan = ...)]</c> is another thing, the policy of the client's <c>fullScan</c> argument, and is not checked.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UnjustifiedFullScanAnalyzer : DiagnosticAnalyzer
{
    private const string Method = "AllowFullScan";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(AthenaDiagnostics.UnjustifiedFullScan);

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

        if (method.Name != Method || method.Parameters.Length != 0 || !AthenaSymbols.InAthena(method.ContainingType))
        {
            return;
        }

        if (invocation.Syntax is not InvocationExpressionSyntax syntax || AthenaReasons.IsGiven(syntax))
        {
            return;
        }

        var name = syntax.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name.GetLocation(),
            MemberBindingExpressionSyntax binding => binding.Name.GetLocation(),
            _ => syntax.Expression.GetLocation()
        };

        context.ReportDiagnostic(Diagnostic.Create(AthenaDiagnostics.UnjustifiedFullScan, name, method.ContainingType.Name + "." + Method + "()"));
    }

    private static void AnalyzeAttribute(SyntaxNodeAnalysisContext context)
    {
        var attribute = (AttributeSyntax)context.Node;

        var argument = attribute.ArgumentList?.Arguments
            .FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == Method);

        if (argument is null || attribute.Parent is not AttributeListSyntax list)
        {
            return;
        }

        if (context.SemanticModel.GetSymbolInfo(attribute, context.CancellationToken).Symbol is not IMethodSymbol constructor
            || !AthenaSymbols.IsAthenaType(constructor.ContainingType, "AthenaRelationAttribute"))
        {
            return;
        }

        var value = context.SemanticModel.GetConstantValue(argument.Expression, context.CancellationToken);

        if (value is { HasValue: true, Value: true } && !AthenaReasons.IsGiven(list))
        {
            context.ReportDiagnostic(Diagnostic.Create(AthenaDiagnostics.UnjustifiedFullScan, argument.GetLocation(), "AllowFullScan = true of [" + constructor.ContainingType.Name.Replace("Attribute", string.Empty) + "]"));
        }
    }
}

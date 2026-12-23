using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace HotChocolate.Data.Athena.Analyzers;

/// <summary>
/// ATHENA003: a field with <c>[UsePaging]</c> or <c>[UseOffsetPaging]</c> over an entity of the library has to have an order that
/// tells the rows of one page from the next. The library puts the key of the entity (<c>[AthenaKey]</c>, else <c>Id</c>) at the end
/// of the order of every cursor page and of an offset page that has no other order, so a field without <c>[UseSorting]</c> is
/// fine; and <c>[UseSorting]</c> does not help when the client sends no <c>order</c>. What cannot be fine is an entity without a
/// key, when nothing in sight orders the rows: an <c>OrderBy</c> of the library in the body, <c>[AthenaSettings]</c> with
/// <c>DefaultOrder</c> or <c>ForcedOrder</c> on the field or on the entity, a key named in <c>ToConnectionAsync</c>, or
/// <c>WithSettings</c> (which may set the order).
/// <para>
/// An order set in <c>AthenaOptions</c>, <c>appsettings.json</c> or <c>ConfigureAthenaField</c> is not in sight, and an order that
/// is not unique is taken for an order. Fields made in code (<c>UseAthena&lt;T&gt;()</c>, <c>AddAthenaEntity&lt;T&gt;</c>), the
/// <c>skip</c> / <c>take</c> arguments of <c>[UseAthenaArguments]</c> and fields that read an aggregation
/// (<c>AthenaAggregate</c>, <c>AthenaAggregation</c>) are not looked at.
/// </para>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UnorderedPagingAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(AthenaDiagnostics.UnorderedPaging);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterSyntaxNodeAction(AnalyzeMethod, SyntaxKind.MethodDeclaration);
    }

    private static void AnalyzeMethod(SyntaxNodeAnalysisContext context)
    {
        var syntax = (MethodDeclarationSyntax)context.Node;

        if (syntax.AttributeLists.Count == 0
            || context.SemanticModel.GetDeclaredSymbol(syntax, context.CancellationToken) is not { } method)
        {
            return;
        }

        var paging = method.GetAttributes().FirstOrDefault(IsPaging);

        if (paging?.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken) is not AttributeSyntax attribute
            || EntityOf(method.ReturnType) is not { } entity)
        {
            return;
        }

        var calls = syntax.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(call => context.SemanticModel.GetSymbolInfo(call, context.CancellationToken).Symbol as IMethodSymbol)
            .Where(call => call is not null && AthenaSymbols.InAthena(call.ContainingType))
            .ToArray();

        // The groups of an aggregation have no key, and the library does not order their pages: that is not for this rule.
        if (calls.Any(call => call!.Name is "AthenaAggregate" or "AthenaAggregation"))
        {
            return;
        }

        // A field that has nothing to do with the library is not the library's to judge.
        if (calls.Length == 0 && !Involves(method.ReturnType) && !IsAthenaEntity(entity))
        {
            return;
        }

        if (HasKey(entity) || HasOrderAttribute(method, entity) || calls.Any(call => OrdersRows(call!)))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(AthenaDiagnostics.UnorderedPaging, attribute.GetLocation(), method.Name, entity.Name));
    }

    // [UsePaging] and [UseOffsetPaging] of Hot Chocolate.
    private static bool IsPaging(AttributeData attribute)
        => attribute.AttributeClass is { Name: "UsePagingAttribute" or "UseOffsetPagingAttribute" } type
            && type.ContainingNamespace?.ToDisplayString().StartsWith("HotChocolate.Types", System.StringComparison.Ordinal) == true;

    // The entity a field returns, whatever wraps it: Task, Connection, CollectionSegment, IExecutable, an array.
    private static INamedTypeSymbol? EntityOf(ITypeSymbol type)
    {
        while (true)
        {
            switch (type)
            {
                case IArrayTypeSymbol array:
                    type = array.ElementType;
                    continue;

                case INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } wrapper:
                    type = wrapper.TypeArguments[0];
                    continue;

                case INamedTypeSymbol { IsGenericType: false, SpecialType: SpecialType.None, TypeKind: TypeKind.Class } entity:
                    return entity;

                default:
                    return null;
            }
        }
    }

    // The type of the result is a type of the library.
    private static bool Involves(ITypeSymbol type)
        => type is INamedTypeSymbol named && AthenaSymbols.InAthena(named);

    private static bool IsAthenaEntity(INamedTypeSymbol entity)
        => AthenaSymbols.Hierarchy(entity).Any(level => level.GetAttributes().Any(AthenaSymbols.IsAnyAthenaAttribute))
            || AthenaSymbols.Properties(entity).Any(property => property.GetAttributes().Any(AthenaSymbols.IsAnyAthenaAttribute));

    // [AthenaKey], or a property called Id that is a column: what the library takes for the key.
    private static bool HasKey(INamedTypeSymbol entity)
        => AthenaSymbols.Properties(entity).Any(property =>
            AthenaSymbols.Has(property, "AthenaKeyAttribute")
            || (property.Name == "Id" && !AthenaSymbols.Has(property, "AthenaIgnoreAttribute") && !AthenaSymbols.Has(property, "AthenaRelationAttribute")));

    // [AthenaSettings(DefaultOrder = "...")] or ForcedOrder on the field, on the entity or on what it inherits.
    private static bool HasOrderAttribute(IMethodSymbol method, INamedTypeSymbol entity)
        => method.GetAttributes().Concat(AthenaSymbols.Hierarchy(entity).SelectMany(level => level.GetAttributes()))
            .Any(attribute => AthenaSymbols.IsAthenaAttribute(attribute, "AthenaSettingsAttribute")
                && (AthenaSymbols.NamesText(attribute, "DefaultOrder") || AthenaSymbols.NamesText(attribute, "ForcedOrder")));

    // A call of the library that orders the rows, or that may.
    private static bool OrdersRows(IMethodSymbol call)
        => call.Name is "OrderBy" or "OrderByDefault" or "ThenBy" or "ThenByDefault" or "WithSettings"
            || (call.Name == "ToConnectionAsync" && call.Parameters.Any(parameter => parameter.Name == "key"));
}

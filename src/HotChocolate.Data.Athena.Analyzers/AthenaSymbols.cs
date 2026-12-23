using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace HotChocolate.Data.Athena.Analyzers;

/// <summary>
/// What the rules know about the library. Types are found by namespace and name, not by the compilation's type table: a project
/// that does not reference the library has none of them and the rules stay silent.
/// </summary>
internal static class AthenaSymbols
{
    private const string Root = "HotChocolate.Data.Athena";

    /// <summary>The symbol is declared in the library (<c>HotChocolate.Data.Athena</c> and its namespaces).</summary>
    public static bool InAthena(ISymbol? symbol)
    {
        if (symbol is null)
        {
            return false;
        }

        var name = symbol.ContainingNamespace?.ToDisplayString();

        return name is not null
            && (name == Root || name.StartsWith(Root + ".", StringComparison.Ordinal));
    }

    /// <summary>The type of the attribute is <paramref name="name"/> of the library, or derives from it.</summary>
    public static bool IsAthenaAttribute(AttributeData attribute, string name)
        => IsAthenaType(attribute.AttributeClass, name);

    /// <summary>The type is <paramref name="name"/> of the library, or derives from it.</summary>
    public static bool IsAthenaType(INamedTypeSymbol? type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.Name == name && InAthena(current))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The type is an attribute of the library, whichever.</summary>
    public static bool IsAnyAthenaAttribute(AttributeData attribute) => InAthena(attribute.AttributeClass);

    /// <summary>The type and its base classes (<c>object</c> too, which has no property and no attribute), the type first.</summary>
    public static IEnumerable<INamedTypeSymbol> Hierarchy(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            yield return current;
        }
    }

    /// <summary>
    /// The public instance properties of the type and of its base classes, as the library maps them; a property that a derived
    /// class overrides is listed once.
    /// </summary>
    public static IReadOnlyList<IPropertySymbol> Properties(INamedTypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<IPropertySymbol>();

        foreach (var level in Hierarchy(type))
        {
            foreach (var property in level.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.DeclaredAccessibility == Accessibility.Public && !property.IsStatic && seen.Add(property.Name))
                {
                    result.Add(property);
                }
            }
        }

        return result;
    }

    /// <summary>The property has an attribute <paramref name="name"/> of the library.</summary>
    public static bool Has(ISymbol symbol, string name)
        => symbol.GetAttributes().Any(a => IsAthenaAttribute(a, name));

    /// <summary>Whether a named argument of an attribute holds a text that is not empty.</summary>
    public static bool NamesText(AttributeData attribute, string argument)
        => attribute.NamedArguments.Any(a => a.Key == argument && a.Value.Value is string { Length: > 0 });
}

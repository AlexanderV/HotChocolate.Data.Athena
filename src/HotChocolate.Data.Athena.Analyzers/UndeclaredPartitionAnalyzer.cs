using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace HotChocolate.Data.Athena.Analyzers;

/// <summary>
/// ATHENA001: an entity of the library that declares no <c>[AthenaPartition]</c> but has a property that is named like a partition
/// column. A static analyzer cannot know that a table is partitioned: the table is in the catalog of the account, not in the code.
/// So the rule goes by the names that are conventional for partitions and is deliberately narrow:
/// <list type="bullet">
/// <item>the class is an entity of the library: some query, aggregation or attribute of the library in the compilation is given it as
/// a type argument, or it carries an attribute of the library on itself or on a property;</item>
/// <item>no property of the class, own or inherited, has <c>[AthenaPartition]</c>: an entity that declares a partition has been
/// thought over, and its other date columns are the author's business;</item>
/// <item>the property is a column (public, not <c>[AthenaIgnore]</c> or <c>[AthenaExpression]</c>) of a type a partition has: text, a
/// whole number, a date (a relation has the type of another entity, so it never is);</item>
/// <item>its column name (<c>[AthenaColumn("name")]</c>, else the property name; case and underscores do not count) is in the list:
/// <c>dt, ds, partition_date, partition_dt</c> and the three <c>year + month + day</c> together. <c>athena_partition_column_names</c>
/// in <c>.editorconfig</c> replaces the list; <c>+</c> joins names that count only when all of them are there; an empty value turns the
/// rule off.</item>
/// </list>
/// What it cannot see: a table that is partitioned by a column with another name, and an entity read only through the schema of a
/// catalog (<c>AddAthenaDynamicSchema</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UndeclaredPartitionAnalyzer : DiagnosticAnalyzer
{
    /// <summary>The key in <c>.editorconfig</c> that replaces the names.</summary>
    public const string NamesOption = "athena_partition_column_names";

    private const string DefaultNames = "dt, ds, partition_date, partition_dt, year + month + day";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(AthenaDiagnostics.UndeclaredPartition);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            var state = new State();

            start.RegisterSymbolAction(state.OnType, SymbolKind.NamedType);
            start.RegisterSymbolAction(state.OnAttributes, SymbolKind.NamedType, SymbolKind.Method, SymbolKind.Property);
            start.RegisterOperationAction(state.OnInvocation, OperationKind.Invocation);
            start.RegisterCompilationEndAction(state.Report);
        });
    }

    // What the compilation says about its types; read at the end, when all of it has been seen.
    private sealed class State
    {
        private readonly ConcurrentDictionary<INamedTypeSymbol, bool> _types = new(SymbolEqualityComparer.Default);
        private readonly ConcurrentDictionary<INamedTypeSymbol, bool> _entities = new(SymbolEqualityComparer.Default);

        public void OnType(SymbolAnalysisContext context) => _types[(INamedTypeSymbol)context.Symbol] = true;

        // A type that is an argument of an attribute of the library: [UseAthenaAggregation<T>].
        public void OnAttributes(SymbolAnalysisContext context)
        {
            foreach (var attribute in context.Symbol.GetAttributes().Where(AthenaSymbols.IsAnyAthenaAttribute))
            {
                Add(attribute.AttributeClass!.TypeArguments);
            }
        }

        // A type that is an argument of a method or of a type of the library: AthenaQuery<T>, AthenaPrestoExecutable<T>.ToListAsync.
        public void OnInvocation(OperationAnalysisContext context)
        {
            var method = ((IInvocationOperation)context.Operation).TargetMethod;

            if (AthenaSymbols.InAthena(method.ContainingType))
            {
                Add(method.TypeArguments);
                Add(method.ContainingType.TypeArguments);
            }
        }

        private void Add(IEnumerable<ITypeSymbol> arguments)
        {
            foreach (var argument in arguments.OfType<INamedTypeSymbol>())
            {
                _entities[argument.OriginalDefinition] = true;
            }
        }

        public void Report(CompilationAnalysisContext context)
        {
            var reported = new HashSet<Location>();

            foreach (var type in _types.Keys.OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal))
            {
                if (type.TypeKind != TypeKind.Class || !IsEntity(type))
                {
                    continue;
                }

                var properties = AthenaSymbols.Properties(type);

                if (properties.Any(p => AthenaSymbols.Has(p, "AthenaPartitionAttribute")))
                {
                    continue;
                }

                foreach (var property in Guess(properties, context))
                {
                    var location = property.Locations.FirstOrDefault(l => l.IsInSource);

                    if (location is not null && reported.Add(location))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(AthenaDiagnostics.UndeclaredPartition, location, property.Name, type.Name));
                    }
                }
            }
        }

        private bool IsEntity(INamedTypeSymbol type)
            => _entities.ContainsKey(type)
                || AthenaSymbols.Hierarchy(type).Any(level => level.GetAttributes().Any(AthenaSymbols.IsAnyAthenaAttribute))
                || AthenaSymbols.Properties(type).Any(p => p.GetAttributes().Any(AthenaSymbols.IsAnyAthenaAttribute));

        // The properties whose names are those of partitions.
        private static IEnumerable<IPropertySymbol> Guess(IReadOnlyList<IPropertySymbol> properties, CompilationAnalysisContext context)
        {
            var candidates = properties.Where(IsColumnOfPartitionType).ToArray();

            if (candidates.Length == 0)
            {
                yield break;
            }

            var byName = candidates.Select(ColumnName).ToArray();

            foreach (var property in candidates)
            {
                // The names are those of the tree the property is in: .editorconfig may differ from one folder to another.
                if (property.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree is not { } tree)
                {
                    continue;
                }

                var column = ColumnName(property);

                if (Names(context.Options.AnalyzerConfigOptionsProvider.GetOptions(tree)).Any(set => set.Contains(column) && set.All(byName.Contains)))
                {
                    yield return property;
                }
            }
        }

        // A name or a set of names that count together, written as `a + b`, normalized.
        private static List<string[]> Names(AnalyzerConfigOptions options)
        {
            var text = options.TryGetValue(NamesOption, out var value) ? value : DefaultNames;

            return [.. text.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries).Select(Normalize).Where(n => n.Length > 0).ToArray())];
        }

        private static string ColumnName(IPropertySymbol property)
        {
            var column = property.GetAttributes().FirstOrDefault(a => AthenaSymbols.IsAthenaAttribute(a, "AthenaColumnAttribute"));

            return Normalize(column?.ConstructorArguments.FirstOrDefault().Value as string ?? property.Name);
        }

        private static string Normalize(string name)
            => new string(name.Where(c => c != '_' && !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant();

        // A property the library maps to a column, of a type a partition column has.
        private static bool IsColumnOfPartitionType(IPropertySymbol property)
            => !AthenaSymbols.Has(property, "AthenaIgnoreAttribute")
                && !AthenaSymbols.Has(property, "AthenaExpressionAttribute")
                && IsPartitionType(property.Type);

        private static bool IsPartitionType(ITypeSymbol type)
        {
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            {
                type = nullable.TypeArguments[0];
            }

            switch (type.SpecialType)
            {
                case SpecialType.System_String:
                case SpecialType.System_Byte:
                case SpecialType.System_SByte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                case SpecialType.System_DateTime:
                    return true;
            }

            return type is { Name: "DateOnly" or "DateTimeOffset", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } };
        }
    }
}

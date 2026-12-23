using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace HotChocolate.Data.Athena.Analyzers.Tests;

/// <summary>
/// Compiles a snippet against the real library and the real Hot Chocolate, runs one analyzer over it and compares the
/// diagnostics with the spans marked in the snippet: <c>[|text|]</c> is a span that has to be reported, no mark means
/// that nothing may be.
/// </summary>
internal static class AnalyzerHarness
{
    // The assemblies of the test host: the framework, the library and everything it stands on.
    private static readonly Lazy<ImmutableArray<MetadataReference>> s_references = new(() =>
    {
        var paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        // The library is referenced by the project, so it is among them; this stops a trimmed host from hiding it.
        var library = typeof(AthenaColumnAttribute).Assembly.Location;

        return [.. paths.Append(library).Distinct(StringComparer.OrdinalIgnoreCase).Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
    });

    private static readonly Lazy<CSharpCompilation> s_empty = new(() => CSharpCompilation.Create(
        "Snippet",
        [],
        s_references.Value,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)));

    /// <summary>The usings every snippet starts with.</summary>
    public const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using HotChocolate;
        using HotChocolate.Data;
        using HotChocolate.Data.Athena;
        using HotChocolate.Resolvers;
        using HotChocolate.Types;
        using HotChocolate.Types.Pagination;

        """;

    /// <summary>
    /// Asserts that <paramref name="analyzer"/> reports <paramref name="id"/> exactly at the marked spans of
    /// <paramref name="source"/> (the <see cref="Usings"/> are put in front), and that the snippet compiles.
    /// </summary>
    public static async Task AssertAsync(
        string source,
        DiagnosticAnalyzer analyzer,
        string id,
        IReadOnlyDictionary<string, string>? options = null,
        bool withUsings = true)
    {
        var (text, expected) = ParseMarks(withUsings ? Usings + source : source);
        var diagnostics = await RunAsync(text, analyzer, options);

        var actual = diagnostics.Where(d => d.Id == id).Select(d => (d.Location.SourceSpan.Start, d.Location.SourceSpan.Length)).OrderBy(s => s).ToArray();
        var wanted = expected.OrderBy(s => s).ToArray();

        Assert.True(
            actual.SequenceEqual(wanted),
            $"Expected {id} at {Describe(text, wanted)} but got {Describe(text, actual)}.{Environment.NewLine}{string.Join(Environment.NewLine, diagnostics.Select(d => d.ToString()))}");

        // A rule that is silent about a snippet that does not compile proves nothing.
        Assert.DoesNotContain(diagnostics, d => d.Id != id && d.Id.StartsWith("ATHENA", StringComparison.Ordinal));
    }

    /// <summary>The diagnostics of the analyzer; fails when the snippet has a compile error.</summary>
    public static async Task<ImmutableArray<Diagnostic>> RunAsync(string text, DiagnosticAnalyzer analyzer, IReadOnlyDictionary<string, string>? options = null)
    {
        var tree = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Latest));

        // The references of the empty compilation are bound once: a snippet is added to it, and the next one reuses them.
        var compilation = s_empty.Value.AddSyntaxTrees(tree);

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, "The snippet does not compile:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => e.ToString())));

        var analyzerOptions = new AnalyzerOptions([], new TestOptionsProvider(options ?? new Dictionary<string, string>()));
        var withAnalyzers = compilation.WithAnalyzers([analyzer], analyzerOptions);

        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }

    private static (string Text, List<(int Start, int Length)> Spans) ParseMarks(string source)
    {
        var text = new StringBuilder();
        var spans = new List<(int, int)>();
        var starts = new Stack<int>();

        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] == '[' && i + 1 < source.Length && source[i + 1] == '|')
            {
                starts.Push(text.Length);
                i++;
            }
            else if (source[i] == '|' && i + 1 < source.Length && source[i + 1] == ']' && starts.Count > 0)
            {
                var start = starts.Pop();
                spans.Add((start, text.Length - start));
                i++;
            }
            else
            {
                text.Append(source[i]);
            }
        }

        return (text.ToString(), spans);
    }

    private static string Describe(string text, IEnumerable<(int Start, int Length)> spans)
        => "[" + string.Join(", ", spans.Select(s => $"`{text.Substring(s.Start, s.Length)}`@{s.Start}")) + "]";

    private sealed class TestOptionsProvider(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        private readonly Options _options = new(values);

        public override AnalyzerConfigOptions GlobalOptions => _options;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _options;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _options;
    }

    private sealed class Options(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
            => values.TryGetValue(key, out value);
    }
}

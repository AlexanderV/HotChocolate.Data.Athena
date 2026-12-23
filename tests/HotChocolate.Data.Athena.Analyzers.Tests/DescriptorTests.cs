using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace HotChocolate.Data.Athena.Analyzers.Tests;

/// <summary>The ids, categories and links of the rules are the contract of the package: a project suppresses a rule by its id.</summary>
public class DescriptorTests
{
    private static readonly DiagnosticAnalyzer[] s_analyzers =
    [
        new UndeclaredPartitionAnalyzer(),
        new BuiltSqlAnalyzer(),
        new UnorderedPagingAnalyzer(),
        new UnjustifiedFullScanAnalyzer()
    ];

    [Fact]
    public void Every_rule_has_one_analyzer_with_its_own_id()
    {
        var ids = s_analyzers.SelectMany(a => a.SupportedDiagnostics).Select(d => d.Id).ToArray();

        Assert.Equal(new[] { "ATHENA001", "ATHENA002", "ATHENA003", "ATHENA004" }, ids);
        Assert.Equal(
            new[] { AthenaDiagnostics.UndeclaredPartitionId, AthenaDiagnostics.BuiltSqlId, AthenaDiagnostics.UnorderedPagingId, AthenaDiagnostics.UnjustifiedFullScanId },
            ids);
    }

    [Fact]
    public void Every_rule_is_on_by_default_as_a_warning_with_a_category_and_a_description()
    {
        foreach (var descriptor in s_analyzers.SelectMany(a => a.SupportedDiagnostics))
        {
            Assert.True(descriptor.IsEnabledByDefault, descriptor.Id);
            Assert.Equal(DiagnosticSeverity.Warning, descriptor.DefaultSeverity);
            Assert.StartsWith("Athena.", descriptor.Category, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Title.ToString()), descriptor.Id);
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Description.ToString()), descriptor.Id);
        }
    }

    [Fact]
    public void Every_analyzer_is_registered_for_csharp()
    {
        foreach (var analyzer in s_analyzers)
        {
            var attribute = analyzer.GetType().GetCustomAttribute<DiagnosticAnalyzerAttribute>();

            Assert.NotNull(attribute);
            Assert.Contains(LanguageNames.CSharp, attribute.Languages);
        }
    }

    [Fact]
    public void Every_rule_links_to_its_section_of_the_page_and_the_section_exists()
    {
        var page = System.IO.Path.Combine(RepositoryRoot(), "doc", "features", "DX-03-roslyn-analyzers.md");
        var text = File.ReadAllText(page);

        foreach (var descriptor in s_analyzers.SelectMany(a => a.SupportedDiagnostics))
        {
            Assert.EndsWith("/doc/features/DX-03-roslyn-analyzers.md#" + descriptor.Id.ToLowerInvariant(), descriptor.HelpLinkUri, StringComparison.Ordinal);

            // GitHub makes the anchor of a heading out of its text in lower case: "### ATHENA001" is "#athena001".
            Assert.Matches(new Regex("^#{2,4} " + descriptor.Id + @"\s*$", RegexOptions.Multiline), text);
        }
    }

    [Fact]
    public void The_release_notes_list_every_rule()
    {
        var notes = File.ReadAllText(System.IO.Path.Combine(RepositoryRoot(), "src", "HotChocolate.Data.Athena.Analyzers", "AnalyzerReleases.Unshipped.md"));

        foreach (var descriptor in s_analyzers.SelectMany(a => a.SupportedDiagnostics))
        {
            Assert.Contains($"{descriptor.Id} | {descriptor.Category} | Warning", notes, StringComparison.Ordinal);
        }
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, "HotChocolate.Data.Athena.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root is not above the test binaries.");
    }
}

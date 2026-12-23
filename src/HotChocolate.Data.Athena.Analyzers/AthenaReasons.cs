using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotChocolate.Data.Athena.Analyzers;

/// <summary>
/// Whether a piece of code has a reason written next to it. <c>AllowFullScan()</c> has no parameter for a reason, so the reason
/// is a comment. A comment counts when it is on a line of the code, or directly above its first line (no blank line between),
/// or, for a member with an expression body, directly above the member; and when its text is at least two words that do not
/// start with a marker of unfinished work (TODO, FIXME, HACK, XXX).
/// </summary>
internal static class AthenaReasons
{
    private static readonly Regex s_tags = new("<[^>]*>", RegexOptions.Compiled);

    private static readonly string[] s_unfinished = ["todo", "fixme", "hack", "xxx"];

    /// <summary>
    /// <paramref name="code"/> has a reason: a comment on its lines or directly above its first one.
    /// </summary>
    public static bool IsGiven(SyntaxNode code)
    {
        var tree = code.SyntaxTree;
        var text = tree.GetText();
        var root = tree.GetRoot();

        var first = text.Lines.GetLineFromPosition(code.SpanStart);
        var last = text.Lines.GetLineFromPosition(Math.Max(code.SpanStart, code.Span.End - 1));

        // The comments on the lines of the code: inside it, and after it on its last line.
        var inside = root
            .DescendantTrivia(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(first.Start, last.End))
            .Where(IsComment)
            .Select(t => t.ToString());

        if (IsReason(inside))
        {
            return true;
        }

        // The comments directly above the first line.
        // The position is in the leading trivia of the first token of the line, and so is the comment above it.
        if (IsReason(Above(root.FindToken(first.Start))))
        {
            return true;
        }

        // A member with an expression body is one statement: the comment above the member is the one above the call.
        var member = code is AttributeListSyntax ? code.Parent as MemberDeclarationSyntax : MemberOfExpressionBody(code);

        return member is not null && IsReason(Above(member.GetFirstToken()));
    }

    // The member whose whole body is an expression, and the node is in it.
    private static MemberDeclarationSyntax? MemberOfExpressionBody(SyntaxNode node)
        => node.Ancestors().OfType<ArrowExpressionClauseSyntax>().FirstOrDefault()?.Parent as MemberDeclarationSyntax;

    // The comments of the lines that end at the token, without a blank line between them and the token.
    private static IEnumerable<string> Above(SyntaxToken token)
    {
        var result = new List<string>();
        var newLines = 0;
        var leading = token.LeadingTrivia;

        for (var i = leading.Count - 1; i >= 0; i--)
        {
            var trivia = leading[i];

            if (trivia.IsKind(SyntaxKind.WhitespaceTrivia))
            {
                continue;
            }

            if (trivia.IsKind(SyntaxKind.EndOfLineTrivia))
            {
                if (++newLines > 1)
                {
                    break;
                }

                continue;
            }

            if (!IsComment(trivia))
            {
                break;
            }

            result.Insert(0, trivia.ToString());
            newLines = 0;
        }

        return result;
    }

    private static bool IsComment(SyntaxTrivia trivia)
        => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
            || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)
            || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
            || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia);

    /// <summary>The comments, put together, are a reason: two words or more, not a promise of work.</summary>
    internal static bool IsReason(IEnumerable<string> comments)
    {
        var words = comments
            .SelectMany(comment => Clean(comment).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Select(word => word.Trim('.', ',', ':', ';', '-', '*', '/', '!', '?', '(', ')', '"', '\''))
            .Where(word => word.Any(char.IsLetterOrDigit))
            .ToArray();

        return words.Length >= 2 && !s_unfinished.Contains(words[0].ToLowerInvariant());
    }

    // The markers of a comment (//, ///, /*, */, *) are trimmed off the words.
    private static string Clean(string comment) => s_tags.Replace(comment, " ");
}

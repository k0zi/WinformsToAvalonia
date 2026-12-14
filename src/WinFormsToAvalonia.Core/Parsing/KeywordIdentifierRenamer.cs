using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WinFormsToAvalonia.Core.Parsing;

/// <summary>
/// Renames <c>@keyword</c> identifiers a Form's own sources declare - <c>this.@event</c> becomes
/// <c>this.event_</c> - before anything reads them.
/// </summary>
/// <remarks>
/// <para>
/// C# lets a control be called <c>@event</c>; nothing in the generated project can. Roslyn hands the
/// walker the name without its <c>@</c>, so the View got <c>x:Name="event"</c> - and Avalonia's own
/// name generator writes that as <c>internal TextBox event;</c>, which does not compile whatever the
/// code-behind says. Escaping every place this converter writes a name would not help with that.
/// </para>
/// <para>
/// Renaming the source instead keeps the designer, the code-behind and every stage after them
/// agreeing on one ordinary identifier, with no stage learning about it. Only names the artifact's
/// own files <em>declare</em> are renamed - a field, a local, a parameter - never a reference to a
/// member declared elsewhere, whose name is not this conversion's to change. The semantic
/// compilation still reads the originals, so a statement naming a renamed member simply does not
/// pass through verbatim, which is the honest answer for it anyway.
/// </para>
/// </remarks>
public static class KeywordIdentifierRenamer
{
    /// <summary>The identifier the keyword <paramref name="keyword"/> is renamed to.</summary>
    public static string RenamedFrom(string keyword) => keyword + "_";

    /// <summary>Adds every keyword the source declares as an identifier (<c>@event</c> → <c>event</c>).</summary>
    public static void CollectDeclared(string? source, ISet<string> names)
    {
        if (source is not null && source.Contains('@', StringComparison.Ordinal))
        {
            CollectDeclared(CSharpSyntaxTree.ParseText(source), names);
        }
    }

    /// <summary>The same, from a tree the caller already holds.</summary>
    public static void CollectDeclared(SyntaxTree tree, ISet<string> names)
    {
        foreach (var token in VerbatimKeywordTokens(tree))
        {
            // A reference is an IdentifierName/GenericName; every other identifier token - a
            // variable, parameter, member, designation, label - declares the name.
            if (token.Parent is not (IdentifierNameSyntax or GenericNameSyntax))
            {
                names.Add(token.ValueText);
            }
        }
    }

    /// <summary>The source with every <c>@name</c> of <paramref name="names"/> renamed.</summary>
    public static string Rename(string source, IReadOnlySet<string> names)
    {
        if (names.Count == 0 || !source.Contains('@', StringComparison.Ordinal))
        {
            return source;
        }

        var tokens = VerbatimKeywordTokens(CSharpSyntaxTree.ParseText(source)).Where(t => names.Contains(t.ValueText)).ToList();
        if (tokens.Count == 0)
        {
            return source;
        }

        var builder = new System.Text.StringBuilder(source);
        foreach (var token in Enumerable.Reverse(tokens))
        {
            builder.Remove(token.SpanStart, token.Span.Length).Insert(token.SpanStart, RenamedFrom(token.ValueText));
        }

        return builder.ToString();
    }

    // Callers test for an '@' first: a file without one cannot hold a verbatim identifier, and parsing is not free.
    private static IEnumerable<SyntaxToken> VerbatimKeywordTokens(SyntaxTree tree) =>
        tree.GetRoot()
            .DescendantTokens()
            .Where(t => t.IsKind(SyntaxKind.IdentifierToken)
                && t.Text.StartsWith('@')
                && SyntaxFacts.GetKeywordKind(t.ValueText) != SyntaxKind.None);
}

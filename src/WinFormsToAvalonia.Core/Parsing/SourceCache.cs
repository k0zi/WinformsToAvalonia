using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace WinFormsToAvalonia.Core.Parsing;

/// <summary>
/// Every source file of one conversion run, read and parsed once.
/// </summary>
/// <remarks>
/// <para>
/// Discovery, the startup-form search, the semantic compilation, the component and model-type
/// carry-over and each artifact's own parse all start from the same files. Each used to read and
/// parse them itself - a file of a typical Form was parsed five times per run. A
/// <see cref="SyntaxTree"/> is immutable, so one tree can serve every reader, and the semantic
/// compilation can take it as it is.
/// </para>
/// <para>
/// Per run, never static: the input is the user's working copy, and a long-lived cache would hand a
/// second conversion in the same process (the test suites do this constantly) a stale file.
/// Not thread-safe; the pipeline reads sources on one thread.
/// </para>
/// </remarks>
public sealed class SourceCache
{
    /// <summary>The one set of parse options every tree is parsed with.</summary>
    public static CSharpParseOptions ParseOptions { get; } = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

    private readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SyntaxTree> _trees = new(StringComparer.Ordinal);

    /// <summary>The file's text, decoded by <see cref="SourceFileReader"/>; an IO error propagates, and is not cached.</summary>
    public string Text(string path)
    {
        if (!_texts.TryGetValue(path, out var text))
        {
            text = SourceFileReader.ReadAllText(path);
            _texts[path] = text;
        }

        return text;
    }

    /// <summary>The file parsed, with its path set - the same tree on every call.</summary>
    public SyntaxTree Tree(string path)
    {
        if (!_trees.TryGetValue(path, out var tree))
        {
            tree = CSharpSyntaxTree.ParseText(Text(path), ParseOptions, path: path);
            _trees[path] = tree;
        }

        return tree;
    }
}

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WinFormsToAvalonia.Core.Pipeline;

/// <summary>
/// A method body held as text, parsed back into a block. One spelling of the wrapper for every
/// caller, because <see cref="HandlerBodyRewriter"/> maps span offsets in the parsed block back
/// into the original text - it depends on exactly <see cref="Prefix"/> coming first.
/// </summary>
internal static class BodyBlock
{
    public const string Prefix = "{\n";

    public static StatementSyntax Parse(string body) => SyntaxFactory.ParseStatement(Prefix + body + "\n}");
}

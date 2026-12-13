namespace WinFormsToAvalonia.Core.Emission;

/// <summary>Text shaping the C# emitters share, so the View and the ViewModel cannot drift apart.</summary>
internal static class EmittedText
{
    /// <summary>Indents every non-empty line; line endings come out as <c>\n</c>.</summary>
    public static string Indent(string text, string indent) =>
        string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Select(l => l.Length == 0 ? l : indent + l));

    /// <summary>Original code placed inside a <c>/* ... */</c> block, which may not contain its terminator.</summary>
    public static string EscapeForBlockComment(string text) => text.Replace("*/", "* /");
}

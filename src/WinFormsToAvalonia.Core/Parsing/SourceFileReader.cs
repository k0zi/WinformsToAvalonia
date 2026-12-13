using System.Text;

namespace WinFormsToAvalonia.Core.Parsing;

/// <summary>
/// Reads a source file of the WinForms project the way the C# compiler does: a byte-order mark
/// wins, otherwise UTF-8 - and when the bytes are not valid UTF-8, a legacy code page.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="File.ReadAllText(string)"/> decodes invalid UTF-8 into U+FFFD without a word. Older
/// WinForms projects were saved by Visual Studio in the machine's ANSI code page, so every accented
/// letter in a designer <c>Text</c> or a string literal arrived in the generated XAML and code as a
/// replacement character - unrecoverably, since the original bytes are gone by then.
/// </para>
/// <para>
/// Which code page cannot be told from the bytes. Windows-1252 is the default (what <c>csc</c> on a
/// Western machine uses); <c>--source-encoding</c> sets <see cref="FallbackEncoding"/> for a project
/// written elsewhere - <c>windows-1250</c> for Central European text (ő, ű).
/// </para>
/// </remarks>
public static class SourceFileReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The code page a file that is neither BOM-marked nor valid UTF-8 is read in. Process-wide,
    /// because it describes the input project rather than any one stage; the CLI sets it once.
    /// </summary>
    /// <remarks>
    /// Resolved through <see cref="ResolveEncoding"/> rather than <see cref="Encoding.GetEncoding(int)"/>
    /// directly: a static field initializer runs <em>before</em> a static constructor's body, so a
    /// provider registered there was not yet registered here, and the type failed to initialize.
    /// </remarks>
    public static Encoding FallbackEncoding { get; set; } = ResolveEncoding("1252");

    /// <summary>Resolves an encoding name (<c>windows-1250</c>, <c>1250</c>, <c>iso-8859-2</c>) or throws <see cref="ArgumentException"/>.</summary>
    public static Encoding ResolveEncoding(string name)
    {
        // The legacy Windows code pages live in a provider .NET does not register by default.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return int.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var codePage)
            ? Encoding.GetEncoding(codePage)
            : Encoding.GetEncoding(name);
    }

    public static string ReadAllText(string path) => Decode(File.ReadAllBytes(path));

    /// <summary>The decoding rule on its own, for callers (and tests) that already hold the bytes.</summary>
    public static string Decode(byte[] bytes)
    {
        // A BOM says what the file is; StreamReader's detection is exactly Visual Studio's.
        if (HasBom(bytes))
        {
            using var reader = new StreamReader(new MemoryStream(bytes), detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return FallbackEncoding.GetString(bytes);
        }
    }

    private static bool HasBom(byte[] bytes) =>
        bytes is [0xEF, 0xBB, 0xBF, ..]
        || bytes is [0xFF, 0xFE, ..]
        || bytes is [0xFE, 0xFF, ..];
}

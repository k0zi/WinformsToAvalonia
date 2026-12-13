using System.Text;
using WinFormsToAvalonia.Core.Parsing;
using Xunit;

namespace WinFormsToAvalonia.Core.Tests.Parsing;

public class SourceFileReaderTests
{
    [Fact]
    public void Decode_ValidUtf8WithoutBom_IsUtf8()
    {
        Assert.Equal("Küldés", SourceFileReader.Decode(Encoding.UTF8.GetBytes("Küldés")));
    }

    [Fact]
    public void Decode_Bom_Wins()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("Bejelentkezés")).ToArray();

        Assert.Equal("Bejelentkezés", SourceFileReader.Decode(bytes));
    }

    /// <summary>
    /// Older Visual Studio saved sources in the machine's ANSI code page. Read as UTF-8, every
    /// accented letter became U+FFFD in the generated XAML - the bytes are not valid UTF-8, so they
    /// are read in the legacy code page instead.
    /// </summary>
    [Fact]
    public void Decode_InvalidUtf8_FallsBackToTheLegacyCodePage()
    {
        var bytes = SourceFileReader.ResolveEncoding("1252").GetBytes("Café Münster");

        Assert.Equal("Café Münster", SourceFileReader.Decode(bytes));
    }

    [Theory]
    [InlineData("windows-1250")]
    [InlineData("1250")]
    public void ResolveEncoding_AcceptsANameOrACodePageNumber(string name)
    {
        Assert.Equal(1250, SourceFileReader.ResolveEncoding(name).CodePage);
    }
}

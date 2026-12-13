using System.Xml.Linq;
using WinFormsToAvalonia.Core.Emission;
using Xunit;

namespace WinFormsToAvalonia.Core.Tests.Emission;

public class AxamlDocumentBuilderTests
{
    /// <summary>
    /// A parser normalizes a literal line break in an attribute value to a space, so a multi-line
    /// Label arrived as one line; written as character references, it survives.
    /// </summary>
    [Fact]
    public void Attribute_LineBreaksAndTabs_SurviveParsing()
    {
        var builder = new AxamlDocumentBuilder();
        builder.OpenElement("TextBlock");
        builder.Attribute("Text", "Line one\r\nLine two\tend & \"quoted\" <x>");
        builder.CloseElement();

        var parsed = XDocument.Parse(builder.ToString());

        Assert.Equal("Line one\r\nLine two\tend & \"quoted\" <x>", parsed.Root!.Attribute("Text")!.Value);
    }

    /// <summary>
    /// An XML comment may not contain `--`. A pairwise replace turned `---` into `- --`, which
    /// still does - and the whole document failed to parse.
    /// </summary>
    [Theory]
    [InlineData("Status ---- unresolved")]
    [InlineData("a---b")]
    [InlineData("ends with -")]
    [InlineData("--")]
    public void Comment_AnyRunOfDashes_StaysAParsableComment(string text)
    {
        var builder = new AxamlDocumentBuilder();
        builder.OpenElement("Canvas");
        builder.Comment(text);
        builder.CloseElement();

        var comment = Assert.Single(XDocument.Parse(builder.ToString()).Root!.Nodes().OfType<XComment>());
        Assert.DoesNotContain("--", comment.Value);
    }

    /// <summary>
    /// XML 1.0 cannot carry the C0 controls (bar tab/CR/LF) or a lone surrogate - not even as a
    /// character reference - so a designer string holding one made the whole document unparseable.
    /// They are dropped; a real surrogate pair is kept.
    /// </summary>
    [Fact]
    public void AttributeAndComment_XmlInvalidCharacters_AreDroppedAndTheDocumentParses()
    {
        var builder = new AxamlDocumentBuilder();
        builder.OpenElement("TextBlock");
        builder.Attribute("Text", "a\0b\fc\uD800d \U0001F600");
        builder.Comment("note\u0001 here");
        builder.CloseElement();

        var parsed = XDocument.Parse(builder.ToString());

        Assert.Equal("abcd \U0001F600", parsed.Root!.Attribute("Text")!.Value);
        Assert.Equal(" note here ", Assert.Single(parsed.Root.Nodes().OfType<XComment>()).Value);
    }

    /// <summary>
    /// An attribute written after the first child lands outside the start tag, and a repeated one
    /// does not merge - both a document that does not parse. Refused where they happen.
    /// </summary>
    [Fact]
    public void Attribute_AfterAChildOrTwice_IsRefused()
    {
        var afterChild = new AxamlDocumentBuilder();
        afterChild.OpenElement("Canvas");
        afterChild.OpenElement("TextBlock");
        afterChild.CloseElement();
        Assert.Throws<InvalidOperationException>(() => afterChild.Attribute("Width", "10"));

        var twice = new AxamlDocumentBuilder();
        twice.OpenElement("TextBlock");
        twice.Attribute("Text", "a");
        Assert.Throws<InvalidOperationException>(() => twice.Attribute("Text", "b"));
    }
}

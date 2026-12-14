using WinFormsToAvalonia.Core.Parsing;
using Xunit;

namespace WinFormsToAvalonia.Core.Tests.Parsing;

public class KeywordIdentifierRenamerTests
{
    [Fact]
    public void DeclaredKeywords_AreCollected_ButReferencesToOthersAreNot()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        KeywordIdentifierRenamer.CollectDeclared(
            """
            class MainForm
            {
                private TextBox @event;
                void Handler(object @object) { var @class = Vendor.@default; }
            }
            """,
            names);

        Assert.Equal(["class", "event", "object"], names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Rename_ChangesEveryOccurrenceOfTheNamedOnes_AndNothingElse()
    {
        var renamed = KeywordIdentifierRenamer.Rename(
            """this.@event = new TextBox(); this.@event.Text = "@event"; var x = Vendor.@default;""",
            new HashSet<string>(StringComparer.Ordinal) { "event" });

        // The string literal is not an identifier, and @default was not declared here.
        Assert.Equal("""this.event_ = new TextBox(); this.event_.Text = "@event"; var x = Vendor.@default;""", renamed);
    }

    [Fact]
    public void ASourceWithoutAnyVerbatimKeyword_ComesBackUnchanged()
    {
        const string source = "this.okButton.Text = \"a@b\";";
        Assert.Same(source, KeywordIdentifierRenamer.Rename(source, new HashSet<string>(StringComparer.Ordinal) { "event" }));
    }
}

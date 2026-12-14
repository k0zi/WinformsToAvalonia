using WinFormsToAvalonia.Core.Emission;
using WinFormsToAvalonia.Core.Model;
using Xunit;

namespace WinFormsToAvalonia.Core.Tests.Emission;

/// <summary>
/// MIGRATION.md on its own, from hand-built summaries - the integration tests read it off a whole
/// conversion, where the order of its sections and entries is only ever as varied as the fixtures.
/// </summary>
public class MigrationChecklistEmitterTests
{
    private static string Emit(
        IReadOnlyList<ArtifactMigrationSummary> artifacts,
        IReadOnlyList<string>? warnings = null,
        IReadOnlyList<string>? convertedElsewhere = null,
        IReadOnlyList<string>? codeBehindNotes = null,
        int migrated = 3,
        int total = 4) =>
        new MigrationChecklistEmitter().Emit(
            "Out", "/src/App/App.csproj", migrated, total, warnings ?? [], artifacts, convertedElsewhere, codeBehindNotes);

    [Fact]
    public void Header_NamesTheProjectTheSourceAndTheMigrationRate()
    {
        var text = Emit([]);

        Assert.StartsWith("# Out — migration checklist\n", text);
        Assert.Contains("Generated from `App.csproj` by WinFormsToAvalonia.", text);
        Assert.Contains("**3 of 4 handler statements (75%)** came across as real Avalonia code.", text);
    }

    [Fact]
    public void NoHandlerStatementsAtAll_SaysNoRateRatherThanDividingByZero()
    {
        var text = Emit([], migrated: 0, total: 0);

        Assert.DoesNotContain("handler statements (", text);
        Assert.DoesNotContain("NaN", text);
    }

    [Fact]
    public void NothingUnfinished_SaysSo()
    {
        var text = Emit([new ArtifactMigrationSummary("MainForm", [], [])]);

        Assert.Contains("## Nothing left", text);
        Assert.DoesNotContain("## Methods to migrate", text);
    }

    /// <summary>
    /// Grouped by file, files and members in ordinal order whatever order the plans came in - the
    /// output is deterministic, and a renamed member says what it was called.
    /// </summary>
    [Fact]
    public void UnfinishedMembers_AreGroupedByFileAndSorted_WithTheirOriginalNameAndFirstLine()
    {
        var text = Emit(
        [
            new ArtifactMigrationSummary(
                "SettingsForm",
                [
                    new UnfinishedMember("Views/SettingsView.axaml.cs", "SaveButton_Click", "SaveButton_Click", "File.Save(x);"),
                ],
                []),
            new ArtifactMigrationSummary(
                "MainForm",
                [
                    new UnfinishedMember("Views/MainView.axaml.cs", "OnLoaded", "MainForm_Load", "grid.Refresh();"),
                    new UnfinishedMember("Views/MainView.axaml.cs", "ExitItem_Click", "ExitItem_Click", ""),
                ],
                []),
        ]);

        Assert.Contains("## Methods to migrate (3)", text);
        var main = text.IndexOf("### `Views/MainView.axaml.cs`", StringComparison.Ordinal);
        var settings = text.IndexOf("### `Views/SettingsView.axaml.cs`", StringComparison.Ordinal);
        Assert.True(main >= 0 && main < settings, text);

        var exit = text.IndexOf("- [ ] `ExitItem_Click`\n", StringComparison.Ordinal);
        var loaded = text.IndexOf("- [ ] `OnLoaded` (was `MainForm_Load`) — `grid.Refresh();`", StringComparison.Ordinal);
        Assert.True(exit >= 0 && exit < loaded, text);
    }

    [Fact]
    public void Sections_AppearInWorkOrder_AndOnlyWhenTheyHaveSomethingToSay()
    {
        var text = Emit(
            [new ArtifactMigrationSummary("MainForm", [], ["ComputeTotals", "cache"])],
            warnings: ["a warning"],
            convertedElsewhere: ["timer1 became a DispatcherTimer field"],
            codeBehindNotes: ["Button1_Click reads e.X"]);

        string[] headings =
        [
            "## Nothing left",
            "## Preserved members",
            "## Needs your attention (1)",
            "## Converted differently (1)",
            "## Stayed in code-behind (1)",
        ];
        var positions = headings.Select(h => text.IndexOf(h, StringComparison.Ordinal)).ToList();
        Assert.All(positions, p => Assert.True(p >= 0, text));
        Assert.Equal(positions.Order(), positions);
        Assert.Contains("- **MainForm**: `ComputeTotals`, `cache`", text);

        var bare = Emit([new ArtifactMigrationSummary("MainForm", [], [])]);
        Assert.DoesNotContain("## Preserved members", bare);
        Assert.DoesNotContain("## Needs your attention", bare);
        Assert.DoesNotContain("## Converted differently", bare);
        Assert.DoesNotContain("## Stayed in code-behind", bare);
    }

    [Fact]
    public void LineEndings_AreLfOnEveryPlatform()
    {
        Assert.DoesNotContain("\r", Emit([new ArtifactMigrationSummary("MainForm", [], ["x"])], warnings: ["w"]));
    }
}

using System.Text.RegularExpressions;
using WinFormsToAvalonia.Core.Pipeline;
using WinFormsToAvalonia.Integration.Tests.TestSupport;
using Xunit;

namespace WinFormsToAvalonia.Integration.Tests;

/// <summary>
/// A control called <c>@event</c>: legal C#, and before the rename every place it reached the output -
/// the View's code-behind and, beyond this converter's reach, Avalonia's own name generator reading
/// <c>x:Name="event"</c> - was a compile error. The fixture is HandlerMigrationApp with two of its
/// controls renamed, because that one's handlers touch them in every shape the rewriter knows.
/// </summary>
public class KeywordNamedControlTests
{
    [Fact]
    public async Task ControlsNamedAfterKeywords_AreRenamed_AndTheProjectBuilds()
    {
        var sourceDir = Path.Combine(AppContext.BaseDirectory, "SampleApps", "HandlerMigrationApp");
        var copyDir = Path.Combine(Path.GetTempPath(), "w2a-keyword-src-" + Guid.NewGuid());
        var outputDir = Path.Combine(Path.GetTempPath(), "w2a-keyword-out-" + Guid.NewGuid());
        try
        {
            Directory.CreateDirectory(copyDir);
            foreach (var file in Directory.EnumerateFiles(sourceDir))
            {
                var text = File.ReadAllText(file);
                if (file.EndsWith(".cs", StringComparison.Ordinal))
                {
                    text = Regex.Replace(text, @"\bstatusLabel\b", "@checked");
                    text = Regex.Replace(text, @"\bnameTextBox\b", "@event");
                }

                File.WriteAllText(Path.Combine(copyDir, Path.GetFileName(file)), text);
            }

            var result = new ConversionPipeline().Run(
                new ConversionOptions(Path.Combine(copyDir, "HandlerMigrationApp.csproj"), outputDir));

            Assert.True(result.Vfs.TryGetText("Views/MainView.axaml", out var axaml));
            Assert.Contains("x:Name=\"event_\"", axaml);
            Assert.Contains("x:Name=\"checked_\"", axaml);
            Assert.Contains(result.Report.Warnings, w => w.Contains("'@event' in MainForm is renamed to 'event_'", StringComparison.Ordinal));

            // The handlers still translate against the renamed controls, rather than all becoming TODOs.
            Assert.True(result.Vfs.TryGetText("Views/MainView.axaml.cs", out var codeBehind));
            Assert.Contains("checked_.Text = \"Accepted\";", codeBehind);

            var build = await DotnetRunner.RunAsync("build", outputDir);
            Assert.True(
                build.ExitCode == 0 && !Regex.IsMatch(build.StdOut, @": warning [A-Z]+[0-9]+"),
                $"dotnet build failed or warned (exit {build.ExitCode}).\n--- stdout ---\n{build.StdOut}\n--- stderr ---\n{build.StdErr}");
        }
        finally
        {
            foreach (var dir in new[] { copyDir, outputDir })
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
        }
    }
}

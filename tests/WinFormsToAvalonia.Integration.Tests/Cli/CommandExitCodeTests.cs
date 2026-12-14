using Spectre.Console.Cli;
using Spectre.Console.Testing;
using WinFormsToAvalonia.Cli.Commands;
using Xunit;

namespace WinFormsToAvalonia.Integration.Tests.Cli;

/// <summary>
/// The commands as a user runs them: settings bound from the command line, validated, executed -
/// and the exit code a script would branch on. The renderers have tests of their own; this is the
/// wiring between them that nothing else checked.
/// </summary>
public class CommandExitCodeTests
{
    private static readonly string HandlerMigrationApp =
        Path.Combine(AppContext.BaseDirectory, "SampleApps", "HandlerMigrationApp", "HandlerMigrationApp.csproj");

    /// <summary>The app Program.cs builds, with its own messages (validation, parse errors) captured.</summary>
    private sealed class App
    {
        private readonly TestConsole _console = new();

        public (int ExitCode, string Output) Run(params string[] args)
        {
            var app = new CommandApp();
            app.Configure(config =>
            {
                config.ConfigureConsole(_console);
                config.AddCommand<ConvertCommand>("convert");
                config.AddCommand<AnalyzeCommand>("analyze");
                config.AddCommand<ListMappingsCommand>("list-mappings");
            });
            var exitCode = app.Run(args);

            // The console wraps at its width; a message is asserted on as one line.
            return (exitCode, string.Join(' ', _console.Output.Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries)));
        }
    }

    private static App CreateApp() => new();

    [Fact]
    public void ListMappings_Succeeds()
    {
        Assert.Equal(0, CreateApp().Run("list-mappings", "--filter", "Box").ExitCode);
    }

    [Fact]
    public void Convert_AMissingSource_IsRejectedBeforeAnythingRuns()
    {
        var output = Path.Combine(Path.GetTempPath(), "w2a-cli-" + Guid.NewGuid());

        var result = CreateApp().Run("convert", "--source", "/nowhere/App.csproj", "--output", output);

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void Convert_AnOutputInsideTheSourceProject_IsRejected()
    {
        var output = Path.Combine(Path.GetDirectoryName(HandlerMigrationApp)!, "Converted");

        var result = CreateApp().Run("convert", "--source", HandlerMigrationApp, "--output", output);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("inside the source project's folder", result.Output);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void Convert_AMappingsFileThatDoesNotExist_IsRejected()
    {
        var output = Path.Combine(Path.GetTempPath(), "w2a-cli-" + Guid.NewGuid());

        var result = CreateApp().Run(
            "convert", "--source", HandlerMigrationApp, "--output", output, "--mappings", "/nowhere/mappings.json");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("does not exist", result.Output);
    }

    [Fact]
    public void Convert_DryRun_ExitsZero_AndWritesNothing()
    {
        var output = Path.Combine(Path.GetTempPath(), "w2a-cli-" + Guid.NewGuid());

        var result = CreateApp().Run(
            "convert", "--source", HandlerMigrationApp, "--output", output, "--dry-run", "--offline", "--prune");

        Assert.Equal(0, result.ExitCode);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void Convert_AProjectWithNothingToConvert_ExitsOne()
    {
        var source = Path.Combine(Path.GetTempPath(), "w2a-cli-src-" + Guid.NewGuid());
        var output = Path.Combine(Path.GetTempPath(), "w2a-cli-" + Guid.NewGuid());
        try
        {
            Directory.CreateDirectory(source);
            File.WriteAllText(
                Path.Combine(source, "Plain.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(source, "Plain.cs"), "public class Plain { }");

            var result = CreateApp().Run(
                "convert", "--source", Path.Combine(source, "Plain.csproj"), "--output", output, "--offline");

            Assert.Equal(1, result.ExitCode);
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            Directory.Delete(source, recursive: true);
        }
    }

    [Fact]
    public void Analyze_AProject_Succeeds()
    {
        Assert.Equal(0, CreateApp().Run("analyze", "--source", HandlerMigrationApp).ExitCode);
    }
}

using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace WinFormsToAvalonia.Cli.Commands;

public sealed class ConvertCommandSettings : CommandSettings
{
    [CommandOption("-s|--source <PATH>")]
    [Description("Path to the WinForms project (.csproj) or solution (.sln/.slnx) to convert.")]
    public required string Source { get; init; }

    [CommandOption("-o|--output <DIR>")]
    [Description("Output directory for the generated Avalonia project.")]
    public required string Output { get; init; }

    [CommandOption("--force")]
    [Description("Allow writing into an output directory that already exists and is not empty.")]
    public bool Force { get; init; }

    [CommandOption("--overwrite-all")]
    [Description("Replace existing output files instead of preserving them and writing the regenerated version as *.w2a-new.")]
    public bool OverwriteAll { get; init; }

    [CommandOption("--mappings <PATH>")]
    [Description("A JSON file mapping third-party control types: { \"controls\": { \"TextEdit\": { \"as\": \"TextBox\" } } } (see docs/known-limitations.md).")]
    public string? Mappings { get; init; }

    [CommandOption("--prune")]
    [Description("Delete files an earlier conversion generated that this one no longer does (a removed or renamed Form), unless they were edited since.")]
    public bool Prune { get; init; }

    [CommandOption("--dry-run")]
    [Description("Run the full pipeline and render the report UI, but write nothing to disk.")]
    public bool DryRun { get; init; }

    [CommandOption("-v|--verbose")]
    [Description("Show what each stage is doing as it runs (what it found, where each handler landed in summary, every NuGet download), and list every warning instead of the first five.")]
    public bool Verbose { get; init; }

    [CommandOption("--trace")]
    [Description("Everything --verbose shows, plus every individual decision: each control type, each handler and the statement it stopped at, each NuGet package lookup, each file written. Implies --verbose.")]
    public bool Trace { get; init; }

    [CommandOption("--no-fallback-controls")]
    [Description("Fail/warn instead of emitting fallback controls (strict mode).")]
    public bool NoFallbackControls { get; init; }

    [CommandOption("--skip-code-behind-comments")]
    [Description("Omit the large commented-out code-behind block from generated views.")]
    public bool SkipCodeBehindComments { get; init; }

    [CommandOption("--with-web")]
    [Description("Also generate a browser (WebAssembly) head: emits a shared library plus a desktop and a browser project instead of one desktop project. Needs the wasm-tools workload to build.")]
    public bool WithWeb { get; init; }

    [CommandOption("--offline")]
    [Description("Never download the source project's NuGet packages from nuget.org; use only what the local NuGet cache already holds. Code calling into a package that is not found stays un-migrated.")]
    public bool Offline { get; init; }

    [CommandOption("--source-encoding <ENCODING>")]
    [Description("Code page for source files that are neither UTF-8 nor BOM-marked (older Visual Studio saved them in the machine's ANSI code page). Default windows-1252; windows-1250 for Central European text.")]
    public string? SourceEncoding { get; init; }

    [CommandOption("--log-file <PATH>")]
    [Description("Write a full structured (JSON) conversion report alongside the console output, including the complete --trace log.")]
    public string? LogFile { get; init; }

    public override ValidationResult Validate()
    {
        var sourceValidation = SourceValidation.ValidateSourceProjectOrSolution(Source);
        if (!sourceValidation.Successful)
        {
            return sourceValidation;
        }

        if (string.IsNullOrWhiteSpace(Output))
        {
            return ValidationResult.Error("--output is required.");
        }

        // An SDK-style project compiles every .cs under its folder: output written inside it is
        // read back as WinForms source on the next run, and breaks the WinForms project's own build.
        if (!WinFormsToAvalonia.Core.Parsing.SolutionReader.IsSolutionPath(Source)
            && IsSameOrUnder(Path.GetFullPath(Output), Path.GetDirectoryName(Path.GetFullPath(Source))!))
        {
            return ValidationResult.Error(
                $"Output directory '{Output}' is inside the source project's folder, where the WinForms project would " +
                "compile the generated files as its own. Choose a folder outside it (e.g. a sibling folder).");
        }

        if (Mappings is not null && !File.Exists(Mappings))
        {
            return ValidationResult.Error($"Mappings file '{Mappings}' does not exist.");
        }

        if (SourceEncoding is not null)
        {
            try
            {
                WinFormsToAvalonia.Core.Parsing.SourceFileReader.ResolveEncoding(SourceEncoding);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException)
            {
                return ValidationResult.Error($"--source-encoding '{SourceEncoding}' is not a known encoding.");
            }
        }

        if (LogFile is not null && Path.GetDirectoryName(Path.GetFullPath(LogFile)) is { } logDirectory && !Directory.Exists(logDirectory))
        {
            return ValidationResult.Error($"The folder for --log-file '{LogFile}' does not exist.");
        }

        if (!DryRun && Directory.Exists(Output) && Directory.EnumerateFileSystemEntries(Output).Any() && !Force)
        {
            return ValidationResult.Error(
                $"Output directory '{Output}' already exists and is not empty. Pass --force to write into it " +
                "(files you have already edited are preserved; the regenerated version lands beside them as *.w2a-new).");
        }

        return ValidationResult.Success();
    }

    private static bool IsSameOrUnder(string path, string directory)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        path = Path.TrimEndingDirectorySeparator(path);
        directory = Path.TrimEndingDirectorySeparator(directory);
        return path.Equals(directory, comparison)
            || path.StartsWith(directory + Path.DirectorySeparatorChar, comparison);
    }
}

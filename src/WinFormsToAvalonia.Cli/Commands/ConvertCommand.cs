using System.Text.Json;
using Spectre.Console;
using Spectre.Console.Cli;
using WinFormsToAvalonia.Cli.Rendering;
using WinFormsToAvalonia.Core.Mapping;
using WinFormsToAvalonia.Core.Parsing;
using WinFormsToAvalonia.Core.Pipeline;

namespace WinFormsToAvalonia.Cli.Commands;

public sealed class ConvertCommand : Command<ConvertCommandSettings>
{
    protected override int Execute(CommandContext context, ConvertCommandSettings settings, CancellationToken cancellationToken)
    {
        var options = new ConversionOptions(
            SourceProjectPath: settings.Source,
            OutputDirectory: settings.Output,
            Force: settings.Force,
            DryRun: settings.DryRun,
            Verbose: settings.Verbose || settings.Trace,
            NoFallbackControls: settings.NoFallbackControls,
            SkipCodeBehindComments: settings.SkipCodeBehindComments,
            LogFile: settings.LogFile,
            OverwriteAll: settings.OverwriteAll,
            WithWeb: settings.WithWeb,
            Prune: settings.Prune,
            MappingsFile: settings.Mappings,
            Offline: settings.Offline);

        if (settings.SourceEncoding is not null)
        {
            SourceFileReader.FallbackEncoding = SourceFileReader.ResolveEncoding(settings.SourceEncoding);
        }

        // Both only decide what happens to files already on disk, and a dry run touches none - said,
        // so a "preview" of a prune is not mistaken for one that found nothing to delete.
        if (settings.DryRun && (settings.Prune || settings.OverwriteAll))
        {
            var ignored = string.Join(" and ", new[] { settings.Prune ? "--prune" : null, settings.OverwriteAll ? "--overwrite-all" : null }
                .OfType<string>());
            AnsiConsole.MarkupLine($"[yellow]Note:[/] {ignored} {(settings.Prune && settings.OverwriteAll ? "have" : "has")} no effect with --dry-run, which writes and deletes nothing.");
        }

        var log = new ConversionLogRenderer(
            AnsiConsole.Console,
            settings.Trace ? ConversionLogLevel.Trace : settings.Verbose ? ConversionLogLevel.Detail : null);

        if (SolutionReader.IsSolutionPath(settings.Source))
        {
            return ConvertSolution(settings, options, log, cancellationToken);
        }

        ConversionRunResult result;
        try
        {
            result = log.Run("Converting...", l => new ConversionPipeline(l).Run(options, cancellationToken: cancellationToken));
        }
        catch (UserMappingsException ex)
        {
            return ReportRejectedMappings(ex);
        }
        catch (NoConvertibleArtifactsException ex)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]Nothing to convert:[/] [grey]{Markup.Escape(ex.ProjectFilePath)}[/] " +
                "contains no WinForms Form, UserControl, or Component.");
            if (ex.UnresolvedBaseTypes.Count > 0)
            {
                var example = ex.UnresolvedBaseTypes[0];
                AnsiConsole.MarkupLine(
                    $"Its designer classes derive from [bold]{Markup.Escape(string.Join(", ", ex.UnresolvedBaseTypes))}[/], which "
                    + "could not be traced to WinForms (a base class from a referenced assembly). If those are Forms or "
                    + "UserControls, say so with [grey]--mappings[/]: "
                    + Markup.Escape($"{{ \"controls\": {{ \"{example}\": {{ \"as\": \"Form\" }} }} }}"));
            }

            return 1;
        }

        SummaryRenderer.RenderReport(AnsiConsole.Console, result.Report, options.Verbose);

        var treeTitle = options.DryRun ? "Would generate (--dry-run)" : $"Generated at {settings.Output}";
        SummaryRenderer.RenderFileTree(AnsiConsole.Console, treeTitle, result.Vfs);

        if (settings.LogFile is not null)
        {
            WriteLogFile(settings.LogFile, result, options, log.Entries);
            AnsiConsole.MarkupLine($"Structured report written to [grey]{Markup.Escape(settings.LogFile)}[/].");
        }

        if (options.DryRun)
        {
            AnsiConsole.MarkupLine("[yellow]Dry run[/] - nothing was written to disk.");
        }
        else
        {
            AnsiConsole.MarkupLine($"[green]Done.[/] Next: [grey]cd {Markup.Escape(settings.Output)} && dotnet build && dotnet run[/]");
        }

        return 0;
    }

    private static int ReportRejectedMappings(UserMappingsException ex)
    {
        AnsiConsole.MarkupLine($"[red]Mappings file rejected:[/] [grey]{Markup.Escape(ex.FilePath)}[/]");
        foreach (var error in ex.Errors)
        {
            AnsiConsole.MarkupLine($"  - {Markup.Escape(error)}");
        }

        return 1;
    }

    /// <summary>
    /// Every WinForms project the solution lists, each through the ordinary single-project
    /// pipeline, into one output solution.
    /// </summary>
    private static int ConvertSolution(
        ConvertCommandSettings settings, ConversionOptions options, ConversionLogRenderer log, CancellationToken cancellationToken)
    {
        SolutionConversionResult solution;
        try
        {
            solution = log.Run("Converting solution...", l => new SolutionConversionPipeline(l).Run(options, cancellationToken));
        }
        catch (UserMappingsException ex)
        {
            return ReportRejectedMappings(ex);
        }

        if (solution.Converted.Count == 0)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]Nothing to convert:[/] no project in [grey]{Markup.Escape(settings.Source)}[/] " +
                "contains a WinForms Form, UserControl, or Component.");
            return 1;
        }

        foreach (var project in solution.Converted)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"[bold]{Markup.Escape(Path.GetFileName(project.SourceProjectPath))}[/]");
            SummaryRenderer.RenderReport(AnsiConsole.Console, project.Result.Report, options.Verbose);
        }

        foreach (var skipped in solution.Skipped)
        {
            AnsiConsole.MarkupLine(
                $"{(skipped.Failed ? "[red]Failed[/]" : "[grey]Skipped[/]")} " +
                $"{Markup.Escape(Path.GetFileName(skipped.SourceProjectPath))}: {Markup.Escape(skipped.Reason)}.");
        }

        if (settings.LogFile is not null)
        {
            WriteSolutionLogFile(settings.LogFile, solution, options, log.Entries);
            AnsiConsole.MarkupLine($"Structured report written to [grey]{Markup.Escape(settings.LogFile)}[/].");
        }

        AnsiConsole.WriteLine();
        if (options.DryRun)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]Dry run[/] - {solution.Converted.Count} project(s) would be written to " +
                $"[grey]{Markup.Escape(settings.Output)}[/], with [grey]{Markup.Escape(solution.SolutionFileName)}[/] alongside them.");
        }
        else
        {
            AnsiConsole.MarkupLine(
                $"[green]Done.[/] {solution.Converted.Count} project(s). " +
                $"Next: [grey]cd {Markup.Escape(settings.Output)} && dotnet build {Markup.Escape(solution.SolutionFileName)}[/]");
        }

        // A project whose conversion threw is a failure even when its siblings converted: exiting
        // 0 let a broken project pass a CI step that only looked at the exit code.
        var failed = solution.Skipped.Count(s => s.Failed);
        if (failed > 0)
        {
            AnsiConsole.MarkupLine($"[red]{failed} project(s) failed to convert[/] - see above.");
            return 2;
        }

        return 0;
    }

    private static void WriteLogFile(
        string logFilePath, ConversionRunResult result, ConversionOptions options, IReadOnlyList<ConversionLogEntry> log)
    {
        var payload = new
        {
            source = options.SourceProjectPath,
            output = options.OutputDirectory,
            dryRun = options.DryRun,
            report = result.Report,
            generatedFiles = result.Vfs.RelativePaths,
            log = LogEntries(log),
        };

        WriteJson(logFilePath, payload);
    }

    /// <summary>
    /// The solution-level counterpart of <see cref="WriteLogFile"/>: one report per converted
    /// project, every skip with its reason, and the shared log.
    /// </summary>
    private static void WriteSolutionLogFile(
        string logFilePath, SolutionConversionResult solution, ConversionOptions options, IReadOnlyList<ConversionLogEntry> log)
    {
        var payload = new
        {
            source = options.SourceProjectPath,
            output = options.OutputDirectory,
            dryRun = options.DryRun,
            solutionFile = solution.SolutionFileName,
            projects = solution.Converted.Select(p => new
            {
                source = p.SourceProjectPath,
                output = p.OutputDirectory,
                report = p.Result.Report,
                generatedFiles = p.Result.Vfs.RelativePaths,
            }),
            skipped = solution.Skipped.Select(s => new
            {
                source = s.SourceProjectPath,
                reason = s.Reason,
                failed = s.Failed,
            }),
            log = LogEntries(log),
        };

        WriteJson(logFilePath, payload);
    }

    private static IEnumerable<object> LogEntries(IReadOnlyList<ConversionLogEntry> log) =>
        log.Select(e => (object)new
        {
            elapsedMs = (long)e.Elapsed.TotalMilliseconds,
            level = e.Level.ToString(),
            message = e.Message,
        });

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static void WriteJson(string path, object payload) =>
        File.WriteAllText(path, JsonSerializer.Serialize(payload, IndentedJson));
}

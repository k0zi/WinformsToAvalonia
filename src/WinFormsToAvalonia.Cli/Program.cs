using Spectre.Console;
using Spectre.Console.Cli;
using WinFormsToAvalonia.Cli.Commands;

var app = new CommandApp();

// The first Ctrl+C asks the conversion to stop at its next safe point - between artifacts, or
// inside a NuGet download - which is never in the middle of writing the output: a half-written
// folder without its manifest makes the next run treat every file as user-edited. A second
// Ctrl+C is the user insisting, and ends the process the ordinary way.
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (!cancellation.IsCancellationRequested)
    {
        e.Cancel = true;
        cancellation.Cancel();
    }
};

app.Configure(config =>
{
    // The name the tool is installed under, so every usage line and example in --help reads the
    // way the user will actually type it.
    config.SetApplicationName("wf2a");

    // An I/O error (a locked file, an output path that is a file) is the user's to fix, not a
    // crash: one line saying what went wrong, and the stack trace only when --trace asked for it.
    config.SetExceptionHandler((exception, _) =>
    {
        if (exception is OperationCanceledException && cancellation.IsCancellationRequested)
        {
            AnsiConsole.MarkupLine("[yellow]Cancelled.[/] Nothing more was written.");
            return 130;
        }

        if (args.Contains("--trace", StringComparer.Ordinal))
        {
            AnsiConsole.WriteException(exception);
        }
        else
        {
            AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(exception.Message)}");
            if (exception is not CommandAppException)
            {
                AnsiConsole.MarkupLine("[grey]Run again with --trace for the full stack trace.[/]");
            }
        }

        return exception is CommandAppException ? 1 : 3;
    });

    config.AddCommand<ConvertCommand>("convert")
        .WithDescription("Convert a WinForms project (.csproj) into a new Avalonia application project.")
        .WithExample("convert", "--source", "MyWinFormsApp.csproj", "--output", "./MyAvaloniaApp");

    config.AddCommand<AnalyzeCommand>("analyze")
        .WithDescription("Run discovery only (no output written) and print what would be converted.")
        .WithExample("analyze", "--source", "MyWinFormsApp.csproj");

    config.AddCommand<ListMappingsCommand>("list-mappings")
        .WithDescription("Print the full WinForms -> Avalonia control mapping table.")
        .WithExample("list-mappings")
        .WithExample("list-mappings", "--filter", "Box");
});

return app.Run(args, cancellation.Token);

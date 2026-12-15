using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Glint.Services;

namespace Glint;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // UTF-8 output for the messages below (only visible when launched from
        // a terminal; a WinExe launched elsewhere simply has no console).
        try { Console.OutputEncoding = new System.Text.UTF8Encoding(false); }
        catch { /* no console attached */ }

        // The GUI's small argument suite. The full CLI lives in Glint.Cli.exe;
        // the shared parser still understands it, so a stray CLI flag is
        // reported instead of rejected.
        CliOptions opts;
        try
        {
            opts = Cli.Parse(args);
        }
        catch (CliUsageException ex)
        {
            Console.Error.WriteLine($"glint: {ex.Message}");
            Console.Error.WriteLine();
            Cli.PrintGuiUsage(Console.Error);
            return 2;
        }

        if (opts.Help)
        {
            Cli.PrintGuiUsage(Console.Out);
            return 0;
        }

        if (opts.ShowVersion)
        {
            Console.WriteLine(Cli.VersionString());
            return 0;
        }

        // Glint.exe is the resident agent — headless runs live in Glint.Cli.exe.
        // Point there instead of silently ignoring the intent.
        var redirected = new List<string>();
        if (opts.Prompt is not null || opts.PromptFromStdin)
            redirected.Add("the prompt");
        if (opts.Effort is not null) redirected.Add("--effort");
        if (opts.MaxRounds is not null) redirected.Add("--max-rounds");
        if (opts.ContextTokens is not null) redirected.Add("--context-tokens");
        if (opts.Stream) redirected.Add("--stream");
        if (opts.Quiet) redirected.Add("--quiet");
        if (redirected.Count > 0)
        {
            try
            {
                Console.Error.WriteLine($"glint: these belong to {Cli.ExecutableName} (headless runs) — " +
                                        $"starting the resident agent ({string.Join(", ", redirected)})");
            }
            catch { /* no console */ }
        }

        CliOptions.Current = opts;

        // Single instance: a second launch exits immediately.
        using var instance = new Mutex(false, "Glint.SingleInstance", out bool isNew);
        if (!isNew) return 0;

        // Physical-pixel DPI awareness (Per-Monitor V2) up front: screenshots,
        // mouse coordinates and window rects must all live in the same space,
        // and screen captures must not be DPI-virtualized. Avalonia would set
        // this anyway; doing it first keeps the computer-use tooling honest.
        // Fails silently if the process is already DPI-aware.
        if (OperatingSystem.IsWindows()) ComputerUse.EnablePhysicalPixels();

        // Optional CLI argument: a starting directory for the agent.
        BuiltinTools.Configure(opts.Workdir);

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        return 0;
    }

    private static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new MacOSPlatformOptions { ShowInDock = false })
            .With(new FontManagerOptions
            {
                // Emoji aren't in Segoe UI; route them to Segoe UI Emoji so
                // they render in color instead of showing as boxes or plain
                // outlines. Verified: normal glyphs (arrows, box drawing,
                // CJK) keep their Segoe UI / system rendering.
                FontFallbacks = new[]
                {
                    new FontFallback
                    {
                        FontFamily = new FontFamily(OperatingSystem.IsMacOS() ? "Apple Color Emoji" : "Segoe UI Emoji"),
                    },
                },
            });
}

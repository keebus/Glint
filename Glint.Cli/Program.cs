using System.Text;
using Glint.Services;

namespace Glint.Cli;

/// <summary>
/// Headless CLI entry point: one agent run per invocation, with the full tool
/// set. The answer goes to stdout, progress to stderr, and --debug writes the
/// full session log (thinking blocks, tool calls and results). Glint.exe is
/// the resident GUI agent — this separate console-subsystem executable exists
/// so the shell waits for CLI runs while the GUI stays a pure WinExe.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        // UTF-8 output for the CLI surface (usage text, statuses, answers).
        try { Console.OutputEncoding = new UTF8Encoding(false); }
        catch { /* no console attached */ }

        // NB: fully qualified — inside namespace Glint.Cli the bare name Cli
        // resolves to this namespace, not to the Glint.Services.Cli class.
        CliOptions opts;
        try
        {
            opts = Glint.Services.Cli.Parse(args);
        }
        catch (CliUsageException ex)
        {
            Console.Error.WriteLine($"glint: {ex.Message}");
            Console.Error.WriteLine();
            Glint.Services.Cli.PrintCliUsage(Console.Error);
            return 2;
        }

        if (opts.Help)
        {
            Glint.Services.Cli.PrintCliUsage(Console.Out);
            return 0;
        }

        if (opts.ShowVersion)
        {
            Console.WriteLine(Glint.Services.Cli.VersionString());
            return 0;
        }

        // Nothing to run: no prompt argument, no '-' and no piped stdin —
        // show the usage instead of a bare error.
        if (opts.Prompt is null && !opts.PromptFromStdin && !Console.IsInputRedirected)
        {
            Glint.Services.Cli.PrintCliUsage(Console.Out);
            return 2;
        }

        return Glint.Services.Cli.RunAsync(opts).GetAwaiter().GetResult();
    }
}

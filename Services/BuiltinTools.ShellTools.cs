using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Glint.Services;

public static partial class BuiltinTools
{
    // ---- run_shell ----

    private const int MaxShellOutput = 24_000;
    private const int DefaultShellTimeout = 120;
    internal static string ShellName => OperatingSystem.IsWindows() ? "PowerShell" : "zsh";

    private static ToolSpec RunShell(ToolContext ctx) => new()
    {
        Name = "run_shell",
        Description = $"Run a {ShellName} command and return exit code, stdout and stderr.",
        Parameters = JsonNode.Parse($$$"""
            {"type":"object","required":["command"],"properties":{
              "command":{"type":"string","description":"{{{ShellName}}} command line"},
              "cwd":{"type":"string","description":"Working directory (default: agent working directory)"},
              "timeout_seconds":{"type":"integer","description":"Timeout (default 120, max 600)"}
            }}
            """)!,
        Describe = a =>
        {
            var cmd = Arg(a, "command", "");
            var firstLine = cmd.Length == 0 ? "" : cmd.Split('\n')[0];
            return $"Running: {Strings.Trunc(firstLine.Trim(), 60)}";
        },
        Run = async (a, ct) =>
        {
            var command = StrArg(a, "command");
            if (string.IsNullOrEmpty(command))
                return new ToolResult("Error: missing 'command'.", true);

            var cwd = ctx.Resolve(StrArg(a, "cwd"));
            int timeout = Math.Clamp(IntArg(a, "timeout_seconds", DefaultShellTimeout), 5, 600);
            return await ExecuteShellAsync(command, cwd, ct, timeout);
        },
    };

    internal static async Task<ToolResult> ExecuteShellAsync(
        string command, string cwd, CancellationToken ct, int timeout = DefaultShellTimeout)
    {
        if (!Directory.Exists(cwd))
            return new ToolResult($"Error: cwd not found: {cwd}", true);

        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = "pwsh";
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(command);
        }
        else
        {
            ConfigureMacShell(psi, command);
        }

        Process process;
        try
        {
            process = Process.Start(psi)!;
        }
        catch (Win32Exception) when (OperatingSystem.IsWindows())
        {
            // pwsh not on PATH — fall back to Windows PowerShell.
            psi.FileName = "powershell.exe";
            try { process = Process.Start(psi)!; }
            catch (Exception ex) { return new ToolResult($"Error: could not start shell: {ex.Message}", true); }
        }
        catch (Win32Exception ex)
        {
            return new ToolResult($"Error: could not start shell: {ex.Message}", true);
        }

        using var shell = process;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        bool timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Timeout or run cancellation — either way the child must not
            // survive the call (an orphaned pwsh keeps running otherwise).
            try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
            if (ct.IsCancellationRequested)
            {
                // Drain so the read tasks aren't abandoned mid-read, then
                // let the cancellation propagate — the runner owns it.
                try { await stdoutTask; } catch { /* ignore */ }
                try { await stderrTask; } catch { /* ignore */ }
                throw;
            }
            timedOut = true;
        }

        string stdout = "", stderr = "";
        try { stdout = await stdoutTask; } catch { /* ignore */ }
        try { stderr = await stderrTask; } catch { /* ignore */ }

        int exitCode;
        try { exitCode = process.ExitCode; } catch { exitCode = -1; }

        var sb = new StringBuilder();
        if (timedOut) sb.AppendLine($"TIMED OUT after {timeout}s (process killed).");
        sb.AppendLine($"exit code: {exitCode}");
        sb.AppendLine("--- stdout ---");
        sb.AppendLine(string.IsNullOrWhiteSpace(stdout) ? "(empty)" : Strings.Trunc(stdout.TrimEnd(), MaxShellOutput));
        sb.AppendLine("--- stderr ---");
        sb.AppendLine(string.IsNullOrWhiteSpace(stderr) ? "(empty)" : Strings.Trunc(stderr.TrimEnd(), MaxShellOutput));
        return new ToolResult(sb.ToString().TrimEnd(), timedOut || exitCode != 0);
    }

    internal static void ConfigureMacShell(ProcessStartInfo startInfo, string command)
    {
        startInfo.FileName = "/bin/zsh";
        // Finder launches without the user's terminal PATH. A login shell loads .zprofile.
        startInfo.ArgumentList.Add("-lc");
        startInfo.ArgumentList.Add(command);
    }

    // ---- open_path ----

    private static ToolSpec OpenPath(ToolContext ctx) => new()
    {
        Name = "open_path",
        Description = "Open a file, folder or application with its default handler.",
        Parameters = JsonNode.Parse("""
            {"type":"object","required":["path"],"properties":{
              "path":{"type":"string","description":"File, folder or application path"}
            }}
            """)!,
        Describe = a => $"Opening {Arg(a, "path", "…")}",
        Run = async (a, ct) =>
        {
            var path = ctx.Resolve(Arg(a, "path"));
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path) && !Directory.Exists(path))
                return new ToolResult($"Error: path not found: {path}", true);
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return new ToolResult($"Opened {path} in its default application.");
            }
            catch (Exception ex)
            {
                return new ToolResult($"Error opening {path}: {ex.Message}", true);
            }
        },
    };
}

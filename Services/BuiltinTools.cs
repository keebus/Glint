using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Glint.Services;

public sealed record ToolResult(string Text, bool IsError = false, ImageAttachment? Image = null);

/// <summary>A tool the agent can call, with its JSON schema and executor.</summary>
public sealed class ToolSpec
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required JsonNode Parameters { get; init; }

    /// <summary>Executes the tool. May throw; the runner turns exceptions into errors.</summary>
    public required Func<JsonElement, CancellationToken, Task<ToolResult>> Run { get; init; }

    /// <summary>Short human-readable status line for the progress overlay.</summary>
    public required Func<string, string> Describe { get; init; }
    internal bool UsesDesktop { get; init; }

    internal ToolSpecDto ToDto() => new()
    {
        Function = new ToolFunctionDto { Name = Name, Description = Description, Parameters = Parameters },
    };
}

/// <summary>
/// The typical local coding / computer-use tool set:
/// list_directory, read_file, write_file, edit_file, glob, search,
/// run_shell, fetch_url, web_search, open_path, computer,
/// remember, forget, and timer tools in the resident desktop app.
///
/// The tools live in partial-class parts grouped by domain:
/// <c>BuiltinTools.FileTools.cs</c>, <c>BuiltinTools.WebTools.cs</c>,
/// <c>BuiltinTools.ShellTools.cs</c>, <c>BuiltinTools.ComputerTool.cs</c>
/// and <c>BuiltinTools.MemoryTools.cs</c> (the memory skills: remember /
/// forget, backed by <see cref="MemoryStore"/>).
/// </summary>
public static partial class BuiltinTools
{
    internal static string DesktopUnit => OperatingSystem.IsMacOS() ? "screen points" : "physical screen pixels";
    internal static string PlatformName => OperatingSystem.IsMacOS() ? "macOS" : "Windows";
    internal static string DataDirectory
    {
        get
        {
            var path = Environment.GetEnvironmentVariable("GLINT_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)) return path;
            var parent = OperatingSystem.IsMacOS()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support")
                : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(parent, "Glint");
        }
    }

    private static string? _workdir;

    public static string WorkingDirectory => _workdir ??= ResolveWorkdir();

    /// <summary>
    /// Sets the agent's starting directory (--workdir, the legacy positional
    /// directory argument, or the GUI). Ignored when the directory doesn't
    /// exist; <see cref="WorkingDirectory"/> then falls back to GLINT_WORKDIR
    /// or the user profile.
    /// </summary>
    public static void Configure(string? workdir)
    {
        if (!string.IsNullOrWhiteSpace(workdir) && Directory.Exists(workdir))
            _workdir = Path.GetFullPath(workdir);
    }

    private static string ResolveWorkdir()
    {
        var env = Environment.GetEnvironmentVariable("GLINT_WORKDIR");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            return Path.GetFullPath(env);
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public static IReadOnlyList<ToolSpec> Create() => Create(timers: null);

    internal static IReadOnlyList<ToolSpec> Create(PromptTimers? timers, Guid? origin = null)
    {
        var ctx = new ToolContext(WorkingDirectory)
        {
            Enumeration = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
                MaxRecursionDepth = 40,
            },
        };

        return
        [
            ListDirectory(ctx),
            ReadFile(ctx),
            WriteFile(ctx),
            EditFile(ctx),
            Glob(ctx),
            Search(ctx),
            RunShell(ctx),
            FetchUrl(),
            WebSearch(),
            OpenPath(ctx),
            Computer(),
            Remember(),
            Forget(),
            CreateSkill(),
            DeleteSkill(),
            Gmail(),
            .. (timers is null ? [] : new[] { SchedulePrompt(timers, origin), ListTimers(timers), CancelTimer(timers) }),
        ];
    }

    /// <summary>Run-scoped settings shared by the tools (working directory + path resolution).</summary>
    internal sealed record ToolContext(string Workdir)
    {
        /// <summary>Options for recursive file enumeration (glob, search).</summary>
        public required EnumerationOptions Enumeration { get; init; }

        /// <summary>Resolves a tool path argument against the working directory.</summary>
        public string Resolve(string? p) =>
            string.IsNullOrWhiteSpace(p)
                ? Workdir
                : Path.IsPathRooted(p)
                    ? Path.GetFullPath(p)
                    : Path.GetFullPath(Path.Combine(Workdir, p));
    }

    // ---- shared helpers ----

    // Directories a coding agent should never scan: VCS internals and build
    // output. Skipping them keeps glob/search fast and results signal-dense.
    private static readonly string[] JunkDirs =
        [".git", ".vs", "bin", "obj", "node_modules"];

    // Prune before descent. An explicitly chosen root may itself live under e.g. bin.
    private static IEnumerable<string> EnumerateFiles(string root, ToolContext ctx, CancellationToken ct) =>
        new FileSystemEnumerable<string>(root, static (ref FileSystemEntry entry) => entry.ToFullPath(), ctx.Enumeration)
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
            {
                ct.ThrowIfCancellationRequested();
                return !JunkDirs.Contains(entry.FileName.ToString(), StringComparer.OrdinalIgnoreCase);
            },
        };

    private static bool IsBinary(string path)
    {
        try
        {
            var buf = new byte[1024];
            using var fs = File.OpenRead(path);
            int n = fs.Read(buf, 0, buf.Length);
            for (int i = 0; i < n; i++)
                if (buf[i] == 0) return true;
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0, idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    private static Regex GlobToRegex(string glob)
    {
        glob = glob.Replace('\\', '/');
        var sb = new StringBuilder("^");
        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i += 1;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, SearchMatchTimeout);
    }

    private static string? StrArg(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object &&
        a.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int IntArg(JsonElement a, string name, int fallback) =>
        a.ValueKind == JsonValueKind.Object &&
        a.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.Number &&
        v.TryGetInt32(out var n)
            ? n
            : fallback;

    private static bool BoolArg(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object &&
        a.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.True;

    /// <summary>String argument for status lines; never throws.</summary>
    private static string Arg(JsonElement a, string name, string fallback = "…")
    {
        var s = StrArg(a, name);
        return string.IsNullOrEmpty(s) ? fallback : s!;
    }

    /// <summary>String overload for Describe lambdas (raw arguments JSON); never throws.</summary>
    private static string Arg(string json, string name, string fallback = "…")
    {
        if (string.IsNullOrWhiteSpace(json)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Arg(doc.RootElement, name, fallback);
        }
        catch
        {
            return fallback;
        }
    }
}

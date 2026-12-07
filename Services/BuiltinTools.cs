using System.ComponentModel;
using System.Diagnostics;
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

    internal ToolSpecDto ToDto() => new()
    {
        Function = new ToolFunctionDto { Name = Name, Description = Description, Parameters = Parameters },
    };
}

/// <summary>
/// The typical local coding / computer-use tool set:
/// list_directory, read_file, write_file, edit_file, glob, search,
/// run_shell, fetch_url, web_search, open_path, computer.
/// </summary>
public static class BuiltinTools
{
    private const int MaxFileBytes = 16 * 1024 * 1024;
    private const int MaxReadChars = 64_000;
    private const int MaxSearchFileBytes = 2 * 1024 * 1024;
    private const int MaxSearchMatches = 200;
    private const int MaxGlobMatches = 500;
    private const int MaxListEntries = 400;
    private const int MaxShellOutput = 24_000;
    private const int MaxFetchBytes = 128 * 1024;
    private const int MaxFetchChars = 32_000;
    private const int MaxSearXngResults = 5;
    private static readonly TimeSpan SearXngTimeout = TimeSpan.FromSeconds(10);
    private const string DefaultSearXngUrl = "http://127.0.0.1:8888";

    private const string BrowserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private static string? _workdir;

    public static string WorkingDirectory => _workdir ??= ResolveWorkdir();

    /// <summary>Optional CLI argument: a starting directory for the agent.</summary>
    public static void Configure(string[] args)
    {
        if (args.Length > 0 && Directory.Exists(args[0]))
            _workdir = Path.GetFullPath(args[0]);
    }

    private static string ResolveWorkdir()
    {
        var env = Environment.GetEnvironmentVariable("GLINT_WORKDIR");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            return Path.GetFullPath(env);
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public static IReadOnlyList<ToolSpec> Create()
    {
        var workdir = WorkingDirectory;

        string Resolve(string? p) =>
            string.IsNullOrWhiteSpace(p)
                ? workdir
                : Path.IsPathRooted(p)
                    ? Path.GetFullPath(p)
                    : Path.GetFullPath(Path.Combine(workdir, p));

        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MaxRecursionDepth = 40,
        };

        static bool IsJunk(string path) =>
            path.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

        static bool IsBinary(string path)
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

        var listDirectory = new ToolSpec
        {
            Name = "list_directory",
            Description = "List the entries of a directory (names, types, sizes).",
            Parameters = JsonNode.Parse("""
                {"type":"object","properties":{
                  "path":{"type":"string","description":"Directory to list (default: working directory)"}
                }}
                """)!,
            Describe = _ => "Listing directory…",
            Run = async (a, ct) =>
            {
                var dir = Resolve(Arg(a, "path"));
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(dir))
                    return new ToolResult($"Error: directory not found: {dir}", true);

                var entries = new List<(string Name, bool IsDir, long Size)>();
                try
                {
                    foreach (var d in Directory.EnumerateDirectories(dir))
                        entries.Add((Path.GetFileName(d), true, 0));
                    foreach (var f in Directory.EnumerateFiles(dir))
                    {
                        long size = 0;
                        try { size = new FileInfo(f).Length; } catch { /* ignore */ }
                        entries.Add((Path.GetFileName(f), false, size));
                    }
                }
                catch (Exception ex)
                {
                    return new ToolResult($"Error listing {dir}: {ex.Message}", true);
                }

                var sb = new StringBuilder();
                sb.AppendLine($"Directory: {dir}");
                int shown = 0;
                foreach (var e in entries.OrderBy(x => !x.IsDir).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (shown >= MaxListEntries)
                    {
                        sb.AppendLine($"… {entries.Count - shown} more entries (truncated)");
                        break;
                    }
                    sb.AppendLine(e.IsDir
                        ? $"d  {e.Name}/"
                        : $"f  {e.Name}  ({e.Size:N0} bytes)");
                    shown++;
                }
                if (entries.Count == 0) sb.AppendLine("(empty)");
                return new ToolResult(sb.ToString());
            },
        };

        var readFile = new ToolSpec
        {
            Name = "read_file",
            Description = "Read a text file. Optional line range via offset (1-based) and limit.",
            Parameters = JsonNode.Parse("""
                {"type":"object","required":["path"],"properties":{
                  "path":{"type":"string","description":"File path"},
                  "offset":{"type":"integer","description":"First line to read (1-based)"},
                  "limit":{"type":"integer","description":"Maximum number of lines"}
                }}
                """)!,
            Describe = a => $"Reading {Arg(a, "path", "file")}",
            Run = async (a, ct) =>
            {
                var path = Resolve(Arg(a, "path"));
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(path))
                    return new ToolResult($"Error: file not found: {path}", true);

                var fi = new FileInfo(path);
                if (fi.Length > MaxFileBytes)
                    return new ToolResult($"Error: file too large ({fi.Length:N0} bytes, max {MaxFileBytes:N0}).", true);
                if (IsBinary(path))
                    return new ToolResult($"Error: {path} is a binary file.", true);

                string[] lines;
                try { lines = File.ReadAllLines(path); }
                catch (Exception ex) { return new ToolResult($"Error reading {path}: {ex.Message}", true); }

                int start = Math.Max(0, IntArg(a, "offset", 1) - 1);
                int limit = IntArg(a, "limit", int.MaxValue);
                if (start >= lines.Length)
                    return new ToolResult($"Error: offset beyond end of file ({lines.Length} lines).", true);

                int end = Math.Min(lines.Length, start + Math.Max(1, limit));
                var slice = lines.Skip(start).Take(end - start);
                var text = string.Join('\n', slice);

                if (text.Length > MaxReadChars)
                    text = text[..Strings.SafeEnd(text, MaxReadChars)] + "\n…[truncated]";

                if (end < lines.Length)
                    text += $"\n…[{lines.Length - end} more lines]";

                return new ToolResult($"File: {path} ({lines.Length} lines)\n\n{text}");
            },
        };

        var writeFile = new ToolSpec
        {
            Name = "write_file",
            Description = "Write (create or overwrite) a text file. Parent directories are created.",
            Parameters = JsonNode.Parse("""
                {"type":"object","required":["path","content"],"properties":{
                  "path":{"type":"string","description":"File path"},
                  "content":{"type":"string","description":"Full file content"}
                }}
                """)!,
            Describe = a => $"Writing {Arg(a, "path", "file")}",
            Run = async (a, ct) =>
            {
                var path = Resolve(Arg(a, "path"));
                var content = StrArg(a, "content");
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(path))
                    return new ToolResult("Error: missing 'path'.", true);
                if (content == null)
                    return new ToolResult("Error: missing 'content'.", true);

                try
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    bool existed = File.Exists(path);
                    await File.WriteAllTextAsync(path, content, new UTF8Encoding(false), ct);
                    return new ToolResult($"{(existed ? "Overwrote" : "Wrote")} {content.Length:N0} chars → {path}");
                }
                catch (Exception ex)
                {
                    return new ToolResult($"Error writing {path}: {ex.Message}", true);
                }
            },
        };

        var editFile = new ToolSpec
        {
            Name = "edit_file",
            Description = "Replace an exact string in a file. old_string must match the file content exactly (including whitespace).",
            Parameters = JsonNode.Parse("""
                {"type":"object","required":["path","old_string","new_string"],"properties":{
                  "path":{"type":"string","description":"File path"},
                  "old_string":{"type":"string","description":"Exact text to replace"},
                  "new_string":{"type":"string","description":"Replacement text"},
                  "replace_all":{"type":"boolean","description":"Replace every occurrence (default: first only)"}
                }}
                """)!,
            Describe = a => $"Editing {Arg(a, "path", "file")}",
            Run = async (a, ct) =>
            {
                var path = Resolve(Arg(a, "path"));
                var oldStr = StrArg(a, "old_string");
                var newStr = StrArg(a, "new_string") ?? "";
                bool replaceAll = BoolArg(a, "replace_all");
                ct.ThrowIfCancellationRequested();

                if (!File.Exists(path))
                    return new ToolResult($"Error: file not found: {path}", true);
                if (string.IsNullOrEmpty(oldStr))
                    return new ToolResult("Error: 'old_string' is required and must be non-empty.", true);

                string text;
                try { text = File.ReadAllText(path); }
                catch (Exception ex) { return new ToolResult($"Error reading {path}: {ex.Message}", true); }

                int count = CountOccurrences(text, oldStr!);
                if (count == 0)
                    return new ToolResult(
                        $"Error: old_string not found in {path}. Read the file first and copy the exact text, including whitespace and indentation.", true);

                string updated;
                if (replaceAll)
                {
                    updated = text.Replace(oldStr!, newStr);
                }
                else
                {
                    int idx = text.IndexOf(oldStr!, StringComparison.Ordinal);
                    updated = text.Remove(idx, oldStr!.Length).Insert(idx, newStr);
                }

                try
                {
                    await File.WriteAllTextAsync(path, updated, new UTF8Encoding(false), ct);
                    return new ToolResult($"Edited {path}: {count} replacement(s){(replaceAll ? "" : " (first only)")}.");
                }
                catch (Exception ex)
                {
                    return new ToolResult($"Error writing {path}: {ex.Message}", true);
                }
            },
        };

        var glob = new ToolSpec
        {
            Name = "glob",
            Description = "Find files matching a glob pattern (supports * ? and **).",
            Parameters = JsonNode.Parse("""
                {"type":"object","required":["pattern"],"properties":{
                  "pattern":{"type":"string","description":"Glob pattern, e.g. src/**/*.cs"},
                  "path":{"type":"string","description":"Directory to search in (default: working directory)"}
                }}
                """)!,
            Describe = _ => "Searching files…",
            Run = async (a, ct) =>
            {
                var pattern = StrArg(a, "pattern");
                if (string.IsNullOrEmpty(pattern))
                    return new ToolResult("Error: missing 'pattern'.", true);

                var baseDir = Resolve(Arg(a, "path"));
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(baseDir))
                    return new ToolResult($"Error: directory not found: {baseDir}", true);

                Regex rx;
                try { rx = GlobToRegex(pattern!); }
                catch (Exception ex) { return new ToolResult($"Error: invalid pattern: {ex.Message}", true); }

                var sb = new StringBuilder();
                int count = 0;
                try
                {
                    foreach (var f in Directory.EnumerateFiles(baseDir, "*", opts))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (IsJunk(f)) continue;
                        var rel = Path.GetRelativePath(baseDir, f).Replace('\\', '/');
                        if (rx.IsMatch(rel))
                        {
                            sb.AppendLine(rel);
                            if (++count >= MaxGlobMatches)
                            {
                                sb.AppendLine($"… (truncated at {MaxGlobMatches})");
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    return new ToolResult($"Error searching {baseDir}: {ex.Message}", true);
                }

                return count == 0
                    ? new ToolResult($"No files matching '{pattern}' under {baseDir}.")
                    : new ToolResult($"{count} match(es) under {baseDir}:\n{sb}".TrimEnd());
            },
        };

        var search = new ToolSpec
        {
            Name = "search",
            Description = "Search file contents with a regular expression (ripgrep-style).",
            Parameters = JsonNode.Parse("""
                {"type":"object","required":["pattern"],"properties":{
                  "pattern":{"type":"string","description":"Regular expression"},
                  "path":{"type":"string","description":"Directory to search in (default: working directory)"},
                  "include":{"type":"string","description":"Filename filter glob, e.g. *.cs"},
                  "case_sensitive":{"type":"boolean","description":"Case-sensitive matching (default: false)"}
                }}
                """)!,
            Describe = a => $"Searching “{Strings.Trunc(Arg(a, "pattern", "…"), 40)}”…",
            Run = async (a, ct) =>
            {
                var pattern = StrArg(a, "pattern");
                if (string.IsNullOrEmpty(pattern))
                    return new ToolResult("Error: missing 'pattern'.", true);

                var baseDir = Resolve(Arg(a, "path"));
                bool caseSensitive = BoolArg(a, "case_sensitive");
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(baseDir))
                    return new ToolResult($"Error: directory not found: {baseDir}", true);

                Regex rx;
                try
                {
                    rx = new Regex(pattern!, caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
                }
                catch (ArgumentException ex)
                {
                    return new ToolResult($"Error: invalid regex: {ex.Message}", true);
                }

                Regex? includeRx = null;
                var include = StrArg(a, "include");
                if (!string.IsNullOrEmpty(include))
                {
                    try { includeRx = GlobToRegex(include!); }
                    catch { includeRx = null; }
                }

                var sb = new StringBuilder();
                int matches = 0;
                try
                {
                    foreach (var f in Directory.EnumerateFiles(baseDir, "*", opts))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (IsJunk(f)) continue;
                        if (includeRx != null && !includeRx.IsMatch(Path.GetFileName(f))) continue;
                        try
                        {
                            var fi = new FileInfo(f);
                            if (fi.Length > MaxSearchFileBytes) continue;
                            if (IsBinary(f)) continue;

                            int lineNo = 0;
                            foreach (var line in File.ReadLines(f))
                            {
                                lineNo++;
                                if (rx.IsMatch(line))
                                {
                                    var rel = Path.GetRelativePath(baseDir, f).Replace('\\', '/');
                                    sb.AppendLine($"{rel}:{lineNo}: {Strings.Trunc(line.Trim(), 240)}");
                                    if (++matches >= MaxSearchMatches) break;
                                }
                            }
                        }
                        catch
                        {
                            // skip unreadable files
                        }
                        if (matches >= MaxSearchMatches) break;
                    }
                }
                catch (Exception ex)
                {
                    return new ToolResult($"Error searching {baseDir}: {ex.Message}", true);
                }

                return matches == 0
                    ? new ToolResult($"No matches for /{pattern}/ under {baseDir}.")
                    : new ToolResult($"{matches} match(es){(matches >= MaxSearchMatches ? " (truncated)" : "")}:\n{sb}".TrimEnd());
            },
        };

        var runShell = new ToolSpec
        {
            Name = "run_shell",
            Description = "Run a PowerShell command and return exit code, stdout and stderr.",
            Parameters = JsonNode.Parse("""
                {"type":"object","required":["command"],"properties":{
                  "command":{"type":"string","description":"PowerShell command line"},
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

                var cwd = Resolve(Arg(a, "cwd"));
                if (!Directory.Exists(cwd))
                    return new ToolResult($"Error: cwd not found: {cwd}", true);

                int timeout = Math.Clamp(IntArg(a, "timeout_seconds", 120), 5, 600);

                var psi = new ProcessStartInfo
                {
                    FileName = "pwsh",
                    WorkingDirectory = cwd,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-NonInteractive");
                psi.ArgumentList.Add("-Command");
                psi.ArgumentList.Add(command!);

                Process process;
                try
                {
                    process = Process.Start(psi)!;
                }
                catch (Win32Exception)
                {
                    // pwsh not on PATH — fall back to Windows PowerShell.
                    psi.FileName = "powershell.exe";
                    try { process = Process.Start(psi)!; }
                    catch (Exception ex) { return new ToolResult($"Error: could not start shell: {ex.Message}", true); }
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));

                var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

                bool timedOut = false;
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    timedOut = true;
                    try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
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
                return new ToolResult(sb.ToString().TrimEnd(), timedOut);
            },
        };

        var fetchUrl = new ToolSpec
        {
            Name = "fetch_url",
            Description = "Fetch a URL (HTTP GET/POST/…) and return status, headers and body.",
            Parameters = JsonNode.Parse("""
                {"type":"object","required":["url"],"properties":{
                  "url":{"type":"string","description":"http(s) URL"},
                  "method":{"type":"string","description":"HTTP method (default GET)"},
                  "body":{"type":"string","description":"Request body for non-GET methods"}
                }}
                """)!,
            Describe = a => $"Fetching {Arg(a, "url", "url")}",
            Run = async (a, ct) =>
            {
                var url = StrArg(a, "url");
                if (string.IsNullOrEmpty(url) ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    return new ToolResult("Error: 'url' must be an absolute http(s) URL.", true);

                var method = (StrArg(a, "method") ?? "GET").ToUpperInvariant();
                var body = StrArg(a, "body");

                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                using var request = new HttpRequestMessage(new HttpMethod(method), uri);
                if (method != "GET" && method != "HEAD" && body != null)
                    request.Content = new StringContent(body, Encoding.UTF8, "text/plain");

                HttpResponseMessage response;
                try
                {
                    response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    return new ToolResult($"Error fetching {url}: {ex.Message}", true);
                }

                using (response)
                {
                    var contentType = response.Content.Headers.ContentType?.ToString() ?? "(none)";
                    bool textish = contentType.Length == 0 ||
                        contentType.Contains("text/", StringComparison.OrdinalIgnoreCase) ||
                        contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                        contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
                        contentType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
                        contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase) ||
                        contentType.Contains("csv", StringComparison.OrdinalIgnoreCase) ||
                        contentType.Contains("yaml", StringComparison.OrdinalIgnoreCase);

                    string bodyText;
                    if (textish)
                    {
                        var buf = new byte[MaxFetchBytes];
                        int total = 0;
                        try
                        {
                            await using var s = await response.Content.ReadAsStreamAsync(ct);
                            while (total < buf.Length)
                            {
                                int n = await s.ReadAsync(buf.AsMemory(total, buf.Length - total), ct);
                                if (n == 0) break;
                                total += n;
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            return new ToolResult($"Error reading response body: {ex.Message}", true);
                        }

                        bodyText = Encoding.UTF8.GetString(buf, 0, total);
                        if (total >= buf.Length)
                            bodyText += "\n…[response body truncated at 128 KB]";
                        bodyText = Strings.Trunc(bodyText, MaxFetchChars);
                    }
                    else
                    {
                        bodyText = $"(binary content: {contentType})";
                    }

                    var sb = new StringBuilder();
                    sb.AppendLine($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
                    sb.AppendLine($"URL: {response.RequestMessage?.RequestUri}");
                    sb.AppendLine($"Content-Type: {contentType}");
                    sb.AppendLine();
                    sb.Append(bodyText);
                    return new ToolResult(sb.ToString());
                }
            },
        };

        var webSearch = new ToolSpec
        {
            Name = "web_search",
            Description = "Search the web and return titles, links and snippets. " +
                "Providers (both keyless): duckduckgo (default) or searxng (a self-hosted SearXNG instance). " +
                "Use fetch_url to read any result page.",
            Parameters = JsonNode.Parse("""
                {"type":"object","required":["query"],"properties":{
                  "query":{"type":"string","description":"Search query"},
                  "max_results":{"type":"integer","description":"Maximum results to return (default 8, max 15; searxng returns at most 5)"},
                  "provider":{"type":"string","enum":["duckduckgo","searxng"],"description":"Search provider (default: duckduckgo)"}
                }}
                """)!,
            Describe = a =>
            {
                var provider = Arg(a, "provider", "");
                var q = Strings.Trunc(Arg(a, "query", "…"), 50);
                return provider.Length == 0
                    ? $"Web search: “{q}”"
                    : $"Web search ({provider.ToLowerInvariant()}): “{q}”";
            },
            Run = async (a, ct) =>
            {
                var query = StrArg(a, "query")?.Trim();
                if (string.IsNullOrEmpty(query))
                    return new ToolResult("Error: missing 'query'.", true);

                SearchProvider provider;
                try
                {
                    provider = ResolveSearchProvider(StrArg(a, "provider"));
                }
                catch (ArgumentException ex)
                {
                    return new ToolResult($"Error: {ex.Message}", true);
                }

                int max = Math.Clamp(IntArg(a, "max_results", 8), 1, 15);

                return provider == SearchProvider.SearXNG
                    ? await SearchSearXngAsync(query!, Math.Min(max, MaxSearXngResults), ct)
                    : await SearchDuckDuckGoAsync(query!, max, ct);
            },
        };

        var openPath = new ToolSpec
        {
            Name = "open_path",
            Description = "Open a file, folder or application with its default Windows handler.",
            Parameters = JsonNode.Parse("""
                {"type":"object","required":["path"],"properties":{
                  "path":{"type":"string","description":"File, folder or application path"}
                }}
                """)!,
            Describe = a => $"Opening {Arg(a, "path", "…")}",
            Run = async (a, ct) =>
            {
                var path = Resolve(Arg(a, "path"));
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

        var computer = new ToolSpec
        {
            Name = "computer",
            Description = "Control the Windows desktop: take screenshots (the image is sent back to you), " +
                "move/click the mouse, drag, scroll, type text, press keys and hotkeys, and list or focus windows. " +
                "Coordinates are physical screen pixels across the whole virtual desktop " +
                "(x grows right, y grows down; origins can be negative for monitors left of / above the primary). " +
                "For screenshot actions the result reports the scale factor between the image and the real screen — " +
                "use it to convert what you see into click coordinates.",
            Parameters = JsonNode.Parse("""
                {"type":"object","required":["action"],"properties":{
                  "action":{"type":"string","enum":["screenshot","click","double_click","right_click","middle_click","mouse_move","drag","scroll","type","key","hotkey","list_windows","focus_window"],"description":"What to do"},
                  "x":{"type":"integer","description":"Screen X coordinate in physical pixels"},
                  "y":{"type":"integer","description":"Screen Y coordinate in physical pixels"},
                  "x2":{"type":"integer","description":"Drag destination X (action=drag)"},
                  "y2":{"type":"integer","description":"Drag destination Y (action=drag)"},
                  "direction":{"type":"string","enum":["up","down","left","right"],"description":"Scroll direction (action=scroll)"},
                  "amount":{"type":"integer","description":"Scroll wheel clicks (action=scroll, default 3, max 10)"},
                  "text":{"type":"string","description":"Text to type (action=type)"},
                  "keys":{"type":"string","description":"action=key: a key name (enter, esc, tab, space, up, f5, win, …) or a single character; '+'-joined combinations also work here. action=hotkey: a '+'-joined combination (ctrl+s, alt+tab, win+d, ctrl+shift+esc)"},
                  "window":{"type":"string","description":"Window title substring. action=screenshot: capture just that window at full resolution — use it to verify what you typed or clicked up close. action=focus_window: bring that window to the front."}
                }}
                """)!,
            Describe = ComputerDescribe,
            Run = async (a, ct) =>
            {
                var action = StrArg(a, "action")?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(action))
                    return new ToolResult("Error: missing 'action'.", true);
                ct.ThrowIfCancellationRequested();

                try
                {
                    switch (action)
                    {
                        case "screenshot":
                        {
                            var window = StrArg(a, "window")?.Trim();
                            if (string.IsNullOrEmpty(window))
                            {
                                var shot = ComputerUse.Capture(MaxScreenshotDim);
                                double fx = (double)shot.ScreenWidth / shot.ImageWidth;
                                double fy = (double)shot.ScreenHeight / shot.ImageHeight;
                                var (vx, vy, _, _) = ComputerUse.VirtualScreen();
                                return new ToolResult(
                                    $"Screenshot of the virtual desktop ({shot.ScreenWidth}x{shot.ScreenHeight}, origin ({vx},{vy})). " +
                                    MapText(vx, vy, fx, fy),
                                    false,
                                    new ImageAttachment(shot.Png, "image/png"));
                            }

                            var win = ComputerUse.CaptureWindow(window!, MaxScreenshotDim);
                            double wfx = (double)win.Image.ScreenWidth / win.Image.ImageWidth;
                            double wfy = (double)win.Image.ScreenHeight / win.Image.ImageHeight;
                            return new ToolResult(
                                $"Screenshot of window “{window}” — window at screen origin ({win.OriginX}, {win.OriginY}), " +
                                $"size {win.Image.ScreenWidth}x{win.Image.ScreenHeight}. {MapText(win.OriginX, win.OriginY, wfx, wfy)}",
                                false,
                                new ImageAttachment(win.Image.Png, "image/png"));
                        }

                        case "click":
                        case "double_click":
                        case "right_click":
                        case "middle_click":
                        {
                            if (!TryIntArg(a, "x", out int x) || !TryIntArg(a, "y", out int y))
                                return new ToolResult("Error: 'x' and 'y' are required (screen pixels).", true);
                            var (cx, cy) = ClampToScreen(x, y);
                            var button = action switch
                            {
                                "right_click" => ComputerUse.MouseButton.Right,
                                "middle_click" => ComputerUse.MouseButton.Middle,
                                _ => ComputerUse.MouseButton.Left,
                            };
                            ComputerUse.Click(cx, cy, button, doubleClick: action == "double_click");
                            string what = action == "click" ? "Clicked" :
                                action == "double_click" ? "Double-clicked" :
                                action == "right_click" ? "Right-clicked" : "Middle-clicked";
                            return new ToolResult($"{what} at ({cx}, {cy}).");
                        }

                        case "mouse_move":
                        {
                            if (!TryIntArg(a, "x", out int x) || !TryIntArg(a, "y", out int y))
                                return new ToolResult("Error: 'x' and 'y' are required (screen pixels).", true);
                            var (cx, cy) = ClampToScreen(x, y);
                            ComputerUse.MoveMouse(cx, cy);
                            return new ToolResult($"Moved the mouse to ({cx}, {cy}).");
                        }

                        case "drag":
                        {
                            if (!TryIntArg(a, "x", out int x) || !TryIntArg(a, "y", out int y) ||
                                !TryIntArg(a, "x2", out int x2) || !TryIntArg(a, "y2", out int y2))
                                return new ToolResult("Error: 'x', 'y', 'x2' and 'y2' are required (screen pixels).", true);
                            var (cx, cy) = ClampToScreen(x, y);
                            var (dx, dy) = ClampToScreen(x2, y2);
                            ComputerUse.Drag(cx, cy, dx, dy);
                            return new ToolResult($"Dragged from ({cx}, {cy}) to ({dx}, {dy}) with the left button.");
                        }

                        case "scroll":
                        {
                            var direction = StrArg(a, "direction")?.Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(direction))
                                return new ToolResult("Error: 'direction' is required (up/down/left/right).", true);
                            int amount = IntArg(a, "amount", 3);
                            int? sx = TryIntArg(a, "x", out int mvX) ? mvX : null;
                            int? sy = TryIntArg(a, "y", out int mvY) ? mvY : null;
                            if (sx is int px && sy is int py)
                                (sx, sy) = ClampToScreen(px, py);
                            ComputerUse.Scroll(sx, sy, direction!, amount);
                            return new ToolResult($"Scrolled {direction} by {Math.Clamp(amount, 1, 10)} wheel click(s)" +
                                (sx is null ? " at the current cursor position." : $" at ({sx}, {sy})."));
                        }

                        case "type":
                        {
                            var text = StrArg(a, "text");
                            if (string.IsNullOrEmpty(text))
                                return new ToolResult("Error: 'text' is required.", true);
                            if (text!.Length > MaxTypedChars)
                                text = text[..Strings.SafeEnd(text, MaxTypedChars)];
                            ComputerUse.TypeText(text!);
                            return new ToolResult($"Typed {text!.Length} character(s) into the focused window.");
                        }

                        case "key":
                        {
                            var keys = StrArg(a, "keys");
                            if (string.IsNullOrEmpty(keys))
                                return new ToolResult("Error: 'keys' is required (e.g. enter, esc, tab, f5).", true);
                            ComputerUse.PressKey(keys!);
                            return new ToolResult($"Pressed '{keys}'.");
                        }

                        case "hotkey":
                        {
                            var keys = StrArg(a, "keys");
                            if (string.IsNullOrEmpty(keys))
                                return new ToolResult("Error: 'keys' is required (e.g. ctrl+s, alt+tab).", true);
                            ComputerUse.PressHotkey(keys!);
                            return new ToolResult($"Pressed '{keys.ToLowerInvariant()}'.");
                        }

                        case "list_windows":
                            return new ToolResult(ComputerUse.ListWindows());

                        case "focus_window":
                        {
                            var window = StrArg(a, "window");
                            if (string.IsNullOrWhiteSpace(window))
                                return new ToolResult("Error: 'window' (title substring) is required.", true);
                            return new ToolResult(ComputerUse.FocusWindow(window!.Trim()));
                        }

                        default:
                            return new ToolResult($"Error: unknown action '{action}'.", true);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException)
                {
                    return new ToolResult($"Error: {ex.Message}", true);
                }
            },
        };

        return new List<ToolSpec>
        {
            listDirectory, readFile, writeFile, editFile, glob, search, runShell, fetchUrl, webSearch, openPath, computer,
        };
    }

    // ---- computer-use helpers ----

    // Screenshots are box-downscaled to at most this many pixels on the long
    // edge. 2000 keeps text (and fine glyphs like em-dash vs hyphen) legible
    // enough for the model to verify what it typed on high-DPI / 4K screens,
    // while staying cheap for the vision context. Window captures of normal
    // windows (<=2000px) are never downscaled at all.
    private const int MaxScreenshotDim = 2000;
    private const int MaxTypedChars = 8000;

    /// <summary>Image-point → screen-point mapping sentence for tool results.</summary>
    private static string MapText(int ox, int oy, double fx, double fy) =>
        fx == 1.0 && fy == 1.0
            ? $"The image is full resolution: screen point = ({ox} + ix, {oy} + iy) for image point (ix, iy)."
            : $"The image was downscaled: screen point = ({ox} + ix*{fx:0.##}, {oy} + iy*{fy:0.##}) " +
              $"for image point (ix, iy).";

    private static (int X, int Y) ClampToScreen(int x, int y)
    {
        var (vx, vy, vw, vh) = ComputerUse.VirtualScreen();
        return (Math.Clamp(x, vx, vx + vw - 1), Math.Clamp(y, vy, vy + vh - 1));
    }

    private static bool TryIntArg(JsonElement a, string name, out int value)
    {
        if (a.ValueKind == JsonValueKind.Object &&
            a.TryGetProperty(name, out var v) &&
            v.ValueKind == JsonValueKind.Number &&
            v.TryGetInt32(out value))
            return true;
        value = 0;
        return false;
    }

    /// <summary>Status line for the progress overlay; parses the raw arguments JSON, never throws.</summary>
    private static string ComputerDescribe(string argsJson)
    {
        string action = "", keys = "", window = "", direction = "";
        string x = "?", y = "?";
        if (!string.IsNullOrWhiteSpace(argsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                var r = doc.RootElement;
                action = JsonStr(r, "action");
                keys = JsonStr(r, "keys");
                window = JsonStr(r, "window");
                direction = JsonStr(r, "direction");
                x = JsonNum(r, "x");
                y = JsonNum(r, "y");
            }
            catch
            {
                // fall through to the generic line
            }
        }

        static string JsonStr(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object &&
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? ""
                : "";

        static string JsonNum(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object &&
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
                ? v.ToString()
                : "?";

        return action switch
        {
            "screenshot" => window.Length > 0 ? $"Capturing window “{Strings.Trunc(window, 40)}”…" : "Taking screenshot…",
            "click" => $"Clicking ({x}, {y})…",
            "double_click" => $"Double-clicking ({x}, {y})…",
            "right_click" => $"Right-clicking ({x}, {y})…",
            "middle_click" => $"Middle-clicking ({x}, {y})…",
            "mouse_move" => $"Moving mouse to ({x}, {y})…",
            "drag" => "Dragging…",
            "scroll" => $"Scrolling {direction}…",
            "type" => "Typing…",
            "key" => $"Pressing {keys}…",
            "hotkey" => $"Pressing {keys.ToLowerInvariant()}…",
            "list_windows" => "Listing windows…",
            "focus_window" => $"Focusing “{Strings.Trunc(window, 40)}”…",
            _ => "Using the computer…",
        };
    }

    // ---- helpers ----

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
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    // ---- web search providers ----

    private enum SearchProvider { DuckDuckGo, SearXNG }

    /// <summary>
    /// Provider for one web_search call: the explicit argument wins, then
    /// GLINT_SEARCH_PROVIDER, then DuckDuckGo. Unknown names throw.
    /// </summary>
    private static SearchProvider ResolveSearchProvider(string? requested)
    {
        string source = "the 'provider' argument";
        var candidate = requested;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = Environment.GetEnvironmentVariable("GLINT_SEARCH_PROVIDER");
            source = "GLINT_SEARCH_PROVIDER";
        }
        if (string.IsNullOrWhiteSpace(candidate))
            return SearchProvider.DuckDuckGo;

        return candidate.Trim().ToLowerInvariant() switch
        {
            "duckduckgo" or "ddg" => SearchProvider.DuckDuckGo,
            "searxng" => SearchProvider.SearXNG,
            _ => throw new ArgumentException(
                $"unknown web search provider '{candidate.Trim()}' (from {source}); valid: duckduckgo, searxng"),
        };
    }

    /// <summary>Local SearXNG instance: GLINT_SEARXNG_URL, else http://127.0.0.1:8888.</summary>
    private static string ResolveSearXngUrl()
    {
        var env = Environment.GetEnvironmentVariable("GLINT_SEARXNG_URL");
        return string.IsNullOrWhiteSpace(env) ? DefaultSearXngUrl : env.Trim();
    }

    /// <summary>DuckDuckGo html search (retried once), Instant Answer API as last resort. Keyless.</summary>
    private static async Task<ToolResult> SearchDuckDuckGoAsync(string query, int max, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserAgent);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

        // DDG's html endpoint, retried once: its anomaly pages are usually transient.
        var searchUrl = "https://html.duckduckgo.com/html/?q=" + Uri.EscapeDataString(query);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var html = await http.GetStringAsync(searchUrl, ct);
                var results = ParseDuckDuckGo(html);
                if (results.Count > 0)
                    return FormatSearchResults(query, "duckduckgo", results, max);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // network hiccup — fall through to the retry / next strategy
            }
            if (attempt == 1)
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        // Last resort: DuckDuckGo's Instant Answer API (different product, still keyless).
        try
        {
            var instant = await SearchDuckDuckGoInstantAsync(http, query, ct);
            if (instant.Count > 0)
                return FormatSearchResults(query, "duckduckgo instant answers", instant, max);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // best effort
        }

        return new ToolResult(
            $"Error: web search for “{query}” found nothing — DuckDuckGo is rate-limiting this machine or blocked the request. " +
            "Try again shortly, or use fetch_url on specific sites directly.",
            true);
    }

    /// <summary>
    /// SearXNG — a self-hosted metasearch engine (free, no API key). Queries the
    /// local instance's JSON endpoint: GET {base}/search?q=…&amp;format=json.
    /// Fails with a clear error when the instance is down, slow, or missing the
    /// json output format — it never silently switches providers.
    /// </summary>
    private static async Task<ToolResult> SearchSearXngAsync(string query, int max, CancellationToken ct)
    {
        var baseUrl = ResolveSearXngUrl();
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
            return new ToolResult($"Error: GLINT_SEARXNG_URL is not a valid http(s) URL: “{baseUrl}”.", true);

        var requestUrl = baseUri.AbsoluteUri.TrimEnd('/') +
            "/search?q=" + Uri.EscapeDataString(query) + "&format=json";

        ct.ThrowIfCancellationRequested();

        using var http = new HttpClient { Timeout = SearXngTimeout };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserAgent);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");

        string json;
        try
        {
            using var response = await http.GetAsync(requestUrl, HttpCompletionOption.ResponseContentRead, ct);
            if (!response.IsSuccessStatusCode)
                return new ToolResult(DescribeSearXngStatus(baseUrl, (int)response.StatusCode), true);
            json = await response.Content.ReadAsStringAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // genuine cancellation — the runner owns it
        }
        catch (TaskCanceledException)
        {
            // HttpClient's own timeout fired (the caller's token is untouched).
            return new ToolResult(
                $"Error: SearXNG at {baseUrl} did not answer within {SearXngTimeout.TotalSeconds:0} s — " +
                "is the instance running and reachable?", true);
        }
        catch (HttpRequestException ex)
        {
            return new ToolResult(
                $"Error: SearXNG at {baseUrl} is unavailable ({ex.Message}). " +
                "Check that the instance is running and reachable from this machine.", true);
        }

        List<(string Title, string Url, string Snippet)> results;
        try
        {
            results = ParseSearXng(json);
        }
        catch (JsonException)
        {
            return new ToolResult(
                $"Error: SearXNG at {baseUrl} did not return JSON — enable the json format in its " +
                "settings.yml (search: formats: [html, json]) and restart it.", true);
        }

        return results.Count == 0
            ? new ToolResult(
                $"Error: SearXNG at {baseUrl} returned no results for “{query}” — the query may simply " +
                "not match, or SearXNG's engines are unreachable (test the instance with your VPN on).", true)
            : FormatSearchResults(query, "searxng", results.Take(max).ToList(), max);
    }

    private static string DescribeSearXngStatus(string baseUrl, int status) => status switch
    {
        403 => $"Error: SearXNG at {baseUrl} rejected the JSON search (HTTP 403). Enable the json " +
               "output format in its settings.yml: search → formats: [html, json], then restart it.",
        _ => $"Error: SearXNG at {baseUrl} returned HTTP {status} for this search.",
    };

    /// <summary>Parses SearXNG's /search?format=json payload: results[].title / .url / .content.</summary>
    private static List<(string Title, string Url, string Snippet)> ParseSearXng(string json)
    {
        var results = new List<(string, string, string)>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("results", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            static string Field(JsonElement o, string name) =>
                o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString() ?? ""
                    : "";

            var url = Field(item, "url").Trim();
            if (url.Length == 0) continue;

            var title = StripTags(Field(item, "title"));
            if (title.Length == 0) title = url;

            var snippet = StripTags(Field(item, "content"));
            if (snippet.Length == 0) snippet = StripTags(Field(item, "snippet"));

            results.Add((title, url, snippet));
        }
        return results;
    }

    // ---- web search parsing ----

    /// <summary>Strip tags, decode entities, collapse whitespace.</summary>
    private static string StripTags(string html)
    {
        var text = Regex.Replace(html, "<[^>]+>", " ");
        text = System.Net.WebUtility.HtmlDecode(text);
        return Regex.Replace(text, "\\s+", " ").Trim();
    }

    /// <summary>DDG result links are redirects like //duckduckgo.com/l/?uddg=&lt;encoded&gt;&amp;rut=…; unwrap them.</summary>
    private static string DecodeDdgRedirect(string href)
    {
        if (href.StartsWith("//", StringComparison.Ordinal))
            href = "https:" + href;

        var m = Regex.Match(href, "[?&]uddg=([^&]+)", RegexOptions.IgnoreCase);
        if (m.Success)
            return Uri.UnescapeDataString(m.Groups[1].Value);

        return href.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? href : "";
    }

    private static List<(string Title, string Url, string Snippet)> ParseDuckDuckGo(string html)
    {
        var results = new List<(string, string, string)>();
        var anchorRx = new Regex("<a\\b[^>]*>.*?</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var openTagRx = new Regex("<a\\b[^>]*>", RegexOptions.IgnoreCase);
        var hrefRx = new Regex("\\bhref=\"([^\"]*)\"", RegexOptions.IgnoreCase);
        var snippetRx = new Regex("<a\\b[^>]*class=\"result__snippet\"[^>]*>.*?</a>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

        foreach (Match m in anchorRx.Matches(html))
        {
            var openTag = openTagRx.Match(m.Value);
            if (!openTag.Success ||
                !openTag.Value.Contains("result__a", StringComparison.OrdinalIgnoreCase))
                continue;

            var hm = hrefRx.Match(openTag.Value);
            if (!hm.Success) continue;
            var url = DecodeDdgRedirect(System.Net.WebUtility.HtmlDecode(hm.Groups[1].Value));
            if (string.IsNullOrEmpty(url)) continue;

            var title = StripTags(m.Value);
            if (string.IsNullOrEmpty(title)) continue;

            string snippet = "";
            var sm = snippetRx.Match(html, m.Index + m.Length);
            if (sm.Success && sm.Index - (m.Index + m.Length) < 4000)
                snippet = StripTags(sm.Value);

            results.Add((title, url, snippet));
        }
        return results;
    }

    /// <summary>DuckDuckGo's Instant Answer API — keyless JSON, used when html search is rate-limited.</summary>
    private static async Task<List<(string Title, string Url, string Snippet)>> SearchDuckDuckGoInstantAsync(
        HttpClient http, string query, CancellationToken ct)
    {
        var results = new List<(string, string, string)>();
        var json = await http.GetStringAsync(
            "https://api.duckduckgo.com/?q=" + Uri.EscapeDataString(query) + "&format=json&no_html=1", ct);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string Str(string name) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? ""
                : "";

        var body = Str("AbstractText");
        if (string.IsNullOrWhiteSpace(body)) body = Str("Definition");
        if (string.IsNullOrWhiteSpace(body)) body = Str("Answer");

        if (!string.IsNullOrWhiteSpace(body))
        {
            var title = Str("Heading");
            if (string.IsNullOrWhiteSpace(title)) title = query;
            results.Add((title, Str("AbstractURL"), body));
        }

        if (root.TryGetProperty("RelatedTopics", out var rel) && rel.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in rel.EnumerateArray())
            {
                if (results.Count >= 6) break;
                if (t.TryGetProperty("Topics", out var nested) && nested.ValueKind == JsonValueKind.Array)
                {
                    foreach (var n in nested.EnumerateArray())
                    {
                        if (results.Count >= 6) break;
                        AddInstantTopic(results, n);
                    }
                }
                else
                {
                    AddInstantTopic(results, t);
                }
            }
        }

        return results;
    }

    private static void AddInstantTopic(List<(string Title, string Url, string Snippet)> results, JsonElement t)
    {
        if (!t.TryGetProperty("Text", out var txt) || txt.ValueKind != JsonValueKind.String) return;
        if (!t.TryGetProperty("FirstURL", out var fu) || fu.ValueKind != JsonValueKind.String) return;
        var url = fu.GetString();
        if (string.IsNullOrWhiteSpace(url)) return;
        results.Add((Strings.Trunc(txt.GetString() ?? "", 90), url!, ""));
    }

    private static ToolResult FormatSearchResults(string query, string provider,
        List<(string Title, string Url, string Snippet)> results, int max)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Web search “{query}” via {provider} — {results.Count} result(s):");
        sb.AppendLine();
        int i = 1;
        foreach (var r in results.Take(max))
        {
            sb.AppendLine($"{i}. {r.Title}");
            sb.AppendLine($"   {r.Url}");
            if (!string.IsNullOrWhiteSpace(r.Snippet))
                sb.AppendLine($"   {Strings.Trunc(r.Snippet, 300)}");
            sb.AppendLine();
            i++;
        }
        return new ToolResult(sb.ToString().TrimEnd());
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

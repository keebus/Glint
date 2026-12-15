using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Glint.Services;

public static partial class BuiltinTools
{
    // ---- list_directory ----

    private const int MaxListEntries = 400;

    private static ToolSpec ListDirectory(ToolContext ctx) => new()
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
            var dir = ctx.Resolve(StrArg(a, "path"));
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(dir))
                return new ToolResult($"Error: directory not found: {dir}", true);

            var entries = new List<(string Name, bool IsDir, long Size)>();
            try
            {
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry is FileInfo file) entries.Add((file.Name, false, file.Length));
                    else entries.Add((entry.Name, true, 0));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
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

    // ---- read_file ----

    private const int MaxFileBytes = 16 * 1024 * 1024;
    // Leave room for the file name and paging notes in the agent's 48k result.
    private const int MaxReadChars = 46_000;

    private static ToolSpec ReadFile(ToolContext ctx) => new()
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
            var target = StrArg(a, "path");
            if (string.IsNullOrWhiteSpace(target))
                return new ToolResult("Error: missing 'path'.", true);
            var path = ctx.Resolve(target);
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path))
                return new ToolResult($"Error: file not found: {path}", true);

            var fi = new FileInfo(path);
            if (fi.Length > MaxFileBytes)
                return new ToolResult($"Error: file too large ({fi.Length:N0} bytes, max {MaxFileBytes:N0}).", true);
            if (IsBinary(path))
                return new ToolResult($"Error: {path} is a binary file.", true);

            int start = Math.Max(1, IntArg(a, "offset", 1));
            int limit = Math.Max(1, IntArg(a, "limit", int.MaxValue));
            int lines = 0, shown = 0;
            var text = new StringBuilder();
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    ct.ThrowIfCancellationRequested();
                    lines++;
                    if (lines < start || shown == limit || text.Length > MaxReadChars) continue;
                    if (shown++ > 0) text.Append('\n');
                    text.Append(line, 0, Math.Min(line.Length, MaxReadChars + 1 - text.Length));
                }
            }
            catch (IOException ex) { return new ToolResult($"Error reading {path}: {ex.Message}", true); }
            if (start > lines && (lines > 0 || start > 1))
                return new ToolResult($"Error: offset beyond end of file ({lines} lines).", true);
            if (text.Length > MaxReadChars)
            {
                text.Length = char.IsLowSurrogate(text[MaxReadChars]) ? MaxReadChars - 1 : MaxReadChars;
                text.Append("\n…[truncated]");
            }
            int remaining = lines - (start - 1) - shown;
            if (remaining > 0) text.Append($"\n…[{remaining} more lines]");
            return new ToolResult($"File: {path} ({lines} lines)\n\n{text}");
        },
    };

    // ---- write_file ----

    private static ToolSpec WriteFile(ToolContext ctx) => new()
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
            var target = StrArg(a, "path");
            var content = StrArg(a, "content");
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(target))
                return new ToolResult("Error: missing 'path'.", true);
            var path = ctx.Resolve(target);
            if (content == null)
                return new ToolResult("Error: missing 'content'.", true);

            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                bool existed = File.Exists(path);
                await SaveTextAsync(path, content, new UTF8Encoding(false), ct);
                return new ToolResult($"{(existed ? "Overwrote" : "Wrote")} {content.Length:N0} chars → {path}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new ToolResult($"Error writing {path}: {ex.Message}", true);
            }
        },
    };

    // ---- edit_file ----

    private static ToolSpec EditFile(ToolContext ctx) => new()
    {
        Name = "edit_file",
            Description = "Replace an exact string in a UTF-8 text file up to 16 MB. Match whitespace exactly. LF line breaks also match CRLF in Windows files.",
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
            var target = StrArg(a, "path");
            if (string.IsNullOrWhiteSpace(target))
                return new ToolResult("Error: missing 'path'.", true);
            var path = ctx.Resolve(target);
            var oldStr = StrArg(a, "old_string");
            var newStr = StrArg(a, "new_string");
            if (newStr is null)
                return new ToolResult("Error: 'new_string' is required. Use an empty string to delete text.", true);
            bool replaceAll = BoolArg(a, "replace_all");
            ct.ThrowIfCancellationRequested();

            if (!File.Exists(path))
                return new ToolResult($"Error: file not found: {path}", true);
            if (string.IsNullOrEmpty(oldStr))
                return new ToolResult("Error: 'old_string' is required and must be non-empty.", true);

            if (new FileInfo(path).Length > MaxFileBytes || IsBinary(path))
                return new ToolResult("Error: editing requires a UTF-8 text file of at most 16 MB.", true);
            var bytes = await File.ReadAllBytesAsync(path, ct);
            var encoding = new UTF8Encoding(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble), true);
            string text;
            try { text = encoding.GetString(bytes.AsSpan(encoding.Preamble.Length)); }
            catch (DecoderFallbackException) { return new ToolResult("Error: file is not valid UTF-8.", true); }

            // read_file presents line breaks as LF. Match them in Windows files too.
            if ((oldStr.Contains('\n') || newStr.Contains('\n')) &&
                text.Contains("\r\n") && !text.Replace("\r\n", "").Contains('\n'))
            {
                oldStr = oldStr.Replace("\r\n", "\n").Replace("\n", "\r\n");
                newStr = newStr.Replace("\r\n", "\n").Replace("\n", "\r\n");
            }

            int count = replaceAll ? CountOccurrences(text, oldStr) : text.Contains(oldStr) ? 1 : 0;
            if (count == 0)
                return new ToolResult(
                    $"Error: old_string not found in {path}. Read the file first and copy the exact text, including whitespace and indentation.", true);

            if (text.Length + (long)count * (newStr.Length - oldStr.Length) > MaxFileBytes)
                return new ToolResult("Error: replacement would exceed the file size limit.", true);
            string updated;
            if (replaceAll)
            {
                updated = text.Replace(oldStr, newStr);
            }
            else
            {
                int idx = text.IndexOf(oldStr, StringComparison.Ordinal);
                updated = text.Remove(idx, oldStr.Length).Insert(idx, newStr);
            }

            try
            {
                if (encoding.GetByteCount(updated) + encoding.Preamble.Length > MaxFileBytes)
                    return new ToolResult("Error: replacement would exceed the file size limit.", true);
                await SaveTextAsync(path, updated, encoding, ct);
                return new ToolResult($"Edited {path}: {count} replacement(s){(replaceAll ? "" : " (first only)")}.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new ToolResult($"Error writing {path}: {ex.Message}", true);
            }
        },
    };

    // Finish writing beside the destination before replacing it. Cancellation or
    // disk errors during the write must leave the previous contents intact.
    private static async Task SaveTextAsync(string path, string content, Encoding encoding, CancellationToken ct)
    {
        if (File.Exists(path))
            path = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        var temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(temp, options);
        try
        {
            await using (stream)
            await using (var writer = new StreamWriter(stream, encoding))
                await writer.WriteAsync(content.AsMemory(), ct);
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path)) File.Move(temp, path);
            else
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
                File.Replace(temp, path, null);
            }
        }
        finally { File.Delete(temp); }
    }

    // ---- glob ----

    private const int MaxGlobMatches = 500;

    private static ToolSpec Glob(ToolContext ctx) => new()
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

            var baseDir = ctx.Resolve(StrArg(a, "path"));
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
                foreach (var f in EnumerateFiles(baseDir, ctx, ct))
                {
                    ct.ThrowIfCancellationRequested();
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
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new ToolResult($"Error searching {baseDir}: {ex.Message}", true);
            }

            return count == 0
                ? new ToolResult($"No files matching '{pattern}' under {baseDir}.")
                : new ToolResult($"{count} match(es) under {baseDir}:\n{sb}".TrimEnd());
        },
    };

    // ---- search ----

    private const int MaxSearchFileBytes = 2 * 1024 * 1024;
    private const int MaxSearchMatches = 200;

    // A model-supplied regex can backtrack catastrophically on some lines, so
    // every match gets a timeout and the whole search gets a wall-clock budget;
    // either limit ends the search with an honest note instead of hanging the run.
    private static readonly TimeSpan SearchMatchTimeout = TimeSpan.FromSeconds(1);
    private const int SearchBudgetMs = 30_000;

    private static ToolSpec Search(ToolContext ctx) => new()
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

            var baseDir = ctx.Resolve(StrArg(a, "path"));
            bool caseSensitive = BoolArg(a, "case_sensitive");
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(baseDir))
                return new ToolResult($"Error: directory not found: {baseDir}", true);

            Regex rx;
            try
            {
                rx = new Regex(pattern!, caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase,
                    SearchMatchTimeout);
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
            int timedOutFiles = 0;
            bool budgetExceeded = false;
            var sw = Stopwatch.StartNew();
            try
            {
                foreach (var f in EnumerateFiles(baseDir, ctx, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (sw.ElapsedMilliseconds > SearchBudgetMs)
                    {
                        budgetExceeded = true;
                        break;
                    }
                    if (includeRx != null && !includeRx.IsMatch(Path.GetFileName(f))) continue;
                    try
                    {
                        var fi = new FileInfo(f);
                        if (fi.Length > MaxSearchFileBytes) continue;
                        if (IsBinary(f)) continue;

                        int lineNo = 0;
                        foreach (var line in File.ReadLines(f))
                        {
                            ct.ThrowIfCancellationRequested();
                            // Budget also applies within a single file — a large
                            // file of pathological lines must not outrun it.
                            if (sw.ElapsedMilliseconds > SearchBudgetMs)
                            {
                                budgetExceeded = true;
                                break;
                            }
                            lineNo++;
                            if (rx.IsMatch(line))
                            {
                                var rel = Path.GetRelativePath(baseDir, f).Replace('\\', '/');
                                sb.AppendLine($"{rel}:{lineNo}: {Strings.Trunc(line.Trim(), 240)}");
                                if (++matches >= MaxSearchMatches) break;
                            }
                        }
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        // pathological pattern on this file — skip it, report below
                        timedOutFiles++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // skip unreadable files
                    }
                    if (matches >= MaxSearchMatches) break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new ToolResult($"Error searching {baseDir}: {ex.Message}", true);
            }

            var notes = new List<string>();
            if (matches >= MaxSearchMatches) notes.Add("truncated");
            if (timedOutFiles > 0) notes.Add($"{timedOutFiles} file(s) skipped: the pattern timed out on them");
            if (budgetExceeded) notes.Add($"stopped after the {SearchBudgetMs / 1000}s search budget");

            return matches == 0
                ? new ToolResult($"No matches for /{pattern}/ under {baseDir}." +
                    (notes.Count > 0 ? $" ({string.Join("; ", notes)})" : ""))
                : new ToolResult($"{matches} match(es)" +
                    (notes.Count > 0 ? $" ({string.Join("; ", notes)})" : "") + $":\n{sb}".TrimEnd());
        },
    };
}

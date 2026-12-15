using System.Text;

namespace Glint.Services;

/// <summary>
/// Debug-mode session recorder: captures the full conversation — thinking
/// blocks, tool calls with their arguments, tool results (with duration),
/// notes and errors — so post-hoc review can show where the agent struggled
/// and feed better tools. Strictly opt-in (--debug / GLINT_DEBUG): the
/// zero-trace default of Glint is untouched.
/// </summary>
public sealed class SessionLog
{
    private readonly object _gate = new();
    private readonly List<string> _header = new();
    private readonly StringBuilder _body = new();

    /// <summary>Unique id of this log instance; used in the default file name.</summary>
    public string SessionId { get; }

    /// <summary>Default log file: %TEMP%\Glint\glint-&lt;session&gt;.log.</summary>
    public string DefaultPath =>
        Path.Combine(Path.GetTempPath(), "Glint", $"glint-{SessionId}.log");

    private SessionLog() =>
        SessionId = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" +
                    Random.Shared.Next(0x1000, 0xFFFF).ToString("x4");

    /// <summary>Creates a log seeded with the run configuration and tool set.</summary>
    public static SessionLog Create(string mode, EndpointInfo endpoint, string workdir,
        string effort, IReadOnlyList<ToolSpec> tools)
    {
        var log = new SessionLog();
        log.SetInfo("Mode", mode);
        log.SetInfo("Started", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        log.SetInfo("Endpoint", endpoint.BaseUrl);
        log.SetInfo("Model", endpoint.Model);
        log.SetInfo("Workdir", workdir);
        log.SetInfo("Reasoning effort", effort);
        log.SetInfo("Tools", string.Join(", ", tools.Select(t => t.Name)));
        return log;
    }

    /// <summary>Adds a header line (run configuration); rendered before the body.</summary>
    public void SetInfo(string label, string value)
    {
        lock (_gate) _header.Add($"{label}: {value}");
    }

    // ---- entry points used by the runner / app ----

    public void SystemPrompt(string text) => Add("SYSTEM PROMPT", text);
    public void User(string prompt) => Add("USER", prompt);
    public void Thinking(string stage, string text) => Add($"THINKING · {stage}", text);
    public void Assistant(string stage, string text) => Add($"ASSISTANT · {stage}", text);

    public void ToolCall(string stage, string name, string argsJson) =>
        Add($"TOOL CALL · {name} · {stage}",
            string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);

    public void ToolResult(string name, string text, TimeSpan took, bool isError,
        ImageAttachment? image)
    {
        var meta = $"{took.TotalSeconds:F2}s, {text.Length} chars" + (isError ? ", ERROR" : "");
        if (image is not null)
            meta += $", {image.MimeType} {image.Data.Length} bytes";
        Add($"TOOL RESULT · {name} ({meta})", text);
    }

    public void Compaction(string text) => Add("COMPACTED", text);
    public void Note(string text) => Add("NOTE", text);
    public void Error(string text) => Add("ERROR", text);
    public void Final(string text) => Add("FINAL", text);

    // ---- internals ----

    private void Add(string kind, string text)
    {
        lock (_gate)
        {
            _body.Append('[').Append(DateTime.Now.ToString("HH:mm:ss.fff"))
                .Append("] ").Append(kind).Append('\n')
                .Append(text).Append("\n\n");
        }
    }

    /// <summary>True once at least one entry has been recorded.</summary>
    public bool HasContent
    {
        get { lock (_gate) return _body.Length > 0; }
    }

    /// <summary>Renders the whole log: configuration header + timestamped entries.</summary>
    public string Dump()
    {
        lock (_gate)
        {
            var sb = new StringBuilder();
            sb.AppendLine("============================================================");
            sb.AppendLine(" Glint debug log");
            foreach (var h in _header) sb.AppendLine(" " + h);
            sb.AppendLine("============================================================");
            sb.AppendLine();
            sb.Append(_body);
            return sb.ToString();
        }
    }

    /// <summary>Writes the full log to <paramref name="path"/> (creating directories).</summary>
    public void Write(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, Dump(), new UTF8Encoding(false));
    }
}

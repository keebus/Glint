using System.Text;
using System.Text.RegularExpressions;

namespace Glint.Services;

/// <summary>
/// Long-term memory — Glint's first "skill" pair (remember / forget): a
/// markdown file of one-line notes the user explicitly asked to remember.
/// The tools in <c>BuiltinTools.MemoryTools.cs</c> mutate it; AgentRunner
/// appends its contents (plus the remember/forget convention) to the system
/// prompt of every run, so notes carry across sessions.
///
/// Location: <c>%APPDATA%\Glint\memory.md</c>, overridable with GLINT_MEMORY.
/// Notes are persisted only when explicitly requested.
/// </summary>
public static class MemoryStore
{
    /// <summary>Cap for a single entry — memories are brief notes, not essays.</summary>
    private const int MaxEntryChars = 500;

    private static readonly object _gate = new();

    /// <summary>The memory file: %APPDATA%\Glint\memory.md, or $GLINT_MEMORY.</summary>
    public static string FilePath
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("GLINT_MEMORY");
            if (!string.IsNullOrWhiteSpace(env))
                return Path.GetFullPath(env.Trim());
            return Path.Combine(BuiltinTools.DataDirectory, "memory.md");
        }
    }

    /// <summary>Outcome of <see cref="Add"/>.</summary>
    public enum AddOutcome { Added, Duplicate }

    /// <summary>Result of <see cref="Add"/>: what happened plus the stored entry.</summary>
    public readonly record struct AddResult(AddOutcome Outcome, string Entry);

    /// <summary>All stored entries, in file order.</summary>
    public static IReadOnlyList<string> Entries()
    {
        lock (_gate) return ReadEntries();
    }

    private static IReadOnlyList<string> ReadEntries()
    {
        if (!File.Exists(FilePath)) return [];
        try
        {
            return File.ReadAllLines(FilePath)
                .Select(l => l.Trim())
                .Where(l => l.StartsWith("- ", StringComparison.Ordinal))
                .Select(l => l[2..].Trim())
                .Where(l => l.Length > 0)
                .ToList();
        }
        catch
        {
            return []; // unreadable memory must never break a run
        }
    }

    /// <summary>
    /// Appends one note (normalized to a single line, capped in length) unless
    /// an identical entry is already stored.
    /// </summary>
    public static AddResult Add(string text)
    {
        var entry = Normalize(text);
        if (entry.Length == 0)
            throw new ArgumentException("empty memory entry", nameof(text));

        lock (_gate)
        {
            if (ReadEntries().Any(e => string.Equals(e, entry, StringComparison.OrdinalIgnoreCase)))
                return new AddResult(AddOutcome.Duplicate, entry);

            var path = FilePath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // Keep whatever else the user may have written in the file; only
            // bullet lines are managed here.
            var lines = File.Exists(path)
                ? File.ReadAllLines(path).ToList()
                : ["# Glint memory", ""];
            lines.Add($"- {entry}");
            File.WriteAllLines(path, lines, new UTF8Encoding(false));
            return new AddResult(AddOutcome.Added, entry);
        }
    }

    /// <summary>
    /// Removes every entry containing <paramref name="query"/> (case-insensitive
    /// substring) and rewrites the file. Returns what was removed, in file order.
    /// </summary>
    public static IReadOnlyList<string> Remove(string query)
    {
        query = query.Trim();
        if (query.Length == 0)
            throw new ArgumentException("empty query", nameof(query));

        lock (_gate)
        {
            var path = FilePath;
            if (!File.Exists(path)) return [];

            var removed = new List<string>();
            var kept = new List<string>();
            foreach (var line in File.ReadAllLines(path))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    var entry = trimmed[2..].Trim();
                    if (entry.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        removed.Add(entry);
                        continue; // drop the line
                    }
                }
                kept.Add(line);
            }

            if (removed.Count > 0)
                File.WriteAllLines(path, kept, new UTF8Encoding(false));
            return removed;
        }
    }

    /// <summary>Normalizes an entry to one line and caps its length.</summary>
    private static string Normalize(string text)
    {
        var flat = Regex.Replace(text.Trim(), @"\s+", " ");
        // The model sometimes passes the entry already bulleted — strip it.
        if (flat.StartsWith("- ", StringComparison.Ordinal) ||
            flat.StartsWith("* ", StringComparison.Ordinal))
            flat = flat[2..].TrimStart();
        return Strings.Trunc(flat, MaxEntryChars);
    }

    /// <summary>
    /// The memory section appended to the system prompt: the remember/forget
    /// convention plus the current entries (or a note that memory is empty).
    /// </summary>
    public static string SystemSection() => SystemSection(canRemember: true, canForget: true);

    internal static string SystemSection(bool canRemember, bool canForget)
    {
        var entries = Entries();
        var sb = new StringBuilder();
        sb.Append(
            "Memory: you keep long-term notes for the user in memory.md; they are auto-loaded into every conversation and listed below.\n");
        if (canRemember)
            sb.Append("When the user explicitly asks you to remember something, call the remember tool with a brief entry — a few sentences max, stored as one line.\n");
        if (canForget)
            sb.Append("When the user asks you to forget something, call forget with a distinctive phrase from the entry.\n");
        sb.Append("Never store secrets, and never store anything the user did not explicitly ask you to remember.\n");
        sb.Append(entries.Count == 0
            ? "\nCurrent memory: (empty)"
            : "\nCurrent memory:\n" + string.Join("\n", entries.Select(e => "- " + e)));
        return sb.ToString();
    }
}

namespace Glint.Windows;

/// <summary>
/// The session transcript is plain markdown where each exchange is the prompt
/// prefixed with ❯, a blank line, then the response. Both the app (source of
/// truth across runs) and the session window (live preview while a run is in
/// flight) build it here, so the two can never drift apart — a mismatch would
/// make the whole transcript jump when a finished run replaces the preview.
/// </summary>
internal static class Transcript
{
    /// <summary>One exchange: "❯ prompt", blank line, response.</summary>
    public static string Exchange(string prompt, string response) => $"❯ {prompt}\n\n{response}";

    /// <summary>Appends an exchange to an existing transcript.</summary>
    public static string AppendExchange(string existing, string prompt, string response) =>
        string.IsNullOrEmpty(existing)
            ? Exchange(prompt, response)
            : existing.TrimEnd() + "\n\n" + Exchange(prompt, response);

    /// <summary>Opens an exchange preview (prompt + trailing blank line) for a run in flight.</summary>
    public static string OpenExchange(string existing, string prompt) =>
        (string.IsNullOrWhiteSpace(existing) ? "" : existing.TrimEnd() + "\n\n") + $"❯ {prompt}\n\n";

    /// <summary>
    /// Splits a transcript into its exchanges, in order — each starts with a
    /// ❯ prompt line, exactly as <see cref="Exchange"/> builds them. Used to
    /// hang a per-exchange footer (the tok/s measurement) off the end of each
    /// response. Text before the first ❯ line (there is none in practice)
    /// joins the first exchange.
    /// </summary>
    public static List<string> SplitExchanges(string? transcript)
    {
        var exchanges = new List<string>();
        if (string.IsNullOrWhiteSpace(transcript)) return exchanges;

        var lines = transcript!.ReplaceLineEndings("\n").Split('\n');
        var current = new List<string>();
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("❯ ", StringComparison.Ordinal) && current.Count > 0)
            {
                exchanges.Add(string.Join("\n", current));
                current.Clear();
            }
            current.Add(line);
            // A shell result may itself print a line beginning with ❯.
            if (current.Count == 3 && current[0].StartsWith("❯ $ ", StringComparison.Ordinal) &&
                line.StartsWith("```", StringComparison.Ordinal))
            {
                int end = MarkdownRenderer.FindFenceEnd(lines, i);
                if (end < lines.Length)
                {
                    current.AddRange(lines[(i + 1)..(end + 1)]);
                    i = end;
                }
            }
        }
        if (current.Count > 0) exchanges.Add(string.Join("\n", current));
        return exchanges;
    }
}

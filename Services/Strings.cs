namespace Glint.Services;

internal static class Strings
{
    /// <summary>
    /// Moves an end-cut index (s[..i]) to a character boundary so slicing
    /// never splits a surrogate pair: when s[i] is a low surrogate, the high
    /// half at i-1 would be left dangling, so back off one.
    /// </summary>
    internal static int SafeEnd(string s, int i) =>
        i > 0 && i < s.Length && char.IsLowSurrogate(s[i]) ? i - 1 : i;

    /// <summary>
    /// Moves a start-cut index (s[i..]) to a character boundary: when s[i] is
    /// a low surrogate its high half was cut off, so skip the orphan.
    /// </summary>
    internal static int SafeStart(string s, int i) =>
        i > 0 && i < s.Length && char.IsLowSurrogate(s[i]) ? i + 1 : i;

    public static string Trunc(string s, int max) =>
        s.Length <= max ? s : s[..SafeEnd(s, max)] + "…";

    /// <summary>Flatten to one line and cut for a toast summary.</summary>
    public static string Summarize(string text, int max = 170)
    {
        var flat = string.Join(' ',
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (flat.Length <= max) return flat;

        var cut = flat[..SafeEnd(flat, max - 1)];
        var space = cut.LastIndexOf(' ');
        if (space > max / 2) cut = cut[..space];
        return cut + "…";
    }

    /// <summary>
    /// Markdown-aware excerpt for the summary card: keeps the opening of the
    /// text with its structure intact (no flattening) and cuts at a paragraph,
    /// line or sentence boundary.
    /// </summary>
    public static string Excerpt(string text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        text = text.Trim();
        if (text.Length <= maxChars) return text;

        var head = text[..SafeEnd(text, maxChars)];

        int para = head.LastIndexOf("\n\n", StringComparison.Ordinal);
        if (para >= maxChars / 2) return head[..para].TrimEnd() + "…";

        int line = head.LastIndexOf('\n');
        if (line >= maxChars / 2) return head[..line].TrimEnd() + "…";

        int sentence = -1;
        foreach (var c in ".!?")
            sentence = Math.Max(sentence, head.LastIndexOf(c));
        if (sentence >= maxChars / 3) return head[..(sentence + 1)] + "…";

        int space = head.LastIndexOf(' ');
        return space > 0 ? head[..space] + "…" : head + "…";
    }
}

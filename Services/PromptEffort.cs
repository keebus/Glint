namespace Glint.Services;

internal sealed record ThinkingEfforts(string[] Levels, int DefaultLevel)
{
    internal static readonly ThinkingEfforts Standard = new(["low", "medium", "high", "xhigh", "max"], 0);

    internal string Resolve(int? level = null) => Levels[level ?? DefaultLevel];

    internal bool IsValid => Levels is { Length: PromptEffort.LevelCount } &&
        Levels.All(level => !string.IsNullOrWhiteSpace(level)) &&
        DefaultLevel is >= 0 and < PromptEffort.LevelCount;
}

internal static class PromptEffort
{
    internal const int LevelCount = 5;

    internal static int CountMarkers(string text)
    {
        int count = 0;
        while (count < text.Length && text[count] == '!') count++;
        return count;
    }

    internal static int Step(int level, int markers) =>
        level + Math.Min(markers, LevelCount - 1 - level);

    internal static (string Prompt, int Markers) Split(string prompt)
    {
        var trimmed = prompt.TrimStart();
        int markers = CountMarkers(trimmed);
        return (trimmed[markers..].TrimStart(), markers);
    }
}

namespace Glint.Services;

/// <summary>
/// The leading "!" effort-marker convention, owned in one place. Every prompt
/// entry point (GUI prompt bar, session window, CLI argument, piped stdin)
/// eats the marker on input and re-attaches it before submit (see
/// EffortMarker); this peels it back off so the marker never leaves the
/// prompt box — the model, the transcript and every window header only ever
/// see the stripped prompt.
/// </summary>
internal static class PromptEffort
{
    /// <summary>
    /// The effort levels, lowest first — index 0 is the default. The i-th
    /// leading "!" selects level i (capped at the last): "!" medium,
    /// "!!" high, "!!!" max.
    /// </summary>
    public static readonly string[] Levels = { "low", "medium", "high", "max" };

    /// <summary>
    /// Splits a (marked) prompt into the prompt the model sees and the
    /// reasoning effort. Each leading "!" steps the effort up (see
    /// <see cref="Levels"/>); no marker means the default. An explicit effort
    /// (CLI --effort) wins — the marker is then just part of the prompt.
    /// </summary>
    public static (string Prompt, string Effort) Split(string prompt, string? explicitEffort = null)
    {
        var trimmed = prompt.TrimStart();
        if (explicitEffort is null)
        {
            int bangs = 0;
            while (bangs < trimmed.Length && trimmed[bangs] == '!') bangs++;
            if (bangs > 0)
                return (trimmed[bangs..].TrimStart(), Levels[Math.Min(bangs, Levels.Length - 1)]);
        }
        return (trimmed, explicitEffort ?? Levels[0]);
    }
}

namespace Glint.Services;

internal sealed record AppearanceSettings(string? Preset = null, Dictionary<string, string>? Colors = null);

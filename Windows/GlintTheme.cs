using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Glint.Services;

namespace Glint.Windows;

internal static class GlintTheme
{
    internal sealed record Preset(string Id, string Name);
    internal sealed record ColorField(string Key, string Label, params string[] PresetColors);

    internal static readonly IReadOnlyList<Preset> Presets =
        [new("default", "Default"), new("midnight", "Midnight"), new("forest", "Forest"), new("ember", "Ember")];

    internal static readonly IReadOnlyList<ColorField> Fields =
    [
        new("Background", "Window background", "#0E171F", "#161322", "#111B16", "#211816"),
        new("Surface", "Panels and controls", "#101E2A", "#201C32", "#18271F", "#2B1F1A"),
        new("Text", "Text", "#ECF6FC", "#F2EDFF", "#EDF8EE", "#FFF2E8"),
        new("Muted", "Secondary text", "#A1B4C7", "#B6ABC9", "#A7C0AE", "#CBB0A2"),
        new("Accent", "Accent and links", "#92EEFA", "#C6B4FF", "#9FE0BD", "#FFC398"),
        new("Border", "Borders", "#345365", "#51446A", "#3B5849", "#63463B"),
        new("Code", "Code and commands", "#F0D19E", "#E4C6FF", "#F1D793", "#F9D0A1"),
        new("Success", "Success", "#82CDB1", "#9EDDD0", "#95D9A6", "#B1D7A5"),
        new("Warning", "Warnings and errors", "#F6BAA7", "#F5B1D0", "#F0BEA3", "#FFACA2"),
        new("Glow", "Processing glow", "#6F62F0", "#9B74F5", "#619C74", "#C87D5E"),
    ];

    private static readonly (string Key, string Role, string DefaultShade)[] Shades =
    [
        ("ThemeTile", "Surface", "#132631"),
        ("ThemeButton", "Surface", "#172733"),
        ("ThemeHover", "Surface", "#244050"),
        ("ThemeButtonText", "Text", "#C6D9E7"),
        ("ThemeHoverText", "Text", "#F1FAFF"),
        ("ThemeActionText", "Text", "#D9E7F1"),
        ("ThemePrimary", "Accent", "#A1EAF1"),
        ("ThemePrimaryHover", "Accent", "#C5F6F9"),
        ("ThemePrimaryText", "Background", "#10212A"),
        ("ThemeSelection", "Accent", "#5565BCCB"),
        ("ThemeCodeSurface", "Surface", "#182631"),
        ("ThemeSummaryLabel", "Success", "#99E2C4"),
        ("ThemeSettingsBackground", "Background", "#111923"),
        ("ThemeSettingsField", "Background", "#111B25"),
        ("ThemeSettingsFooter", "Background", "#151F2B"),
        ("ThemeSettingsGroup", "Surface", "#192531"),
        ("ThemeSettingsSidebar", "Surface", "#1B2837"),
        ("ThemeSettingsBorder", "Border", "#293B4B"),
        ("ThemeSettingsDivider", "Border", "#2D4052"),
        ("ThemeSettingsMuted", "Muted", "#A5B6C7"),
        ("ThemeSettingsText", "Text", "#FFFFFF"),
        ("ThemeSettingsWarning", "Warning", "#F6BEA4"),
        ("ThemeNavAppearance", "Glow", "#63458B"),
        ("ThemeNavTools", "Success", "#356B61"),
        ("ThemeNavProviders", "Accent", "#216380"),
        ("ThemeNavModels", "Glow", "#43569F"),
        ("ThemeNavSpecialists", "Warning", "#874A5D"),
        ("ThemeFocusGlow", "Accent", "#5AD7F2"),
        ("ThemeGlowAccent", "Accent", "#36CCEA"),
        ("ThemeGlowWarm", "Warning", "#D75E9F"),
    ];

    private static readonly IReadOnlyDictionary<string, Color> DefaultColors = Resolve(null);
    private static readonly Dictionary<string, SolidColorBrush> Brushes =
        Compose(DefaultColors).ToDictionary(pair => pair.Key, pair => new SolidColorBrush(pair.Value));
    private static ColorPaletteResources? _fluentPalette;

    internal static event Action? Changed;

    internal static void Register(Application app)
    {
        foreach (var (key, brush) in Brushes) app.Resources[key] = brush;
        var fluent = app.Styles.OfType<FluentTheme>().FirstOrDefault();
        if (fluent?.Palettes.TryGetValue(ThemeVariant.Dark, out var palette) == true) _fluentPalette = palette;
    }

    internal static IBrush Brush(string key) => Brushes[key];
    internal static Color GetColor(string key) => Brushes[key].Color;

    internal static int PresetIndex(string? id)
    {
        for (int i = 0; i < Presets.Count; i++)
            if (Presets[i].Id == id) return i;
        return 0;
    }

    internal static bool TryParseColor(string? text, out Color color)
    {
        color = default;
        var hex = text?.Trim();
        return hex is { Length: 7 } && hex[0] == '#' && Color.TryParse(hex, out color);
    }

    internal static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static IReadOnlyDictionary<string, Color> Resolve(AppearanceSettings? settings)
    {
        var preset = PresetIndex(settings?.Preset);
        return Fields.ToDictionary(field => field.Key, field =>
            settings?.Colors is { } overrides && overrides.TryGetValue(field.Key, out var value) &&
            TryParseColor(value, out var custom) ? custom : Color.Parse(field.PresetColors[preset]));
    }

    internal static void Apply(AppearanceSettings? settings)
    {
        var colors = Resolve(settings);
        foreach (var (key, color) in Compose(colors)) Brushes[key].Color = color;
        if (_fluentPalette is not null)
            _fluentPalette.Accent = colors["Accent"] == DefaultColors["Accent"] ? default : colors["Accent"];
        Changed?.Invoke();
    }

    private static IEnumerable<KeyValuePair<string, Color>> Compose(IReadOnlyDictionary<string, Color> colors)
    {
        foreach (var (key, color) in colors) yield return new("Theme" + key, color);
        foreach (var (key, role, shade) in Shades)
            yield return new(key, Shift(Color.Parse(shade), DefaultColors[role], colors[role]));
    }

    // Keep the original shade offsets so the Default theme is unchanged.
    private static Color Shift(Color shade, Color basis, Color color)
    {
        static byte Channel(int shade, int basis, int color) => (byte)Math.Clamp(shade - basis + color, 0, 255);
        return Color.FromArgb(shade.A, Channel(shade.R, basis.R, color.R),
            Channel(shade.G, basis.G, color.G), Channel(shade.B, basis.B, color.B));
    }
}

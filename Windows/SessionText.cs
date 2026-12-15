using Avalonia.Controls;
using Avalonia.Media;

namespace Glint.Windows;

internal static class SessionText
{
    public static readonly MarkdownStyle Transcript = new()
    {
        FontSize = 16.875,
        Foreground = GlintTheme.Brush("ThemeText"),
        Muted = GlintTheme.Brush("ThemeMuted"),
        UserForeground = GlintTheme.Brush("ThemeAccent"),
        CodeForeground = GlintTheme.Brush("ThemeCode"),
        CodeBackground = GlintTheme.Brush("ThemeCodeSurface"),
        LinkForeground = GlintTheme.Brush("ThemeAccent"),
    };

    public static void StyleStatus(TextBlock text)
    {
        text.FontSize = 14.375;
        text.FontStyle = FontStyle.Italic;
        text.Foreground = Transcript.MutedOrForeground;
    }
}

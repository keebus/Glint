using Avalonia.Controls;
using Avalonia.Media;

namespace Glint.Windows;

internal static class SessionText
{
    public static readonly MarkdownStyle Transcript = new()
    {
        FontSize = 16.875,
        Foreground = Brush.Parse("#ECF6FC"),
        Muted = Brush.Parse("#A1B4C7"),
        UserForeground = Brush.Parse("#92EEFA"),
        CodeForeground = Brush.Parse("#F0D19E"),
        CodeBackground = Brush.Parse("#182631"),
        LinkForeground = Brush.Parse("#92EEFA"),
    };

    public static void StyleStatus(TextBlock text)
    {
        text.FontSize = 14.375;
        text.FontStyle = FontStyle.Italic;
        text.Foreground = Transcript.MutedOrForeground;
    }
}

using Avalonia.Controls;
using Avalonia.Media;

namespace Glint.Windows;

/// <summary>
/// The "!" high-effort marker for a prompt box. A leading "!" (typed or
/// pasted) is eaten from the text and toggles the marker instead; the little
/// icon beside the box shows the state — red while high effort is on. On
/// submit, <see cref="Mark"/> re-attaches the marker so the runner receives
/// the same prompt it always has.
/// </summary>
internal sealed class EffortMarker
{
    private static readonly IBrush OffBrush = Brush.Parse("#7AA2F7"); // the icon's normal blue
    private static readonly IBrush OnBrush = Brush.Parse("#F7768E");  // Tokyo Night red

    private readonly TextBox _input;
    private readonly TextBlock _icon;
    private bool _highEffort;

    public EffortMarker(TextBox input, TextBlock icon)
    {
        _input = input;
        _icon = icon;
        _input.TextChanged += OnTextChanged;
    }

    /// <summary>Prepends the marker back so the submitted prompt carries it.</summary>
    public string Mark(string text) => _highEffort ? "!" + text : text;

    /// <summary>Clears the marker state (fresh prompt).</summary>
    public void Reset()
    {
        if (!_highEffort) return;
        _highEffort = false;
        _icon.Foreground = OffBrush;
    }

    private void OnTextChanged(object? sender, TextChangedEventArgs e)
    {
        var text = _input.Text;
        if (string.IsNullOrEmpty(text) || text[0] != '!') return;

        // A leading "!" is the marker, never content: eat it and toggle.
        _highEffort = !_highEffort;
        _icon.Foreground = _highEffort ? OnBrush : OffBrush;

        var caret = Math.Max(0, _input.CaretIndex - 1);
        _input.Text = text[1..];
        _input.CaretIndex = caret;
    }
}

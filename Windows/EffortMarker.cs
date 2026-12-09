using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Glint.Services;

namespace Glint.Windows;

/// <summary>
/// Moves leading mode markers out of the text box and onto the prompt icon.
/// </summary>
internal sealed class EffortMarker
{
    // One brush per effort level, parallel to PromptEffort.Levels:
    // low (default) → medium → high → max.
    private static readonly IReadOnlyList<IBrush> LevelBrushes = new IBrush[]
    {
        Brush.Parse("#6E7488"), // gray   — low
        Brush.Parse("#7AA2F7"), // blue   — medium  (!)
        Brush.Parse("#E0AF68"), // yellow — high    (!!)
        Brush.Parse("#F7768E"), // red    — max     (!!!)
    };

    private readonly TextBox _input;
    private readonly TextBlock _icon;
    private readonly string? _promptWatermark;
    private int _level; // index into LevelBrushes — 0 = low (default)
    private bool _commandMode;

    public EffortMarker(TextBox input, TextBlock icon)
    {
        _input = input;
        _icon = icon;
        _promptWatermark = input.Watermark;
        _input.TextChanged += (_, _) => ConsumeMarker();
        _input.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    public string? GetSubmission(string? fallback = null)
    {
        ConsumeMarker();
        var text = _input.Text;
        if (string.IsNullOrWhiteSpace(text)) text = _commandMode ? null : fallback;
        if (text is null) return null;
        return _commandMode ? "$" + text : new string('!', _level) + text.Trim();
    }

    /// <summary>Clears the marker state (fresh prompt).</summary>
    public void Reset()
    {
        if (!_commandMode && _level == 0) return;
        _commandMode = false;
        _level = 0;
        _input.Classes.Remove("command");
        _icon.Text = "❯";
        _icon.Foreground = LevelBrushes[0];
        _input.Watermark = _promptWatermark;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_commandMode || _input.IsReadOnly || e.Key != Key.Back ||
            !string.IsNullOrEmpty(_input.Text)) return;
        Reset();
        e.Handled = true;
    }

    private void ConsumeMarker()
    {
        var text = _input.Text;
        if (_commandMode || string.IsNullOrEmpty(text)) return;

        int consumed = 0;
        while (consumed < text.Length && text[consumed] == '!') consumed++;
        _commandMode = consumed < text.Length && text[consumed] == '$';
        if (consumed == 0 && !_commandMode) return;

        _level = _commandMode ? 0 : Math.Min(_level + consumed, LevelBrushes.Count - 1);
        if (_commandMode)
        {
            consumed++;
            _input.Classes.Add("command");
            _icon.Text = "$";
            _input.Watermark = $"Enter a {BuiltinTools.ShellName} command…";
        }
        _icon.Foreground = LevelBrushes[_level];

        var caret = Math.Max(0, _input.CaretIndex - consumed);
        _input.Text = text[consumed..];
        _input.CaretIndex = caret;
    }
}

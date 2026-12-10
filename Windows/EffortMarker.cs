using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Glint.Services;

namespace Glint.Windows;

/// <summary>
/// Selects reasoning effort with function keys or leading markers and updates the prompt icon.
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
    private string? _promptWatermark;
    private string _commandHint = "";
    private int _level; // index into LevelBrushes — 0 = low (default)
    private bool _commandMode;

    public EffortMarker(TextBox input, TextBlock icon, InputElement shortcutScope)
    {
        _input = input;
        _icon = icon;
        _promptWatermark = input.Watermark;
        SetLevel(0);
        _input.TextChanged += (_, _) => ConsumeMarker();
        shortcutScope.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    public string? GetSubmission(string? fallback = null)
    {
        ConsumeMarker();
        var text = _input.Text;
        if (string.IsNullOrWhiteSpace(text)) text = _commandMode ? null : fallback;
        if (text is null) return null;
        return _commandMode ? "$" + text : new string('!', _level) + text.Trim();
    }

    public void SetWatermark(string watermark, string commandHint = "")
    {
        _promptWatermark = watermark;
        _commandHint = commandHint;
        UpdateWatermark();
    }

    /// <summary>Clears the marker state (fresh prompt).</summary>
    public void Reset()
    {
        if (!_commandMode && _level == 0) return;
        _commandMode = false;
        _input.Classes.Remove("command");
        _icon.Text = "❯";
        SetLevel(0);
        UpdateWatermark();
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_input.IsReadOnly) return;

        var level = e.Key switch
        {
            Key.F1 => 0,
            Key.F2 => 1,
            Key.F3 => 2,
            Key.F4 => 3,
            _ => -1,
        };
        if (level >= 0 && e.KeyModifiers == KeyModifiers.None)
        {
            ConsumeMarker();
            if (_commandMode) return;
            SetLevel(level);
            e.Handled = true;
            return;
        }

        if (!_commandMode || !_input.IsFocused || e.Key != Key.Back ||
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

        SetLevel(_commandMode ? 0 : Math.Min(_level + consumed, LevelBrushes.Count - 1));
        if (_commandMode)
        {
            consumed++;
            _input.Classes.Add("command");
            _icon.Text = "$";
            UpdateWatermark();
        }
        var caret = Math.Max(0, _input.CaretIndex - consumed);
        _input.Text = text[consumed..];
        _input.CaretIndex = caret;
    }

    private void SetLevel(int level)
    {
        _level = level;
        _icon.Foreground = LevelBrushes[level];
        ToolTip.SetTip(_icon, _commandMode ? null : $"Reasoning effort · {PromptEffort.Levels[level]} (F1–F4)");
    }

    private void UpdateWatermark() => _input.Watermark = _commandMode
        ? $"Enter a {BuiltinTools.ShellName} command…{_commandHint}"
        : _promptWatermark;
}

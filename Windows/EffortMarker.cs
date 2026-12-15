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
    private static readonly IReadOnlyList<IBrush> LevelBrushes = new IBrush[]
    {
        Brush.Parse("#6E7488"), // gray   — low
        Brush.Parse("#7AA2F7"), // blue   — medium  (!)
        Brush.Parse("#E0AF68"), // yellow — high    (!!)
        Brush.Parse("#FF9E64"), // orange — xhigh   (!!!)
        Brush.Parse("#F7768E"), // red    — max     (!!!!)
    };

    private readonly TextBox _input;
    private readonly TextBlock _icon;
    private string? _promptWatermark;
    private string _commandHint = "";
    private ThinkingEfforts _efforts = ThinkingEfforts.Standard;
    private int? _selectedLevel;
    private bool _commandMode;
    public bool IsCommand => _commandMode;

    public int? SelectedLevel
    {
        get => _selectedLevel;
        set
        {
            _selectedLevel = value;
            UpdateIcon();
        }
    }

    private int Level => _selectedLevel ?? _efforts.DefaultLevel;

    public EffortMarker(TextBox input, TextBlock icon, InputElement shortcutScope)
    {
        _input = input;
        _icon = icon;
        _promptWatermark = input.Watermark;
        UpdateIcon();
        _input.TextChanged += (_, _) => ConsumeMarker();
        shortcutScope.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    public string? GetSubmission(string? fallback = null)
    {
        ConsumeMarker();
        var text = _input.Text;
        if (string.IsNullOrWhiteSpace(text)) text = _commandMode ? null : fallback;
        if (text is null) return null;
        return _commandMode ? text : text.Trim();
    }

    public void SetThinkingEfforts(ThinkingEfforts efforts)
    {
        _efforts = efforts;
        UpdateIcon();
    }

    public void SetWatermark(string watermark, string commandHint = "")
    {
        _promptWatermark = watermark;
        _commandHint = commandHint;
        UpdateWatermark();
    }

    /// <summary>Clears the marker state (fresh prompt).</summary>
    public void Reset() => RestorePromptMode(null);

    public void ExitCommandMode()
    {
        if (_commandMode) RestorePromptMode(_selectedLevel);
    }

    private void RestorePromptMode(int? level)
    {
        if (!_commandMode && _selectedLevel == level) return;
        _commandMode = false;
        _input.Classes.Remove("command");
        _icon.Text = "❯";
        SelectedLevel = level;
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
            Key.F5 => 4,
            _ => -1,
        };
        if (level >= 0 && e.KeyModifiers == KeyModifiers.None)
        {
            ConsumeMarker();
            if (_commandMode) return;
            SelectedLevel = level;
            e.Handled = true;
            return;
        }

        if (!_commandMode || !_input.IsFocused || e.Key != Key.Back ||
            !string.IsNullOrEmpty(_input.Text)) return;
        ExitCommandMode();
        e.Handled = true;
    }

    private void ConsumeMarker()
    {
        var text = _input.Text;
        if (_commandMode || string.IsNullOrEmpty(text)) return;

        int consumed = PromptEffort.CountMarkers(text);
        _commandMode = consumed < text.Length && text[consumed] == '$';
        if (consumed == 0 && !_commandMode) return;

        if (_commandMode)
        {
            consumed++;
            _input.Classes.Add("command");
            _icon.Text = "$";
            UpdateIcon();
            UpdateWatermark();
        }
        else SelectedLevel = PromptEffort.Step(Level, consumed);
        var caret = Math.Max(0, _input.CaretIndex - consumed);
        _input.Text = text[consumed..];
        _input.CaretIndex = caret;
    }

    private void UpdateIcon()
    {
        int level = Level;
        _icon.Foreground = LevelBrushes[_commandMode ? 0 : level];
        ToolTip.SetTip(_icon, _commandMode ? null : $"Thinking effort · {_efforts.Resolve(level)} (F{level + 1})");
    }

    private void UpdateWatermark() => _input.Watermark = _commandMode
        ? $"Enter a {BuiltinTools.ShellName} command…{_commandHint}"
        : _promptWatermark;
}

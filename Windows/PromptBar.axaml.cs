using Avalonia.Controls;
using Avalonia.Input;

namespace Glint.Windows;

/// <summary>The prompt bar shown by Ctrl+Shift+H, centered on the screen.</summary>
public partial class PromptBar : Window
{
    public event Action<string>? Submitted;

    /// <summary>Raised when the user closes the bar (Esc or click-away): Glint closes.</summary>
    public event Action? Dismissed;

    // A leading "!" is eaten from the input and shown by EffortIcon turning
    // red; Mark re-attaches it to the submitted prompt.
    private readonly EffortMarker _effort;

    public PromptBar()
    {
        InitializeComponent();
        Opened += (_, _) => this.ExcludeFromCapture();
        Deactivated += OnDeactivated;
        this.GlowBorderWhenActive(Root);
        _effort = new EffortMarker(Input, EffortIcon);
        UpdatePlaceholder();
        Input.TextChanged += (_, _) => UpdatePlaceholder();
        Input.KeyDown += OnInputKeyDown;
    }

    // Clicking away from the bar (another window, the desktop, Alt-Tab)
    // closes it — exactly like pressing Esc: the one close path, which also
    // cancels anything in flight. IsVisible guards the Deactivated that
    // follows our own intentional Hide()/submit.
    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (IsVisible) Dismissed?.Invoke();
    }

    private void UpdatePlaceholder() =>
        Placeholder.IsVisible = string.IsNullOrEmpty(Input.Text);

    public void Reset()
    {
        Input.Text = "";
        _effort.Reset();
        UpdatePlaceholder();
    }

    public void Present()
    {
        this.PresentWorkAreaCenter();
        Activate();
        Input.Focus();
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            var text = Input.Text?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                e.Handled = true;
                var marked = _effort.Mark(text);
                Reset();
                Submitted?.Invoke(marked);
            }
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Dismissed?.Invoke();
        }
    }
}

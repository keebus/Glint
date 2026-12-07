using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Glint.Services;

namespace Glint.Windows;

/// <summary>
/// The small always-on-top window at the top of the screen. While the agent
/// runs it shows progress (pulsing dot, cross-fading status line, tail of the
/// streaming output); when a run finishes it turns into the summary card.
/// The window takes the keyboard focus as soon as the first prompt is sent,
/// so while it's focused (brighter border): <c>Esc</c> interrupts the run
/// and closes Glint's UI (same as right-click), <c>↵</c> opens the session
/// window — mid-run it takes the run over, once finished it shows the
/// conversation. Left-click does the same as ↵.
/// </summary>
public partial class ProgressOverlay : Window
{
    /// <summary>Raised when the summary card is clicked.</summary>
    public event Action? Clicked;

    /// <summary>Raised when the card is right-clicked: dismiss and wipe the session.</summary>
    public event Action? Dismissed;

    private static readonly MarkdownStyle SummaryStyle = new()
    {
        FontSize = 15.625,
        Foreground = Brush.Parse("#FFFFFF"),
        Muted = Brush.Parse("#8A90A6"),
        CodeForeground = Brush.Parse("#E0AF68"),
        CodeBackground = Brush.Parse("#1E1E2A"),
        LinkForeground = Brush.Parse("#7AA2F7"),
    };

    private readonly StringBuilder _stream = new();
    private DispatcherTimer? _pulse;
    private double _phase;
    private string _status = "";
    private int _fadeSeq;
    private bool _summaryMode;

    public ProgressOverlay()
    {
        InitializeComponent();
        Opened += (_, _) => this.ExcludeFromCapture();
        KeyDown += OnWindowKeyDown;
        this.GlowBorderWhenActive(Root);
    }

    /// <summary>Shows the window in progress mode.</summary>
    public void Begin()
    {
        _summaryMode = false;
        SummaryHost.IsVisible = false;
        SummaryHint.IsVisible = false;
        Pulse.IsVisible = true;
        Status.IsVisible = true;

        _fadeSeq++;
        _status = "Thinking…";
        Status.Text = "Thinking…";
        Status.Opacity = 1;
        ClearStream();
        Pulse.Opacity = 1;
        this.PresentTopCenter(32);
        // Own the keyboard right after the first prompt: Esc interrupts and
        // closes, ↵ opens the session window (the brighter border shows the
        // window is focused).
        Activate();
        StartPulse();
    }

    /// <summary>Turns the window into the summary card (replaces the old toast). The text is markdown.</summary>
    public void ShowSummary(string text)
    {
        _summaryMode = true;
        StopPulse();
        Pulse.IsVisible = false;
        Status.IsVisible = false;
        StreamText.IsVisible = false;

        SummaryHost.Children.Clear();
        SummaryHost.Children.Add(MarkdownRenderer.Render(text, SummaryStyle));
        SummaryHost.IsVisible = true;
        SummaryHint.IsVisible = true;
        this.PresentTopCenter(32);
    }

    /// <summary>Hides the window and returns it to progress mode.</summary>
    public void End()
    {
        _summaryMode = false;
        Hide();
        StopPulse();
    }

    public void SetStatus(string text)
    {
        if (_summaryMode || text == _status) return;
        _status = text;
        var seq = ++_fadeSeq;
        _ = FadeSwapAsync(text, seq);
    }

    public void AppendStream(string delta)
    {
        if (_summaryMode) return;
        _stream.Append(delta);
        if (_stream.Length > 4000)
        {
            var cut = _stream.Length - 2000;
            if (char.IsLowSurrogate(_stream[cut])) cut++; // never start the buffer mid-emoji
            _stream.Remove(0, cut);
        }

        var tail = _stream.ToString();
        if (tail.Length > 160)
            tail = "…" + tail[Strings.SafeStart(tail, tail.Length - 160)..];

        StreamText.Text = tail;
        StreamText.IsVisible = true;
    }

    public void ClearStream()
    {
        _stream.Clear();
        StreamText.Text = "";
        StreamText.IsVisible = false;
    }

    private void OnRootTapped(object? sender, TappedEventArgs e)
    {
        // Any click on the visible window opens the session window — mid-run
        // it takes the run over (App decides based on its state).
        if (IsVisible)
            Clicked?.Invoke();
    }

    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsVisible) return;
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            e.Handled = true;
            Dismissed?.Invoke();
        }
    }

    // No child takes focus here, so window-level keys reach the window itself
    // while it's the focused one. Esc interrupts + closes (same as right-click
    // dismiss); ↵ opens the session window whatever stage the run is at.
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsVisible) return;

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Dismissed?.Invoke();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Clicked?.Invoke();
        }
    }

    private async Task FadeSwapAsync(string text, int seq)
    {
        await FadeStatusOpacity(0, 90);
        if (seq != _fadeSeq) return;
        Status.Text = text;
        await FadeStatusOpacity(1, 140);
    }

    private DispatcherTimer? _fadeTimer;
    private TaskCompletionSource? _fadeTcs;

    private Task FadeStatusOpacity(double target, int ms)
    {
        _fadeTimer?.Stop();
        _fadeTcs?.TrySetResult();

        var tcs = new TaskCompletionSource();
        _fadeTcs = tcs;

        double from = Status.Opacity;
        var sw = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _fadeTimer = timer;

        timer.Tick += (_, _) =>
        {
            var t = Math.Min(1.0, sw.ElapsedMilliseconds / (double)ms);
            Status.Opacity = from + (target - from) * t;
            if (t >= 1.0)
            {
                timer.Stop();
                if (ReferenceEquals(_fadeTimer, timer)) _fadeTimer = null;
                tcs.TrySetResult();
            }
        };
        timer.Start();
        return tcs.Task;
    }

    private void StartPulse()
    {
        _pulse ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _pulse.Tick += (_, _) =>
        {
            _phase += 0.16;
            Pulse.Opacity = 0.4 + 0.6 * (0.5 + 0.5 * Math.Sin(_phase));
        };
        _pulse.Start();
    }

    private void StopPulse()
    {
        _pulse?.Stop();
        Pulse.Opacity = 1;
    }
}
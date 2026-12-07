using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Glint.Services;

namespace Glint.Windows;

/// <summary>
/// The session window: shown when the summary card is clicked. The response
/// transcript fills the window (rendered as markdown) with the prompt docked
/// at the bottom — typing in it and pressing ↵ continues the same agent
/// session, with all further progress and output staying inside this window.
/// </summary>
public partial class ResponseWindow : Window
{
    /// <summary>Raised when the user submits a follow-up prompt (↵ in the prompt box).</summary>
    public event Action<string>? ContinueSubmitted;

    /// <summary>Raised when the user closes the window (Esc or ✕): Glint closes.</summary>
    public event Action? Dismissed;

    private static readonly MarkdownStyle TranscriptStyle = new()
    {
        FontSize = 16.875,
        Foreground = Brush.Parse("#FFFFFF"),
        Muted = Brush.Parse("#9AA0B5"),
        UserForeground = Brush.Parse("#9AA0B5"),
        CodeForeground = Brush.Parse("#E0AF68"),
        CodeBackground = Brush.Parse("#1E1E2A"),
        LinkForeground = Brush.Parse("#7AA2F7"),
    };

    // Generated once per session from the conversation; once set it owns the header.
    private string? _title;

    // A leading "!" in the prompt box is eaten and shown by EffortIcon turning
    // red; Mark re-attaches it to the submitted prompt.
    private readonly EffortMarker _effort;

    // Inline status line (Thinking…, tool activity) shown at the end of the
    // transcript while a continued run is in flight — harness style, below the
    // user's message rather than in the header.
    private TextBlock? _statusLine;
    private string? _activeStatus;

    // Source of truth for everything shown in the transcript area. Rendered
    // as markdown; kept as plain text so Copy hands out the raw source.
    private string _transcript = "";
    private int _streamMark;      // end of the stable region (start of the streaming tail)
    private bool _renderQueued;   // coalesces re-renders during streaming

    public ResponseWindow()
    {
        InitializeComponent();
        Opened += (_, _) => this.ExcludeFromCapture();
        this.GlowBorderWhenActive(Root);
        _effort = new EffortMarker(Prompt, EffortIcon);
        Prompt.KeyDown += OnPromptKeyDown;
        KeyDown += OnWindowKeyDown;
        _statusLine = new TextBlock
        {
            FontSize = 14.375,
            FontStyle = FontStyle.Italic,
            Foreground = Brush.Parse("#9AA0B5"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };
    }

    /// <summary>Opens the window centered, transcript filled, prompt box empty and focused.</summary>
    public void Present(string prompt, string transcript)
    {
        Prompt.Text = "";
        _effort.Reset();
        _transcript = transcript ?? "";
        _streamMark = _transcript.Length;
        RenderTranscript();
        RestoreHeader(prompt);
        this.PresentWorkAreaCenter();
        Activate();
        Prompt.Focus();
    }

    /// <summary>Refreshes the transcript after a continued run finished.</summary>
    public void UpdateTranscript(string prompt, string transcript)
    {
        _transcript = transcript ?? "";
        _streamMark = _transcript.Length;
        RenderTranscript();
        RestoreHeader(prompt);
    }

    /// <summary>Sets the generated conversation title; from then on it owns the header.</summary>
    public void SetTitle(string title)
    {
        _title = title;
        Subtitle.Text = title;
    }

    private void RestoreHeader(string prompt) =>
        Subtitle.Text = _title ?? Strings.Summarize(prompt, 80);

    // ---- continued runs: everything happens inside this window ----

    /// <summary>Previews the new exchange and locks the prompt while it runs.</summary>
    public void BeginRun(string prompt)
    {
        var prefix = _transcript.TrimEnd();
        _transcript = (prefix.Length == 0 ? "" : prefix + "\n\n") + $"❯ {prompt}\n\n";
        _streamMark = _transcript.Length;
        RenderTranscript();
        Prompt.IsReadOnly = true;
        SetStatus("Thinking…");
        ScrollTranscriptToEnd();
        Prompt.Focus();
    }

    /// <summary>Status during a continued run (Thinking…, tool activity…), shown inline at the transcript's end.</summary>
    public void SetStatus(string status)
    {
        _activeStatus = status;
        if (_statusLine is null) return;
        _statusLine.Text = status;
        if (TranscriptBody.Children.Count == 0 ||
            !ReferenceEquals(TranscriptBody.Children[^1], _statusLine))
            TranscriptBody.Children.Add(_statusLine);
        ScrollTranscriptToEnd();
    }

    /// <summary>Streams the model's reply into the transcript as it generates.</summary>
    public void AppendStream(string delta)
    {
        _transcript += delta;
        if (_activeStatus is not null) ClearStatus(); // real output has started
        QueueRender();
    }

    /// <summary>Drops the streamed tail when a tool round starts.</summary>
    public void ClearStream()
    {
        if (_transcript.Length > _streamMark)
            _transcript = _transcript[.._streamMark];
        RenderTranscript();
    }

    /// <summary>Notes a cancelled run in the transcript.</summary>
    public void ShowCancelled()
    {
        if (_transcript.Length > _streamMark)
            _transcript = _transcript[.._streamMark];
        _transcript += "(run cancelled)\n";
        _streamMark = _transcript.Length;
        ClearStatus();
        RenderTranscript();
        Subtitle.Text = _title ?? "Cancelled";
    }

    /// <summary>Unlocks the prompt after a run of any outcome.</summary>
    public void EndRun()
    {
        ClearStatus();
        Prompt.IsReadOnly = false;
        if (IsVisible) Prompt.Focus();
    }

    /// <summary>Locks/unlocks the prompt (used when opening the window while a run is in flight).</summary>
    public void SetRunning(bool running)
    {
        Prompt.IsReadOnly = running;
        if (running) SetStatus("Running…");
    }

    private void ClearStatus()
    {
        _activeStatus = null;
        if (_statusLine is not null && TranscriptBody.Children.Contains(_statusLine))
            TranscriptBody.Children.Remove(_statusLine);
    }

    // ---- rendering ----

    private void RenderTranscript()
    {
        TranscriptBody.Children.Clear();
        TranscriptBody.Children.Add(MarkdownRenderer.Render(_transcript, TranscriptStyle));
        if (_activeStatus is not null && _statusLine is not null)
        {
            _statusLine.Text = _activeStatus;
            TranscriptBody.Children.Add(_statusLine);
        }
        ScrollTranscriptToEnd();
    }

    /// <summary>
    /// Streams arrive in bursts; coalesce them into at most one re-render per
    /// idle moment so long replies don't rebuild the tree token by token.
    /// </summary>
    private void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _renderQueued = false;
            RenderTranscript();
        }, DispatcherPriority.Background);
    }

    private void OnPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            var text = Prompt.Text?.Trim();
            if (!string.IsNullOrEmpty(text) && !Prompt.IsReadOnly)
            {
                e.Handled = true;
                var marked = _effort.Mark(text);
                Prompt.Text = "";
                _effort.Reset();
                ContinueSubmitted?.Invoke(marked);
            }
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Dismissed?.Invoke();
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        // Escape closes Glint from anywhere (the prompt box handles it
        // first and marks the event handled, so this is the fallback).
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Dismissed?.Invoke();
        }
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.Clipboard != null)
                await topLevel.Clipboard.SetTextAsync(_transcript);
        }
        catch
        {
            // clipboard is best effort
        }

        CopyButton.Content = "Copied ✓";
        await Task.Delay(1100);
        CopyButton.Content = "Copy";
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Dismissed?.Invoke();

    /// <summary>Borderless window: dragging the background/header moves it.
    /// Text fields, buttons and the transcript keep their normal behavior.</summary>
    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed) return;
        if (e.Source is Visual src &&
            src.GetVisualAncestors().Any(a => a is TextBox or Button or ScrollViewer))
            return; // selection/copying and buttons behave normally; text stays selectable

        BeginMoveDrag(e);
    }

    private void ScrollTranscriptToEnd()
    {
        Dispatcher.UIThread.Post(() => TranscriptScroll.ScrollToEnd(), DispatcherPriority.Loaded);
    }
}

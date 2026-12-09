using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Glint.Services;

namespace Glint.Windows;

public partial class ConversationView : UserControl
{
    public event Action<string>? ContinueSubmitted;
    public event Action? Dismissed;

    private static readonly MarkdownStyle TranscriptStyle = new()
    {
        FontSize = 16.875,
        Foreground = Brush.Parse("#ECF6FC"),
        Muted = Brush.Parse("#A1B4C7"),
        UserForeground = Brush.Parse("#92EEFA"),
        CodeForeground = Brush.Parse("#F0D19E"),
        CodeBackground = Brush.Parse("#182631"),
        LinkForeground = Brush.Parse("#92EEFA"),
    };

    // Generated once per session from the conversation; once set it owns the header.
    private string? _title;

    private readonly EffortMarker _effort;

    // Inline status line (Thinking…, tool activity) shown at the end of the
    // transcript while a continued run is in flight — harness style, below the
    // user's message rather than in the header.
    private readonly TextBlock _statusLine;
    private string? _activeStatus;

    // Source of truth for everything shown in the transcript area. Rendered
    // as markdown; kept as plain text so Copy hands out the raw source.
    private string _transcript = "";
    private int _streamMark;      // end of the stable region (start of the streaming tail)
    private bool _renderQueued;   // coalesces re-renders during streaming

    // Real generation measurements, one entry per transcript exchange
    // (parallel to the ❯-delimited exchanges in _transcript). Each entry is
    // rendered as a small right-aligned tok/s line at the end of its response;
    // null/missing entries (run in flight, cancelled, endpoint without usage)
    // show nothing. Supplied by the app — never part of the copied source.
    private IReadOnlyList<TurnStats?> _exchangeStats = Array.Empty<TurnStats?>();

    public ConversationView()
    {
        InitializeComponent();
        _effort = new EffortMarker(Prompt, EffortIcon);
        Prompt.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);
        ComposerHost.SizeChanged += (_, _) =>
        {
            if (Prompt.IsFocused) ScrollTranscriptToEnd();
        };
        _statusLine = new TextBlock
        {
            FontSize = 14.375,
            FontStyle = FontStyle.Italic,
            Foreground = Brush.Parse("#A1B4C7"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };
    }

    /// <summary>
    /// Prepares the transcript and composer for the conversation view.
    /// <paramref name="exchangeStats"/> carries the per-exchange tok/s
    /// measurements (parallel to the transcript's exchanges).
    /// </summary>
    public void Present(string prompt, string transcript, IReadOnlyList<TurnStats?>? exchangeStats = null)
    {
        Prompt.Text = "";
        Prompt.IsReadOnly = false;
        _effort.Reset();
        _transcript = transcript ?? "";
        _streamMark = _transcript.Length;
        _exchangeStats = exchangeStats ?? Array.Empty<TurnStats?>();
        RenderTranscript();
        RestoreHeader(prompt);
    }

    /// <summary>Refreshes the transcript after a continued run finished.</summary>
    public void UpdateTranscript(string prompt, string transcript,
        IReadOnlyList<TurnStats?>? exchangeStats = null)
    {
        _transcript = transcript ?? "";
        _streamMark = _transcript.Length;
        if (exchangeStats is not null) _exchangeStats = exchangeStats;
        RenderTranscript();
        RestoreHeader(prompt);
    }

    /// <summary>Sets the generated conversation title; from then on it owns the header.</summary>
    public void SetTitle(string title)
    {
        _title = title;
        Subtitle.Text = title;
    }

    public void Reset(bool stoppingRun)
    {
        _title = null;
        ClearStatus();
        Present("", "");
        Prompt.IsReadOnly = stoppingRun;
    }

    private void RestoreHeader(string prompt)
    {
        Subtitle.Text = _title ?? (prompt.Length == 0 ? "New conversation" : Strings.Summarize(prompt, 80));
        Prompt.Watermark = prompt.Length == 0 ? "Ask Glint anything…" : "Ask a follow-up…";
    }

    // ---- continued runs: everything happens inside this window ----

    /// <summary>Previews the new exchange and locks the prompt while it runs.</summary>
    public void BeginRun(string prompt, string status = "Thinking…", string stream = "")
    {
        _transcript = Transcript.OpenExchange(_transcript, prompt);
        _streamMark = _transcript.Length;
        _transcript += stream;
        _activeStatus = stream.Length == 0 ? status : null;
        Prompt.IsReadOnly = true;
        RenderTranscript();
    }

    /// <summary>Status during a continued run (Thinking…, tool activity…), shown inline at the transcript's end.</summary>
    public void SetStatus(string status)
    {
        _activeStatus = status;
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
    }

    private void ClearStatus()
    {
        _activeStatus = null;
        if (TranscriptBody.Children.Contains(_statusLine))
            TranscriptBody.Children.Remove(_statusLine);
    }

    // ---- rendering ----

    private void RenderTranscript()
    {
        TranscriptBody.Children.Clear();

        // Render exchange by exchange so each response can carry its own
        // footer: the real tok/s measurement of the turn that produced it.
        var exchanges = Transcript.SplitExchanges(_transcript);
        for (int i = 0; i < exchanges.Count; i++)
        {
            TranscriptBody.Children.Add(MarkdownRenderer.Render(exchanges[i], TranscriptStyle));
            if (i < _exchangeStats.Count && _exchangeStats[i] is { } stats)
                TranscriptBody.Children.Add(BuildStatsLine(stats));
        }

        if (_activeStatus is not null)
        {
            _statusLine.Text = _activeStatus;
            TranscriptBody.Children.Add(_statusLine);
        }
        ScrollTranscriptToEnd();
    }

    /// <summary>
    /// The small right-aligned line at the end of a response: the real
    /// measured generation speed of that reply — server-reported token count
    /// over the request's measured wall time.
    /// </summary>
    private static TextBlock BuildStatsLine(TurnStats stats)
    {
        double rate = stats.TokensPerSecond;
        string rateText = rate >= 100 ? rate.ToString("F0") : rate.ToString("F1");
        return new TextBlock
        {
            Text = $"{stats.CompletionTokens:N0} tokens in {stats.Elapsed.TotalSeconds:F1}s · {rateText} tok/s",
            FontSize = 12.75,
            Foreground = Brush.Parse("#A1B4C7"),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Margin = new Thickness(0, 2, 0, 8),
        };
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

    public void SetComposerVisible(bool visible)
    {
        Composer.IsHitTestVisible = visible;
        Composer.Opacity = visible ? 1 : 0;
    }

    public void DisableComposerAnimation() => Composer.Transitions = null;

    public void FocusInput() => Prompt.Focus();

    internal void SetModelNotice(string? message)
    {
        ModelNotice.Text = message;
        ModelNotice.IsVisible = message is not null;
        Subtitle.IsVisible = message is null;
    }

    private void OnPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers == KeyModifiers.Shift) return;
        e.Handled = true;
        Submit();
    }

    private void Submit()
    {
        if (Prompt.IsReadOnly || _effort.GetSubmission() is not { } submission) return;
        Prompt.Text = "";
        _effort.Reset();
        FocusInput();
        ContinueSubmitted?.Invoke(submission);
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

    private void ScrollTranscriptToEnd()
    {
        Dispatcher.UIThread.Post(() => TranscriptScroll.ScrollToEnd(), DispatcherPriority.Loaded);
    }
}

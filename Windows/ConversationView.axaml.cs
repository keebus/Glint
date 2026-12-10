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
    internal event Action<PromptSubmission>? ContinueSubmitted;
    public event Action? Dismissed;

    private string? _title;
    private readonly EffortMarker _effort;
    private readonly ComposerAttachments _attachments;
    private readonly TextBlock _statusLine;
    private readonly ContentControl _liveResponse = new();
    private readonly StackPanel _liveUpdates = new();

    private IReadOnlyList<TranscriptExchange> _transcript = [];
    private int _renderedExchanges;
    private StackPanel? _liveExchange;
    private ActivityView? _liveActivity;
    private string? _livePrompt;
    private string _stream = "";
    private bool _renderQueued;

    public ConversationView()
    {
        InitializeComponent();
        _effort = new EffortMarker(Prompt, EffortIcon);
        _attachments = new ComposerAttachments(Prompt, AttachButton, AttachmentList, AttachmentError);
        Prompt.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);
        ComposerHost.SizeChanged += (_, _) =>
        {
            if (Prompt.IsFocused) ScrollTranscriptToEnd();
        };
        _statusLine = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };
        SessionText.StyleStatus(_statusLine);
    }

    internal void Present(string prompt, IReadOnlyList<TranscriptExchange> transcript)
    {
        Prompt.Text = "";
        Prompt.IsReadOnly = false;
        _effort.Reset();
        _attachments.Clear();
        TranscriptBody.Children.Clear();
        _renderedExchanges = 0;
        UpdateTranscript(prompt, transcript);
        ScrollTranscriptToEnd();
    }

    internal void UpdateTranscript(string prompt, IReadOnlyList<TranscriptExchange> transcript)
    {
        bool follow = IsNearEnd;
        RemoveLiveExchange();
        _transcript = transcript;
        for (; _renderedExchanges < transcript.Count; _renderedExchanges++)
        {
            var exchange = transcript[_renderedExchanges];
            var panel = BuildPrompt(exchange.Prompt);
            bool hasActivity = exchange.Activity.Entries.Count > 0;
            if (hasActivity)
            {
                TightenPromptSpacing(panel);
                panel.Children.Add(new ActivityView(exchange.Activity));
            }
            panel.Children.Add(BuildResponse(exchange.Response, hasActivity));
            if (exchange.Stats is { } stats) panel.Children.Add(BuildStatsLine(stats));
            TranscriptBody.Children.Add(panel);
        }
        RestoreHeader(prompt);
        if (follow) ScrollTranscriptToEnd();
    }

    public void SetTitle(string title)
    {
        _title = title;
        Subtitle.Text = title;
    }

    public void Reset(bool stoppingRun)
    {
        _title = null;
        Present("", []);
        Prompt.IsReadOnly = stoppingRun;
    }

    private void RestoreHeader(string prompt)
    {
        Subtitle.Text = _title ?? (prompt.Length == 0 ? "New conversation" : Strings.Summarize(prompt, 80));
        Prompt.Watermark = prompt.Length == 0 ? "Ask Glint anything…" : "Ask a follow-up…";
    }

    internal void BeginRun(string prompt, RunActivity activity, string status, string stream = "")
    {
        _livePrompt = prompt;
        _stream = stream;
        _liveExchange = BuildPrompt(prompt);
        _liveActivity = new ActivityView(activity, showUpdates: false);
        if (_liveActivity.IsVisible) TightenPromptSpacing(_liveExchange);
        _liveExchange.Children.Add(_liveActivity);
        _liveExchange.Children.Add(_liveUpdates);
        AppendLiveUpdates(activity);
        _liveExchange.Children.Add(_liveResponse);
        _liveExchange.Children.Add(_statusLine);
        _statusLine.Text = status;
        _statusLine.IsVisible = stream.Length == 0;
        TranscriptBody.Children.Add(_liveExchange);
        Prompt.IsReadOnly = true;
        RenderStream();
        ScrollTranscriptToEnd();
    }

    public void SetStatus(string status)
    {
        if (_liveExchange is null) return;
        bool follow = IsNearEnd;
        _statusLine.Text = status;
        _statusLine.IsVisible = true;
        if (follow) ScrollTranscriptToEnd();
    }

    public void AppendStream(string delta)
    {
        if (_liveExchange is null) return;
        _stream += delta;
        _statusLine.IsVisible = false;
        QueueRender();
    }

    internal void ClearStream(RunActivity activity)
    {
        _stream = "";
        AppendLiveUpdates(activity);
        RenderStream();
    }

    private void AppendLiveUpdates(RunActivity activity)
    {
        foreach (var update in activity.Entries.OfType<AssistantUpdate>().Skip(_liveUpdates.Children.Count))
            _liveUpdates.Children.Add(MarkdownRenderer.Render(update.Text, SessionText.Transcript));
    }

    internal void RefreshActivity()
    {
        bool follow = IsNearEnd;
        if (_liveExchange is not null && _liveActivity is { IsVisible: false })
            TightenPromptSpacing(_liveExchange);
        _liveActivity?.Refresh();
        if (follow) ScrollTranscriptToEnd();
    }

    public void EndRun()
    {
        RemoveLiveExchange();
        Prompt.IsReadOnly = false;
    }

    private void RemoveLiveExchange()
    {
        if (_liveExchange is null) return;
        _liveExchange.Children.Clear();
        TranscriptBody.Children.Remove(_liveExchange);
        _liveExchange = null;
        _liveActivity = null;
        _livePrompt = null;
        _stream = "";
        _liveUpdates.Children.Clear();
        _liveResponse.Content = null;
    }

    private static StackPanel BuildPrompt(string prompt) => new()
    {
        Children = { MarkdownRenderer.Render($"❯ {prompt}", SessionText.Transcript) },
    };

    private static void TightenPromptSpacing(StackPanel exchange)
    {
        if (exchange.Children[0] is StackPanel prompt && prompt.Children.LastOrDefault() is { } last)
        {
            var margin = last.Margin;
            last.Margin = new Thickness(margin.Left, margin.Top, margin.Right, 0);
        }
    }

    private static StackPanel BuildResponse(string response, bool followsActivity)
    {
        var body = MarkdownRenderer.Render(response, SessionText.Transcript);
        if (followsActivity && body.Children.FirstOrDefault() is { } first)
        {
            var margin = first.Margin;
            first.Margin = new Thickness(margin.Left, 0, margin.Right, margin.Bottom);
        }
        return body;
    }

    private bool IsNearEnd =>
        TranscriptScroll.Extent.Height - TranscriptScroll.Viewport.Height - TranscriptScroll.Offset.Y < 36;

    private void RenderStream()
    {
        if (_liveExchange is null) return;
        bool follow = IsNearEnd;
        _liveResponse.Content = _stream.Length == 0 ? null : BuildResponse(_stream, _liveActivity?.IsVisible == true);
        if (follow) ScrollTranscriptToEnd();
    }

    private static TextBlock BuildStatsLine(TurnStats stats)
    {
        double rate = stats.TokensPerSecond;
        string rateText = rate >= 100 ? rate.ToString("F0") : rate.ToString("F1");
        return new TextBlock
        {
            Text = $"{stats.CompletionTokens:N0} tokens · {stats.Elapsed.TotalSeconds:F1}s · {rateText} tok/s",
            FontSize = 12.75,
            Foreground = Brush.Parse("#A1B4C7"),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Margin = new Thickness(0, 2, 0, 8),
        };
    }

    private void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _renderQueued = false;
            RenderStream();
        }, DispatcherPriority.Background);
    }

    public void SetComposerVisible(bool visible)
    {
        ComposerHost.IsHitTestVisible = visible;
        ComposerHost.Opacity = visible ? 1 : 0;
    }

    public void DisableComposerAnimation() => ComposerHost.Transitions = null;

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
        if (_attachments.GetSubmission(_effort) is not { } submission) return;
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
            {
                var exchanges = _transcript.Select(exchange => exchange.Markdown.TrimEnd());
                if (_livePrompt is not null) exchanges = exchanges.Append($"❯ {_livePrompt}\n\n{_stream}".TrimEnd());
                await topLevel.Clipboard.SetTextAsync(string.Join("\n\n", exchanges));
            }
        }
        catch
        {
            // Clipboard is best effort.
        }

        CopyButton.Content = "Copied ✓";
        await Task.Delay(1100);
        CopyButton.Content = "Copy";
    }

    private void ScrollTranscriptToEnd()
    {
        Dispatcher.UIThread.Post(() => TranscriptScroll.ScrollToEnd(), DispatcherPriority.Loaded);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Dismissed?.Invoke();
}

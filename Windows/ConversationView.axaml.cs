using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Glint.Services;

namespace Glint.Windows;

internal enum FollowUpMode { Send, Steer, Queue }

public partial class ConversationView : UserControl
{
    private static readonly string QueueShortcut = OperatingSystem.IsMacOS() ? "Cmd+Enter" : "Ctrl+Enter";

    internal event Func<PromptSubmission, FollowUpMode, bool>? ContinueSubmitted;
    internal event Action<int>? RemoveQueued;
    internal event Action? ResumeQueue;
    public event Action? Dismissed;
    internal event Action? StopRequested;

    private string? _title;
    private readonly EffortMarker _effort;
    private readonly ComposerAttachments _attachments;
    private readonly TextBlock _statusLine;
    private readonly AssistantReplySelection _replySelection;
    private readonly ContentControl _liveResponse = new();
    private readonly StackPanel _liveUpdates = new();

    private IReadOnlyList<TranscriptExchange> _transcript = [];
    private int _renderedExchanges;
    private StackPanel? _liveExchange;
    private ActivityView? _liveActivity;
    private string? _livePrompt;
    private readonly StringBuilder _stream = new();
    private string _liveStatus = "";
    private bool _showLiveStatus;
    private bool _renderQueued;
    private bool _scrollQueued;
    private bool _running;
    private bool _canSteer;
    private string _idleWatermark = "Ask a follow-up…";

    public ConversationView()
    {
        InitializeComponent();
        _replySelection = new AssistantReplySelection(this, TranscriptScroll, TranscriptBody, ComposerHost);
        _effort = new EffortMarker(Prompt, EffortIcon, this);
        _attachments = new ComposerAttachments(Prompt, AttachButton, AttachmentList, AttachmentError);
        Prompt.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);
        ResumeQueueButton.Click += (_, _) => ResumeQueue?.Invoke();
        StopButton.Click += (_, _) => StopRequested?.Invoke();
        LatestButton.Click += (_, _) =>
        {
            _replySelection.Clear();
            ScrollTranscriptToEnd();
            FocusInput();
        };
        TranscriptScroll.ScrollChanged += (_, _) => LatestButton.IsVisible = DistanceFromEnd > 80;
        ComposerHost.SizeChanged += (_, _) =>
        {
            if (Prompt.IsFocused) ScrollTranscriptToEnd();
        };
        _statusLine = new CopyableTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };
        SessionText.StyleStatus(_statusLine);
    }

    internal void Present(string prompt, IReadOnlyList<TranscriptExchange> transcript)
    {
        _replySelection.Clear();
        TranscriptBody.Children.Clear();
        _renderedExchanges = 0;
        UpdateTranscript(prompt, transcript);
        ScrollTranscriptToEnd();
    }

    internal void UpdateTranscript(string prompt, IReadOnlyList<TranscriptExchange> transcript)
    {
        bool follow = IsNearEnd;
        var restoreSelection = RemoveLiveExchange();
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
            panel.Children.Add(BuildFooter(exchange));
            TranscriptBody.Children.Add(panel);
        }
        restoreSelection?.Invoke();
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
        Prompt.Text = "";
        _effort.Reset();
        _attachments.Clear();
        Present("", []);
        Prompt.IsReadOnly = stoppingRun;
    }

    private void RestoreHeader(string prompt)
    {
        Subtitle.Text = _title ?? (prompt.Length == 0 ? "New conversation" : Strings.Summarize(prompt, 80));
        _idleWatermark = prompt.Length == 0 ? "Ask Glint anything…" : "Ask a follow-up…";
        UpdatePromptWatermark();
    }

    private void UpdatePromptWatermark()
    {
        if (!_running)
        {
            _effort.SetWatermark(_idleWatermark);
            return;
        }

        var queueHint = _canSteer ? $"{QueueShortcut} to queue" : "Enter to queue";
        var hint = _canSteer ? $"Enter to steer · {queueHint}" : queueHint;
        _effort.SetWatermark($"Message ({hint})", $" ({queueHint})");
    }

    internal void BeginRun(string prompt, RunActivity activity, string status, string stream = "")
    {
        _livePrompt = prompt;
        _stream.Clear().Append(stream);
        _liveExchange = BuildPrompt(prompt);
        _liveActivity = new ActivityView(activity, showUpdates: false);
        if (_liveActivity.IsVisible) TightenPromptSpacing(_liveExchange);
        _liveExchange.Children.Add(_liveActivity);
        _liveExchange.Children.Add(_liveUpdates);
        AppendLiveUpdates(activity);
        _liveExchange.Children.Add(_liveResponse);
        _liveExchange.Children.Add(_statusLine);
        _liveStatus = status;
        _showLiveStatus = stream.Length == 0;
        RenderStatus();
        TranscriptBody.Children.Add(_liveExchange);
        RenderStream();
        ScrollTranscriptToEnd();
    }

    public void SetStatus(string status)
    {
        if (_liveExchange is null) return;
        bool follow = IsNearEnd;
        _liveStatus = status;
        _showLiveStatus = true;
        RenderStatus();
        if (follow) ScrollTranscriptToEnd();
    }

    public void AppendStream(string delta)
    {
        if (_liveExchange is null) return;
        _stream.Append(delta);
        if (_showLiveStatus)
        {
            _showLiveStatus = false;
            RenderStatus();
        }
        QueueRender();
    }

    private void RenderStatus()
    {
        if (_liveExchange is null || CopyableTextBlock.DeferRefresh(_statusLine, RenderStatus)) return;
        _statusLine.Text = _liveStatus;
        _statusLine.IsVisible = _showLiveStatus;
    }

    internal void ClearStream(RunActivity activity)
    {
        _stream.Clear();
        AppendLiveUpdates(activity);
        RenderStream();
    }

    internal void AppendLiveUpdates(RunActivity activity)
    {
        if (_liveExchange is null) return;
        bool follow = IsNearEnd;
        int displayed = _liveUpdates.Children.Count;
        var updates = activity.Entries.Where(entry => entry is AssistantUpdate or SteeringUpdate);
        foreach (var entry in updates.Skip(displayed))
        {
            if (entry is SteeringUpdate steering) _liveUpdates.Children.Add(BuildPrompt(steering.Text));
            else if (entry is AssistantUpdate update)
                _liveUpdates.Children.Add(MarkdownRenderer.RenderReply(update.Text, SessionText.Transcript));
        }
        if (follow && _liveUpdates.Children.Count > displayed) ScrollTranscriptToEnd();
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

    internal void ShowPendingMessages(bool running, bool canSteer, IReadOnlyList<PromptSubmission> steering,
        IReadOnlyList<PromptSubmission> queue)
    {
        _running = running;
        StopButton.IsVisible = running;
        _canSteer = canSteer;
        UpdatePromptWatermark();
        PendingHost.IsVisible = steering.Count > 0 || queue.Count > 0;
        SteeringHost.IsVisible = steering.Count > 0;
        SteeringStatus.Text = "Steering pending";
        SteeringMessages.Children.Clear();
        foreach (var message in steering)
            SteeringMessages.Children.Add(BuildPendingLabel(message.DisplayText));

        QueueHost.IsVisible = queue.Count > 0;
        QueueStatus.Text = $"{queue.Count} queued";
        ResumeQueueButton.IsVisible = !running;
        QueuedMessages.Children.Clear();
        for (int i = 0; i < queue.Count; i++)
        {
            int index = i;
            var label = BuildPendingLabel(queue[i].DisplayText);
            var remove = new Button { Content = "✕", Padding = new Thickness(6, 2) };
            Avalonia.Automation.AutomationProperties.SetName(remove, $"Remove queued message {i + 1}");
            remove.Click += (_, _) => RemoveQueued?.Invoke(index);
            Grid.SetColumn(remove, 1);
            QueuedMessages.Children.Add(new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { label, remove } });
        }
    }

    private static TextBlock BuildPendingLabel(string message)
    {
        var label = new CopyableTextBlock
        {
            Text = message, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        ToolTip.SetTip(label, message);
        return label;
    }

    private Action? RemoveLiveExchange()
    {
        if (_liveExchange is null) return null;
        var restoreSelection = _replySelection.OnRemoving(_liveExchange);
        _liveExchange.Children.Clear();
        TranscriptBody.Children.Remove(_liveExchange);
        _liveExchange = null;
        _liveActivity = null;
        _livePrompt = null;
        _stream.Clear();
        _liveUpdates.Children.Clear();
        _liveResponse.Content = null;
        return restoreSelection;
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
        var body = MarkdownRenderer.RenderReply(response, SessionText.Transcript);
        if (followsActivity && body.Children.FirstOrDefault() is { } first)
        {
            var margin = first.Margin;
            first.Margin = new Thickness(margin.Left, 0, margin.Right, margin.Bottom);
        }
        return body;
    }

    private double DistanceFromEnd => TranscriptScroll.Extent.Height - TranscriptScroll.Viewport.Height - TranscriptScroll.Offset.Y;

    private bool IsNearEnd => DistanceFromEnd < 36 &&
        !_replySelection.IsActive && CopyableTextBlock.ActiveSelection(TranscriptBody) is null;

    private void RenderStream()
    {
        if (_liveExchange is null || _replySelection.DeferRefresh(_liveResponse, RenderStream) ||
            CopyableTextBlock.DeferRefresh(_liveResponse, RenderStream)) return;
        bool follow = IsNearEnd;
        _liveResponse.Content = _stream.Length == 0 ? null : BuildResponse(_stream.ToString(), _liveActivity?.IsVisible == true);
        if (follow) ScrollTranscriptToEnd();
    }

    private Grid BuildFooter(TranscriptExchange exchange)
    {
        var copy = new Button
        {
            Content = "Copy reply", Classes = { "action" }, FontSize = 12.75,
            Padding = new Thickness(8, 3), MinHeight = 26,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
        };
        ToolTip.SetTip(copy, "Copy just this reply as Markdown");
        copy.Click += async (_, _) => await CopyAsync(copy, exchange.Response);
        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10, Margin = new Thickness(0, 0, 0, 14), Children = { copy },
        };
        if (exchange.Stats is { } stats)
        {
            var label = BuildStatsLine(stats);
            Grid.SetColumn(label, 1);
            footer.Children.Add(label);
        }
        return footer;
    }

    private static TextBlock BuildStatsLine(TurnStats stats)
    {
        double rate = stats.TokensPerSecond;
        string rateText = rate >= 100 ? rate.ToString("F0") : rate.ToString("F1");
        var label = new CopyableTextBlock
        {
            Text = $"{stats.CompletionTokens:N0} tokens · {stats.Elapsed.TotalSeconds:F1}s · {rateText} tok/s",
            FontSize = 12.75,
            Foreground = GlintTheme.Brush("ThemeMuted"),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (stats.ActiveTokens is { } active)
            ToolTip.SetTip(label, $"{active:N0} total tokens reported for this request, including the reply");
        return label;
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

    internal void SetEffortLevel(int? level) => _effort.SelectedLevel = level;

    internal void SetThinkingEfforts(ThinkingEfforts efforts) => _effort.SetThinkingEfforts(efforts);

    internal void SetModelNotice(string? message)
    {
        ModelNotice.Text = message;
        ModelNotice.IsVisible = message is not null;
        Subtitle.IsVisible = message is null;
    }

    private void OnPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        if (!_running) Submit(FollowUpMode.Send);
        else if (_canSteer && e.KeyModifiers is not (KeyModifiers.Control or KeyModifiers.Meta))
            Submit(FollowUpMode.Steer);
        else Submit(FollowUpMode.Queue);
    }

    private void Submit(FollowUpMode mode)
    {
        if (_attachments.GetSubmission(_effort) is not { } submission) return;
        if (mode == FollowUpMode.Steer && submission.IsCommand)
        {
            _attachments.SetError($"Press {QueueShortcut} to queue the shell command.");
            return;
        }
        if (ContinueSubmitted?.Invoke(submission, mode) != true) return;
        Prompt.Text = "";
        _effort.ExitCommandMode();
        _attachments.Clear();
        FocusInput();
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        var exchanges = _transcript.Select(exchange => exchange.Markdown.TrimEnd());
        if (_livePrompt is not null) exchanges = exchanges.Append($"❯ {_livePrompt}\n\n{_stream}".TrimEnd());
        await CopyAsync(CopyButton, string.Join("\n\n", exchanges));
    }

    private async Task CopyAsync(Button button, string text)
    {
        if (!button.IsEnabled) return;
        button.IsEnabled = false;
        var original = button.Content;
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
                throw new InvalidOperationException("Clipboard unavailable.");
            await clipboard.SetTextAsync(text);
            button.Content = "Copied ✓";
        }
        catch
        {
            button.Content = "Copy failed";
        }
        await Task.Delay(1100);
        button.Content = original;
        button.IsEnabled = true;
    }

    private void ScrollTranscriptToEnd()
    {
        if (_scrollQueued) return;
        _scrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollQueued = false;
            TranscriptScroll.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Dismissed?.Invoke();
}

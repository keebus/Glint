using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Glint.Windows;

public partial class RunView : UserControl
{
    private static readonly MarkdownStyle SummaryStyle = new()
    {
        FontSize = 15.625,
        Foreground = GlintTheme.Brush("ThemeText"),
        Muted = GlintTheme.Brush("ThemeMuted"),
        CodeForeground = GlintTheme.Brush("ThemeCode"),
        CodeBackground = GlintTheme.Brush("ThemeCodeSurface"),
        LinkForeground = GlintTheme.Brush("ThemeAccent"),
    };

    private readonly DispatcherTimer _statusFade = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly AssistantReplySelection _summarySelection;
    private string _nextStatus = "";
    private string _nextStream = "";
    private bool _animateStatus;

    internal event Action? ContentSizeChanged;

    public RunView()
    {
        InitializeComponent();
        _summarySelection = new AssistantReplySelection(this, SummaryBody, SummaryHost);
        SessionText.StyleStatus(StatusLine);
        StreamText.FontSize = SessionText.Transcript.FontSize;
        StreamText.Foreground = SessionText.Transcript.Foreground;
        _statusFade.Tick += (_, _) => FinishStatusFade();
    }

    public void Begin(string status)
    {
        _nextStatus = status;
        FinishStatusFade();
        SetStream("");
    }

    public void SetStatus(string status)
    {
        if (status == _nextStatus) return;
        _nextStatus = status;
        if (CopyableTextBlock.DeferRefresh(StatusLine, FinishStatusFade)) return;
        if (!_animateStatus)
        {
            FinishStatusFade();
        }
        else if (!_statusFade.IsEnabled)
        {
            StatusLine.Opacity = 0;
            _statusFade.Start();
        }
    }

    public void AnimateStatus(bool animate)
    {
        _animateStatus = animate;
        if (!animate) FinishStatusFade();
    }

    private void FinishStatusFade()
    {
        _statusFade.Stop();
        StatusLine.Opacity = 1;
        if (CopyableTextBlock.DeferRefresh(StatusLine, FinishStatusFade)) return;
        if (StatusLine.Text != _nextStatus)
        {
            StatusLine.Text = _nextStatus;
            ContentSizeChanged?.Invoke();
        }
    }

    public void SetStream(string stream)
    {
        _nextStream = stream.TrimEnd();
        ApplyStream();
    }

    private void ApplyStream()
    {
        if (StreamText.Text == _nextStream || CopyableTextBlock.DeferRefresh(StreamText, ApplyStream)) return;

        StreamText.Text = _nextStream;
        StreamText.IsVisible = _nextStream.Length > 0;
        ContentSizeChanged?.Invoke();
    }

    public void ShowSummary(string text, string label)
    {
        SetVoiceStatus(null);
        _summarySelection.Clear();
        SummaryHost.Children.Clear();
        SummaryLabel.Text = label;
        SummaryHost.Children.Add(MarkdownRenderer.RenderReply(text, SummaryStyle));
        SummaryBody.Offset = default;

        // The window measures the card before the next layout pass propagates the new content size.
        foreach (var control in SummaryHost.GetVisualAncestors().OfType<Layoutable>())
        {
            control.InvalidateMeasure();
            if (control == this) break;
        }
    }

    internal void SetVoiceStatus(string? text, string? detail = null)
    {
        VoiceStatus.Text = text;
        ToolTip.SetTip(VoiceStatus, detail);
        VoiceStatus.IsVisible = text is not null;
    }

    internal static string SpeechText(string summary) =>
        string.Join(" ", MarkdownRenderer.Render(summary, SummaryStyle).GetVisualDescendants()
            .OfType<MarkdownRenderer.MarkdownTextBlock>().Select(block => block.PlainText));

    internal bool SummaryFits(string text, string label, Size cardSize)
    {
        ShowSummary(text, label);
        var margin = CardLayout.Margin;
        var width = cardSize.Width - margin.Left - margin.Right;
        var height = Math.Min(SummaryBody.MaxHeight, cardSize.Height - margin.Top - margin.Bottom);
        if (width <= 0 || height <= 0) return false;

        // Measure the content at the card's width without the scroll viewport's height cap.
        SummaryContent.Measure(new Size(width, double.PositiveInfinity));
        return SummaryContent.DesiredSize.Height <= height;
    }

    public void SetSummaryMode(bool summary)
    {
        ProgressBody.IsVisible = !summary;
        SummaryBody.IsVisible = summary;
    }
}

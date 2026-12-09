using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Glint.Windows;

public partial class RunView : UserControl
{
    private static readonly MarkdownStyle SummaryStyle = new()
    {
        FontSize = 15.625,
        Foreground = Brush.Parse("#ECF6FC"),
        Muted = Brush.Parse("#A1B4C7"),
        CodeForeground = Brush.Parse("#F0D19E"),
        CodeBackground = Brush.Parse("#182631"),
        LinkForeground = Brush.Parse("#92EEFA"),
    };

    private readonly DispatcherTimer _statusFade = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private string _nextStatus = "";
    private bool _animateStatus;

    public RunView()
    {
        InitializeComponent();
        _statusFade.Tick += (_, _) => FinishStatusFade();
    }

    public void Begin(string status)
    {
        _nextStatus = status;
        FinishStatusFade();
        StreamText.Text = "";
    }

    public void SetStatus(string status)
    {
        if (status == _nextStatus) return;
        _nextStatus = status;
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
        StatusLine.Text = _nextStatus;
        StatusLine.Opacity = 1;
    }

    public void SetStream(string stream) => StreamText.Text = stream;

    public void Pulse(double seconds) =>
        Halo.Opacity = 0.35 + 0.55 * (1 + Math.Sin(seconds * 4)) / 2;

    public void ShowSummary(string text, string label)
    {
        SummaryHost.Children.Clear();
        SummaryLabel.Text = label;
        SummaryHost.Children.Add(MarkdownRenderer.Render(text, SummaryStyle));
        SummaryBody.Offset = default;
    }

    public void SetSummaryMode(bool summary)
    {
        ProgressBody.IsVisible = ActivitySignal.IsVisible = !summary;
        SummaryBody.IsVisible = ReadySignal.IsVisible = summary;
    }
}

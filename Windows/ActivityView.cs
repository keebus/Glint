using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Glint.Services;

namespace Glint.Windows;

internal sealed class ActivityView : Expander
{
    private static readonly IBrush Muted = GlintTheme.Brush("ThemeMuted");
    private static readonly IBrush Success = GlintTheme.Brush("ThemeSuccess");
    private static readonly IBrush Warning = GlintTheme.Brush("ThemeWarning");
    private readonly RunActivity _activity;
    private readonly bool _showUpdates;
    private readonly StackPanel _rows = new() { Spacing = 8 };

    protected override Type StyleKeyOverride => typeof(Expander);

    public ActivityView(RunActivity activity, bool showUpdates = true)
    {
        _activity = activity;
        _showUpdates = showUpdates;
        Classes.Add("runActivity");
        IsExpanded = activity.IsExpanded;
        Content = new Border
        {
            BorderBrush = GlintTheme.Brush("ThemeBorder"),
            BorderThickness = new Thickness(1, 0, 0, 0),
            Margin = new Thickness(12, 0, 0, 0),
            Padding = new Thickness(12, 4, 8, 2),
            Child = _rows,
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsExpandedProperty) return;
            _activity.IsExpanded = IsExpanded;
            if (IsExpanded) RenderRows();
        };
        Refresh();
    }

    public void Refresh()
    {
        var steps = _activity.Entries.OfType<ToolActivity>().ToArray();
        int updates = _showUpdates ? _activity.Entries.Count(entry => entry is AssistantUpdate or SteeringUpdate) : 0;
        IsVisible = steps.Length + updates > 0;
        if (!IsVisible) return;
        var title = steps.Length switch { 0 => "", 1 => "1 action", _ => $"{steps.Length} actions" };
        if (updates > 0)
        {
            if (steps.Length > 0) title += " · ";
            title += updates == 1 ? "1 update" : $"{updates} updates";
        }
        int failed = steps.Count(step => step.State == ToolActivityState.Failed);
        if (failed > 0) title += $" · {failed} failed";
        var lastState = steps.LastOrDefault()?.State;
        if (lastState == ToolActivityState.Running) title += " · In progress";
        if (lastState == ToolActivityState.Interrupted) title += " · Interrupted";
        Header = title;
        if (IsExpanded) RenderRows();
    }

    private void RenderRows()
    {
        if (CopyableTextBlock.DeferRefresh(_rows, RenderRows)) return;
        _rows.Children.Clear();
        foreach (var entry in _activity.Entries)
        {
            if (entry is SteeringUpdate steering)
            {
                if (_showUpdates) _rows.Children.Add(MarkdownRenderer.Render($"❯ {steering.Text}", SessionText.Transcript));
                continue;
            }
            if (entry is AssistantUpdate update)
            {
                if (_showUpdates) _rows.Children.Add(MarkdownRenderer.RenderReply(update.Text, SessionText.Transcript));
                continue;
            }
            if (entry is not ToolActivity step) continue;

            var (mark, color, status) = step.State switch
            {
                ToolActivityState.Completed => ("✓", Success, "Completed"),
                ToolActivityState.Failed => ("!", Warning, "Failed"),
                ToolActivityState.Interrupted => ("■", Warning, "Interrupted"),
                _ => ("●", Muted, "In progress"),
            };
            var icon = new CopyableTextBlock { Text = mark, Foreground = color, FontSize = 13 };
            var label = new CopyableTextBlock
            {
                Text = step.Label,
                FontSize = 14,
                Foreground = GlintTheme.Brush("ThemeActionText"),
                TextWrapping = TextWrapping.Wrap,
            };
            Avalonia.Automation.AutomationProperties.SetName(label, $"{status}. {step.Label}");
            var text = new StackPanel { Spacing = 2, Children = { label } };
            if (!string.IsNullOrWhiteSpace(step.Detail))
                text.Children.Add(new CopyableTextBlock
                {
                    Text = step.Detail, FontSize = 13, Foreground = Muted, TextWrapping = TextWrapping.Wrap,
                });
            Grid.SetColumn(text, 1);
            _rows.Children.Add(new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("18,*"),
                Children = { icon, text },
            });
        }
    }
}

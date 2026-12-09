using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Glint.Services;

namespace Glint.Windows;

internal sealed class ActivityView : Expander
{
    private static readonly IBrush Muted = Brush.Parse("#A1B4C7");
    private static readonly IBrush Success = Brush.Parse("#82CDB1");
    private static readonly IBrush Warning = Brush.Parse("#F6BAA7");
    private readonly RunActivity _activity;
    private readonly StackPanel _rows = new() { Spacing = 8 };

    protected override Type StyleKeyOverride => typeof(Expander);

    public ActivityView(RunActivity activity)
    {
        _activity = activity;
        Classes.Add("runActivity");
        IsExpanded = activity.IsExpanded;
        Content = new Border
        {
            BorderBrush = Brush.Parse("#345365"),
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
        int count = _activity.Steps.Count;
        IsVisible = count > 0;
        if (count == 0) return;
        string title = count == 1 ? "1 action" : $"{count} actions";
        int failed = _activity.Steps.Count(step => step.State == ToolActivityState.Failed);
        if (failed > 0) title += $" · {failed} failed";
        if (_activity.Steps[^1].State == ToolActivityState.Running) title += " · In progress";
        if (_activity.Steps[^1].State == ToolActivityState.Interrupted) title += " · Interrupted";
        Header = title;
        if (IsExpanded) RenderRows();
    }

    private void RenderRows()
    {
        _rows.Children.Clear();
        foreach (var step in _activity.Steps)
        {
            var (mark, color, status) = step.State switch
            {
                ToolActivityState.Completed => ("✓", Success, "Completed"),
                ToolActivityState.Failed => ("!", Warning, "Failed"),
                ToolActivityState.Interrupted => ("■", Warning, "Interrupted"),
                _ => ("●", Muted, "In progress"),
            };
            var icon = new TextBlock { Text = mark, Foreground = color, FontSize = 13 };
            var label = new TextBlock
            {
                Text = step.Label,
                FontSize = 14,
                Foreground = Brush.Parse("#D9E7F1"),
                TextWrapping = TextWrapping.Wrap,
            };
            Avalonia.Automation.AutomationProperties.SetName(label, $"{status}. {step.Label}");
            var text = new StackPanel { Spacing = 2, Children = { label } };
            if (!string.IsNullOrWhiteSpace(step.Detail))
                text.Children.Add(new SelectableTextBlock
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

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Glint.Services;

namespace Glint.Windows;

internal partial class SettingsWindow
{
    private readonly Dictionary<GlintTheme.ColorField, (TextBox Input, Border Swatch, ColorPickerView Picker)> _appearanceColors = [];

    private void InitializeAppearance(AppearanceSettings? saved)
    {
        ThemePreset.ItemsSource = GlintTheme.Presets.Select(preset => preset.Name).ToArray();
        ThemePreset.SelectedIndex = GlintTheme.PresetIndex(saved?.Preset);

        foreach (var field in GlintTheme.Fields)
        {
            var label = new CopyableTextBlock { Text = field.Label, VerticalAlignment = VerticalAlignment.Center };
            var swatch = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1), BorderBrush = GlintTheme.Brush("ThemeSettingsBorder"),
            };
            var input = new TextBox { Width = 106, MaxLength = 7 };
            AutomationProperties.SetName(input, field.Label + " hex color");
            var picker = new ColorPickerView();
            var flyout = new Flyout
            {
                Content = picker,
                Placement = PlacementMode.BottomEdgeAlignedRight,
            };
            var swatchButton = new Button
            {
                Content = swatch,
                // The app-level button style supplies the CopyableCaption text
                // template; clear it so the Border is rendered as a color square.
                ContentTemplate = null,
                Flyout = flyout,
                Width = 26, Height = 26, MinWidth = 0, MinHeight = 0,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
            };
            swatchButton.Classes.Add("customContent");
            AutomationProperties.SetName(swatchButton, field.Label + " color");
            ToolTip.SetTip(swatchButton, "Choose " + field.Label.ToLowerInvariant() + " color");
            picker.ColorChanged += color => input.Text = GlintTheme.Hex(color);
            flyout.Opened += (_, _) =>
            {
                if (GlintTheme.TryParseColor(input.Text, out var color)) picker.SetColor(color);
                else if (swatch.Background is ISolidColorBrush brush) picker.SetColor(brush.Color);
            };
            Grid.SetColumn(swatchButton, 1);
            Grid.SetColumn(input, 2);
            ThemeColors.Children.Add(new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                ColumnSpacing = 8,
                Children = { label, swatchButton, input },
            });
            _appearanceColors.Add(field, (input, swatch, picker));
        }

        LoadAppearanceColors(saved);
        foreach (var (input, _, picker) in _appearanceColors.Values)
            input.TextChanged += (_, _) =>
            {
                if (GlintTheme.TryParseColor(input.Text, out var color) && color != picker.CurrentColor)
                    picker.SetColor(color);
                UpdateAppearancePreview();
            };
        ThemePreset.SelectionChanged += (_, _) => LoadAppearanceColors(new(SelectedPreset.Id));
    }

    private GlintTheme.Preset SelectedPreset => GlintTheme.Presets[Math.Max(0, ThemePreset.SelectedIndex)];

    private void OnResetColors(object? sender, RoutedEventArgs e) => LoadAppearanceColors(new(SelectedPreset.Id));

    private void LoadAppearanceColors(AppearanceSettings? settings)
    {
        var colors = GlintTheme.Resolve(settings);
        foreach (var (field, controls) in _appearanceColors)
            controls.Input.Text = GlintTheme.Hex(colors[field.Key]);
        UpdateAppearancePreview();
    }

    private AppearanceSettings ReadAppearance(bool validate)
    {
        var preset = SelectedPreset;
        var overrides = new Dictionary<string, string>();
        var presetColors = GlintTheme.Resolve(new(preset.Id));
        foreach (var (field, controls) in _appearanceColors)
        {
            if (GlintTheme.TryParseColor(controls.Input.Text, out var color))
            {
                if (color != presetColors[field.Key]) overrides.Add(field.Key, GlintTheme.Hex(color));
            }
            else if (validate)
                throw new InvalidDataException($"Enter a #RRGGBB color for {field.Label.ToLowerInvariant()}.");
        }
        return new(preset.Id, overrides.Count > 0 ? overrides : null);
    }

    private void UpdateAppearancePreview()
    {
        var colors = GlintTheme.Resolve(ReadAppearance(validate: false));
        foreach (var (field, controls) in _appearanceColors)
            controls.Swatch.Background = new SolidColorBrush(colors[field.Key]);

        ThemePreview.Background = new SolidColorBrush(colors["Background"]);
        ThemePreview.BorderBrush = new SolidColorBrush(colors["Border"]);
        PreviewTitle.Foreground = new SolidColorBrush(colors["Text"]);
        PreviewDetail.Foreground = new SolidColorBrush(colors["Muted"]);
        PreviewAccent.Background = new SolidColorBrush(colors["Accent"]);
        PreviewAccentText.Foreground = new SolidColorBrush(colors["Background"]);
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Glint.Windows;

/// <summary>
/// A compact HSV color picker: saturation/value square, hue bar and preview.
/// The hue is kept separately so dragging through gray/black does not lose it.
/// </summary>
internal sealed class ColorPickerView : UserControl
{
    private const double SquareWidth = 208;
    private const double SquareHeight = 144;
    private const double HueHeight = 20;
    private const double SquareThumbSize = 16;
    private const double HueThumbWidth = 8;
    private const double HueThumbHeight = 20;

    private readonly Border _hueFill;
    private readonly Border _squareThumb;
    private readonly Border _hueThumb;
    private readonly Border _preview;
    private readonly TextBlock _hexLabel;
    private readonly Grid _squareArea;
    private readonly Grid _hueArea;
    private double _hue;
    private double _saturation;
    private double _value;
    private IPointer? _squarePointer;
    private IPointer? _huePointer;

    internal event Action<Color>? ColorChanged;

    internal ColorPickerView()
    {
        _hueFill = new Border { CornerRadius = new CornerRadius(5) };

        _squareThumb = new Border
        {
            Width = SquareThumbSize,
            Height = SquareThumbSize,
            CornerRadius = new CornerRadius(SquareThumbSize / 2),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(2),
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            Child = new Border
            {
                Width = SquareThumbSize - 4,
                Height = SquareThumbSize - 4,
                CornerRadius = new CornerRadius((SquareThumbSize - 4) / 2),
                BorderBrush = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
                BorderThickness = new Thickness(1),
            },
        };

        var whiteToTransparent = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Colors.White, 0),
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 1),
            },
        };
        var transparentToBlack = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Colors.Transparent, 0),
                new GradientStop(Colors.Black, 1),
            },
        };

        var squareClip = new Border
        {
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            Child = new Grid
            {
                Children =
                {
                    _hueFill,
                    new Border { Background = whiteToTransparent },
                    new Border { Background = transparentToBlack },
                },
            },
        };
        _squareArea = new Grid
        {
            Width = SquareWidth,
            Height = SquareHeight,
            Background = Brushes.Transparent,
            Children =
            {
                squareClip,
                new Canvas { Children = { _squareThumb } },
            },
        };

        _hueThumb = new Border
        {
            Width = HueThumbWidth,
            Height = HueThumbHeight,
            CornerRadius = new CornerRadius(HueThumbWidth / 2),
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
        };
        var hueBar = new Border
        {
            Height = 14,
            CornerRadius = new CornerRadius(7),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromRgb(255, 0, 0), 0 / 6d),
                    new GradientStop(Color.FromRgb(255, 255, 0), 1 / 6d),
                    new GradientStop(Color.FromRgb(0, 255, 0), 2 / 6d),
                    new GradientStop(Color.FromRgb(0, 255, 255), 3 / 6d),
                    new GradientStop(Color.FromRgb(0, 0, 255), 4 / 6d),
                    new GradientStop(Color.FromRgb(255, 0, 255), 5 / 6d),
                    new GradientStop(Color.FromRgb(255, 0, 0), 1),
                },
            },
        };
        _hueArea = new Grid
        {
            Width = SquareWidth,
            Height = HueHeight,
            Background = Brushes.Transparent,
            Children =
            {
                hueBar,
                new Canvas { Children = { _hueThumb } },
            },
        };

        _preview = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = GlintTheme.Brush("ThemeSettingsBorder"),
        };
        _hexLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var summary = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _preview, _hexLabel },
        };

        Content = new StackPanel
        {
            Width = SquareWidth,
            Spacing = 8,
            Children = { _squareArea, _hueArea, summary },
        };

        Canvas.SetTop(_hueThumb, 0);
        _squareArea.PointerPressed += OnSquarePointerPressed;
        _squareArea.PointerMoved += OnSquarePointerMoved;
        _squareArea.PointerReleased += OnSquarePointerReleased;
        _squareArea.PointerCaptureLost += (_, e) =>
        {
            if (_squarePointer == e.Pointer) _squarePointer = null;
        };
        _hueArea.PointerPressed += OnHuePointerPressed;
        _hueArea.PointerMoved += OnHuePointerMoved;
        _hueArea.PointerReleased += OnHuePointerReleased;
        _hueArea.PointerCaptureLost += (_, e) =>
        {
            if (_huePointer == e.Pointer) _huePointer = null;
        };

        UpdateVisuals();
    }

    internal Color CurrentColor => FromHsv(_hue, _saturation, _value);

    internal void SetColor(Color color)
    {
        var (hue, saturation, value) = ToHsv(color);
        _saturation = saturation;
        _value = value;
        // Achromatic colors carry no hue: keep the current one so the thumb
        // does not jump when picking white, gray or black.
        if (saturation > 0.0001 && value > 0.0001) _hue = hue;
        UpdateVisuals();
    }

    private void UpdateVisuals()
    {
        var color = CurrentColor;
        _hueFill.Background = new SolidColorBrush(FromHsv(_hue, 1, 1));
        Canvas.SetLeft(_squareThumb, _saturation * SquareWidth - SquareThumbSize / 2);
        Canvas.SetTop(_squareThumb, (1 - _value) * SquareHeight - SquareThumbSize / 2);
        Canvas.SetLeft(_hueThumb, _hue / 360 * (SquareWidth - HueThumbWidth));
        _preview.Background = new SolidColorBrush(color);
        _hexLabel.Text = GlintTheme.Hex(color);
    }

    private void OnSquarePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_squareArea);
        if (!point.Properties.IsLeftButtonPressed) return;
        _squarePointer = e.Pointer;
        e.Pointer.Capture(_squareArea);
        SetSquare(point.Position);
        e.Handled = true;
    }

    private void OnSquarePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_squarePointer != e.Pointer) return;
        var point = e.GetCurrentPoint(_squareArea);
        if (!point.Properties.IsLeftButtonPressed) return;
        SetSquare(point.Position);
        e.Handled = true;
    }

    private void OnSquarePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_squarePointer != e.Pointer) return;
        _squarePointer = null;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnHuePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_hueArea);
        if (!point.Properties.IsLeftButtonPressed) return;
        _huePointer = e.Pointer;
        e.Pointer.Capture(_hueArea);
        SetHue(point.Position.X);
        e.Handled = true;
    }

    private void OnHuePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_huePointer != e.Pointer) return;
        var point = e.GetCurrentPoint(_hueArea);
        if (!point.Properties.IsLeftButtonPressed) return;
        SetHue(point.Position.X);
        e.Handled = true;
    }

    private void OnHuePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_huePointer != e.Pointer) return;
        _huePointer = null;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void SetSquare(Point point)
    {
        var saturation = Math.Clamp(point.X / SquareWidth, 0, 1);
        var value = 1 - Math.Clamp(point.Y / SquareHeight, 0, 1);
        if (Math.Abs(saturation - _saturation) < 0.00001 && Math.Abs(value - _value) < 0.00001) return;
        _saturation = saturation;
        _value = value;
        UpdateFromUser();
    }

    private void SetHue(double x)
    {
        var hue = Math.Clamp(x / SquareWidth, 0, 1) * 360;
        if (Math.Abs(hue - _hue) < 0.00001) return;
        _hue = hue;
        UpdateFromUser();
    }

    private void UpdateFromUser()
    {
        UpdateVisuals();
        ColorChanged?.Invoke(CurrentColor);
    }

    private static (double Hue, double Saturation, double Value) ToHsv(Color color)
    {
        double r = color.R / 255d, g = color.G / 255d, b = color.B / 255d;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var hue = 0d;
        if (delta > 0)
        {
            if (max == r) hue = 60 * (((g - b) / delta) % 6);
            else if (max == g) hue = 60 * ((b - r) / delta + 2);
            else hue = 60 * ((r - g) / delta + 4);
            if (hue < 0) hue += 360;
        }
        var saturation = max <= 0 ? 0 : delta / max;
        return (hue, saturation, max);
    }

    private static Color FromHsv(double hue, double saturation, double value)
    {
        hue = (hue % 360 + 360) % 360;
        saturation = Math.Clamp(saturation, 0, 1);
        value = Math.Clamp(value, 0, 1);
        var chroma = value * saturation;
        var x = chroma * (1 - Math.Abs(hue / 60 % 2 - 1));
        var m = value - chroma;
        double r, g, b;
        if (hue < 60) (r, g, b) = (chroma, x, 0);
        else if (hue < 120) (r, g, b) = (x, chroma, 0);
        else if (hue < 180) (r, g, b) = (0, chroma, x);
        else if (hue < 240) (r, g, b) = (0, x, chroma);
        else if (hue < 300) (r, g, b) = (x, 0, chroma);
        else (r, g, b) = (chroma, 0, x);
        static byte Channel(double channel) => (byte)Math.Clamp(Math.Round(channel * 255), 0, 255);
        return Color.FromRgb(Channel(r + m), Channel(g + m), Channel(b + m));
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using SkiaSharp;
using static Glint.Services.ComputerUse;

namespace Glint.Services;

internal sealed class DexterDesktop : IDisposable
{
    private static readonly (int Width, int Height)[] TrainingSizes = [(1366, 768), (1280, 800), (1512, 982), (1024, 768)];
    private readonly bool _mac = OperatingSystem.IsMacOS();
    private readonly string? _window;
    private readonly Screenshot _target;
    private readonly SKBitmap _view;
    private readonly SKBitmap? _windowsPixels;
    private readonly byte[]? _windowsBuffer;
    private readonly SKCanvas _canvas;
    private readonly SKPaint _sampling = new() { FilterQuality = SKFilterQuality.Low };
    private readonly SKRect _content;
    private readonly PointerButton _left = new(MouseButton.Left);
    private readonly PointerButton _right = new(MouseButton.Right);
    private ScreenPoint? _lastPoint;
    private double _scrollRemainder;
    private double _lastScroll;

    internal int Width => _view.Width;
    internal int Height => _view.Height;

    internal DexterDesktop(string? window)
    {
        _window = window;
        _target = CaptureWindow();
        double aspect = (double)_target.ScreenWidth / _target.ScreenHeight;
        var (width, height) = TrainingSizes.MinBy(size => Math.Abs(Math.Log(aspect * size.Height / size.Width)));
        double scale = Math.Min((double)width / _target.ScreenWidth, (double)height / _target.ScreenHeight);
        var contentWidth = (float)(_target.ScreenWidth * scale);
        var contentHeight = (float)(_target.ScreenHeight * scale);
        _content = SKRect.Create((width - contentWidth) / 2, (height - contentHeight) / 2, contentWidth, contentHeight);
        _view = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        _canvas = new SKCanvas(_view);
        if (!_mac)
        {
            _windowsPixels = new SKBitmap(_target.ScreenWidth, _target.ScreenHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
            _windowsBuffer = new byte[checked(_target.ScreenWidth * _target.ScreenHeight * 4)];
        }
    }

    private Screenshot CaptureWindow() => _mac ? MacComputerUse.Capture(1600, _window, foreground: _window is null)
        : _window is null ? CaptureForegroundWindow(1600) : ComputerUse.CaptureWindow(_window, 1600);

    internal byte[] Frame()
    {
        _canvas.Clear(SKColors.Black);
        if (_windowsPixels is { } pixels)
        {
            var raw = CapturePixels(_target.OriginX, _target.OriginY, pixels.Width, pixels.Height, _windowsBuffer);
            Marshal.Copy(raw, 0, pixels.GetPixels(), raw.Length);
            pixels.NotifyPixelsChanged();
            _canvas.DrawBitmap(pixels, _content, _sampling);
        }
        else
        {
            var shot = MacComputerUse.Capture(1600, x: _target.OriginX, y: _target.OriginY,
                width: _target.ScreenWidth, height: _target.ScreenHeight);
            if (shot.OriginX != _target.OriginX || shot.OriginY != _target.OriginY ||
                shot.ScreenWidth != _target.ScreenWidth || shot.ScreenHeight != _target.ScreenHeight)
                throw new InvalidOperationException("The desktop layout changed during the Dexter gesture.");
            using var pixelsFromMac = SKBitmap.Decode(shot.Png)
                ?? throw new InvalidDataException("Could not read the desktop capture.");
            _canvas.DrawBitmap(pixelsFromMac, _content, _sampling);
        }

        using var encoded = _view.Encode(SKEncodedImageFormat.Jpeg, 80)
            ?? throw new InvalidDataException("Could not encode the Dexter frame.");
        return encoded.ToArray();
    }

    internal double[] CursorState()
    {
        var (x, y) = _mac ? MacComputerUse.CursorPosition() : CursorPosition();
        double horizontal = Math.Clamp((double)(x - _target.OriginX) / _target.ScreenWidth, 0, 1);
        double vertical = Math.Clamp((double)(y - _target.OriginY) / _target.ScreenHeight, 0, 1);
        double scroll = _lastScroll;
        _lastScroll = 0;
        return [(_content.Left + horizontal * _content.Width) / Width,
            (_content.Top + vertical * _content.Height) / Height,
            _left.Pressed ? 1 : 0, _right.Pressed ? 1 : 0, scroll];
    }

    internal void Apply(double[] row, double buttonThreshold, double scrollThreshold, double scrollGain)
    {
        double x = (row[0] * Width - _content.Left) / _content.Width;
        double y = (row[1] * Height - _content.Top) / _content.Height;
        bool left = row[2] > buttonThreshold, right = row[3] > buttonThreshold;
        bool scroll = Math.Abs(row[4]) >= scrollThreshold;
        bool releasing = (_left.Pressed && !left) || (_right.Pressed && !right);
        if (releasing && _lastPoint is { } heldPoint)
        {
            if (!left) SetButton(_left, heldPoint, false);
            if (!right) SetButton(_right, heldPoint, false);
            // The release belongs to the last drag/click point.
            return;
        }

        if (x is < 0 or > 1 || y is < 0 or > 1) return; // padding around the captured window
        var point = new ScreenPoint(_target.OriginX + Math.Min((int)Math.Round(x * _target.ScreenWidth), _target.ScreenWidth - 1),
            _target.OriginY + Math.Min((int)Math.Round(y * _target.ScreenHeight), _target.ScreenHeight - 1));
        if (point != _lastPoint)
        {
            var held = _left.Pressed ? _left : _right.Pressed ? _right : null;
            if (_mac) MacComputerUse.MovePointer(point, held?.Button, held?.ClickCount ?? 0);
            else MoveMouse(point.X, point.Y);
            _lastPoint = point;
        }

        SetButton(_left, point, left);
        SetButton(_right, point, right);
        if (!scroll) return;
        _lastScroll = Math.Clamp(row[4], -1, 1);
        _scrollRemainder += _lastScroll * scrollGain;
        int ticks = (int)_scrollRemainder;
        _scrollRemainder -= ticks;
        if (ticks == 0) return;
        string direction = ticks > 0 ? "up" : "down";
        if (_mac) MacComputerUse.Scroll(null, direction, Math.Abs(ticks));
        else Scroll(null, null, direction, Math.Abs(ticks));
    }

    private void SetButton(PointerButton button, ScreenPoint point, bool pressed)
    {
        if (button.Pressed == pressed) return;
        if (pressed)
        {
            long now = Stopwatch.GetTimestamp();
            bool repeat = button.LastPress != 0 && Stopwatch.GetElapsedTime(button.LastPress, now).TotalMilliseconds < 300 &&
                Math.Abs(point.X - button.LastPressPoint.X) <= 4 && Math.Abs(point.Y - button.LastPressPoint.Y) <= 4;
            button.ClickCount = repeat ? 2 : 1;
            button.LastPress = repeat ? 0 : now;
            button.LastPressPoint = point;
        }
        if (_mac) MacComputerUse.SetMouseButton(point, button.Button, pressed, button.ClickCount);
        else SetMouseButton(button.Button, pressed);
        button.Pressed = pressed;
    }

    internal void ReleaseButtons()
    {
        if (_lastPoint is not { } point) return;
        try { SetButton(_left, point, false); }
        finally { SetButton(_right, point, false); }
    }

    public void Dispose()
    {
        try { ReleaseButtons(); }
        finally
        {
            _canvas.Dispose();
            _sampling.Dispose();
            _view.Dispose();
            _windowsPixels?.Dispose();
        }
    }

    private sealed class PointerButton(MouseButton button)
    {
        internal MouseButton Button { get; } = button;
        internal bool Pressed { get; set; }
        internal long LastPress { get; set; }
        internal ScreenPoint LastPressPoint { get; set; }
        internal int ClickCount { get; set; }
    }
}

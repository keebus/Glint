using System.Runtime.InteropServices;
using Glint.Services;
using SkiaSharp;

namespace Glint.Windows;

// The click-through layered window keeps the shadow outside the session's input area.
internal sealed class SessionShadow : IDisposable
{
    private const string ClassName = "GlintSessionShadow";
    private const uint ShowWindowFlag = 0x0040;

    private static readonly NativeMethods.WndProcDelegate WindowProc = NativeMethods.DefWindowProcW;
    private static bool _classRegistered;

    private IntPtr _window;
    private (int Width, int Height, double Scale) _rendered;

    public void Update(IntPtr session, double scale)
    {
        if (!NativeMethods.GetWindowRect(session, out var bounds)) return;

        int width = bounds.Right - bounds.Left;
        int height = bounds.Bottom - bounds.Top;
        if (width <= 0 || height <= 0) return;
        if (_window == IntPtr.Zero && !CreateWindow()) return;

        int margin = (int)Math.Ceiling(26 * scale);
        var position = new NativeMethods.POINT { X = bounds.Left - margin, Y = bounds.Top - margin };
        if (_rendered != (width, height, scale))
        {
            if (!Draw(position, width, height, margin, scale)) return;
            _rendered = (width, height, scale);
        }

        NativeMethods.SetWindowPos(_window, session, position.X, position.Y, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | ShowWindowFlag);
    }

    private bool CreateWindow()
    {
        var instance = NativeMethods.GetModuleHandle(null);
        if (!_classRegistered)
        {
            var windowClass = new NativeMethods.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                lpfnWndProc = WindowProc,
                hInstance = instance,
                lpszClassName = ClassName,
            };
            if (NativeMethods.RegisterClassExW(ref windowClass) == 0) return false;
            _classRegistered = true;
        }

        _window = NativeMethods.CreateWindowExW(
            NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOPMOST |
            NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW,
            ClassName, "", NativeMethods.WS_POPUP, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (_window == IntPtr.Zero) return false;
        if (NativeMethods.SetWindowDisplayAffinity(_window, NativeMethods.WDA_EXCLUDEFROMCAPTURE)) return true;

        Dispose();
        return false;
    }

    private bool Draw(NativeMethods.POINT position, int width, int height, int margin, double scale)
    {
        var size = new NativeMethods.SIZE { cx = width + 2 * margin, cy = height + 2 * margin };
        var info = new SKImageInfo(size.cx, size.cy, SKColorType.Bgra8888, SKAlphaType.Premul);
        var header = new NativeMethods.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
            biWidth = size.cx,
            biHeight = -size.cy,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = NativeMethods.BI_RGB,
        };
        var screen = NativeMethods.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return false;
        var bitmap = IntPtr.Zero;
        var memory = IntPtr.Zero;
        try
        {
            bitmap = NativeMethods.CreateDIBSection(screen, ref header, NativeMethods.DIB_RGB_COLORS,
                out var pixels, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero) return false;

            using (var surface = SKSurface.Create(info, pixels, info.RowBytes))
            {
                if (surface is null) return false;
                var radius = (float)(SessionWindow.SurfaceCornerRadius * scale);
                using var card = new SKRoundRect(new SKRect(margin, margin, margin + width, margin + height),
                    radius, radius);
                var sigma = (float)(6 * scale);
                using var filter = SKImageFilter.CreateDropShadowOnly(0, sigma, sigma, sigma,
                    new SKColor(0, 0, 0, 153));
                using var paint = new SKPaint { IsAntialias = true, ImageFilter = filter };
                surface.Canvas.Clear(SKColors.Transparent);
                surface.Canvas.ClipRoundRect(card, SKClipOperation.Difference, antialias: true);
                surface.Canvas.DrawRoundRect(card, paint);
                surface.Canvas.Flush();
            }

            memory = NativeMethods.CreateCompatibleDC(screen);
            if (memory == IntPtr.Zero) return false;
            NativeMethods.SelectObject(memory, bitmap);
            var source = new NativeMethods.POINT();
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AC_SRC_OVER,
                SourceConstantAlpha = 255,
                AlphaFormat = NativeMethods.AC_SRC_ALPHA,
            };
            return NativeMethods.UpdateLayeredWindow(_window, screen, ref position, ref size, memory,
                ref source, 0, ref blend, NativeMethods.ULW_ALPHA);
        }
        finally
        {
            if (memory != IntPtr.Zero) NativeMethods.DeleteDC(memory);
            if (bitmap != IntPtr.Zero) NativeMethods.DeleteObject(bitmap);
            NativeMethods.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    public void Dispose()
    {
        if (_window == IntPtr.Zero) return;
        NativeMethods.DestroyWindow(_window);
        _window = IntPtr.Zero;
        _rendered = default;
    }
}

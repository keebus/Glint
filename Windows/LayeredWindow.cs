using System.Runtime.InteropServices;
using Glint.Services;
using SkiaSharp;

namespace Glint.Windows;

// Windows copies the pixels during UpdateLayeredWindow. Draw directly into the
// temporary DIB, then release it, even when the window stays visible.
internal static class LayeredWindow
{
    internal static bool Draw(IntPtr window, NativeMethods.POINT position, int width, int height,
        Action<SKCanvas> paint)
    {
        if (width <= 0 || height <= 0 || (long)width * height > int.MaxValue / 4) return false;
        var size = new NativeMethods.SIZE { cx = width, cy = height };
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var header = new NativeMethods.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height,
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
            if (bitmap == IntPtr.Zero || pixels == IntPtr.Zero) return false;
            using (var surface = SKSurface.Create(info, pixels, info.RowBytes))
            {
                if (surface is null) return false;
                surface.Canvas.Clear(SKColors.Transparent);
                paint(surface.Canvas);
                surface.Canvas.Flush();
            }
            memory = NativeMethods.CreateCompatibleDC(screen);
            if (memory == IntPtr.Zero || NativeMethods.SelectObject(memory, bitmap) == IntPtr.Zero) return false;
            var source = new NativeMethods.POINT();
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AC_SRC_OVER,
                SourceConstantAlpha = 255,
                AlphaFormat = NativeMethods.AC_SRC_ALPHA,
            };
            return NativeMethods.UpdateLayeredWindow(window, screen, ref position, ref size, memory,
                ref source, 0, ref blend, NativeMethods.ULW_ALPHA);
        }
        finally
        {
            if (memory != IntPtr.Zero) NativeMethods.DeleteDC(memory);
            if (bitmap != IntPtr.Zero) NativeMethods.DeleteObject(bitmap);
            NativeMethods.ReleaseDC(IntPtr.Zero, screen);
        }
    }
}

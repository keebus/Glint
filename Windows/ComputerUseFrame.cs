using System.Runtime.InteropServices;
using Avalonia;
using Glint.Services;
using SkiaSharp;

namespace Glint.Windows;

/// <summary>
/// The thick blue frame drawn around the whole virtual desktop while the agent
/// is using the computer (ChatGPT-style). It's a raw Win32 layered window
/// rather than an Avalonia one, because it must be completely invisible to the
/// rest of the system: WS_EX_TRANSPARENT makes every click pass through,
/// WS_EX_NOACTIVATE + SW_SHOWNOACTIVATE keep it from ever stealing focus from
/// the window the agent works in, WS_EX_TOOLWINDOW keeps it out of the taskbar
/// and Alt-Tab, and WDA_EXCLUDEFROMCAPTURE keeps it out of the agent's own
/// screenshots. UpdateLayeredWindow paints the rounded frame in one shot with
/// per-pixel alpha. Touch only from the UI thread.
/// </summary>
internal sealed class ComputerUseFrame
{
    private const string ClassName = "GlintComputerUseFrame";

    // Frame geometry in DIPs, scaled by the monitor DPI so the frame looks
    // equally thick on every display.
    private const double ThicknessDip = 12;
    private const double CornerRadiusDip = 24;

    private static readonly NativeMethods.WndProcDelegate WindowProc = NativeMethods.DefWindowProcW;
    private static bool _classRegistered;
    private IntPtr _hwnd;
    private (PixelRect Bounds, int Thickness, int Radius) _drawn;

    /// <summary>Draw once per desktop geometry. Moving a secondary monitor may change only the origin.</summary>
    public bool Show()
    {
        var vs = NativeMethods.GetVirtualScreen();
        if (vs.Width <= 0 || vs.Height <= 0) return false;
        if (_hwnd == IntPtr.Zero && !CreateWindow()) return false;
        uint dpi = NativeMethods.GetMonitorDpi(vs.X, vs.Y);
        int thickness = Math.Max(6, (int)Math.Round(ThicknessDip * dpi / 96.0));
        int radius = Math.Max(thickness, (int)Math.Round(CornerRadiusDip * dpi / 96.0));
        if (_drawn == (vs, thickness, radius)) return true;

        var position = new NativeMethods.POINT { X = vs.X, Y = vs.Y };
        if (!LayeredWindow.Draw(_hwnd, position, vs.Width, vs.Height,
                canvas => PaintFrame(canvas, vs.Width, vs.Height, thickness, radius)))
            return false;

        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        _drawn = (vs, thickness, radius);
        return true;
    }

    internal static void PaintFrame(SKCanvas canvas, int width, int height, int thickness, int radius)
    {
        using var paint = new SKPaint
        {
            IsAntialias = true, Color = new SKColor(0x3B, 0x82, 0xF6, 235),
            Style = SKPaintStyle.Stroke, StrokeWidth = thickness,
        };
        float inset = thickness / 2f;
        canvas.DrawRoundRect(new SKRect(inset, inset, width - inset, height - inset),
            radius - inset, radius - inset, paint);
    }

    public void Hide()
    {
        if (_hwnd == IntPtr.Zero) return;
        NativeMethods.DestroyWindow(_hwnd);
        _hwnd = IntPtr.Zero;
        _drawn = default;
    }

    private bool CreateWindow()
    {
        var hInstance = NativeMethods.GetModuleHandle(null);

        var wc = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            lpfnWndProc = WindowProc,
            hInstance = hInstance,
            lpszClassName = ClassName,
        };
        if (!_classRegistered && NativeMethods.RegisterClassExW(ref wc) == 0) return false;
        _classRegistered = true;

        _hwnd = NativeMethods.CreateWindowExW(
            NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT |
            NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW |
            NativeMethods.WS_EX_NOACTIVATE,
            ClassName, "", NativeMethods.WS_POPUP,
            0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) return false;

        // The agent must never see its own indicator in a screenshot.
        if (NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE)) return true;
        Hide();
        return false;
    }
}

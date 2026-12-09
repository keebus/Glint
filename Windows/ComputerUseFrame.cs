using System.Runtime.InteropServices;
using Avalonia;
using Glint.Services;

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

    // ChatGPT-ish blue (BGRA order for the DIB), very slightly translucent.
    private const byte BlueR = 0x3B, BlueG = 0x82, BlueB = 0xF6;
    private const byte FrameAlpha = 235;

    private IntPtr _hwnd;
    private IntPtr _hBitmap;   // DIB section holding the frame pixels
    private IntPtr _bits;      // raw pointer to the DIB's 32bpp BGRA buffer
    private int _bmpW, _bmpH;
    private byte[]? _pixels;   // scratch buffer, reused while the size holds

    // Geometry of the currently drawn frame — Show() is called on every
    // computer tool call and must not repaint (and memset the whole
    // virtual desktop) when nothing changed.
    private int _drawnW, _drawnH, _drawnThickness;

    // Root reference so the delegate is not collected by the GC.
    private NativeMethods.WndProcDelegate? _wndProcRef;

    /// <summary>True while the frame is drawn.</summary>
    public bool Visible { get; private set; }

    /// <summary>Draws the frame around the virtual desktop. Idempotent.</summary>
    public void Show()
    {
        var vs = NativeMethods.GetVirtualScreen();
        if (vs.Width <= 0 || vs.Height <= 0) return;

        if (_hwnd == IntPtr.Zero && !CreateWindow()) return;

        // Frame thickness follows the DPI of the monitor the desktop starts on.
        uint dpi = NativeMethods.GetMonitorDpi(vs.X, vs.Y);
        int thickness = Math.Max(6, (int)Math.Round(ThicknessDip * dpi / 96.0));
        int radius = Math.Max(thickness, (int)Math.Round(CornerRadiusDip * dpi / 96.0));

        // Already framed at this geometry — every computer tool call would
        // otherwise repaint (and memset) the whole virtual desktop.
        if (Visible && _drawnW == vs.Width && _drawnH == vs.Height && _drawnThickness == thickness)
            return;

        if (!RenderFrame(vs, thickness, radius)) return;

        var dst = new NativeMethods.POINT { X = vs.X, Y = vs.Y };
        var size = new NativeMethods.SIZE { cx = vs.Width, cy = vs.Height };
        var src = new NativeMethods.POINT();
        var blend = new NativeMethods.BLENDFUNCTION
        {
            BlendOp = NativeMethods.AC_SRC_OVER,
            BlendFlags = 0,
            SourceConstantAlpha = 255,
            AlphaFormat = NativeMethods.AC_SRC_ALPHA,
        };

        IntPtr hdcScreen = NativeMethods.GetDC(IntPtr.Zero);
        IntPtr hdcMem = NativeMethods.CreateCompatibleDC(hdcScreen);
        NativeMethods.SelectObject(hdcMem, _hBitmap);
        NativeMethods.UpdateLayeredWindow(
            _hwnd, hdcScreen, ref dst, ref size, hdcMem, ref src, 0, ref blend, NativeMethods.ULW_ALPHA);
        NativeMethods.DeleteDC(hdcMem);
        NativeMethods.ReleaseDC(IntPtr.Zero, hdcScreen);

        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        Visible = true;
        _drawnW = vs.Width;
        _drawnH = vs.Height;
        _drawnThickness = thickness;
    }

    /// <summary>Removes the frame. Idempotent.</summary>
    public void Hide()
    {
        if (_hwnd != IntPtr.Zero)
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        Visible = false;
    }

    private bool CreateWindow()
    {
        var hInstance = NativeMethods.GetModuleHandle(null);

        var wc = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            lpfnWndProc = _wndProcRef = WndProc,
            hInstance = hInstance,
            lpszClassName = ClassName,
        };
        NativeMethods.RegisterClassExW(ref wc); // 0 when already registered — harmless

        _hwnd = NativeMethods.CreateWindowExW(
            NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT |
            NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW |
            NativeMethods.WS_EX_NOACTIVATE,
            ClassName, "", NativeMethods.WS_POPUP,
            0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) return false;

        // The agent must never see its own indicator in a screenshot.
        NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        return true;
    }

    /// <summary>
    /// Renders the rounded frame into the DIB section (recreating it when the
    /// virtual desktop changes size) and leaves the pixels ready for
    /// UpdateLayeredWindow.
    /// </summary>
    private bool RenderFrame(PixelRect vs, int thickness, int radius)
    {
        if (_hBitmap != IntPtr.Zero && (_bmpW != vs.Width || _bmpH != vs.Height))
        {
            NativeMethods.DeleteObject(_hBitmap);
            _hBitmap = IntPtr.Zero;
        }

        if (_hBitmap == IntPtr.Zero)
        {
            var bmi = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = vs.Width,
                biHeight = -vs.Height, // top-down: buffer row 0 is the top edge
                biPlanes = 1,
                biBitCount = 32,
                biCompression = NativeMethods.BI_RGB,
            };
            IntPtr hdc = NativeMethods.GetDC(IntPtr.Zero);
            _hBitmap = NativeMethods.CreateDIBSection(hdc, ref bmi, NativeMethods.DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
            NativeMethods.ReleaseDC(IntPtr.Zero, hdc);
            if (_hBitmap == IntPtr.Zero) return false;
            _bmpW = vs.Width;
            _bmpH = vs.Height;
            _pixels = null;
        }

        int len = vs.Width * vs.Height * 4;
        if (_pixels is null || _pixels.Length != len) _pixels = new byte[len];
        else Array.Clear(_pixels, 0, len);

        FillFrame(_pixels, vs.Width, vs.Height, thickness, radius);
        Marshal.Copy(_pixels, 0, _bits, len);
        return true;
    }

    /// <summary>
    /// Paints a rounded-corner ring of <paramref name="thickness"/> px around
    /// the screen edge into a 32bpp BGRA buffer; 2×2 supersampling keeps the
    /// corners smooth. Everything inside the ring stays fully transparent.
    /// </summary>
    private static void FillFrame(byte[] pixels, int w, int h, int thickness, int radius)
    {
        const double quarter = 255.0 / 4;
        double rIn = Math.Max(0, radius - thickness);
        int edge = thickness + 2; // only pixels this close to an edge can be frame

        for (int y = 0; y < h; y++)
        {
            bool nearTopBottom = y < edge || y >= h - edge;
            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                if (!nearTopBottom && x >= edge && x < w - edge) continue; // interior

                double coverage = 0;
                for (int sy = 0; sy < 2; sy++)
                {
                    double py = y + 0.25 + sy * 0.5;
                    for (int sx = 0; sx < 2; sx++)
                    {
                        double px = x + 0.25 + sx * 0.5;
                        if (InRoundedRect(px, py, 0, 0, w, h, radius) &&
                            !InRoundedRect(px, py, thickness, thickness, w - 2 * thickness, h - 2 * thickness, rIn))
                            coverage += quarter;
                    }
                }
                if (coverage <= 0) continue;

                int i = row + x * 4;
                pixels[i] = BlueB;
                pixels[i + 1] = BlueG;
                pixels[i + 2] = BlueR;
                pixels[i + 3] = (byte)(coverage * FrameAlpha / 255.0);
            }
        }
    }

    /// <summary>Point-in-rounded-rectangle test (the rectangle spans [l, l+w) × [t, t+h)).</summary>
    private static bool InRoundedRect(double x, double y, double l, double t, double w, double h, double r)
    {
        if (x < l || y < t || x > l + w || y > t + h) return false;
        double dx = Math.Max(Math.Max(l + r - x, x - (l + w - r)), 0);
        double dy = Math.Max(Math.Max(t + r - y, y - (t + h - r)), 0);
        return dx <= 0 || dy <= 0 || dx * dx + dy * dy <= r * r;
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        => NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Glint.Services;

namespace Glint.Windows;

/// <summary>
/// DPI-correct window placement. Window.Position is in physical pixels while
/// Width/Height are DIPs, so we show first, measure the real (physical) size
/// and snap to the final position.
/// </summary>
internal static class WindowPlacement
{
    public static void PresentTopCenter(this Window window, int topOffsetPx)
    {
        var wa = NativeMethods.GetWorkArea();
        window.Position = new PixelPoint(
            wa.X + Center(wa.Width, (int)window.Width),
            wa.Y + topOffsetPx);
        window.Show();
        if (TryGetPhysicalSize(window, out int w, out _))
            window.Position = new PixelPoint(wa.X + Center(wa.Width, w), wa.Y + topOffsetPx);
    }

    public static void PresentWorkAreaCenter(this Window window)
    {
        var wa = NativeMethods.GetWorkArea();
        window.Position = new PixelPoint(
            wa.X + Center(wa.Width, (int)window.Width),
            wa.Y + Center(wa.Height, (int)window.Height));
        window.Show();
        if (TryGetPhysicalSize(window, out int w, out int h))
            window.Position = new PixelPoint(
                wa.X + Center(wa.Width, w),
                wa.Y + Center(wa.Height, h));
    }

    private static int Center(int span, int size) => Math.Max(0, (span - size) / 2);

    /// <summary>
    /// Focus cue: brightens the window's root border while the window is the
    /// activated one and restores the idle border on deactivation — at a glance
    /// it's clear which Glint window owns the keyboard (and thus which keys
    /// reach it, e.g. Esc/↵ on the top window).
    /// </summary>
    public static void GlowBorderWhenActive(this Window window, Border root)
    {
        var idle = root.BorderBrush ?? Brushes.Transparent;
        var focused = Brush.Parse("#66FFFFFF");
        window.Activated += (_, _) => root.BorderBrush = focused;
        window.Deactivated += (_, _) => root.BorderBrush = idle;
    }

    /// <summary>
    /// Marks the window as excluded from screen captures, so Glint's own UI
    /// (prompt bar, progress overlay, session window) never shows up in the
    /// screenshots the computer-use agent takes. Idempotent.
    /// </summary>
    public static void ExcludeFromCapture(this Window window)
    {
        if (window.TryGetPlatformHandle() is { } handle)
            NativeMethods.SetWindowDisplayAffinity(handle.Handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    private static bool TryGetPhysicalSize(Window window, out int width, out int height)
    {
        width = height = 0;
        if (window.TryGetPlatformHandle() is not { } handle) return false;
        if (!NativeMethods.GetWindowRect(handle.Handle, out var rect)) return false;
        width = rect.Right - rect.Left;
        height = rect.Bottom - rect.Top;
        return true;
    }
}

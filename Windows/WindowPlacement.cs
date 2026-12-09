using Avalonia.Controls;
using Glint.Services;

namespace Glint.Windows;

internal static class WindowPlacement
{
    /// <summary>
    /// Marks the window as excluded from screen captures, so Glint's own UI
    /// (including its active session) never shows up in the
    /// screenshots the computer-use agent takes. Idempotent.
    /// </summary>
    public static void ExcludeFromCapture(this Window window)
    {
        if (OperatingSystem.IsWindows() && window.TryGetPlatformHandle() is { } handle)
            NativeMethods.SetWindowDisplayAffinity(handle.Handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }
}

using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Glint.Services;

namespace Glint;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Single instance: a second launch exits immediately.
        using var instance = new Mutex(false, "Glint.SingleInstance", out bool isNew);
        if (!isNew) return;

        // Physical-pixel DPI awareness (Per-Monitor V2) up front: screenshots,
        // mouse coordinates and window rects must all live in the same space,
        // and screen captures must not be DPI-virtualized. Avalonia would set
        // this anyway; doing it first keeps the computer-use tooling honest.
        // Fails silently if the process is already DPI-aware.
        SetProcessDpiAwarenessContext(new IntPtr(-4)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2

        // Optional CLI argument: a starting directory for the agent.
        BuiltinTools.Configure(args);

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr valueContext);

    private static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new FontManagerOptions
            {
                // Emoji aren't in Segoe UI; route them to Segoe UI Emoji so
                // they render in color instead of showing as boxes or plain
                // outlines. Verified: normal glyphs (arrows, box drawing,
                // CJK) keep their Segoe UI / system rendering.
                FontFallbacks = new[]
                {
                    new FontFallback { FontFamily = new FontFamily("Segoe UI Emoji") },
                },
            });
}
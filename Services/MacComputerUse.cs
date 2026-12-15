using System.Diagnostics;
using System.Runtime.InteropServices;
using Computer = Glint.Services.ComputerUse;
using MouseButton = Glint.Services.ComputerUse.MouseButton;
using ScreenPoint = Glint.Services.ComputerUse.ScreenPoint;

namespace Glint.Services;

internal static class MacComputerUse
{
    private const string NativeLibrary = "libGlintMac.dylib";
    private const int Move = 0, Down = 1, Up = 2, Drag = 3;
    private const ulong Shift = 1 << 17, Control = 1 << 18, Option = 1 << 19, Command = 1 << 20;

    private static readonly Dictionary<string, ushort> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a"] = 0, ["s"] = 1, ["d"] = 2, ["f"] = 3, ["h"] = 4, ["g"] = 5, ["z"] = 6, ["x"] = 7,
        ["c"] = 8, ["v"] = 9, ["b"] = 11, ["q"] = 12, ["w"] = 13, ["e"] = 14, ["r"] = 15, ["y"] = 16,
        ["t"] = 17, ["1"] = 18, ["2"] = 19, ["3"] = 20, ["4"] = 21, ["6"] = 22, ["5"] = 23, ["="] = 24,
        ["9"] = 25, ["7"] = 26, ["-"] = 27, ["8"] = 28, ["0"] = 29, ["]"] = 30, ["o"] = 31, ["u"] = 32,
        ["["] = 33, ["i"] = 34, ["p"] = 35, ["enter"] = 36, ["return"] = 36, ["l"] = 37, ["j"] = 38,
        ["'"] = 39, ["k"] = 40, [";"] = 41, ["\\"] = 42, [","] = 43, ["/"] = 44, ["n"] = 45,
        ["m"] = 46, ["."] = 47, ["tab"] = 48, ["space"] = 49, ["`"] = 50, ["backspace"] = 51,
        ["esc"] = 53, ["escape"] = 53, ["cmd"] = 55, ["command"] = 55, ["shift"] = 56, ["capslock"] = 57,
        ["alt"] = 58, ["option"] = 58, ["ctrl"] = 59, ["control"] = 59,
        ["f1"] = 122, ["f2"] = 120, ["f3"] = 99, ["f4"] = 118, ["f5"] = 96, ["f6"] = 97,
        ["f7"] = 98, ["f8"] = 100, ["f9"] = 101, ["f10"] = 109, ["f11"] = 103, ["f12"] = 111,
        ["home"] = 115, ["pageup"] = 116, ["delete"] = 117, ["end"] = 119, ["pagedown"] = 121,
        ["left"] = 123, ["right"] = 124, ["down"] = 125, ["up"] = 126,
    };

    internal static Computer.Screenshot Capture(int maxDimension, string? window = null, bool foreground = false,
        int x = 0, int y = 0, int width = 0, int height = 0)
    {
        int mode = width > 0 ? 1 : window is not null ? 2 : foreground ? 3 : 0;
        ThrowIfError(GlintCapture(mode, window ?? "", x, y, width, height, maxDimension, out var shot));
        try
        {
            var png = new byte[shot.Length];
            Marshal.Copy(shot.Png, png, 0, png.Length);
            return new Computer.Screenshot(png, shot.Width, shot.Height, shot.ImageWidth, shot.ImageHeight,
                shot.X, shot.Y, Marshal.PtrToStringUTF8(shot.Title));
        }
        finally
        {
            GlintFree(shot.Png);
            GlintFree(shot.Title);
        }
    }

    internal static string ListWindows() => ReadMessage(GlintListWindows());

    internal static string FocusWindow(string title)
    {
        RequireControl();
        ThrowIfError(GlintFocusWindow(title, out var focused));
        return ReadMessage(focused);
    }

    internal static ScreenPoint CursorPosition()
    {
        CheckEvent(GlintCursor(out var point));
        return point;
    }

    internal static void MoveMouse(ScreenPoint point)
    {
        RequireControl();
        ValidatePoint(point);
        Mouse(point, MouseButton.Left, Move);
    }

    internal static void MovePointer(ScreenPoint point, MouseButton? held, int clicks)
    {
        RequireControl();
        ValidatePoint(point);
        Mouse(point, held ?? MouseButton.Left, held.HasValue ? Drag : Move, clicks);
    }

    internal static void SetMouseButton(ScreenPoint point, MouseButton button, bool pressed, int clicks)
    {
        RequireControl();
        if (pressed) ValidatePoint(point);
        Mouse(point, button, pressed ? Down : Up, clicks);
    }

    internal static void Click(ScreenPoint point, MouseButton button, bool doubleClick, CancellationToken ct)
    {
        MoveMouse(point);
        int count = doubleClick ? 2 : 1;
        for (int click = 1; click <= count; click++)
        {
            Computer.Wait(click > 1 ? 50 : 0, ct);
            Mouse(point, button, Down, click);
            Mouse(point, button, Up, click);
        }
    }

    internal static void MovePath(ScreenPoint[] points, MouseButton? button, int durationMs, CancellationToken ct)
    {
        RequireControl();
        var start = points[0];
        var moves = Computer.GetPathSteps(points, durationMs).ToArray();
        ValidatePoint(start);
        foreach (var (point, _) in moves) ValidatePoint(point);

        ct.ThrowIfCancellationRequested();
        Mouse(start, MouseButton.Left, Move);
        var last = start;
        var held = button.GetValueOrDefault();
        if (button.HasValue) Mouse(start, held, Down, 1);
        try
        {
            if (button.HasValue) Computer.Wait(25, ct);
            var clock = Stopwatch.StartNew();
            foreach (var (point, atMs) in moves)
            {
                Computer.Wait(Math.Max(0, atMs - (int)clock.ElapsedMilliseconds), ct);
                Mouse(point, held, button.HasValue ? Drag : Move);
                last = point;
            }
        }
        finally
        {
            if (button.HasValue) Mouse(last, held, Up, 1);
        }
    }

    internal static void Scroll(ScreenPoint? point, string direction, int amount)
    {
        amount = Math.Clamp(amount, 1, 10);
        var (vertical, horizontal) = direction switch
        {
            "up" => (amount, 0),
            "down" => (-amount, 0),
            "left" => (0, amount),
            "right" => (0, -amount),
            _ => throw new ArgumentException($"Unknown scroll direction '{direction}' (use up/down/left/right)."),
        };
        if (point is { } location) MoveMouse(location);
        else RequireControl();
        CheckEvent(GlintScroll(vertical, horizontal));
    }

    internal static void TypeText(string text, CancellationToken ct)
    {
        RequireControl();
        foreach (var rune in text.ReplaceLineEndings("\n").EnumerateRunes())
        {
            ct.ThrowIfCancellationRequested();
            if (rune.Value == '\n') Key(36);
            else if (rune.Value == '\t') Key(48);
            else Key(0, text: rune.ToString());
        }
    }

    internal static void PressKeys(string keys, CancellationToken ct)
    {
        var tokens = keys.Split('+', StringSplitOptions.TrimEntries);
        ulong modifiers = 0;
        foreach (var modifier in tokens[..^1])
        {
            modifiers |= modifier.ToLowerInvariant() switch
            {
                "shift" => Shift,
                "ctrl" or "control" => Control,
                "opt" or "option" or "alt" => Option,
                "cmd" or "command" or "meta" => Command,
                _ => throw new ArgumentException($"Unknown macOS modifier '{modifier}'."),
            };
        }
        string key = tokens[^1];
        if (!Keys.TryGetValue(key, out ushort code))
            throw new ArgumentException($"Unknown macOS key '{key}'. Use type to enter text.");
        ct.ThrowIfCancellationRequested();
        RequireControl();
        Key(code, modifiers);
    }

    private static void Mouse(ScreenPoint point, MouseButton button, int phase, int clicks = 0) =>
        CheckEvent(GlintMouse(point.X, point.Y, (int)button, phase, clicks));

    private static void Key(ushort code, ulong flags = 0, string? text = null) =>
        CheckEvent(GlintKey(code, flags, text, text?.Length ?? 0));

    private static void ValidatePoint(ScreenPoint point)
    {
        if (GlintIsOnDisplay(point.X, point.Y) == 0)
            throw new ArgumentException($"Point ({point.X}, {point.Y}) is outside the active monitors. Take a screenshot to check the coordinates.");
    }

    private static void RequireControl()
    {
        if (GlintCanControl() == 0)
            throw new InvalidOperationException("Allow Glint under System Settings → Privacy & Security → Accessibility to control the desktop.");
    }

    private static void CheckEvent(int success)
    {
        if (success == 0) throw new InvalidOperationException("macOS could not create the input event.");
    }

    private static void ThrowIfError(IntPtr message)
    {
        if (message != IntPtr.Zero) throw new InvalidOperationException(ReadMessage(message));
    }

    private static string ReadMessage(IntPtr pointer)
    {
        try { return Marshal.PtrToStringUTF8(pointer) ?? ""; }
        finally { GlintFree(pointer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeScreenshot
    {
        public IntPtr Png;
        public int Length, X, Y, Width, Height, ImageWidth, ImageHeight;
        public IntPtr Title;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void EscapeCallback();

    [DllImport(NativeLibrary)]
    internal static extern void GlintArmEscape(EscapeCallback callback);
    [DllImport(NativeLibrary)]
    internal static extern void GlintShowFrames();
    [DllImport(NativeLibrary)]
    internal static extern void GlintHideFrames();
    [DllImport(NativeLibrary)]
    private static extern void GlintFree(IntPtr pointer);
    [DllImport(NativeLibrary)]
    private static extern IntPtr GlintCapture(int mode, [MarshalAs(UnmanagedType.LPUTF8Str)] string window,
        int x, int y, int width, int height, int maximum, out NativeScreenshot shot);
    [DllImport(NativeLibrary)]
    private static extern IntPtr GlintListWindows();
    [DllImport(NativeLibrary)]
    private static extern IntPtr GlintFocusWindow([MarshalAs(UnmanagedType.LPUTF8Str)] string window, out IntPtr message);
    [DllImport(NativeLibrary)]
    private static extern int GlintIsOnDisplay(int x, int y);
    [DllImport(NativeLibrary)]
    private static extern int GlintCanControl();
    [DllImport(NativeLibrary)]
    private static extern int GlintMouse(int x, int y, int button, int phase, int clicks);
    [DllImport(NativeLibrary)]
    private static extern int GlintCursor(out ScreenPoint point);
    [DllImport(NativeLibrary)]
    private static extern int GlintScroll(int vertical, int horizontal);
    [DllImport(NativeLibrary)]
    private static extern int GlintKey(ushort code, ulong flags, [MarshalAs(UnmanagedType.LPWStr)] string? text, int length);
}

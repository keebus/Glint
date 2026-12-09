using System.Text.Json;
using System.Text.Json.Nodes;

namespace Glint.Services;

public static partial class BuiltinTools
{
    // ---- computer ----

    // Screenshots are box-downscaled to at most this many pixels on the long
    // edge. 2000 keeps text (and fine glyphs like em-dash vs hyphen) legible
    // enough for the model to verify what it typed on high-DPI / 4K screens,
    // while staying cheap for the vision context. Window captures of normal
    // windows (<=2000px) are never downscaled at all.
    private const int MaxScreenshotDim = 2000;
    private const int MaxTypedChars = 8000;

    private static ToolSpec Computer() => new()
    {
        Name = "computer",
        Description = "Control the Windows desktop: take screenshots (the image is sent back to you), " +
            "move/click the mouse, drag, scroll, type text, press keys and hotkeys, and list or focus windows. " +
            "Coordinates are physical screen pixels across the whole virtual desktop " +
            "(x grows right, y grows down; origins can be negative for monitors left of / above the primary). " +
            "For screenshot actions the result reports the scale factor between the image and the real screen — " +
            "use it to convert what you see into click coordinates.",
        Parameters = JsonNode.Parse("""
            {"type":"object","required":["action"],"properties":{
              "action":{"type":"string","enum":["screenshot","click","double_click","right_click","middle_click","mouse_move","drag","scroll","type","key","hotkey","list_windows","focus_window"],"description":"What to do"},
              "x":{"type":"integer","description":"Screen X coordinate in physical pixels"},
              "y":{"type":"integer","description":"Screen Y coordinate in physical pixels"},
              "x2":{"type":"integer","description":"Drag destination X (action=drag)"},
              "y2":{"type":"integer","description":"Drag destination Y (action=drag)"},
              "direction":{"type":"string","enum":["up","down","left","right"],"description":"Scroll direction (action=scroll)"},
              "amount":{"type":"integer","description":"Scroll wheel clicks (action=scroll, default 3, max 10)"},
              "text":{"type":"string","description":"Text to type (action=type)"},
              "keys":{"type":"string","description":"action=key: a key name (enter, esc, tab, space, up, f5, win, …) or a single character; '+'-joined combinations also work here. action=hotkey: a '+'-joined combination (ctrl+s, alt+tab, win+d, ctrl+shift+esc)"},
              "window":{"type":"string","description":"Window title substring. action=screenshot: crop the visible desktop to the window bounds, downscaling if needed. Bring the window into view first and use the returned coordinate mapping. action=focus_window: bring that window to the front."}
            }}
            """)!,
        Describe = ComputerDescribe,
        Run = async (a, ct) =>
        {
            var action = StrArg(a, "action")?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
                return new ToolResult("Error: missing 'action'.", true);
            ct.ThrowIfCancellationRequested();

            try
            {
                switch (action)
                {
                    case "screenshot":
                    {
                        var window = StrArg(a, "window")?.Trim();
                        if (string.IsNullOrEmpty(window))
                        {
                            var shot = ComputerUse.Capture(MaxScreenshotDim);
                            double fx = (double)shot.ScreenWidth / shot.ImageWidth;
                            double fy = (double)shot.ScreenHeight / shot.ImageHeight;
                            var (vx, vy, _, _) = ComputerUse.VirtualScreen();
                            return new ToolResult(
                                $"Screenshot of the virtual desktop ({shot.ScreenWidth}x{shot.ScreenHeight}, origin ({vx},{vy})). " +
                                MapText(vx, vy, fx, fy),
                                false,
                                new ImageAttachment(shot.Png, "image/png"));
                        }

                        var win = ComputerUse.CaptureWindow(window!, MaxScreenshotDim);
                        double wfx = (double)win.Image.ScreenWidth / win.Image.ImageWidth;
                        double wfy = (double)win.Image.ScreenHeight / win.Image.ImageHeight;
                        return new ToolResult(
                            $"Screenshot of window “{window}” — window at screen origin ({win.OriginX}, {win.OriginY}), " +
                            $"size {win.Image.ScreenWidth}x{win.Image.ScreenHeight}. {MapText(win.OriginX, win.OriginY, wfx, wfy)}",
                            false,
                            new ImageAttachment(win.Image.Png, "image/png"));
                    }

                    case "click":
                    case "double_click":
                    case "right_click":
                    case "middle_click":
                    {
                        if (!TryIntArg(a, "x", out int x) || !TryIntArg(a, "y", out int y))
                            return new ToolResult("Error: 'x' and 'y' are required (screen pixels).", true);
                        var (cx, cy) = ClampToScreen(x, y);
                        var button = action switch
                        {
                            "right_click" => ComputerUse.MouseButton.Right,
                            "middle_click" => ComputerUse.MouseButton.Middle,
                            _ => ComputerUse.MouseButton.Left,
                        };
                        ComputerUse.Click(cx, cy, button, doubleClick: action == "double_click");
                        string what = action == "click" ? "Clicked" :
                            action == "double_click" ? "Double-clicked" :
                            action == "right_click" ? "Right-clicked" : "Middle-clicked";
                        return new ToolResult($"{what} at ({cx}, {cy}).");
                    }

                    case "mouse_move":
                    {
                        if (!TryIntArg(a, "x", out int x) || !TryIntArg(a, "y", out int y))
                            return new ToolResult("Error: 'x' and 'y' are required (screen pixels).", true);
                        var (cx, cy) = ClampToScreen(x, y);
                        ComputerUse.MoveMouse(cx, cy);
                        return new ToolResult($"Moved the mouse to ({cx}, {cy}).");
                    }

                    case "drag":
                    {
                        if (!TryIntArg(a, "x", out int x) || !TryIntArg(a, "y", out int y) ||
                            !TryIntArg(a, "x2", out int x2) || !TryIntArg(a, "y2", out int y2))
                            return new ToolResult("Error: 'x', 'y', 'x2' and 'y2' are required (screen pixels).", true);
                        var (cx, cy) = ClampToScreen(x, y);
                        var (dx, dy) = ClampToScreen(x2, y2);
                        ComputerUse.Drag(cx, cy, dx, dy);
                        return new ToolResult($"Dragged from ({cx}, {cy}) to ({dx}, {dy}) with the left button.");
                    }

                    case "scroll":
                    {
                        var direction = StrArg(a, "direction")?.Trim().ToLowerInvariant();
                        if (string.IsNullOrEmpty(direction))
                            return new ToolResult("Error: 'direction' is required (up/down/left/right).", true);
                        int amount = IntArg(a, "amount", 3);
                        int? sx = TryIntArg(a, "x", out int mvX) ? mvX : null;
                        int? sy = TryIntArg(a, "y", out int mvY) ? mvY : null;
                        if (sx is int px && sy is int py)
                            (sx, sy) = ClampToScreen(px, py);
                        ComputerUse.Scroll(sx, sy, direction!, amount);
                        return new ToolResult($"Scrolled {direction} by {Math.Clamp(amount, 1, 10)} wheel click(s)" +
                            (sx is null ? " at the current cursor position." : $" at ({sx}, {sy})."));
                    }

                    case "type":
                    {
                        var text = StrArg(a, "text");
                        if (string.IsNullOrEmpty(text))
                            return new ToolResult("Error: 'text' is required.", true);
                        if (text!.Length > MaxTypedChars)
                            text = text[..Strings.SafeEnd(text, MaxTypedChars)];
                        ComputerUse.TypeText(text!);
                        return new ToolResult($"Typed {text!.Length} character(s) into the focused window.");
                    }

                    case "key":
                    {
                        var keys = StrArg(a, "keys");
                        if (string.IsNullOrEmpty(keys))
                            return new ToolResult("Error: 'keys' is required (e.g. enter, esc, tab, f5).", true);
                        ComputerUse.PressKey(keys!);
                        return new ToolResult($"Pressed '{keys}'.");
                    }

                    case "hotkey":
                    {
                        var keys = StrArg(a, "keys");
                        if (string.IsNullOrEmpty(keys))
                            return new ToolResult("Error: 'keys' is required (e.g. ctrl+s, alt+tab).", true);
                        ComputerUse.PressHotkey(keys!);
                        return new ToolResult($"Pressed '{keys.ToLowerInvariant()}'.");
                    }

                    case "list_windows":
                        return new ToolResult(ComputerUse.ListWindows());

                    case "focus_window":
                    {
                        var window = StrArg(a, "window");
                        if (string.IsNullOrWhiteSpace(window))
                            return new ToolResult("Error: 'window' (title substring) is required.", true);
                        return new ToolResult(ComputerUse.FocusWindow(window!.Trim()));
                    }

                    default:
                        return new ToolResult($"Error: unknown action '{action}'.", true);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException)
            {
                return new ToolResult($"Error: {ex.Message}", true);
            }
        },
    };

    /// <summary>Image-point → screen-point mapping sentence for tool results.</summary>
    private static string MapText(int ox, int oy, double fx, double fy) =>
        fx == 1.0 && fy == 1.0
            ? $"The image is full resolution: screen point = ({ox} + ix, {oy} + iy) for image point (ix, iy)."
            : $"The image was downscaled: screen point = ({ox} + ix*{fx:0.##}, {oy} + iy*{fy:0.##}) " +
              $"for image point (ix, iy).";

    private static (int X, int Y) ClampToScreen(int x, int y)
    {
        var (vx, vy, vw, vh) = ComputerUse.VirtualScreen();
        return (Math.Clamp(x, vx, vx + vw - 1), Math.Clamp(y, vy, vy + vh - 1));
    }

    private static bool TryIntArg(JsonElement a, string name, out int value)
    {
        if (a.ValueKind == JsonValueKind.Object &&
            a.TryGetProperty(name, out var v) &&
            v.ValueKind == JsonValueKind.Number &&
            v.TryGetInt32(out value))
            return true;
        value = 0;
        return false;
    }

    /// <summary>Status line for the progress overlay; parses the raw arguments JSON, never throws.</summary>
    private static string ComputerDescribe(string argsJson)
    {
        string action = "", keys = "", window = "", direction = "";
        string x = "?", y = "?";
        if (!string.IsNullOrWhiteSpace(argsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                var r = doc.RootElement;
                action = JsonStr(r, "action");
                keys = JsonStr(r, "keys");
                window = JsonStr(r, "window");
                direction = JsonStr(r, "direction");
                x = JsonNum(r, "x");
                y = JsonNum(r, "y");
            }
            catch
            {
                // fall through to the generic line
            }
        }

        static string JsonStr(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object &&
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? ""
                : "";

        static string JsonNum(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object &&
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
                ? v.ToString()
                : "?";

        return action switch
        {
            "screenshot" => window.Length > 0 ? $"Capturing window “{Strings.Trunc(window, 40)}”…" : "Taking screenshot…",
            "click" => $"Clicking ({x}, {y})…",
            "double_click" => $"Double-clicking ({x}, {y})…",
            "right_click" => $"Right-clicking ({x}, {y})…",
            "middle_click" => $"Middle-clicking ({x}, {y})…",
            "mouse_move" => $"Moving mouse to ({x}, {y})…",
            "drag" => "Dragging…",
            "scroll" => $"Scrolling {direction}…",
            "type" => "Typing…",
            "key" => $"Pressing {keys}…",
            "hotkey" => $"Pressing {keys.ToLowerInvariant()}…",
            "list_windows" => "Listing windows…",
            "focus_window" => $"Focusing “{Strings.Trunc(window, 40)}”…",
            _ => "Using the computer…",
        };
    }
}

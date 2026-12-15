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
        UsesDesktop = true,
        Description = $"Control the {PlatformName} desktop: take screenshots of individual windows, regions or the whole desktop, " +
            "move/click the mouse, follow multi-point paths, drag, scroll, type text, press keys and hotkeys, and list or focus windows. " +
            $"Coordinates are {DesktopUnit} across the whole virtual desktop " +
            "(x grows right, y grows down; origins can be negative for monitors left of / above the primary). " +
            "For screenshot actions the result reports the scale factor between the image and the real screen — " +
            "use it to convert what you see into click coordinates.",
        Parameters = JsonNode.Parse($$$$"""
            {"type":"object","required":["action"],"properties":{
              "action":{"type":"string","enum":["screenshot","click","double_click","right_click","middle_click","mouse_move","mouse_position","mouse_path","drag","scroll","type","key","hotkey","list_windows","focus_window"],"description":"What to do"},
              "x":{"type":"integer","description":"Screen X coordinate in {{{{DesktopUnit}}}}"},
              "y":{"type":"integer","description":"Screen Y coordinate in {{{{DesktopUnit}}}}"},
              "x2":{"type":"integer","description":"Drag destination X (action=drag)"},
              "y2":{"type":"integer","description":"Drag destination Y (action=drag)"},
              "points":{"type":"array","minItems":2,"maxItems":128,
                "items":{"type":"object","required":["x","y"],"properties":{"x":{"type":"integer"},"y":{"type":"integer"}}},
                "description":"action=mouse_path: ordered screen points. The cursor moves to the first point, then follows the path. Close a shape by repeating the first point at the end."},
              "button":{"type":"string","enum":["none","left","right","middle"],"description":"action=mouse_path or drag: hold this button from the first to the last point. Defaults to none for mouse_path and left for drag."},
              "duration_ms":{"type":"integer","minimum":100,"maximum":5000,"description":"action=mouse_path or drag: travel time in milliseconds. Defaults to 500 for mouse_path and 250 for drag."},
              "region":{"type":"object","required":["x","y","width","height"],
                "properties":{"x":{"type":"integer"},"y":{"type":"integer"},"width":{"type":"integer","minimum":1},"height":{"type":"integer","minimum":1}},
                "description":"action=screenshot: capture this rectangle in {{{{DesktopUnit}}}}."},
              "foreground":{"type":"boolean","description":"action=screenshot: true captures the foreground window's visible bounds. Use only one of foreground, window or region. Omit all three for the whole desktop."},
              "max_dimension":{"type":"integer","minimum":320,"maximum":2000,"description":"action=screenshot: maximum image width or height. Default 2000. Use a smaller value when detail is unnecessary."},
              "wait_ms":{"type":"integer","minimum":0,"maximum":2000,"description":"action=screenshot: optional delay before capture so a menu, tooltip or animation can settle."},
              "direction":{"type":"string","enum":["up","down","left","right"],"description":"Scroll direction (action=scroll)"},
              "amount":{"type":"integer","description":"Scroll wheel clicks (action=scroll, default 3, max 10)"},
              "text":{"type":"string","description":"Text to type (action=type)"},
              "keys":{"type":"string","description":"action=key: a key name (enter, esc, tab, space, up, f5, …) or a single character. action=hotkey: a '+'-joined combination ({{{{(OperatingSystem.IsMacOS() ? "cmd+s, cmd+tab, cmd+shift+z" : "ctrl+s, alt+tab, win+d, ctrl+shift+esc")}}}})"},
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
            bool mac = OperatingSystem.IsMacOS();

            try
            {
                switch (action)
                {
                    case "screenshot":
                    {
                        var window = StrArg(a, "window")?.Trim();
                        bool hasWindow = !string.IsNullOrEmpty(window);
                        if (a.TryGetProperty("window", out _) && !hasWindow)
                            return new ToolResult("Error: 'window' must be a non-empty window title or title substring.", true);
                        bool foreground = false;
                        if (a.TryGetProperty("foreground", out var scope))
                        {
                            if (scope.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                return new ToolResult("Error: 'foreground' must be true or false.", true);
                            foreground = scope.GetBoolean();
                        }

                        bool hasRegion = a.TryGetProperty("region", out var region);
                        if ((hasWindow ? 1 : 0) + (hasRegion ? 1 : 0) + (foreground ? 1 : 0) > 1)
                            return new ToolResult("Error: choose one of 'window', 'foreground: true', or 'region' for a screenshot.", true);
                        int waitMs = BoundedComputerArg(a, "wait_ms", 0, 0, 2000);
                        int maxDim = BoundedComputerArg(a, "max_dimension", MaxScreenshotDim, 320, MaxScreenshotDim);
                        if (waitMs > 0) await Task.Delay(waitMs, ct);

                        ComputerUse.Screenshot shot;
                        string target;
                        if (hasRegion)
                        {
                            var (x, y) = ReadScreenPoint(region);
                            if (!TryIntArg(region, "width", out int width) || !TryIntArg(region, "height", out int height))
                                return new ToolResult("Error: 'region' requires integer width and height.", true);
                            if (width <= 0 || height <= 0)
                                throw new ArgumentException("Screenshot width and height must be positive.");
                            shot = mac ? MacComputerUse.Capture(maxDim, x: x, y: y, width: width, height: height)
                                : ComputerUse.CaptureVisibleRegion(x, y, width, height, maxDim);
                            target = "the requested region";
                        }
                        else if (hasWindow || foreground)
                        {
                            shot = mac ? MacComputerUse.Capture(maxDim, window, foreground) : foreground
                                ? ComputerUse.CaptureForegroundWindow(maxDim)
                                : ComputerUse.CaptureWindow(window!, maxDim);
                            target = string.IsNullOrEmpty(shot.WindowTitle) ? "the foreground window's visible bounds"
                                : $"the visible desktop within window “{shot.WindowTitle}”";
                        }
                        else
                        {
                            shot = mac ? MacComputerUse.Capture(maxDim) : ComputerUse.Capture(maxDim);
                            target = "the virtual desktop";
                        }
                        return new ToolResult(
                            $"Screenshot of {target}. Image {shot.ImageWidth}×{shot.ImageHeight}, " +
                            $"covering {shot.ScreenWidth}×{shot.ScreenHeight} {DesktopUnit} from ({shot.OriginX}, {shot.OriginY}). " +
                            MapText(shot),
                            false,
                            new ImageAttachment(shot.Png, "image/png"));
                    }

                    case "click":
                    case "double_click":
                    case "right_click":
                    case "middle_click":
                    {
                        var (x, y) = ReadScreenPoint(a);
                        var button = action switch
                        {
                            "right_click" => ComputerUse.MouseButton.Right,
                            "middle_click" => ComputerUse.MouseButton.Middle,
                            _ => ComputerUse.MouseButton.Left,
                        };
                        if (mac) MacComputerUse.Click(new(x, y), button, doubleClick: action == "double_click", ct);
                        else ComputerUse.Click(x, y, button, doubleClick: action == "double_click", ct);
                        string what = action == "click" ? "Clicked" :
                            action == "double_click" ? "Double-clicked" :
                            action == "right_click" ? "Right-clicked" : "Middle-clicked";
                        return new ToolResult($"{what} at ({x}, {y}).");
                    }

                    case "mouse_move":
                    {
                        var (x, y) = ReadScreenPoint(a);
                        if (mac) MacComputerUse.MoveMouse(new(x, y));
                        else ComputerUse.MoveMouse(x, y);
                        return new ToolResult($"Moved the mouse to ({x}, {y}).");
                    }

                    case "mouse_position":
                    {
                        var (x, y) = mac ? MacComputerUse.CursorPosition() : ComputerUse.CursorPosition();
                        return new ToolResult($"Cursor is at ({x}, {y}) in {DesktopUnit}.");
                    }

                    case "mouse_path":
                    case "drag":
                    {
                        bool drag = action == "drag";
                        ComputerUse.ScreenPoint[] points;
                        if (drag)
                        {
                            if (!TryIntArg(a, "x2", out int x2) || !TryIntArg(a, "y2", out int y2))
                                return new ToolResult("Error: drag requires integer coordinates 'x', 'y', 'x2' and 'y2'.", true);
                            points = [ReadScreenPoint(a), new(x2, y2)];
                        }
                        else
                        {
                            if (!a.TryGetProperty("points", out var path) || path.ValueKind != JsonValueKind.Array ||
                                path.GetArrayLength() is < 2 or > 128)
                                return new ToolResult("Error: 'points' must contain 2 to 128 screen points.", true);
                            points = path.EnumerateArray().Select(ReadScreenPoint).ToArray();
                        }

                        var buttonName = drag ? "left" : "none";
                        if (a.TryGetProperty("button", out _))
                            buttonName = StrArg(a, "button")?.Trim().ToLowerInvariant();
                        ComputerUse.MouseButton? button = buttonName switch
                        {
                            "none" => null,
                            "left" => ComputerUse.MouseButton.Left,
                            "right" => ComputerUse.MouseButton.Right,
                            "middle" => ComputerUse.MouseButton.Middle,
                            _ => throw new ArgumentException("'button' must be none, left, right or middle."),
                        };
                        int duration = BoundedComputerArg(a, "duration_ms", drag ? 250 : 500, 100, 5000);
                        if (mac) MacComputerUse.MovePath(points, button, duration, ct);
                        else ComputerUse.MovePath(points, button, duration, ct);
                        var (x, y) = points[0];
                        var (endX, endY) = points[^1];
                        var interaction = button is null ? "with no button held" : $"holding the {buttonName} button";
                        return new ToolResult($"Moved through {points.Length} points from ({x}, {y}) to ({endX}, {endY}) {interaction}.");
                    }

                    case "scroll":
                    {
                        var direction = StrArg(a, "direction")?.Trim().ToLowerInvariant();
                        if (string.IsNullOrEmpty(direction))
                            return new ToolResult("Error: 'direction' is required (up/down/left/right).", true);
                        int amount = IntArg(a, "amount", 3);
                        ComputerUse.ScreenPoint? point = a.TryGetProperty("x", out _) || a.TryGetProperty("y", out _)
                            ? ReadScreenPoint(a) : null;
                        int? sx = point?.X, sy = point?.Y;
                        if (mac) MacComputerUse.Scroll(point, direction, amount);
                        else ComputerUse.Scroll(sx, sy, direction, amount);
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
                        if (mac) MacComputerUse.TypeText(text, ct);
                        else ComputerUse.TypeText(text, ct);
                        return new ToolResult($"Typed {text!.Length} character(s) into the focused window.");
                    }

                    case "key":
                    {
                        var keys = StrArg(a, "keys");
                        if (string.IsNullOrEmpty(keys))
                            return new ToolResult("Error: 'keys' is required (e.g. enter, esc, tab, f5).", true);
                        if (mac) MacComputerUse.PressKeys(keys, ct);
                        else ComputerUse.PressKey(keys, ct);
                        return new ToolResult($"Pressed '{keys}'.");
                    }

                    case "hotkey":
                    {
                        var keys = StrArg(a, "keys");
                        if (string.IsNullOrEmpty(keys))
                            return new ToolResult("Error: 'keys' is required (e.g. ctrl+s, alt+tab).", true);
                        if (mac) MacComputerUse.PressKeys(keys, ct);
                        else ComputerUse.PressHotkey(keys, ct);
                        return new ToolResult($"Pressed '{keys.ToLowerInvariant()}'.");
                    }

                    case "list_windows":
                        return new ToolResult(mac ? MacComputerUse.ListWindows() : ComputerUse.ListWindows());

                    case "focus_window":
                    {
                        var window = StrArg(a, "window");
                        if (string.IsNullOrWhiteSpace(window))
                            return new ToolResult("Error: 'window' (title substring) is required.", true);
                        return new ToolResult(mac ? MacComputerUse.FocusWindow(window.Trim())
                            : ComputerUse.FocusWindow(window.Trim(), ct));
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
    private static string MapText(ComputerUse.Screenshot shot)
    {
        var (ox, oy) = (shot.OriginX, shot.OriginY);
        double fx = (double)shot.ScreenWidth / shot.ImageWidth;
        double fy = (double)shot.ScreenHeight / shot.ImageHeight;
        if (fx == 1 && fy == 1)
            return $"For image point (ix, iy), use screen point ({ox} + ix, {oy} + iy).";
        return FormattableString.Invariant(
            $"For image point (ix, iy), use screen point ({ox} + floor((ix + 0.5) * {fx:0.######}), {oy} + floor((iy + 0.5) * {fy:0.######})).");
    }

    private static ComputerUse.ScreenPoint ReadScreenPoint(JsonElement a)
    {
        if (!TryIntArg(a, "x", out int x) || !TryIntArg(a, "y", out int y))
            throw new ArgumentException($"Expected integer 'x' and 'y' coordinates in {DesktopUnit}.");
        return new ComputerUse.ScreenPoint(x, y);
    }

    private static int BoundedComputerArg(JsonElement a, string name, int fallback, int min, int max)
    {
        if (!a.TryGetProperty(name, out _)) return fallback;
        if (TryIntArg(a, name, out int value) && value >= min && value <= max) return value;
        throw new ArgumentException($"'{name}' must be an integer from {min} to {max}.");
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
            "mouse_position" => "Reading cursor position…",
            "mouse_path" => "Following mouse path…",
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

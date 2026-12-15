using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace Glint.Services;

/// <summary>
/// Computer-use primitives: GDI screen capture (hand-rolled PNG encoding —
/// no packages), SendInput mouse/keyboard injection, and window
/// enumeration/focus. Everything lives in physical screen pixels across the
/// virtual desktop, the same space Program.cs makes the process DPI-aware in,
/// so what a screenshot shows, what SendInput clicks and what GetWindowRect
/// reports all agree. Coordinates may be negative for monitors placed left
/// of / above the primary one.
/// </summary>
internal static class ComputerUse
{
    // ---- screen geometry ----

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    public static void EnablePhysicalPixels() => SetProcessDpiAwarenessContext(new IntPtr(-4)); // Per-Monitor V2

    /// <summary>Virtual desktop bounds in physical pixels.</summary>
    public static (int X, int Y, int Width, int Height) VirtualScreen() =>
        (GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
         GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN));

    // ---- screenshot ----

    /// <param name="Png">PNG-encoded image bytes.</param>
    /// <param name="ScreenWidth">Real virtual-desktop size the image covers.</param>
    /// <param name="ImageWidth">Size of the PNG (possibly downscaled).</param>
    public sealed record Screenshot(byte[] Png, int ScreenWidth, int ScreenHeight,
        int ImageWidth, int ImageHeight, int OriginX, int OriginY, string? WindowTitle = null);

    /// <summary>
    /// Captures the whole virtual desktop. If it exceeds <paramref name="maxDimension"/>
    /// the image is box-downscaled so screenshots stay cheap for the model; the
    /// caller reports the scale factor so coordinates can be mapped back.
    /// </summary>
    public static Screenshot Capture(int maxDimension)
    {
        var (vx, vy, vw, vh) = VirtualScreen();
        if (vw <= 0 || vh <= 0)
            throw new InvalidOperationException("Could not determine the screen size.");
        return CaptureRect(vx, vy, vw, vh, maxDimension);
    }

    /// <summary>
    /// Captures the visible desktop within the window bounds, downscaling to
    /// the specified maximum dimension if needed. Overlapping windows are visible.
    /// Throws when no visible window matches or the window is minimized.
    /// </summary>
    public static Screenshot CaptureWindow(string titleSubstring, int maxDimension)
    {
        var (hwnd, title) = FindWindowByTitle(titleSubstring);
        if (hwnd == IntPtr.Zero)
            throw new ArgumentException(
                $"No visible window with “{titleSubstring}” in its title. " +
                "Use the list_windows action to see what is open.");
        return CaptureWindowBounds(hwnd, title, maxDimension);
    }

    public static Screenshot CaptureForegroundWindow(int maxDimension)
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            throw new InvalidOperationException("There is no foreground window. Use list_windows to find a capture target.");
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)Environment.ProcessId)
            throw new InvalidOperationException("Glint is in the foreground. Specify the target by its window title.");

        var title = new StringBuilder(GetWindowTextLength(hwnd) + 1);
        GetWindowText(hwnd, title, title.Capacity);
        return CaptureWindowBounds(hwnd, title.ToString(), maxDimension);
    }

    private static Screenshot CaptureWindowBounds(IntPtr hwnd, string title, int maxDimension)
    {
        if (IsIconic(hwnd))
            throw new InvalidOperationException(
                "The target window is minimized — focus it first (focus_window restores it).");
        if (!GetWindowRect(hwnd, out var r))
            throw new InvalidOperationException("Could not read the window rectangle.");

        return CaptureVisibleRegion(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, maxDimension)
            with { WindowTitle = title };
    }

    public static Screenshot CaptureVisibleRegion(int x, int y, int width, int height, int maxDimension)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentException("Screenshot width and height must be positive.");

        var (vx, vy, vw, vh) = VirtualScreen();
        int left = Math.Max(x, vx), top = Math.Max(y, vy);
        long right = Math.Min((long)x + width, (long)vx + vw);
        long bottom = Math.Min((long)y + height, (long)vy + vh);
        if (left >= right || top >= bottom ||
            MonitorFromRect(new RECTL { Left = left, Top = top, Right = (int)right, Bottom = (int)bottom }, 0) == IntPtr.Zero)
            throw new ArgumentException("The capture rectangle does not intersect an active monitor.");

        return CaptureRect(left, top, (int)right - left, (int)bottom - top, maxDimension);
    }

    /// <summary>
    /// Captures a rectangle of the virtual desktop (physical pixels) and
    /// returns it as PNG, downscaled to at most <paramref name="maxDimension"/>.
    /// </summary>
    private static Screenshot CaptureRect(int x, int y, int width, int height, int maxDimension)
    {
        var bgra = CapturePixels(x, y, width, height);
        int iw = width, ih = height;
        byte[] rgb;
        if (Math.Max(width, height) > maxDimension)
            (rgb, iw, ih) = DownscaleToRgb(bgra, width, height, maxDimension);
        else
            rgb = BgraToRgb(bgra, width * height);
        return new Screenshot(EncodePng(rgb, iw, ih), width, height, iw, ih, x, y);
    }

    internal static byte[] CapturePixels(int x, int y, int width, int height, byte[]? buffer = null)
    {
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("Capture rectangle must have positive size.");

        if ((long)width * height > Array.MaxLength / 4)
            throw new ArgumentException("The capture rectangle is too large. Capture a window or smaller region.");

        IntPtr screenDc = IntPtr.Zero, memDc = IntPtr.Zero, bmp = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) throw CaptureFailed();
            memDc = CreateCompatibleDC(screenDc);
            bmp = CreateCompatibleBitmap(screenDc, width, height);
            if (memDc == IntPtr.Zero || bmp == IntPtr.Zero)
                throw CaptureFailed();
            IntPtr previous = SelectObject(memDc, bmp);
            if (previous == IntPtr.Zero)
                throw CaptureFailed();

            bool copied = BitBlt(memDc, 0, 0, width, height, screenDc, x, y, SRCCOPY | CAPTUREBLT);
            if (SelectObject(memDc, previous) == IntPtr.Zero || !copied)
                throw CaptureFailed();

            // Negative height → top-down DIB: row 0 is the top of the capture.
            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB,
            };
            var bgra = buffer ?? new byte[width * height * 4];
            if (bgra.Length != width * height * 4)
                throw new ArgumentException("The pixel buffer must match the capture rectangle.", nameof(buffer));
            if (GetDIBits(screenDc, bmp, 0, (uint)height, bgra, ref bmi, DIB_RGB_COLORS) != height)
                throw CaptureFailed();

            return bgra;
        }
        finally
        {
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (bmp != IntPtr.Zero) DeleteObject(bmp);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static InvalidOperationException CaptureFailed() =>
        new("Screen capture failed (GDI BitBlt/GetDIBits returned an error).");

    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern int DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy,
        IntPtr hdcSrc, int x1, int y1, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint start, uint lines,
        byte[] bits, ref BITMAPINFOHEADER bmi, uint usage);

    /// <summary>32bpp BGRA (GDI order) → packed RGB, dropping the unused alpha byte.</summary>
    private static byte[] BgraToRgb(byte[] bgra, int pixelCount)
    {
        var rgb = new byte[pixelCount * 3];
        for (int i = 0, j = 0; i < pixelCount * 4; i += 4, j += 3)
        {
            rgb[j] = bgra[i + 2];     // R
            rgb[j + 1] = bgra[i + 1]; // G
            rgb[j + 2] = bgra[i];     // B
        }
        return rgb;
    }

    /// <summary>Box-filter downscale (area average) — crisp enough for UI text.</summary>
    private static (byte[] Rgb, int Width, int Height) DownscaleToRgb(byte[] bgra, int w, int h, int maxDim)
    {
        double scale = (double)maxDim / Math.Max(w, h);
        int nw = Math.Max(1, (int)Math.Round(w * scale));
        int nh = Math.Max(1, (int)Math.Round(h * scale));

        var rgb = new byte[nw * nh * 3];
        double sx = (double)w / nw, sy = (double)h / nh;
        for (int y = 0; y < nh; y++)
        {
            int y0 = (int)(y * sy);
            int y1 = Math.Min(h, Math.Max(y0 + 1, (int)((y + 1) * sy)));
            int rowBase = y * nw * 3;
            for (int x = 0; x < nw; x++)
            {
                int x0 = (int)(x * sx);
                int x1 = Math.Min(w, Math.Max(x0 + 1, (int)((x + 1) * sx)));
                long r = 0, g = 0, b = 0, n = 0;
                for (int yy = y0; yy < y1; yy++)
                {
                    int row = yy * w * 4;
                    for (int xx = x0; xx < x1; xx++)
                    {
                        int p = row + xx * 4;
                        b += bgra[p];
                        g += bgra[p + 1];
                        r += bgra[p + 2];
                        n++;
                    }
                }
                int o = rowBase + x * 3;
                rgb[o] = (byte)(r / n);
                rgb[o + 1] = (byte)(g / n);
                rgb[o + 2] = (byte)(b / n);
            }
        }
        return (rgb, nw, nh);
    }

    // ---- PNG encoding (RFC 2083; zlib-wrapped raw DEFLATE via BCL) ----

    private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    private static byte[] EncodePng(byte[] rgb, int width, int height)
    {
        // Scanlines: one filter byte (0 = None) + RGB triplets per row.
        var raw = new byte[height * (1 + width * 3)];
        for (int y = 0; y < height; y++)
        {
            int src = y * width * 3;
            int dst = y * (1 + width * 3);
            Array.Copy(rgb, src, raw, dst + 1, width * 3);
        }

        using var compressed = new MemoryStream();
        compressed.WriteByte(0x78);
        compressed.WriteByte(0x9C); // zlib header, default compression
        using (var deflate = new DeflateStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(raw, 0, raw.Length);
        WriteUInt32BE(compressed, Adler32(raw));
        byte[] idat = compressed.ToArray();

        using var png = new MemoryStream();
        png.Write(PngSignature, 0, PngSignature.Length);
        WriteChunk(png, "IHDR", Ihdr(width, height));
        WriteChunk(png, "IDAT", idat);
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static byte[] Ihdr(int width, int height)
    {
        var d = new byte[13];
        WriteUInt32BEAt(d, 0, (uint)width);
        WriteUInt32BEAt(d, 4, (uint)height);
        d[8] = 8;  // bit depth
        d[9] = 2;  // color type: truecolor RGB
        // compression / filter / interlace: all 0
        return d;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var typeBytes = Encoding.ASCII.GetBytes(type);
        WriteUInt32BE(s, (uint)data.Length); // chunk length = data bytes only (type not counted)
        s.Write(typeBytes, 0, 4);
        s.Write(data, 0, data.Length);

        var crcInput = new byte[4 + data.Length];
        Array.Copy(typeBytes, 0, crcInput, 0, 4);
        Array.Copy(data, 0, crcInput, 4, data.Length);
        WriteUInt32BE(s, Crc32(crcInput));
    }

    private static void WriteUInt32BE(Stream s, uint v)
    {
        s.WriteByte((byte)(v >> 24));
        s.WriteByte((byte)(v >> 16));
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    private static void WriteUInt32BEAt(byte[] d, int offset, uint v)
    {
        d[offset] = (byte)(v >> 24);
        d[offset + 1] = (byte)(v >> 16);
        d[offset + 2] = (byte)(v >> 8);
        d[offset + 3] = (byte)v;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(byte[] data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in data)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    private static uint Adler32(byte[] data)
    {
        uint a = 1, b = 0;
        foreach (byte x in data)
        {
            a = (a + x) % 65521;
            b = (b + a) % 65521;
        }
        return (b << 16) | a;
    }

    // ---- SendInput plumbing ----

    private const int INPUT_MOUSE = 0;
    private const int INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_MOVE_NOCOALESCE = 0x2000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    // Marks our injected events so they are recognizable in diagnostics.
    private static readonly IntPtr ExtraInfo = new(0x474C494E); // "GLIN"

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public Union u;

        [StructLayout(LayoutKind.Explicit)]
        public struct Union
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint cInputs, INPUT[] pInputs, int cbSize);

    private static readonly int InputSize = Marshal.SizeOf<INPUT>();

    /// <summary>Maps a physical-pixel coordinate to the 0..65535 absolute space.</summary>
    private static int ToAbsolute(int value, int origin, int span) =>
        // Round up to the first normalized unit that maps into this pixel.
        (int)(((long)(value - origin) * 65536 + span - 1) / span);

    private static INPUT MouseInput(uint flags, int dx = 0, int dy = 0, uint data = 0) =>
        new()
        {
            type = INPUT_MOUSE,
            u = new INPUT.Union
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = data,
                    dwFlags = flags,
                    dwExtraInfo = ExtraInfo,
                },
            },
        };
    private static void SendMouse(uint flags, uint data = 0)
    {
        if (SendInput(1, [MouseInput(flags, data: data)], InputSize) == 0)
            throw Blocked("Mouse");
    }

    private static InvalidOperationException Blocked(string what) =>
        new($"{what} input was blocked by Windows — the target window may be elevated " +
            "(running as admin), part of the UAC secure desktop, or otherwise protected.");

    // ---- mouse actions ----

    public enum MouseButton { Left, Right, Middle }

    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct ScreenPoint(int X, int Y);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(ScreenPoint point, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(in RECTL rect, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out ScreenPoint point);

    public static ScreenPoint CursorPosition() =>
        GetCursorPos(out var point) ? point : throw new InvalidOperationException("Could not read the cursor position.");

    private static INPUT MouseMoveInput(ScreenPoint point)
    {
        var (x, y) = point;
        var (vx, vy, vw, vh) = VirtualScreen();
        if (x < vx || y < vy || (long)x >= (long)vx + vw || (long)y >= (long)vy + vh ||
            MonitorFromPoint(point, 0) == IntPtr.Zero)
            throw new ArgumentException($"Point ({x}, {y}) is outside the active monitors. Take a screenshot to check the coordinates.");

        return MouseInput(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK |
            MOUSEEVENTF_MOVE_NOCOALESCE, ToAbsolute(x, vx, vw), ToAbsolute(y, vy, vh));
    }

    public static void MoveMouse(int x, int y) => SendMove(MouseMoveInput(new ScreenPoint(x, y)));

    private static void SendMove(INPUT input)
    {
        if (SendInput(1, [input], InputSize) != 1)
            throw Blocked("Mouse movement");
    }

    private static (uint Down, uint Up) ButtonFlags(MouseButton button) => button switch
    {
        MouseButton.Left => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        MouseButton.Right => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
        _ => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
    };

    internal static void SetMouseButton(MouseButton button, bool pressed)
    {
        var (down, up) = ButtonFlags(button);
        SendMouse(pressed ? down : up);
    }

    public static void Click(int x, int y, MouseButton button, bool doubleClick, CancellationToken ct)
    {
        var move = MouseMoveInput(new ScreenPoint(x, y));
        var (down, up) = ButtonFlags(button);
        INPUT[] click = [move, MouseInput(down), MouseInput(up)];
        SendClick();
        if (doubleClick)
        {
            Wait(50, ct);
            SendClick();
        }

        void SendClick()
        {
            ct.ThrowIfCancellationRequested();
            uint sent = SendInput((uint)click.Length, click, InputSize);
            if (sent == click.Length) return;
            if (sent == 2) SendMouse(up);
            throw Blocked("Mouse click");
        }
    }

    /// <summary>Wheel scroll; optionally move the cursor to (x, y) first.</summary>
    public static void Scroll(int? x, int? y, string direction, int amount)
    {
        uint delta = (uint)(120 * Math.Clamp(amount, 1, 10));
        var (wheel, data) = direction switch
        {
            "up" => (MOUSEEVENTF_WHEEL, delta),
            "down" => (MOUSEEVENTF_WHEEL, unchecked(0u - delta)),
            "left" => (MOUSEEVENTF_HWHEEL, unchecked(0u - delta)),
            "right" => (MOUSEEVENTF_HWHEEL, delta),
            _ => throw new ArgumentException($"Unknown scroll direction '{direction}' (use up/down/left/right)."),
        };
        INPUT[] inputs = x is int px && y is int py
            ? [MouseMoveInput(new ScreenPoint(px, py)), MouseInput(wheel, data: data)]
            : [MouseInput(wheel, data: data)];
        if (SendInput((uint)inputs.Length, inputs, InputSize) != inputs.Length)
            throw Blocked("Mouse wheel");
    }

    /// <summary>Follows a polyline, holding an optional button only for this call.</summary>
    public static void MovePath(ScreenPoint[] points, MouseButton? button, int durationMs, CancellationToken ct)
    {
        var start = MouseMoveInput(points[0]);
        var moves = GetPathSteps(points, durationMs)
            .Select(step => (Input: MouseMoveInput(step.Point), step.AtMs)).ToArray();

        ct.ThrowIfCancellationRequested();
        SendMove(start);
        if (button is not { } held)
        {
            PlayMoves();
            return;
        }

        var (down, up) = ButtonFlags(held);
        ct.ThrowIfCancellationRequested();
        SendMouse(down);
        try
        {
            Wait(25, ct);
            PlayMoves();
        }
        finally
        {
            SendMouse(up);
        }

        void PlayMoves()
        {
            var clock = Stopwatch.StartNew();
            foreach (var (input, atMs) in moves)
            {
                Wait(Math.Max(0, atMs - (int)clock.ElapsedMilliseconds), ct);
                SendMove(input);
            }
        }
    }

    internal static IEnumerable<(ScreenPoint Point, int AtMs)> GetPathSteps(ScreenPoint[] points, int durationMs)
    {
        var lengths = new double[points.Length - 1];
        for (int i = 0; i < lengths.Length; i++)
        {
            double dx = (double)points[i + 1].X - points[i].X;
            double dy = (double)points[i + 1].Y - points[i].Y;
            lengths[i] = Math.Sqrt(dx * dx + dy * dy);
        }

        // Allocate time by distance and keep every waypoint, even on short segments.
        double total = lengths.Sum();
        double elapsed = 0;
        for (int i = 0; i < lengths.Length; i++)
        {
            double segmentMs = total == 0 ? (double)durationMs / lengths.Length : durationMs * lengths[i] / total;
            int steps = Math.Max(1, (int)Math.Ceiling(segmentMs / 12));
            var from = points[i];
            var to = points[i + 1];
            for (int step = 1; step <= steps; step++)
            {
                double fraction = (double)step / steps;
                var point = new ScreenPoint(
                    (int)Math.Round(from.X + ((double)to.X - from.X) * fraction),
                    (int)Math.Round(from.Y + ((double)to.Y - from.Y) * fraction));
                yield return (point, (int)Math.Round(elapsed + segmentMs * fraction));
            }
            elapsed += segmentMs;
        }

    }

    internal static void Wait(int milliseconds, CancellationToken ct)
    {
        if (milliseconds > 0) ct.WaitHandle.WaitOne(milliseconds);
        ct.ThrowIfCancellationRequested();
    }

    // ---- keyboard actions ----

    /// <summary>
    /// Types text via KEYEVENTF_UNICODE — layout-independent and handles any
    /// Unicode (surrogate pairs travel as two units, which is correct).
    /// Newlines are injected as real Enter presses: many apps (Notepad
    /// included) ignore an injected Unicode LF character, which silently
    /// collapses multi-line text into one line.
    /// </summary>
    public static void TypeText(string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return;

        text = text.Replace("\r\n", "\n").Replace('\r', '\n');

        var batch = new List<INPUT>(256);
        foreach (char c in text)
        {
            if (c == '\n')
            {
                batch.Add(KeyVkInput(VK_RETURN, 0));
                batch.Add(KeyVkInput(VK_RETURN, KEYEVENTF_KEYUP));
            }
            else
            {
                batch.Add(KeyInput(c, KEYEVENTF_UNICODE));
                batch.Add(KeyInput(c, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
            }
            if (batch.Count >= 256)
            {
                FlushText(batch, ct);
                batch.Clear();
            }
        }
        if (batch.Count > 0) FlushText(batch, ct);
    }

    private const ushort VK_RETURN = 0x0D;

    private static INPUT KeyInput(char c, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new INPUT.Union
        {
            ki = new KEYBDINPUT { wVk = 0, wScan = c, dwFlags = flags, dwExtraInfo = ExtraInfo },
        },
    };

    private static INPUT KeyVkInput(ushort vk, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new INPUT.Union
        {
            ki = new KEYBDINPUT { wVk = vk, dwFlags = flags, dwExtraInfo = ExtraInfo },
        },
    };

    private static void FlushText(List<INPUT> batch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int sent = (int)SendInput((uint)batch.Count, batch.ToArray(), InputSize);
        if (sent == batch.Count) return;
        if (sent % 2 != 0) SendInput(1, [batch[sent]], InputSize);
        throw Blocked("Keyboard");
    }

    private static readonly Dictionary<string, ushort> KeyVk = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Modifiers = new(StringComparer.OrdinalIgnoreCase)
        { "ctrl", "control", "alt", "menu", "shift", "win", "windows", "meta", "super", "lwin", "rwin" };

    static ComputerUse()
    {
        KeyVk["backspace"] = 0x08;
        KeyVk["tab"] = 0x09;
        KeyVk["enter"] = 0x0D;
        KeyVk["return"] = 0x0D;
        KeyVk["shift"] = 0x10;
        KeyVk["ctrl"] = 0x11;
        KeyVk["control"] = 0x11;
        KeyVk["alt"] = 0x12;
        KeyVk["menu"] = 0x12;
        KeyVk["pause"] = 0x13;
        KeyVk["capslock"] = 0x14;
        KeyVk["escape"] = 0x1B;
        KeyVk["esc"] = 0x1B;
        KeyVk["space"] = 0x20;
        KeyVk["pageup"] = 0x21;
        KeyVk["pagedown"] = 0x22;
        KeyVk["end"] = 0x23;
        KeyVk["home"] = 0x24;
        KeyVk["left"] = 0x25;
        KeyVk["up"] = 0x26;
        KeyVk["right"] = 0x27;
        KeyVk["printscreen"] = 0x2C;
        KeyVk["insert"] = 0x2D;
        KeyVk["delete"] = 0x2E;
        KeyVk["del"] = 0x2E;
        KeyVk["win"] = 0x5B;
        KeyVk["windows"] = 0x5B;
        KeyVk["meta"] = 0x5B;
        KeyVk["super"] = 0x5B;
        KeyVk["lwin"] = 0x5B;
        KeyVk["rwin"] = 0x5C;
        KeyVk["numlock"] = 0x90;
        KeyVk["scrolllock"] = 0x91;
        KeyVk["multiply"] = 0x6A;
        KeyVk["add"] = 0x6B;
        KeyVk["separator"] = 0x6C;
        KeyVk["subtract"] = 0x6D;
        KeyVk["decimal"] = 0x6E;
        KeyVk["divide"] = 0x6F;
        for (char c = 'A'; c <= 'Z'; c++) KeyVk[c.ToString()] = c;
        for (char c = '0'; c <= '9'; c++) KeyVk[c.ToString()] = c;
        for (int f = 1; f <= 24; f++) KeyVk["f" + f] = (ushort)(0x70 + f - 1);
    }

    /// <summary>Presses a single named key (enter, esc, tab, f5, up, win…) or one character.</summary>
    public static void PressKey(string name, CancellationToken ct)
    {
        name = name.Trim();
        if (name.Length == 0)
            throw new ArgumentException("Missing key name.");

        // Combinations are a hotkey — accept them here too so "ctrl+a" via the
        // key action works instead of erroring out.
        if (name.Length > 1 && name.Contains('+'))
        {
            PressHotkey(name, ct);
            return;
        }

        if (KeyVk.TryGetValue(name, out ushort vk))
        {
            PressChord([vk], ct);
        }
        else if (name.Length == 1)
        {
            TypeText(name, ct); // single symbol character
        }
        else
        {
            throw new ArgumentException(
                $"Unknown key '{name}'. Use a key name (enter, esc, tab, space, up, f5, win, …) or a single character.");
        }
    }

    /// <summary>Presses a '+'-joined combination, e.g. ctrl+shift+s or alt+tab.</summary>
    public static void PressHotkey(string combo, CancellationToken ct)
    {
        var tokens = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            throw new ArgumentException("Missing hotkey combination.");

        var mods = new List<ushort>();
        ushort? main = null;
        foreach (var token in tokens)
        {
            if (Modifiers.Contains(token))
            {
                ushort modifier = KeyVk[token];
                if (!mods.Contains(modifier)) mods.Add(modifier);
            }
            else if (main is null && KeyVk.TryGetValue(token, out var vk))
            {
                main = vk;
            }
            else
            {
                throw new ArgumentException(
                    $"Unknown key '{token}' in hotkey '{combo}'. Separate with '+' (ctrl+shift+s); " +
                    "for a literal '+' key use the key action with the plus character.");
            }
        }
        if (main is null)
            throw new ArgumentException($"Hotkey '{combo}' has no non-modifier key.");
        if (main == KeyVk["delete"] && mods.Contains(KeyVk["ctrl"]) && mods.Contains(KeyVk["alt"]))
            throw new NotSupportedException(
                "Ctrl+Alt+Del is a Windows secure attention sequence and cannot be injected.");

        mods.Add(main.Value);
        PressChord(mods, ct);
    }

    private static void PressChord(IReadOnlyList<ushort> keys, CancellationToken ct)
    {
        var inputs = new INPUT[keys.Count * 2];
        for (int i = 0; i < keys.Count; i++)
        {
            inputs[i] = KeyVkInput(keys[i], 0);
            inputs[inputs.Length - 1 - i] = KeyVkInput(keys[i], KEYEVENTF_KEYUP);
        }

        ct.ThrowIfCancellationRequested();
        int sent = (int)SendInput((uint)inputs.Length, inputs, InputSize);
        if (sent == inputs.Length) return;
        int held = Math.Min(sent, inputs.Length - sent);
        if (held > 0) SendInput((uint)held, inputs[^held..], InputSize);
        throw Blocked("Keyboard");
    }

    // ---- windows ----

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private const int MaxWindowListEntries = 60;

    /// <summary>Frontmost visible window whose title contains the substring (case-insensitive).</summary>
    private static (IntPtr Hwnd, string Title) FindWindowByTitle(string titleSubstring)
    {
        IntPtr found = IntPtr.Zero;
        string foundTitle = "";

        EnumWindowsProc callback = (hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            int len = GetWindowTextLength(hWnd);
            if (len == 0) return true;
            var title = new StringBuilder(len + 1);
            GetWindowText(hWnd, title, title.Capacity);
            if (title.ToString().Contains(titleSubstring, StringComparison.OrdinalIgnoreCase))
            {
                found = hWnd;
                foundTitle = title.ToString();
                return false; // stop at the frontmost match
            }
            return true;
        };
        EnumWindows(callback, IntPtr.Zero);
        return (found, foundTitle);
    }

    /// <summary>
    /// Visible top-level windows with titles, in z-order (frontmost first),
    /// annotated with process, pid, position/size and state.
    /// </summary>
    public static string ListWindows()
    {
        var lines = new List<string>();
        IntPtr foreground = GetForegroundWindow();

        EnumWindowsProc callback = (hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;

            int len = GetWindowTextLength(hWnd);
            if (len == 0) return true;
            var title = new StringBuilder(len + 1);
            GetWindowText(hWnd, title, title.Capacity);
            if (title.Length == 0) return true;

            if (!GetWindowRect(hWnd, out var r)) return true;
            if (r.Right - r.Left <= 0 || r.Bottom - r.Top <= 0) return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            string process;
            try
            {
                using var owner = Process.GetProcessById((int)pid);
                process = owner.ProcessName;
            }
            catch { process = "?"; }

            string state = hWnd == foreground ? " [foreground]" : IsIconic(hWnd) ? " [minimized]" : "";
            lines.Add($"- “{title}”  ({process}, pid {pid}, {r.Left},{r.Top} {r.Right - r.Left}x{r.Bottom - r.Top}){state}");
            return lines.Count < MaxWindowListEntries;
        };
        EnumWindows(callback, IntPtr.Zero);

        return lines.Count == 0
            ? "No visible windows with titles were found."
            : $"{lines.Count} window(s), frontmost first:\n" + string.Join('\n', lines);
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECTL lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECTL
    {
        public int Left, Top, Right, Bottom;
    }

    /// <summary>
    /// Brings the frontmost visible window whose title contains
    /// <paramref name="titleSubstring"/> to the foreground. Best effort:
    /// Windows may refuse when the target is elevated.
    /// </summary>
    public static string FocusWindow(string titleSubstring, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(titleSubstring))
            throw new ArgumentException("Missing window title substring.");

        var (found, foundTitle) = FindWindowByTitle(titleSubstring);
        if (found == IntPtr.Zero)
            throw new ArgumentException($"No visible window with “{titleSubstring}” in its title. " +
                "Use the list_windows action to see what is open.");

        ct.ThrowIfCancellationRequested();
        if (IsIconic(found))
            ShowWindowAsync(found, SW_RESTORE);

        bool focused = TryFocus(found, ct);
        if (!focused)
        {
            Wait(60, ct);
            focused = TryFocus(found, ct);
        }
        if (!focused)
            throw new InvalidOperationException($"Windows did not bring “{foundTitle}” to the foreground. " +
                "Use a fresh screenshot to locate the window or its taskbar button before clicking.");
        return $"Focused window: “{foundTitle}”.";
    }

    /// <summary>
    /// The AttachThreadInput dance defeats the foreground lock: the CALLING
    /// thread must be attached to the thread owning the current foreground
    /// window (attaching other pairs does nothing). SetForegroundWindow's
    /// effect can lag a few ms, so poll briefly before giving up.
    /// </summary>
    private static bool TryFocus(IntPtr hwnd, CancellationToken ct)
    {
        uint current = GetCurrentThreadId();
        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        bool attached = fgThread != 0 && fgThread != current && AttachThreadInput(current, fgThread, true);
        try { SetForegroundWindow(hwnd); }
        finally
        {
            if (attached) AttachThreadInput(current, fgThread, false);
        }

        for (int i = 0; i < 15; i++)
        {
            if (GetForegroundWindow() == hwnd && !IsIconic(hwnd)) return true;
            Wait(20, ct);
        }
        return false;
    }
}

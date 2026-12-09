using Avalonia;
using Avalonia.Input;
using Glint.Services;

namespace Glint.Windows;

public partial class SessionWindow
{
    private const double ResizeGrip = 8;
    private const double ResizeCorner = 20;
    private const double MinimumSurfaceWidth = 420;
    private const double MinimumSurfaceHeight = 250;

    private static readonly Cursor HorizontalResizeCursor = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor VerticalResizeCursor = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor NorthwestResizeCursor = new(StandardCursorType.TopLeftCorner);
    private static readonly Cursor NortheastResizeCursor = new(StandardCursorType.TopRightCorner);

    private readonly record struct ResizeDirection(int X, int Y);
    private sealed record ResizeDrag(IPointer Pointer, ResizeDirection Direction, PixelPoint Start,
        NativeMethods.RECT Bounds, int MinimumWidth, int MinimumHeight);

    private ResizeDrag? _resizeDrag;

    private ResizeDirection GetResizeDirection(Point point)
    {
        if (_shown != View.Conversation || _target != View.Conversation || _motion.IsEnabled)
            return default;

        var size = Surface.Bounds.Size;
        if (!new Rect(size).Inflate(ResizeGrip).Contains(point)) return default;

        double right = size.Width - point.X;
        double bottom = size.Height - point.Y;
        int x = point.X <= ResizeGrip ? -1 : right <= ResizeGrip ? 1 : 0;
        int y = point.Y <= ResizeGrip ? -1 : bottom <= ResizeGrip ? 1 : 0;

        if (x != 0 && y == 0)
            y = point.Y <= ResizeCorner ? -1 : bottom <= ResizeCorner ? 1 : 0;
        if (y != 0 && x == 0)
            x = point.X <= ResizeCorner ? -1 : right <= ResizeCorner ? 1 : 0;

        return new ResizeDirection(x, y);
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_resizeDrag is not null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var direction = GetResizeDirection(e.GetPosition(Surface));
        if (direction == default) return;
        NativeMethods.RECT bounds;
        if (OperatingSystem.IsWindows())
        {
            if (TryGetPlatformHandle() is not { } handle || !NativeMethods.GetWindowRect(handle.Handle, out bounds))
                return;
        }
        else
        {
            bounds = new NativeMethods.RECT
            {
                Left = Position.X,
                Top = Position.Y,
                Right = Position.X + (int)Math.Round(ClientSize.Width * RenderScaling),
                Bottom = Position.Y + (int)Math.Round(ClientSize.Height * RenderScaling),
            };
        }

        int minimumWidth = (int)Math.Ceiling(MinimumSurfaceWidth * RenderScaling);
        int minimumHeight = (int)Math.Ceiling(MinimumSurfaceHeight * RenderScaling);
        _resizeDrag = new ResizeDrag(e.Pointer, direction, this.PointToScreen(e.GetPosition(this)), bounds,
            Math.Min(minimumWidth, bounds.Right - bounds.Left),
            Math.Min(minimumHeight, bounds.Bottom - bounds.Top));
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void OnResizePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_resizeDrag is not { } drag)
        {
            Cursor = GetResizeDirection(e.GetPosition(Surface)) switch
            {
                (0, 0) => null,
                (_, 0) => HorizontalResizeCursor,
                (0, _) => VerticalResizeCursor,
                (-1, -1) or (1, 1) => NorthwestResizeCursor,
                _ => NortheastResizeCursor,
            };
            return;
        }

        if (e.Pointer != drag.Pointer || TryGetPlatformHandle() is not { } handle) return;

        var delta = this.PointToScreen(e.GetPosition(this)) - drag.Start;
        var bounds = drag.Bounds;
        if (drag.Direction.X < 0) bounds.Left = Math.Min(bounds.Left + delta.X, bounds.Right - drag.MinimumWidth);
        if (drag.Direction.X > 0) bounds.Right = Math.Max(bounds.Right + delta.X, bounds.Left + drag.MinimumWidth);
        if (drag.Direction.Y < 0) bounds.Top = Math.Min(bounds.Top + delta.Y, bounds.Bottom - drag.MinimumHeight);
        if (drag.Direction.Y > 0) bounds.Bottom = Math.Max(bounds.Bottom + delta.Y, bounds.Top + drag.MinimumHeight);

        if (OperatingSystem.IsWindows())
        {
            NativeMethods.SetWindowPos(handle.Handle, IntPtr.Zero, bounds.Left, bounds.Top,
                bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        }
        else
        {
            Width = (bounds.Right - bounds.Left) / RenderScaling;
            Height = (bounds.Bottom - bounds.Top) / RenderScaling;
            Position = new PixelPoint(bounds.Left, bounds.Top);
        }
        e.Handled = true;
    }

    private void OnResizePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizeDrag?.Pointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left) return;
        EndResizeDrag();
        e.Handled = true;
    }

    private void OnResizeCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_resizeDrag?.Pointer == e.Pointer) EndResizeDrag();
    }

    private void EndResizeDrag()
    {
        var drag = _resizeDrag;
        _resizeDrag = null;
        if (drag?.Pointer.Captured == this) drag.Pointer.Capture(null);
        Cursor = null;
    }
}

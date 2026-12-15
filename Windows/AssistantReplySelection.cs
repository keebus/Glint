using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MarkdownTextBlock = Glint.Windows.MarkdownRenderer.MarkdownTextBlock;

namespace Glint.Windows;

// Give the separately rendered Markdown blocks one set of text offsets for selection and copy.
internal sealed class AssistantReplySelection
{
    private sealed record Part(MarkdownTextBlock Block, int Start, int Length)
    {
        public int End => Start + Length;
    }

    private sealed record Document(Part[] Parts, string Text);

    private readonly ScrollViewer _scroll;
    private readonly Panel _body;
    private readonly DispatcherTimer _edgeScroll = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private Document? _document;
    private Part? _pressedPart;
    private IPointer? _pointer;
    private Point _pressPosition;
    private Point _position;
    private bool _dragging;
    private int _anchor;
    private int _end;
    private Action? _refreshWhenIdle;

    private bool HasRange => _document is not null && _anchor != _end;
    internal bool IsActive => _pointer is not null || HasRange;

    internal AssistantReplySelection(Control owner, ScrollViewer scroll, Panel body, Control? composer = null)
    {
        _scroll = scroll;
        _body = body;
        owner.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, handledEventsToo: true);
        owner.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
        owner.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel);
        owner.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        owner.AddHandler(SelectableTextBlock.CopyingToClipboardEvent, OnCopying);
        owner.LostFocus += OnLostFocus;
        owner.DetachedFromVisualTree += (_, _) => Clear();
        _scroll.ScrollChanged += (_, e) =>
        {
            if (e.OffsetDelta.Y != 0 && _dragging) ExtendToPointer();
        };
        _edgeScroll.Tick += (_, _) => ScrollAtEdge(composer);
    }

    private static MarkdownTextBlock? ReplyBlock(object? source) =>
        source is MarkdownTextBlock { IsAssistantReply: true } block ? block : null;

    private Document ReadDocument()
    {
        var text = new StringBuilder();
        var parts = new List<Part>();
        foreach (var block in _body.GetVisualDescendants().OfType<MarkdownTextBlock>())
        {
            if (!block.IsAssistantReply || !block.IsEffectivelyVisible) continue;
            if (parts.Count > 0) text.Append(block.CopySeparator);
            var value = block.PlainText;
            parts.Add(new Part(block, text.Length, value.Length));
            text.Append(value);
        }
        return new Document(parts.ToArray(), text.ToString());
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(_body).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        var block = ReplyBlock(e.Source);
        // The window captures a press on blank space to initiate a window move.
        if (block is null || e.Pointer.Type != PointerType.Mouse || e.Pointer.Captured != block)
        {
            Clear();
            return;
        }

        Part? shiftAnchor = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            ? _document?.Parts.LastOrDefault(part => part.Start <= _anchor)
            : null;
        int shiftOffset = _anchor - (shiftAnchor?.Start ?? 0);
        Clear(block);
        _document = ReadDocument();
        _pressedPart = _document.Parts.FirstOrDefault(part => part.Block == block);
        if (_pressedPart is not { } pressed) return;

        _pointer = e.Pointer;
        pressed.Block.PointerCaptureLost += OnPointerCaptureLost;
        _pressPosition = _position = e.GetPosition(_scroll);
        if (shiftAnchor is not null && _document.Parts.FirstOrDefault(part => part.Block == shiftAnchor.Block) is { } anchor)
        {
            _anchor = anchor.Start + Math.Clamp(shiftOffset, 0, anchor.Length);
            SetRange(OffsetAt(pressed, e.GetPosition(block)));
        }
        else
        {
            _anchor = pressed.Start + Math.Clamp(block.SelectionStart, 0, pressed.Length);
            _end = pressed.Start + Math.Clamp(block.SelectionEnd, 0, pressed.Length);
        }
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pointer != e.Pointer || !e.GetCurrentPoint(_body).Properties.IsLeftButtonPressed) return;
        UpdateDrag(e);
        // Keep the native paragraph selection from overwriting the shared range.
        e.Handled = true;
    }

    private void UpdateDrag(PointerEventArgs e)
    {
        _position = e.GetPosition(_scroll);
        if (!_dragging)
        {
            var delta = _position - _pressPosition;
            var tap = TopLevel.GetTopLevel(_body)?.PlatformSettings?.GetTapSize(e.Pointer.Type) ?? new Size(4, 4);
            if (Math.Abs(delta.X) <= tap.Width / 2 && Math.Abs(delta.Y) <= tap.Height / 2) return;
            _dragging = true;
            _edgeScroll.Start();
        }
        ExtendToPointer();
    }

    private void ExtendToPointer()
    {
        if (_document is not { } document || _scroll.TranslatePoint(_position, _body) is not { } point)
            return;

        Part? nearest = null;
        var nearestOrigin = default(Point);
        double best = double.PositiveInfinity;
        foreach (var part in document.Parts)
        {
            if (part.Length == 0 || part.Block.TranslatePoint(default, _body) is not { } origin) continue;
            var bounds = new Rect(origin, part.Block.Bounds.Size);
            double dx = Math.Max(0, Math.Max(bounds.X - point.X, point.X - bounds.Right));
            double dy = Math.Max(0, Math.Max(bounds.Y - point.Y, point.Y - bounds.Bottom));
            double distance = dx * dx + dy * dy;
            if (distance >= best) continue;
            nearest = part;
            nearestOrigin = origin;
            best = distance;
            if (distance == 0) break;
        }

        if (nearest is null) return;
        int offset = OffsetAt(nearest, point - new Vector(nearestOrigin.X, nearestOrigin.Y));
        if (offset != _end) SetRange(offset);
    }

    private static int OffsetAt(Part part, Point point)
    {
        if (point.Y < 0) return part.Start;
        if (point.Y > part.Block.Bounds.Height) return part.End;
        var padding = part.Block.Padding;
        int index = part.Block.GetTextLayoutForHitTest()
            .HitTestPoint(point - new Vector(padding.Left, padding.Top)).TextPosition;
        return part.Start + Math.Clamp(index, 0, part.Length);
    }

    private void ScrollAtEdge(Control? composer)
    {
        if (_pointer is null) return;
        const double edge = 22;
        var offset = _scroll.Offset;
        var bottom = _scroll.Viewport.Height - edge;
        if (composer is { IsHitTestVisible: true })
            bottom -= composer.Bounds.Height;
        double delta = _position.Y < edge ? _position.Y - edge : Math.Max(0, _position.Y - bottom);
        double limit = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        double y = Math.Clamp(offset.Y + Math.Clamp(delta * 0.4, -40, 40), 0, limit);
        if (y != offset.Y) _scroll.Offset = new Vector(offset.X, y);
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pointer || e.InitialPressMouseButton != MouseButton.Left) return;
        UpdateDrag(e);
        FinishDrag();
    }

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _pointer) FinishDrag();
    }

    private void FinishDrag()
    {
        _pointer = null;
        _dragging = false;
        if (_pressedPart is { } pressed) pressed.Block.PointerCaptureLost -= OnPointerCaptureLost;
        _pressedPart = null;
        _edgeScroll.Stop();
        if (_refreshWhenIdle is not { } refresh) return;
        _refreshWhenIdle = null;
        Dispatcher.UIThread.Post(refresh);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (ReplyBlock(e.Source) is not { } block ||
            TopLevel.GetTopLevel(_body)?.PlatformSettings?.HotkeyConfiguration is not { } keys) return;

        if (keys.SelectAll.Any(key => key.Matches(e)))
        {
            Clear(block);
            _document = ReadDocument();
            _anchor = 0;
            SetRange(_document.Text.Length);
            e.Handled = true;
        }
        else if (HasRange && keys.Copy.Any(key => key.Matches(e)))
        {
            e.Handled = true;
            _ = CopyAsync();
        }
    }

    private void OnCopying(object? sender, RoutedEventArgs e)
    {
        if (!HasRange || ReplyBlock(e.Source) is null) return;
        e.Handled = true;
        _ = CopyAsync();
    }

    private async Task CopyAsync()
    {
        if (_document is not { } document || TopLevel.GetTopLevel(_body)?.Clipboard is not { } clipboard)
            return;
        try { await clipboard.SetTextAsync(document.Text[Math.Min(_anchor, _end)..Math.Max(_anchor, _end)]); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
    }

    private void SetRange(int end)
    {
        _end = end;
        Paint();
    }

    private void Paint()
    {
        if (_document is not { } document) return;
        int start = Math.Min(_anchor, _end);
        int end = Math.Max(_anchor, _end);
        foreach (var part in document.Parts)
        {
            if (part.End <= start || part.Start >= end)
            {
                if (part.Block.CanCopy) part.Block.ClearSelection();
                continue;
            }
            part.Block.SelectionStart = Math.Clamp(start - part.Start, 0, part.Length);
            part.Block.SelectionEnd = Math.Clamp(end - part.Start, 0, part.Length);
        }
    }

    private void OnLostFocus(object? sender, RoutedEventArgs e)
    {
        if (!HasRange) return;
        // Focus may move to another paragraph or to the Copy flyout for this same selection.
        Dispatcher.UIThread.Post(() =>
        {
            if (ReplyBlock(TopLevel.GetTopLevel(_body)?.FocusManager?.GetFocusedElement()) is { } focused &&
                _body.IsVisualAncestorOf(focused))
            {
                if (HasRange) Paint();
            }
            else if (ReplyBlock(e.Source)?.ContextFlyout?.IsOpen != true)
                Clear();
        });
    }

    internal Action? OnRemoving(Control region)
    {
        if (_document is not { } previous || !RangeIntersects(region))
        {
            if (_pressedPart is { } pressed && region.IsVisualAncestorOf(pressed.Block)) Clear();
            return null;
        }

        // The final exchange replaces the live controls. Rebind only if the selected
        // text survived Markdown parsing and any intermediate updates folding away.
        int start = Math.Min(_anchor, _end);
        int end = Math.Max(_anchor, _end);
        int anchor = _anchor;
        int caret = _end;
        bool restoreFocus = region.IsKeyboardFocusWithin;
        Clear();
        return () =>
        {
            var current = ReadDocument();
            if (current.Text.Length < end ||
                !current.Text.AsSpan(start, end - start).SequenceEqual(previous.Text.AsSpan(start, end - start)))
                return;

            _document = current;
            _anchor = anchor;
            SetRange(caret);
            if (restoreFocus)
                current.Parts.FirstOrDefault(part => part.Start < end && part.End > start)?.Block.Focus();
        };
    }

    private bool RangeIntersects(Control region) =>
        HasRange && _document?.Parts.Any(part => part.Start < Math.Max(_anchor, _end) &&
            part.End > Math.Min(_anchor, _end) && region.IsVisualAncestorOf(part.Block)) == true;

    internal void Clear(MarkdownTextBlock? except = null)
    {
        if (_document is { } document)
            foreach (var part in document.Parts)
                if (part.Block != except) part.Block.ClearSelection();

        _document = null;
        FinishDrag();
    }

    internal bool DeferRefresh(Control region, Action refresh)
    {
        if (_pointer is null && !RangeIntersects(region)) return false;
        _refreshWhenIdle = refresh;
        return true;
    }
}

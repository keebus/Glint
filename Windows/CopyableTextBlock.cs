using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Glint.Windows;

internal class CopyableTextBlock : SelectableTextBlock
{
    private PointerPressedEventArgs? _actionPress;
    private InputElement? _actionOwner;
    private bool _gestureMoved;
    private bool _selectingWithPointer;
    private Action? _refreshWhenUnfocused;

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    internal TextLayout GetTextLayoutForHitTest()
    {
        // Updating the selection invalidates the inline runs until the next measure pass.
        if (!IsMeasureValid && LayoutInformation.GetPreviousMeasureConstraint(this) is { } constraint)
            Measure(constraint);
        return TextLayout;
    }

    internal bool IsOverText(Point point)
    {
        // HitTestPoint.IsInside compares the block-relative Y to a single line's height.
        // Only give the window the space clearly beyond the end of the actual line.
        double y = point.Y - Padding.Top;
        foreach (var line in GetTextLayoutForHitTest().TextLines)
        {
            if (y < line.Height)
            {
                const double slop = 5;
                double x = point.X - Padding.Left;
                return x >= line.Start - slop && x <= line.Start + line.WidthIncludingTrailingWhitespace + slop;
            }
            y -= line.Height;
        }
        return true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        _actionPress = null;
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed &&
            this.GetVisualAncestors().FirstOrDefault(ancestor => ancestor is Button or ListBoxItem or ComboBox or MenuItem)
                is InputElement owner)
        {
            // Touch and pen taps keep the enclosing control's native gestures and scrolling.
            if (e.Pointer.Type != PointerType.Mouse) return;
            _actionPress = e;
            _actionOwner = owner;
            _gestureMoved = false;
        }

        _selectingWithPointer = true;
        base.OnPointerPressed(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_actionPress is { } press && press.Pointer == e.Pointer)
            _gestureMoved |= IsOutsideTap(press, e);
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        var press = _actionPress;
        var owner = _actionOwner;
        _actionPress = null;
        _actionOwner = null;
        base.OnPointerReleased(e);

        if (press?.Pointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left) return;
        if (_gestureMoved || CanCopy || IsOutsideTap(press, e) ||
            !new Rect(Bounds.Size).Contains(e.GetPosition(this)) || this.GetVisualParent() is not Interactive parent)
        {
            e.Handled = true;
            return;
        }

        // A click still reaches the enclosing control, including its native selection or flyout.
        // Start above this label so the press isn't interpreted as another text gesture.
        press.Handled = false;
        parent.RaiseEvent(press);
        Dispatcher.UIThread.Post(() =>
        {
            if (IsFocused) owner?.Focus(NavigationMethod.Pointer);
        });
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _actionPress = null;
        _actionOwner = null;
        _selectingWithPointer = false;
        base.OnPointerCaptureLost(e);
        if (!CanCopy) RefreshAfterSelection();
    }

    internal static bool DeferRefresh(Control region, Action refresh)
    {
        if (ActiveSelection(region) is not { } text) return false;
        text._refreshWhenUnfocused = refresh;
        return true;
    }

    internal static CopyableTextBlock? ActiveSelection(Control region)
    {
        return TopLevel.GetTopLevel(region)?.FocusManager?.GetFocusedElement() is CopyableTextBlock text &&
               (text._selectingWithPointer || text.CanCopy) &&
               (text == region || region.IsVisualAncestorOf(text))
            ? text
            : null;
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        RefreshAfterSelection();
    }

    private void RefreshAfterSelection()
    {
        if (_refreshWhenUnfocused is not { } refresh) return;
        _refreshWhenUnfocused = null;
        if (ContextFlyout is { IsOpen: true } flyout)
        {
            flyout.Closed += RefreshAfterFlyout;
            void RefreshAfterFlyout(object? sender, EventArgs args)
            {
                flyout.Closed -= RefreshAfterFlyout;
                Dispatcher.UIThread.Post(refresh);
            }
        }
        else
        {
            Dispatcher.UIThread.Post(refresh);
        }
    }

    private bool IsOutsideTap(PointerPressedEventArgs press, PointerEventArgs current)
    {
        var tap = TopLevel.GetTopLevel(this)?.PlatformSettings?.GetTapSize(press.Pointer.Type) ?? new Size(4, 4);
        var delta = current.GetPosition(this) - press.GetPosition(this);
        return Math.Abs(delta.X) > tap.Width / 2 || Math.Abs(delta.Y) > tap.Height / 2;
    }
}

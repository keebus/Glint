using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Glint.Services;

namespace Glint.Windows;

public partial class SessionWindow : Window
{
    private enum View { Prompt, Progress, Summary, Conversation, ProviderStart }

    private const double SessionWidth = 820;
    private const double ConversationHeight = 620;
    internal const int SurfaceCornerRadius = 16;
    private const int TopInset = 32;
    private const double SwapPoint = 0.30;
    private const double GlareFadeSeconds = 0.5;
    private const double GlareHueCycleSeconds = 12.0;

    private readonly Dictionary<View, Control> _panes;
    private readonly DispatcherTimer _motion = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly DispatcherTimer _pulse = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer _glare = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer _modelNotice = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Stopwatch _motionClock = new();
    private readonly Stopwatch _pulseClock = new();
    private readonly Stopwatch _glareClock = new();
    private readonly GradientStop[] _glareStops;
    private readonly HslColor[] _glareBaseHsl;
    private readonly StringBuilder _stream = new();
    private readonly SessionShadow _shadow = new();

    private View _shown;
    private View _target;
    private PixelPoint _startPosition;
    private PixelPoint _endPosition;
    private double _startHeight;
    private double _endHeight;
    private double _startOpacity;
    private Size? _conversationSurfaceSize;
    private bool _animate;
    private bool _closing;
    private bool _showingWarning;
    private bool _shadowUpdateQueued;
    private bool _promptResizeQueued;
    private string _status = "";
    private TaskCompletionSource<bool>? _providerConfirmation;
    private PointerPressedEventArgs? _headerPress;

    internal event Action<PromptSubmission>? Submitted;
    internal event Action<PromptSubmission>? ContinueSubmitted;
    public event Action? OpenRequested;
    public event Action? DockRequested;
    public event Action? EscapePressed;
    public event Action? NewConversationRequested;
    internal event Action? ModelSwitchRequested;

    public bool IsPromptOpen => !_closing && IsVisible && _target == View.Prompt;

    public SessionWindow()
    {
        InitializeComponent();
        if (OperatingSystem.IsWindows()) FontFamily = new FontFamily("Segoe UI");
        Surface.CornerRadius = new CornerRadius(SurfaceCornerRadius);
        _glareStops = ((LinearGradientBrush)FocusGlare.Fill!).GradientStops.ToArray();
        _glareBaseHsl = _glareStops.Select(stop => stop.Color.ToHsl()).ToArray();
        _panes = new()
        {
            [View.Prompt] = PromptPane,
            [View.Progress] = ProgressPane,
            [View.Summary] = SummaryPane,
            [View.Conversation] = ConversationPane,
            [View.ProviderStart] = ProviderStartPane,
        };

        PromptPane.Submitted += prompt =>
        {
            if (_target == View.Prompt) Submitted?.Invoke(prompt);
        };
        PromptPane.ContentSizeChanged += QueuePromptResize;
        ConversationPane.ContinueSubmitted += prompt => ContinueSubmitted?.Invoke(prompt);
        ConversationPane.Dismissed += Close;
        SummaryPane.SetSummaryMode(true);

        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsActiveProperty || e.Property == IsPointerOverProperty)
                ConversationPane.SetComposerVisible(IsActive || IsPointerOver);
        };

        Opened += (_, _) =>
        {
            this.ExcludeFromCapture();
            QueueShadowUpdate();
        };
        Activated += (_, _) =>
        {
            QueueShadowUpdate();
            StartGlare();
        };
        PositionChanged += (_, _) => QueueShadowUpdate();
        SizeChanged += (_, _) => QueueShadowUpdate();
        ScalingChanged += (_, _) =>
        {
            QueueShadowUpdate();
            QueuePromptResize();
        };
        Deactivated += (_, _) =>
        {
            _glare.Stop();
            if (IsPromptOpen && !PromptPane.IsPickingFiles) Close();
        };
        Closing += (_, _) => _closing = true;
        Closed += (_, _) =>
        {
            _motion.Stop();
            _glare.Stop();
            _modelNotice.Stop();
            StopPulse();
            _shadow.Dispose();
            _providerConfirmation?.TrySetResult(false);
            _providerConfirmation = null;
        };
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel);
        PointerMoved += OnResizePointerMoved;
        PointerReleased += OnResizePointerReleased;
        PointerCaptureLost += OnResizeCaptureLost;
        PointerExited += (_, _) =>
        {
            if (_resizeDrag is null) Cursor = null;
        };
        Surface.PointerPressed += OnSurfacePointerPressed;
        Surface.PointerMoved += OnSurfacePointerMoved;
        Surface.PointerReleased += (_, e) =>
        {
            if (_headerPress?.Pointer == e.Pointer && e.InitialPressMouseButton == MouseButton.Left)
                _headerPress = null;
        };
        ConversationPane.Header.DoubleTapped += (_, e) =>
        {
            if (_target != View.Conversation || _motion.IsEnabled ||
                e.Source is not Visual source ||
                source.GetSelfAndVisualAncestors().Any(visual => visual is Button))
                return;

            e.Handled = true;
            DockRequested?.Invoke();
        };
        Surface.Tapped += (_, e) =>
        {
            if (e.Source is Visual source &&
                !source.GetSelfAndVisualAncestors().Any(visual => visual is Button))
                OpenConversation();
        };

        _motion.Tick += (_, _) => AnimateFrame();
        _pulse.Tick += (_, _) => ProgressPane.Pulse(_pulseClock.Elapsed.TotalSeconds);
        _glare.Tick += (_, _) => AnimateGlare();
        _modelNotice.Tick += (_, _) => SetModelNotice(null);
    }

    public void ShowPrompt()
    {
        PromptPane.Reset();
        ShowView(View.Prompt);
    }

    internal void BeginRun(string prompt, RunActivity activity, bool continuation, string status)
    {
        _status = status;
        _stream.Clear();

        if (continuation)
        {
            ConversationPane.BeginRun(prompt, activity, status);
        }
        else
        {
            ProgressPane.Begin(status);
            ShowView(View.Progress);
        }
    }

    public void SetStatus(string status)
    {
        _status = status;
        if (_target == View.Conversation) ConversationPane.SetStatus(status);
        else ProgressPane.SetStatus(status);
    }

    public void AppendStream(string delta)
    {
        _stream.Append(delta);
        if (_target == View.Conversation)
            ConversationPane.AppendStream(delta);
        else
            UpdateProgressStream();
    }

    private void UpdateProgressStream()
    {
        const int previewLength = 200;
        int start = Math.Max(0, _stream.Length - previewLength);
        if (start > 0 && char.IsLowSurrogate(_stream[start])) start++;
        var preview = _stream.ToString(start, _stream.Length - start);
        ProgressPane.SetStream(start > 0 ? "…" + preview : preview);
    }

    public void ClearStream()
    {
        _stream.Clear();
        if (_target == View.Conversation) ConversationPane.ClearStream();
        else ProgressPane.SetStream("");
    }

    public void ShowSummary(string summary, string label, bool warning = false)
    {
        _showingWarning = warning;
        SummaryPane.ShowSummary(summary, label);
        ShowView(View.Summary);
    }

    internal void ShowConversation(string prompt, IReadOnlyList<TranscriptExchange> transcript,
        RunActivity? activity)
    {
        ConversationPane.Present(prompt, transcript);
        if (activity is not null) ConversationPane.BeginRun(prompt, activity, _status, _stream.ToString());
        RestoreConversation();
    }

    public void RestoreConversation() => ShowView(View.Conversation);

    public void DockConversation(string summary, string label, bool running)
    {
        _conversationSurfaceSize = Surface.Bounds.Size;
        if (!running)
        {
            ShowSummary(summary, label);
            return;
        }

        ProgressPane.Begin(_status);
        UpdateProgressStream();
        ShowView(View.Progress);
    }

    internal void UpdateTranscript(string prompt, IReadOnlyList<TranscriptExchange> transcript) =>
        ConversationPane.UpdateTranscript(prompt, transcript);

    internal void RefreshActivity() => ConversationPane.RefreshActivity();

    public void ResetConversation(bool stoppingRun)
    {
        var confirmation = _providerConfirmation;
        _providerConfirmation = null;
        confirmation?.TrySetResult(false);
        _stream.Clear();
        ConversationPane.Reset(stoppingRun);
        if (_target == View.Conversation) FocusView();
        else ShowView(View.Conversation);
    }

    public void SetTitle(string title) => ConversationPane.SetTitle(title);
    public void EndRun() => ConversationPane.EndRun();

    public async Task<bool> ConfirmProviderStartAsync(string providerName)
    {
        var previousView = _target;
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _providerConfirmation = confirmation;
        ProviderStartMessage.Text = $"{Strings.Trunc(providerName, 64)} isn’t responding. Start it to send your prompt?";
        ShowView(View.ProviderStart);

        bool confirmed = await confirmation.Task;
        if (ReferenceEquals(_providerConfirmation, confirmation))
        {
            _providerConfirmation = null;
            if (confirmed || previousView == View.Conversation)
                ShowView(previousView);
        }
        return confirmed;
    }

    private void OnStartProvider(object? sender, RoutedEventArgs e) => _providerConfirmation?.TrySetResult(true);
    public void CancelProviderStart() => _providerConfirmation?.TrySetResult(false);
    private void OnCancelProvider(object? sender, RoutedEventArgs e) => CancelProviderStart();

    private void OpenConversation()
    {
        if (_shown != _target || _target is not (View.Progress or View.Summary)) return;
        if (_showingWarning) Close();
        else OpenRequested?.Invoke();
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (EscapePressed is { } escapePressed) escapePressed();
            else Close();
        }
        else if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.Control &&
                 _target is View.Prompt or View.Conversation && ModelSwitchRequested is { } switchModel)
        {
            e.Handled = true;
            switchModel();
        }
        else if (e.Key == Key.N &&
                 e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control) &&
                 _target != View.Prompt && NewConversationRequested is { } newConversationRequested)
        {
            e.Handled = true;
            newConversationRequested();
        }
        else if (e.Key == Key.Enter && _target is View.Progress or View.Summary)
        {
            e.Handled = true;
            OpenConversation();
        }
    }

    internal void SetModelNotice(string? message)
    {
        _modelNotice.Stop();
        PromptPane.SetModelNotice(message);
        ConversationPane.SetModelNotice(message);
        if (message is not null) _modelNotice.Start();
    }

    private void QueuePromptResize()
    {
        if (_promptResizeQueued || !IsPromptOpen) return;
        _promptResizeQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _promptResizeQueued = false;
            if (!IsPromptOpen || _shown != View.Prompt) return;
            var area = Screens.ScreenFromWindow(this)?.WorkingArea ?? GetDefaultWorkArea();
            var scale = PositionScale;
            var height = GetViewHeight(View.Prompt, Width, area.Height / scale);
            if (height == _endHeight) return;
            // Grow around the work area's center while leaving the editor focused.
            _startHeight = _endHeight = Height = height;
            _startPosition = _endPosition = Position = GetViewPosition(View.Prompt, area, scale);
        }, DispatcherPriority.Render);
    }

    private void OnSurfacePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var properties = e.GetCurrentPoint(this).Properties;
        if (properties.IsRightButtonPressed && _target is View.Progress or View.Summary)
        {
            e.Handled = true;
            Close();
        }
        else if (properties.IsLeftButtonPressed && _target == View.Conversation && !_motion.IsEnabled &&
                 e.Source is Visual source &&
                 !source.GetSelfAndVisualAncestors().Any(visual => visual is TextBox or Button or ScrollViewer))
        {
            if (source.GetSelfAndVisualAncestors().Contains(ConversationPane.Header))
                _headerPress = e;
            else
                BeginMoveDrag(e);
        }
    }

    private void OnSurfacePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_headerPress is not { } press || press.Pointer != e.Pointer) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _headerPress = null;
            return;
        }

        var start = press.GetPosition(this);
        var tapSize = PlatformSettings?.GetTapSize(e.Pointer.Type) ?? new Size(4, 4);
        var tapBounds = new Rect(start - new Vector(tapSize.Width / 2, tapSize.Height / 2), tapSize);
        if (tapBounds.Contains(e.GetPosition(this))) return;
        _headerPress = null;
        BeginMoveDrag(press);
    }

    private void ShowView(View view)
    {
        _headerPress = null;
        bool alreadyVisible = IsVisible;
        bool keepPosition = alreadyVisible && view == View.ProviderStart && _target == View.Conversation;
        bool returningToConversation = alreadyVisible && view == View.Conversation && _target == View.ProviderStart;
        if (keepPosition) _conversationSurfaceSize = Surface.Bounds.Size;

        EndResizeDrag();
        _motion.Stop();
        StopPulse();
        _target = view;
        var screen = keepPosition || returningToConversation ? Screens.ScreenFromWindow(this) : null;
        if (!OperatingSystem.IsWindows()) screen ??= Screens.Primary;
        var area = screen?.WorkingArea ?? GetDefaultWorkArea();
        double scale = OperatingSystem.IsWindows()
            ? NativeMethods.GetMonitorDpi(area.X + area.Width / 2, area.Y + area.Height / 2) / 96.0
            : screen?.Scaling ?? RenderScaling;
        double preferredWidth = (keepPosition || view == View.Conversation)
            ? _conversationSurfaceSize?.Width ?? SessionWidth
            : SessionWidth;
        double width = Math.Min(preferredWidth, area.Width / scale);
        double availableHeight = area.Height / scale;
        if (view == View.Summary)
        {
            var desiredSize = MeasurePane(SummaryPane, width, availableHeight);
            width = Math.Min(Math.Ceiling(desiredSize.Width), width);
        }

        Width = width;
        _endHeight = GetViewHeight(view, width, availableHeight);
        _endPosition = GetViewPosition(view, area, scale);

        if (keepPosition)
        {
            _endPosition = Position;
        }
        else if (returningToConversation)
        {
            // Inline confirmation preserves the user's dragged position. Clamp the expanded height
            // to the current work area if the compact confirmation was near its bottom edge.
            _endPosition = new PixelPoint(Position.X,
                Math.Max(area.Y, Math.Min(Position.Y, area.Bottom - (int)Math.Round(_endHeight * scale))));
        }

        if (!alreadyVisible)
        {
            _animate = !OperatingSystem.IsWindows() || NativeMethods.AnimationsEnabled();
            if (!_animate) ConversationPane.DisableComposerAnimation();
            Height = _endHeight;
            Position = _endPosition;
            SwapView();
            _panes[_shown].Opacity = _animate ? 0 : 1;
            Show();
            Activate();
            FocusView();
        }
        else if (_shown != view)
        {
            _panes[_shown].IsHitTestVisible = false;
            Focus();
        }

        if (!_animate)
        {
            FinishMotion();
            return;
        }

        _startPosition = Position;
        _startHeight = Height;
        _startOpacity = _panes[_shown].Opacity;
        _motionClock.Restart();
        _motion.Start();
    }

    private double GetViewHeight(View view, double surfaceWidth, double availableHeight)
    {
        if (view == View.Conversation)
            return Math.Min(_conversationSurfaceSize?.Height ?? ConversationHeight, availableHeight);
        var desiredSize = MeasurePane(_panes[view], surfaceWidth, availableHeight);
        return Math.Min(Math.Ceiling(desiredSize.Height), availableHeight);
    }

    private static Size MeasurePane(Control pane, double availableWidth, double availableHeight)
    {
        bool wasVisible = pane.IsVisible;
        pane.IsVisible = true;
        pane.Measure(new Size(availableWidth, availableHeight));
        var desiredSize = pane.DesiredSize;
        pane.IsVisible = wasVisible;
        return desiredSize;
    }

    private PixelPoint GetViewPosition(View view, PixelRect area, double scale)
    {
        int width = (int)Math.Round(Width * scale);
        int height = (int)Math.Round(_endHeight * scale);
        int x = area.X + Math.Max(0, (area.Width - width) / 2);
        int y = area.Y + (view is View.Prompt or View.Conversation
            ? Math.Max(0, (area.Height - height) / 2)
            : Math.Clamp(TopInset, 0, Math.Max(0, area.Height - height)));
        return new PixelPoint(x, y);
    }

    private void AnimateFrame()
    {
        double t = Math.Min(1, _motionClock.Elapsed.TotalMilliseconds / 340);
        double eased = 1 - Math.Pow(1 - t, 3);
        Position = new PixelPoint(
            (int)Math.Round(Lerp(_startPosition.X, _endPosition.X, eased)),
            (int)Math.Round(Lerp(_startPosition.Y, _endPosition.Y, eased)));
        Height = Lerp(_startHeight, _endHeight, eased);

        if (_shown != _target && t < SwapPoint)
        {
            _panes[_shown].Opacity = _startOpacity * (1 - t / SwapPoint);
        }
        else
        {
            if (_shown != _target)
            {
                SwapView();
                _startOpacity = 0;
                FocusView();
            }
            double fade = Math.Clamp((t - SwapPoint) / 0.45, 0, 1);
            _panes[_shown].Opacity = Lerp(_startOpacity, 1, fade);
        }

        if (t >= 1) FinishMotion();
    }

    private void FinishMotion()
    {
        _motion.Stop();
        Position = _endPosition;
        Height = _endHeight;
        if (_shown != _target)
        {
            SwapView();
            FocusView();
        }
        _panes[_shown].Opacity = 1;
        _panes[_shown].IsHitTestVisible = true;
        if (_shown == View.Progress && _animate)
        {
            ProgressPane.AnimateStatus(true);
            _pulseClock.Restart();
            _pulse.Start();
        }
    }

    private void SwapView()
    {
        _panes[_shown].IsVisible = false;
        _panes[_shown].IsHitTestVisible = false;
        _shown = _target;
        _panes[_shown].Opacity = 0;
        _panes[_shown].IsVisible = true;
        _panes[_shown].IsHitTestVisible = true;
    }

    private void FocusView()
    {
        var view = _shown;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible || !IsActive || view != _shown || view != _target) return;
            if (view == View.Prompt) PromptPane.FocusInput();
            else if (view == View.Conversation) ConversationPane.FocusInput();
            else if (view == View.ProviderStart) StartProviderButton.Focus();
            else Focus();
        }, DispatcherPriority.Loaded);
    }

    private void StopPulse()
    {
        _pulse.Stop();
        ProgressPane.AnimateStatus(false);
        ProgressPane.Pulse(0);
    }

    private void StartGlare()
    {
        _glareClock.Restart();
        ApplyGlare(0);
        FocusGlare.Opacity = _animate ? 0 : 1;
        if (_animate) _glare.Start();
        else _glare.Stop();
    }

    private void AnimateGlare()
    {
        double seconds = _glareClock.Elapsed.TotalSeconds;
        FocusGlare.Opacity = Math.Min(1, seconds / GlareFadeSeconds);
        ApplyGlare(360.0 * seconds / GlareHueCycleSeconds % 360.0);
    }

    /// <summary>Rotates the glare's hue <paramref name="hueShift"/> degrees around the color
    /// wheel, keeping each stop's alpha, saturation and lightness. Stop colors are mutated live
    /// — the brush tracks per-stop changes and repaints through the compositor.</summary>
    private void ApplyGlare(double hueShift)
    {
        for (int i = 0; i < _glareStops.Length; i++)
        {
            HslColor hsl = _glareBaseHsl[i];
            _glareStops[i].Color = HslColor.ToRgb(hsl.H + hueShift, hsl.S, hsl.L, hsl.A);
        }
    }

    private void QueueShadowUpdate()
    {
        if (!OperatingSystem.IsWindows() || _shadowUpdateQueued || _closing || !IsVisible) return;
        _shadowUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _shadowUpdateQueued = false;
            if (!_closing && IsVisible && TryGetPlatformHandle() is { } handle)
                _shadow.Update(handle.Handle, RenderScaling);
        }, DispatcherPriority.Render);
    }

    private PixelRect GetDefaultWorkArea() => OperatingSystem.IsWindows()
        ? NativeMethods.GetWorkArea()
        : Screens.Primary?.WorkingArea ?? new PixelRect(0, 0, 1024, 768);

    // Avalonia's macOS backend reports window and screen positions in logical points.
    private double PositionScale => OperatingSystem.IsWindows() ? RenderScaling : 1;

    private static double Lerp(double from, double to, double t) => from + (to - from) * t;
}

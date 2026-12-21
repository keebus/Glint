using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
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
    private const double ViewMotionMilliseconds = 340;
    private const double CompactResizeMilliseconds = 160;
    private const double SwapPoint = 0.30;
    private const double GlareFadeSeconds = 0.5;
    private const double GlareHueCycleSeconds = 12.0;
    private const double GlowCycleSeconds = 9.0;

    private readonly Dictionary<View, Control> _panes;
    private readonly DispatcherTimer _motion = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly DispatcherTimer _glare = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer _modelNotice = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Stopwatch _motionClock = new();
    private readonly Stopwatch _fadeClock = new();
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
    private double _motionMilliseconds;
    private Size? _conversationSurfaceSize;
    private bool _animate;
    private bool _closing;
    private bool _showingWarning;
    private bool _summarizing;
    private bool _shadowUpdateQueued;
    private bool _compactResizeQueued;
    private string _status = "";
    private string _lastProgressUpdate = "";
    private TaskCompletionSource<bool>? _providerConfirmation;
    private PointerPressedEventArgs? _movePress;

    internal event Action<PromptSubmission>? Submitted;
    internal event Func<PromptSubmission, FollowUpMode, bool>? ContinueSubmitted;
    internal event Action<int>? RemoveQueued;
    internal event Action? ResumeQueue;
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
        _glareBaseHsl = new HslColor[_glareStops.Length];
        ApplyThemeGlows();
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
            if (_target != View.Prompt) return;
            ConversationPane.SetEffortLevel(PromptPane.SelectedEffortLevel);
            Submitted?.Invoke(prompt);
        };
        PromptPane.ContentSizeChanged += () => QueueCompactResize(View.Prompt);
        ProgressPane.ContentSizeChanged += () => QueueCompactResize(View.Progress);
        ConversationPane.ContinueSubmitted += (prompt, mode) => ContinueSubmitted?.Invoke(prompt, mode) == true;
        ConversationPane.RemoveQueued += index => RemoveQueued?.Invoke(index);
        ConversationPane.ResumeQueue += () => ResumeQueue?.Invoke();
        ConversationPane.Dismissed += Close;
        ConversationPane.StopRequested += () => EscapePressed?.Invoke();
        SummaryPane.SetSummaryMode(true);

        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsActiveProperty || e.Property == IsPointerOverProperty)
                ConversationPane.SetComposerVisible(IsActive || IsPointerOver);
            if (e.Property == IsActiveProperty) UpdateGlare();
        };

        Opened += (_, _) =>
        {
            GlintTheme.Changed += ApplyThemeGlows;
            ApplyThemeGlows();
            this.ExcludeFromCapture();
            QueueShadowUpdate();
        };
        Activated += (_, _) => QueueShadowUpdate();
        PositionChanged += (_, _) => QueueShadowUpdate();
        SizeChanged += (_, _) => QueueShadowUpdate();
        ScalingChanged += (_, _) =>
        {
            QueueShadowUpdate();
            QueueCompactResize(_target);
        };
        Deactivated += (_, _) =>
        {
            if (IsPromptOpen && !PromptPane.IsPickingFiles) Close();
        };
        Closing += (_, _) => _closing = true;
        Closed += (_, _) =>
        {
            GlintTheme.Changed -= ApplyThemeGlows;
            _motion.Stop();
            _glare.Stop();
            _modelNotice.Stop();
            ProgressPane.AnimateStatus(false);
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
        Surface.AddHandler(PointerPressedEvent, OnMovePointerPressed, RoutingStrategies.Tunnel);
        Surface.PointerMoved += OnMovePointerMoved;
        Surface.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (_movePress?.Pointer == e.Pointer && e.InitialPressMouseButton == MouseButton.Left)
                _movePress = null;
        }, handledEventsToo: true);
        ConversationPane.Header.DoubleTapped += (_, e) =>
        {
            if (e.Source is not Visual source ||
                source.GetSelfAndVisualAncestors().Any(visual => visual is Button))
                return;

            RequestDock(e);
        };
        Surface.Tapped += (_, e) =>
        {
            if (e.Source is Visual source &&
                !source.GetSelfAndVisualAncestors().Any(visual =>
                    visual is Button || visual is SelectableTextBlock { CanCopy: true }))
                OpenConversation();
        };

        _motion.Tick += (_, _) => AnimateFrame();
        _glare.Tick += (_, _) => AnimateGlare(_glareClock.Elapsed.TotalSeconds);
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
        _lastProgressUpdate = "";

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
        if (_stream.Length == 0)
        {
            ProgressPane.SetStream(_lastProgressUpdate);
            return;
        }

        const int previewLength = 200;
        int start = Math.Max(0, _stream.Length - previewLength);
        if (start > 0 && char.IsLowSurrogate(_stream[start])) start++;
        var preview = _stream.ToString(start, _stream.Length - start);
        ProgressPane.SetStream(start > 0 ? "…" + preview : preview);
    }

    internal void ClearStream(RunActivity activity)
    {
        _stream.Clear();
        _lastProgressUpdate = Strings.Excerpt(activity.Entries.OfType<AssistantUpdate>().LastOrDefault()?.Text ?? "", 200);
        if (_target == View.Conversation) ConversationPane.ClearStream(activity);
        else UpdateProgressStream();
    }

    internal bool SummaryFits(string text, string label)
    {
        var area = GetDefaultWorkArea();
        var scale = GetPositionScale(area);
        return SummaryPane.SummaryFits(text, label,
            new Size(Math.Min(SessionWidth, area.Width / scale), area.Height / scale));
    }

    public void ShowSummary(string summary, string label, bool warning = false, bool summarizing = false)
    {
        _showingWarning = warning;
        _summarizing = summarizing;
        SummaryPane.ShowSummary(summary, label);
        ShowView(View.Summary);
    }

    internal void SetVoiceStatus(string? text, string? detail = null) => SummaryPane.SetVoiceStatus(text, detail);

    internal void ShowConversation(string prompt, IReadOnlyList<TranscriptExchange> transcript,
        RunActivity? activity)
    {
        ConversationPane.Present(prompt, transcript);
        if (activity is not null) ConversationPane.BeginRun(prompt, activity, _status, _stream.ToString());
        RestoreConversation();
    }

    public void RestoreConversation() => ShowView(View.Conversation);

    public void DockConversation(string summary, string label, bool running, bool summarizing)
    {
        _conversationSurfaceSize = Surface.Bounds.Size;
        if (!running)
        {
            ShowSummary(summary, label, summarizing: summarizing);
            return;
        }

        ProgressPane.Begin(_status);
        UpdateProgressStream();
        ShowView(View.Progress);
    }

    internal void UpdateTranscript(string prompt, IReadOnlyList<TranscriptExchange> transcript) =>
        ConversationPane.UpdateTranscript(prompt, transcript);

    internal void RefreshActivity() => ConversationPane.RefreshActivity();

    internal void ShowPendingMessages(bool running, bool canSteer, IReadOnlyList<PromptSubmission> steering,
        IReadOnlyList<PromptSubmission> queue) =>
        ConversationPane.ShowPendingMessages(running, canSteer, steering, queue);

    internal void AppendLiveUpdates(RunActivity activity) => ConversationPane.AppendLiveUpdates(activity);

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

    private void RequestDock(RoutedEventArgs e)
    {
        if (_target != View.Conversation || _motion.IsEnabled) return;

        e.Handled = true;
        DockRequested?.Invoke();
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
        else if (e.Key == Key.H && e.KeyModifiers == KeyModifiers.Control)
        {
            RequestDock(e);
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

    internal void SetThinkingEfforts(ThinkingEfforts efforts)
    {
        PromptPane.SetThinkingEfforts(efforts);
        ConversationPane.SetThinkingEfforts(efforts);
    }

    internal void SetModelNotice(string? message)
    {
        _modelNotice.Stop();
        PromptPane.SetModelNotice(message);
        ConversationPane.SetModelNotice(message);
        if (message is not null) _modelNotice.Start();
    }

    private void QueueCompactResize(View view)
    {
        if (_closing || !IsVisible || view != _target || view == View.Conversation || _compactResizeQueued)
            return;

        _compactResizeQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _compactResizeQueued = false;
            if (_closing || !IsVisible || _target == View.Conversation) return;

            var area = Screens.ScreenFromPoint(_endPosition)?.WorkingArea ?? GetDefaultWorkArea();
            double scale = GetPositionScale(area);
            double height = GetViewHeight(_target, Width, area.Height / scale);
            if (height == _endHeight) return;

            _endHeight = height;
            if (_target != View.ProviderStart)
                _endPosition = GetViewPosition(_target, area, scale);

            // Retarget from the current frame while the pane's fade continues.
            StartMotion(CompactResizeMilliseconds);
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
    }

    private void OnMovePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _movePress = null;
        if (_target != View.Conversation || _motion.IsEnabled ||
            e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed ||
            e.Source is not Visual source)
            return;

        var ancestors = source.GetSelfAndVisualAncestors().ToArray();
        if (ancestors.Any(visual => visual is TextBox or Button or ScrollBar or Image)) return;
        if (e.Pointer.Type != PointerType.Mouse && ancestors.Any(visual => visual is ScrollViewer)) return;

        if (ancestors.OfType<SelectableTextBlock>().FirstOrDefault() is { } text)
        {
            if (text is not CopyableTextBlock copyable || copyable.IsOverText(e.GetPosition(text))) return;

            e.Pointer.Capture(Surface);
            e.Handled = true;
        }
        _movePress = e;
    }

    private void OnMovePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_movePress is not { } press || press.Pointer != e.Pointer) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _movePress = null;
            return;
        }

        var start = press.GetPosition(this);
        var tapSize = PlatformSettings?.GetTapSize(e.Pointer.Type) ?? new Size(4, 4);
        var tapBounds = new Rect(start - new Vector(tapSize.Width / 2, tapSize.Height / 2), tapSize);
        if (tapBounds.Contains(e.GetPosition(this))) return;
        _movePress = null;
        BeginMoveDrag(press);
    }

    private void ShowView(View view)
    {
        _movePress = null;
        var previousTarget = _target;
        bool alreadyVisible = IsVisible;
        bool keepPosition = alreadyVisible && view == View.ProviderStart && _target == View.Conversation;
        bool returningToConversation = alreadyVisible && view == View.Conversation && _target == View.ProviderStart;
        if (keepPosition) _conversationSurfaceSize = Surface.Bounds.Size;

        EndResizeDrag();
        _target = view;
        if (previousTarget == View.Progress && view != View.Progress)
            ProgressPane.AnimateStatus(false);
        var screen = keepPosition || returningToConversation ? Screens.ScreenFromWindow(this) : null;
        if (!OperatingSystem.IsWindows()) screen ??= Screens.Primary;
        var area = screen?.WorkingArea ?? GetDefaultWorkArea();
        double scale = GetPositionScale(area);
        double preferredWidth = (keepPosition || view == View.Conversation)
            ? _conversationSurfaceSize?.Width ?? SessionWidth
            : SessionWidth;
        Width = Math.Min(preferredWidth, area.Width / scale);
        _endHeight = GetViewHeight(view, Width, area.Height / scale);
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
            if (ShowActivated) Activate();
            FocusView();
        }
        else if (_shown != view)
        {
            _panes[_shown].IsHitTestVisible = false;
            Focus();
        }

        UpdateGlare();
        if (_animate && (!alreadyVisible || previousTarget != view))
        {
            _startOpacity = _panes[_shown].Opacity;
            _fadeClock.Restart();
        }
        StartMotion(previousTarget == view && alreadyVisible ? CompactResizeMilliseconds : ViewMotionMilliseconds);
    }

    private void StartMotion(double milliseconds)
    {
        if (!_animate)
        {
            FinishMotion();
            return;
        }
        _startPosition = Position;
        _startHeight = Height;
        _motionMilliseconds = milliseconds;
        _motionClock.Restart();
        _motion.Start();
    }

    private double GetViewHeight(View view, double surfaceWidth, double availableHeight)
    {
        if (view == View.Conversation)
            return Math.Min(_conversationSurfaceSize?.Height ?? ConversationHeight, availableHeight);
        var pane = _panes[view];
        bool wasVisible = pane.IsVisible;
        pane.IsVisible = true;
        pane.Measure(new Size(surfaceWidth, availableHeight));
        double height = pane.DesiredSize.Height;
        pane.IsVisible = wasVisible;
        return Math.Min(height, availableHeight);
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
        double t = Math.Min(1, _motionClock.Elapsed.TotalMilliseconds / _motionMilliseconds);
        double eased = 1 - Math.Pow(1 - t, 3);
        Position = new PixelPoint(
            (int)Math.Round(Lerp(_startPosition.X, _endPosition.X, eased)),
            (int)Math.Round(Lerp(_startPosition.Y, _endPosition.Y, eased)));
        Height = Lerp(_startHeight, _endHeight, eased);

        if (_fadeClock.IsRunning) AnimateFade();
        if (t >= 1 && !_fadeClock.IsRunning) FinishMotion();
    }

    private void AnimateFade()
    {
        double t = _fadeClock.Elapsed.TotalMilliseconds / ViewMotionMilliseconds;
        if (_shown != _target && t < SwapPoint)
        {
            _panes[_shown].Opacity = _startOpacity * (1 - t / SwapPoint);
            return;
        }
        if (_shown != _target)
        {
            SwapView();
            _startOpacity = 0;
            FocusView();
        }
        double fade = Math.Clamp((t - SwapPoint) / 0.45, 0, 1);
        _panes[_shown].Opacity = Lerp(_startOpacity, 1, fade);
        if (fade >= 1) _fadeClock.Reset();
    }

    private void FinishMotion()
    {
        _motion.Stop();
        _motionClock.Reset();
        _fadeClock.Reset();
        Position = _endPosition;
        Height = _endHeight;
        if (_shown != _target)
        {
            SwapView();
            FocusView();
        }
        _panes[_shown].Opacity = 1;
        _panes[_shown].IsHitTestVisible = true;
        if (_shown == View.Progress) ProgressPane.AnimateStatus(_animate);
    }

    private void SwapView()
    {
        _panes[_shown].IsVisible = false;
        _panes[_shown].IsHitTestVisible = false;
        _shown = _target;
        _panes[_shown].Opacity = 0;
        _panes[_shown].IsVisible = true;
        _panes[_shown].IsHitTestVisible = true;
        UpdateGlare();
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

    private void UpdateGlare()
    {
        bool compactCard = _shown is View.Progress or View.Summary;
        bool processing = compactCard && (_target == View.Progress || (_target == View.Summary && _summarizing));
        bool focus = IsActive && !compactCard && _target is not (View.Progress or View.Summary);
        if (ProcessingGlows.IsVisible == processing && FocusGlare.IsVisible == focus) return;

        ProcessingGlows.IsVisible = processing;
        FocusGlare.IsVisible = focus;
        _glare.Stop();
        if (!processing && !focus) return;

        _glareClock.Restart();
        AnimateGlare(_animate ? 0 : GlareFadeSeconds);
        if (_animate) _glare.Start();
    }

    private void AnimateGlare(double seconds)
    {
        double opacity = Math.Min(1, seconds / GlareFadeSeconds);
        if (ProcessingGlows.IsVisible)
        {
            double phase = seconds * Math.Tau / GlowCycleSeconds;
            ProcessingGlows.Opacity = opacity;
            PositionGlow(CyanGlow, 0.22 + 0.17 * Math.Sin(phase), 0.06, 0.84 + 0.16 * Math.Cos(phase));
            PositionGlow(VioletGlow, 0.58 + 0.21 * Math.Cos(phase), 0.94, 0.83 + 0.17 * Math.Sin(phase));
            PositionGlow(RoseGlow, 0.86 + 0.12 * Math.Sin(phase + 2), 0.12, 0.78 + 0.22 * Math.Cos(phase + 2));
            return;
        }

        FocusGlare.Opacity = opacity;
        ApplyGlare(_animate ? 360.0 * seconds / GlareHueCycleSeconds % 360.0 : 0);
    }

    private void ApplyThemeGlows()
    {
        static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);
        static void SetGlow(Rectangle glow, string key)
        {
            var color = GlintTheme.GetColor(key);
            foreach (var stop in ((RadialGradientBrush)glow.Fill!).GradientStops)
                stop.Color = WithAlpha(color, stop.Color.A);
        }

        var focus = GlintTheme.GetColor("ThemeFocusGlow");
        for (int i = 0; i < _glareStops.Length; i++)
            _glareBaseHsl[i] = WithAlpha(focus, _glareStops[i].Color.A).ToHsl();
        ApplyGlare(0);
        SetGlow(CyanGlow, "ThemeGlowAccent");
        SetGlow(VioletGlow, "ThemeGlow");
        SetGlow(RoseGlow, "ThemeGlowWarm");
    }

    private static void PositionGlow(Rectangle glow, double x, double y, double opacity)
    {
        var fill = (RadialGradientBrush)glow.Fill!;
        fill.Center = fill.GradientOrigin = new RelativePoint(x, y, RelativeUnit.Relative);
        glow.Opacity = opacity;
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

    private static double GetPositionScale(PixelRect area) => OperatingSystem.IsWindows()
        ? NativeMethods.GetMonitorDpi(area.X + area.Width / 2, area.Y + area.Height / 2) / 96.0
        : 1;

    // Avalonia's macOS backend reports window and screen positions in logical points.
    private double PositionScale => OperatingSystem.IsWindows() ? RenderScaling : 1;

    private static double Lerp(double from, double to, double t) => from + (to - from) * t;
}

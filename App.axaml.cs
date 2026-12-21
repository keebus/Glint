using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Glint.Services;
using Glint.Windows;

namespace Glint;

public partial class App : Application
{
    private Session? _compactSession;
    private IHotkeyListener? _hotkeys;
    private readonly ComputerUseFrame _computerFrame = new();
    private readonly SemaphoreSlim _computerGate = new(1, 1);
    private Session? _computerSession;
    private Func<Session>? _newSession;
    private SettingsWindow? _settingsWindow;
    private ModelSettings _settings = ModelSettings.Empty;
    private sealed record ModelConnection(EndpointInfo Endpoint, LlmClient Client, LocalProviderLauncher? Launcher);
    private ModelConnection? _connection;
    private readonly List<LocalProviderLauncher> _providerLaunchers = [];
    private LocalProviderLauncher? _localProvider => _connection?.Launcher;
    private TrayIcon? _trayIcon;
    private DispatcherTimer? _serverTimer;
    private LocalProviderLauncher? _serverProbeInFlight;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        GlintTheme.Register(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();

        var workdir = BuiltinTools.WorkingDirectory;
        var options = CliOptions.Current;
        bool usedConfiguredPath = false;
        string GetLogPath(SessionLog log)
        {
            if (options.LogPath is not { } path) return log.DefaultPath;
            if (!usedConfiguredPath)
            {
                usedConfiguredPath = true;
                return path;
            }
            return Path.Combine(Path.GetDirectoryName(path) ?? "",
                $"{Path.GetFileNameWithoutExtension(path)}-{log.SessionId}{Path.GetExtension(path)}");
        }

        _newSession = () =>
        {
            var tools = _settings.CreateEnabledTools(_timers);
            var session = new Session(this, _connection!, tools, workdir,
                options.Debug ? SessionLog.Create("gui", _connection!.Endpoint, workdir,
                    _connection.Endpoint.ThinkingEfforts.Resolve(), tools) : null,
                GetLogPath);
            _sessions.Add(session);
            return session;
        };

        _hotkeys = OperatingSystem.IsMacOS() ? new MacHotkeyListener() : new HotkeyListener();
        _hotkeys.Pressed += () => Dispatcher.UIThread.Post(OnHotkeyPressed);
        _hotkeys.EscapePressed += () =>
        {
            // Esc interrupts the session that owned the desktop when the key was pressed.
            var session = Volatile.Read(ref _computerSession);
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(session, _computerSession)) session?.CancelRun();
            });
        };
        _hotkeys.Start();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Exit += (_, _) => { _hotkeys.Dispose(); _serverTimer?.Stop(); _timerPoll.Stop(); };

        if (!_hotkeys.Registered)
            new SessionWindow().ShowSummary("Ctrl+Alt+Shift+G could not be registered. Open Glint from its menu.",
                "Hotkey unavailable", warning: true);

        if (TrayIcon.GetIcons(this) is { Count: > 0 } icons)
            _trayIcon = icons[0];
        _serverTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _serverTimer.Tick += (_, _) => _ = ProbeServerAsync();
        try
        {
            var settings = ModelSettings.Load(ModelSettings.FilePath);
            GlintTheme.Apply(settings.Appearance);
            _settings = settings;
            ConfigureEndpoint(settings.ResolveEndpoint());
        }
        catch (Exception ex) when (ModelSettings.IsReadError(ex))
        {
            // Opening a prompt will show Settings so the user can repair the configuration.
        }
        _timerPoll.Tick += (_, _) => DispatchDuePrompt();
        _timerPoll.Start();
    }

    private void ApplySettings(ModelSettings settings, EndpointInfo endpoint)
    {
        GlintTheme.Apply(settings.Appearance);
        if (settings.Voice != _settings.Voice) _compactSession?.CancelSummarySpeech();
        _settings = settings;
        ConfigureEndpoint(endpoint);
    }

    private void ConfigureEndpoint(EndpointInfo endpoint)
    {
        if (endpoint == _connection?.Endpoint) return;
        var launcher = _providerLaunchers.Find(candidate => candidate.Matches(endpoint));
        if (launcher is null && endpoint.Launch is { } launch)
        {
            launcher = new LocalProviderLauncher(endpoint, launch);
            _providerLaunchers.Add(launcher);
        }
        _connection = new ModelConnection(endpoint, new LlmClient(endpoint), launcher);
        SetServerTooltip(running: false);
        if (_localProvider is null) _serverTimer?.Stop();
        else
        {
            _serverTimer?.Start();
            _ = ProbeServerAsync();
        }
    }

    private (ModelConnection Connection, string Name)? SwitchModel(Guid? currentModelId, string path)
    {
        var settings = ModelSettings.Load(path);
        if (settings.NextModel(currentModelId) is not { } next) return null;

        var selected = settings with { DefaultModelId = next.Id };
        var endpoint = selected.ResolveEndpoint();
        if (settings.DefaultModelId != next.Id) selected.Save(path);
        ConfigureEndpoint(endpoint);
        _settingsWindow?.UseActiveModel(next.Id);
        return (_connection!, next.Name);
    }

    private void OnHotkeyPressed()
    {
        if (_compactSession is { IsExpanded: false } compact)
        {
            bool wasPromptOpen = compact.IsPromptOpen;
            compact.Close();
            if (wasPromptOpen) return;
        }

        ShowNewPrompt();
    }

    private void OnTrayOpen(object? sender, EventArgs e)
    {
        if (_compactSession is { IsExpanded: false } compact) compact.Activate();
        else ShowNewPrompt();
    }

    private void OnTraySettings(object? sender, EventArgs e) => ShowSettings();

    private void ShowSettings()
    {
        if (_settingsWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }

        var window = new SettingsWindow(ModelSettings.FilePath, _timers);
        _settingsWindow = window;
        window.SettingsSaved += ApplySettings;
        window.Closed += (_, _) => _settingsWindow = null;
        window.Show();
    }

    private void OnTrayQuit(object? sender, EventArgs e)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    /// <summary>Refreshes the tray tooltip from the selected provider's availability.</summary>
    private async Task ProbeServerAsync()
    {
        var provider = _localProvider;
        if (provider is null || ReferenceEquals(_serverProbeInFlight, provider)) return;
        _serverProbeInFlight = provider;
        try
        {
            bool running = await provider.IsReachableAsync(CancellationToken.None);
            if (ReferenceEquals(_localProvider, provider)) SetServerTooltip(running);
        }
        finally
        {
            if (ReferenceEquals(_serverProbeInFlight, provider)) _serverProbeInFlight = null;
        }
    }

    private void SetServerTooltip(bool running)
    {
        if (_trayIcon is not null)
            _trayIcon.ToolTipText = running && _localProvider is { } provider
                ? $"Glint — {Strings.Trunc(provider.Name, 64)} is online" : "Glint";
    }

    private void ShowNewPrompt()
    {
        if (_connection is null)
        {
            ShowSettings();
            return;
        }
        _compactSession = _newSession!();
        _compactSession.ShowPrompt();
    }

    private void SetCompactSession(Session session)
    {
        if (_compactSession is { IsExpanded: false } compact && !ReferenceEquals(compact, session))
            compact.Close();
        _compactSession = session;
    }

    private void OnSessionClosed(Session session)
    {
        _sessions.Remove(session);
        if (ReferenceEquals(_compactSession, session)) _compactSession = null;
        HideComputerFrame(session);
    }

    private void ShowComputerFrame(Session session)
    {
        if (OperatingSystem.IsMacOS()) MacComputerUse.GlintShowFrames();
        else if (!_computerFrame.Show())
        {
            _computerFrame.Hide();
            throw new AgentException("Windows could not show the computer-use frame. Desktop control was stopped.");
        }
        Volatile.Write(ref _computerSession, session);
        if (_hotkeys is not null) _hotkeys.ComputerUseArmed = true;
    }

    private void HideComputerFrame(Session session)
    {
        if (!ReferenceEquals(_computerSession, session)) return;
        if (_hotkeys is not null) _hotkeys.ComputerUseArmed = false;
        Volatile.Write(ref _computerSession, null);
        if (OperatingSystem.IsMacOS()) MacComputerUse.GlintHideFrames();
        else _computerFrame.Hide();
    }
}

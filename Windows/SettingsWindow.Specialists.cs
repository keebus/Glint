using System.Net.WebSockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Glint.Services;

namespace Glint.Windows;

internal partial class SettingsWindow
{
    private const string InvalidDexterUrl = "Enter a ws:// or wss:// URL ending in /ws, without credentials, a query, or a fragment.";
    private string? _dexterProtectedKey;
    private string? _savedDexterUrl;
    private CancellationTokenSource? _dexterTest;

    private string? DexterUrl => DexterUrlBox.Text?.Trim() is { Length: > 0 } url ? url : null;
    private string? NewDexterKey => DexterKeyBox.Text?.Trim() is { Length: > 0 } key ? key : null;

    private void LoadSpecialistSettings(ModelSettings settings)
    {
        _dexterProtectedKey = settings.DexterProtectedKey;
        _savedDexterUrl = settings.DexterUrl;
        DexterUrlBox.Text = settings.DexterUrl;
        // Existing configurations enabled Dexter by supplying a URL unless the tool was disabled.
        DexterToggle.IsChecked = settings.DexterUrl is not null && settings.IsToolEnabled(DexterClient.ToolName);
        DelegationToggle.IsChecked = settings.IsToolEnabled(ModelDelegation.ToolName);
    }

    private void InitializeSpecialists()
    {
        DexterToggle.IsCheckedChanged += (_, _) => RefreshDexter();
        DexterUrlBox.PropertyChanged += OnDexterInputChanged;
        DexterKeyBox.PropertyChanged += OnDexterInputChanged;
        Closed += (_, _) => _dexterTest?.Cancel();
        RefreshSpecialists();
    }

    private void OnDexterInputChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.TextProperty) DexterConnectionChanged();
    }

    private void RefreshSpecialists()
    {
        var specialists = _models.Where(model => !string.IsNullOrWhiteSpace(model.Specialty)).ToArray();
        SpecialistList.ItemsSource = specialists;
        NoSpecialists.IsVisible = specialists.Length == 0;
        RefreshDexter();
    }

    private void RefreshDexter()
    {
        var url = DexterUrl;
        bool valid = DexterClient.TryParseUrl(url, out _);
        DexterAvailability.Text = DexterToggle.IsChecked != true ? "Dexter is off. You can set up and test the connection here."
            : url is null ? "Enter the address of a running Dexter server."
            : !valid ? InvalidDexterUrl
            : !_tools.Single(tool => tool.Name == "computer").IsEnabled ? "Turn on computer in Tools to use Dexter."
            : "During a gesture, Glint streams live frames of the target window to this server.";

        TestDexterButton.IsEnabled = valid && _dexterTest is null;
        ClearDexterKeyButton.IsEnabled = _dexterProtectedKey is not null || NewDexterKey is not null;
        DexterKeyBox.Watermark = _dexterProtectedKey is not null ? "Saved key · enter replacement"
            : !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DexterClient.KeyVariable)) ? "Using environment key"
            : "Enter a key if required";
    }

    private void DexterConnectionChanged()
    {
        _dexterTest?.Cancel();
        DexterTestResult.IsVisible = false;
        RefreshDexter();
    }

    private void OnUseLocalDexter(object? sender, RoutedEventArgs e)
    {
        DexterUrlBox.Text = DexterClient.LocalAddress;
        DexterToggle.IsChecked = true;
    }

    private void OnClearDexterKey(object? sender, RoutedEventArgs e)
    {
        _dexterProtectedKey = null;
        DexterKeyBox.Text = null;
        DexterConnectionChanged();
    }

    private string? SavedDexterKey()
    {
        if (_dexterProtectedKey is not null && _savedDexterUrl != DexterUrl)
            throw new InvalidDataException("The Dexter address changed. Clear the saved key or enter a new one.");
        return _dexterProtectedKey;
    }

    private string? SaveDexterKey(List<string> newKeys)
    {
        if (NewDexterKey is not { } key) return SavedDexterKey();
        var protectedKey = ProviderKey.Protect(key);
        if (protectedKey is not null) newKeys.Add(protectedKey);
        return protectedKey;
    }

    private async void OnTestDexter(object? sender, RoutedEventArgs e)
    {
        if (_dexterTest is not null || !DexterClient.TryParseUrl(DexterUrl, out var address)) return;
        using var test = new CancellationTokenSource();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        _dexterTest = test;
        RefreshDexter();
        ShowDexterResult("Checking Dexter server…", "ThemeSettingsMuted");
        try
        {
            var key = NewDexterKey ?? ProviderKey.Unprotect(SavedDexterKey());
            await DexterClient.TestConnectionAsync(address, key, timeout.Token);
            if (!test.IsCancellationRequested) ShowDexterResult("Connected to a compatible Dexter server.", "ThemeSummaryLabel");
        }
        catch (OperationCanceledException)
        {
            if (!test.IsCancellationRequested)
                ShowDexterResult("Connection timed out. Check that the server is running and reachable.", "ThemeSettingsWarning");
        }
        catch (Exception ex) when (ex is WebSocketException or ArgumentException || ModelSettings.IsReadError(ex))
        {
            if (!test.IsCancellationRequested)
                ShowDexterResult($"Connection failed. {Strings.Excerpt(ex.Message, 200)}", "ThemeSettingsWarning");
        }
        finally
        {
            _dexterTest = null;
            RefreshDexter();
        }
    }

    private void ShowDexterResult(string message, string color)
    {
        DexterTestResult.Foreground = GlintTheme.Brush(color);
        DexterTestResult.Text = message;
        DexterTestResult.IsVisible = true;
    }

    private async void OnDexterDocs(object? sender, RoutedEventArgs e)
    {
        if (!await Launcher.LaunchUriAsync(new Uri("https://github.com/Steelman-Labs/dexter#running-the-server")))
            ShowDexterResult("Could not open the Dexter server setup guide.", "ThemeSettingsWarning");
    }

    private void OnOpenModels(object? sender, RoutedEventArgs e) => Navigation.SelectedItem = ModelsNav;

    private void OnOpenSpecialists(object? sender, RoutedEventArgs e) => Navigation.SelectedItem = SpecialistsNav;

    private void OnEditSpecialist(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { CommandParameter: ModelDraft model }) return;
        Navigation.SelectedItem = ModelsNav;
        ModelList.SelectedItem = model;
        Dispatcher.UIThread.Post(() =>
        {
            ModelSpecialtyBox.BringIntoView();
            ModelSpecialtyBox.Focus();
        }, DispatcherPriority.Loaded);
    }
}

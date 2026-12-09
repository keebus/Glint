using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Glint.Services;

namespace Glint.Windows;

internal partial class SettingsWindow : Window
{
    private readonly ObservableCollection<ProviderDraft> _providers = [];
    private readonly ObservableCollection<ModelDraft> _models = [];
    private readonly ToolDraft[] _tools = BuiltinTools.Create().Select(tool => new ToolDraft(tool)).ToArray();
    private readonly string _settingsPath;
    private ModelDraft? _defaultModel;
    private IDisposable? _defaultLabelBinding;

    public event Action<ModelSettings, EndpointInfo>? SettingsSaved;

    public SettingsWindow() : this(ModelSettings.FilePath) { }

    internal SettingsWindow(string settingsPath)
    {
        _settingsPath = settingsPath;
        InitializeComponent();
        Opened += (_, _) => this.ExcludeFromCapture();
        ProviderList.ItemsSource = _providers;
        ModelList.ItemsSource = _models;
        ModelProviderBox.ItemsSource = _providers;

        try
        {
            var settings = ModelSettings.Load(_settingsPath);
            foreach (var tool in _tools) tool.IsEnabled = settings.IsToolEnabled(tool.Name);
            foreach (var provider in settings.Providers) _providers.Add(new ProviderDraft(provider));
            foreach (var model in settings.Models)
            {
                var provider = _providers.Single(p => p.Id == model.ProviderId);
                var draft = new ModelDraft(model, provider);
                _models.Add(draft);
                if (model.Id == settings.DefaultModelId) _defaultModel = draft;
            }
        }
        catch (Exception ex) when (ModelSettings.IsReadError(ex))
        {
            Status.Text = $"Could not read settings in {_settingsPath}. {ex.Message}";
            SaveButton.IsEnabled = false;
        }

        ToolList.ItemsSource = _tools;
        ProviderList.SelectedIndex = _providers.Count > 0 ? 0 : -1;
        ModelList.SelectedItem = _defaultModel ?? _models.FirstOrDefault();
        RefreshLists();
        RefreshDefault();
    }

    private void OnPanelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ProvidersPanel is null || ModelsPanel is null || ToolsPanel is null || PanelScroll is null) return;
        ProvidersPanel.IsVisible = Navigation.SelectedIndex <= 0;
        ModelsPanel.IsVisible = Navigation.SelectedIndex == 1;
        ToolsPanel.IsVisible = Navigation.SelectedIndex == 2;
        PanelScroll.Offset = default;
    }

    private void OnProviderSelected(object? sender, SelectionChangedEventArgs e)
    {
        ProviderEditor.DataContext = ProviderList.SelectedItem;
        ProviderEditor.IsVisible = ProviderList.SelectedItem is not null;
    }

    private void OnModelSelected(object? sender, SelectionChangedEventArgs e)
    {
        ModelEditor.DataContext = ModelList.SelectedItem;
        ModelEditor.IsVisible = ModelList.SelectedItem is not null;
        RefreshDefault();
    }

    private void OnAddLocal(object? sender, RoutedEventArgs e) =>
        AddProvider("Local", OpenCodeEndpoint.FallbackBaseUrl);

    private void OnAddOpenRouter(object? sender, RoutedEventArgs e) =>
        AddProvider("OpenRouter", "https://openrouter.ai/api/v1");

    private void OnAddCustom(object? sender, RoutedEventArgs e) => AddProvider("Custom", "");

    private void AddProvider(string name, string baseUrl)
    {
        var provider = new ProviderDraft(new ModelProvider(Guid.NewGuid(), name, baseUrl, null));
        _providers.Add(provider);
        RefreshLists();
        ProviderList.SelectedItem = provider;
        ProviderNameBox.Focus();
        ProviderNameBox.SelectAll();
    }

    private void OnClearKey(object? sender, RoutedEventArgs e)
    {
        if (ProviderList.SelectedItem is ProviderDraft provider) provider.ClearKey();
    }

    private void OnRemoveProvider(object? sender, RoutedEventArgs e)
    {
        if (ProviderList.SelectedItem is not ProviderDraft provider) return;
        if (_models.Any(model => model.Provider == provider))
        {
            Status.Text = "Reassign or remove this provider’s models before removing it.";
            return;
        }

        _providers.Remove(provider);
        ProviderList.SelectedIndex = _providers.Count > 0 ? 0 : -1;
        RefreshLists();
    }

    private void OnAddModel(object? sender, RoutedEventArgs e)
    {
        var provider = ProviderList.SelectedItem as ProviderDraft ?? _providers.FirstOrDefault();
        if (provider is null) return;
        var model = new ModelDraft(new ConfiguredModel(Guid.NewGuid(), provider.Id, "New model", ""), provider);
        _models.Add(model);
        RefreshLists();
        ModelList.SelectedItem = model;
        ModelNameBox.Focus();
        ModelNameBox.SelectAll();
    }

    private void OnRemoveModel(object? sender, RoutedEventArgs e)
    {
        if (ModelList.SelectedItem is not ModelDraft model) return;
        if (_defaultModel == model) _defaultModel = null;
        _models.Remove(model);
        ModelList.SelectedIndex = _models.Count > 0 ? 0 : -1;
        RefreshLists();
        RefreshDefault();
    }

    private void OnSetDefault(object? sender, RoutedEventArgs e)
    {
        _defaultModel = ModelList.SelectedItem as ModelDraft;
        RefreshDefault();
    }

    private void OnUseFallback(object? sender, RoutedEventArgs e)
    {
        _defaultModel = null;
        RefreshDefault();
    }

    internal void UseActiveModel(Guid modelId)
    {
        if (_models.FirstOrDefault(model => model.Id == modelId) is not { } model) return;
        _defaultModel = model;
        RefreshDefault();
    }

    private void RefreshLists()
    {
        ProviderList.IsVisible = _providers.Count > 0;
        NoProviders.IsVisible = !ProviderList.IsVisible;
        AddModelButton.IsEnabled = ProviderList.IsVisible;
        ModelList.IsVisible = _models.Count > 0;
        NoModels.IsVisible = !ModelList.IsVisible;
        NoModels.Text = AddModelButton.IsEnabled ? "No models configured." : "Add a provider first.";
    }

    private void RefreshDefault()
    {
        if (DefaultModelLabel is null) return;
        _defaultLabelBinding?.Dispose();
        if (_defaultModel is null) DefaultModelLabel.Text = "Automatic (OpenCode / environment)";
        else
        {
            DefaultModelLabel.ClearValue(TextBlock.TextProperty);
            _defaultLabelBinding = DefaultModelLabel.Bind(TextBlock.TextProperty,
                new Avalonia.Data.Binding(nameof(ModelDraft.Name)) { Source = _defaultModel });
        }
        UseFallbackButton.IsVisible = _defaultModel is not null;
        SetDefaultButton.IsEnabled = ModelList.SelectedItem is ModelDraft model && model != _defaultModel;
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        var newKeys = new List<string>();
        bool saved = false;
        try
        {
            var previous = ModelSettings.Load(_settingsPath);
            var settings = new ModelSettings(_providers.Select(provider => provider.ToSettings(newKeys)).ToArray(),
                _models.Select(model => model.ToSettings()).ToArray(), _defaultModel?.Id)
            {
                DisabledTools = (previous.DisabledTools ?? []).Except(_tools.Select(tool => tool.Name))
                    .Concat(_tools.Where(tool => !tool.IsEnabled).Select(tool => tool.Name)).ToArray(),
            };
            var endpoint = settings.ResolveEndpoint();
            settings.Save(_settingsPath);
            saved = true;
            var retainedKeys = settings.Providers.Select(provider => provider.ProtectedKey).ToHashSet();
            foreach (var provider in previous.Providers)
                if (!retainedKeys.Contains(provider.ProtectedKey)) ProviderKey.Delete(provider.ProtectedKey);
            SettingsSaved?.Invoke(settings, endpoint);
            Close();
        }
        catch (Exception ex) when (ModelSettings.IsReadError(ex))
        {
            Status.Text = ex.Message;
        }
        finally
        {
            if (!saved)
                foreach (var key in newKeys) ProviderKey.Delete(key);
        }
    }

    private sealed class ToolDraft(ToolSpec tool)
    {
        public string Name => tool.Name;
        public string Description => tool.Description;
        public bool IsEnabled { get; set; } = true;
    }

    private abstract class Draft(string name) : INotifyPropertyChanged
    {
        private string _name = name;
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void Notify(string property) => PropertyChanged?.Invoke(this, new(property));
        public string Name { get => _name; set { _name = value; Notify(nameof(Name)); } }
    }

    private sealed class ProviderDraft(ModelProvider provider) : Draft(provider.Name)
    {
        private string? _protectedKey = provider.ProtectedKey;
        private string _baseUrl = provider.BaseUrl;
        public Guid Id { get; } = provider.Id;
        public string BaseUrl
        {
            get => _baseUrl;
            set
            {
                _baseUrl = value;
                Notify(nameof(BaseUrl));
                Notify(nameof(IsLocal));
            }
        }
        public bool IsLocal => LocalProviderLauncher.IsLocal(BaseUrl?.Trim());
        public string? LaunchCommand { get; set; } = provider.LaunchCommand;
        public string LaunchHint => OperatingSystem.IsWindows() ? "Enter a Command Prompt command" : "Enter a zsh command";
        public string? NewKey { get; set; }
        public string KeyHint => _protectedKey is not null ? "Saved key · enter replacement" : "Enter an API key";

        public void ClearKey()
        {
            _protectedKey = null;
            NewKey = null;
            Notify(nameof(NewKey));
            Notify(nameof(KeyHint));
        }

        public ModelProvider ToSettings(List<string> newKeyReferences)
        {
            var protectedKey = ProviderKey.Protect(NewKey?.Trim());
            if (protectedKey is not null) newKeyReferences.Add(protectedKey);
            return new ModelProvider(Id, Name?.Trim() ?? "", BaseUrl?.Trim() ?? "",
                protectedKey ?? _protectedKey, IsLocal ? LaunchCommand?.Trim() : null);
        }
    }

    private sealed class ModelDraft(ConfiguredModel model, ProviderDraft provider) : Draft(model.Name)
    {
        private ProviderDraft? _provider = provider;
        public Guid Id { get; } = model.Id;
        public ProviderDraft? Provider { get => _provider; set { _provider = value; Notify(nameof(Provider)); } }
        public string ModelId { get; set; } = model.ModelId;

        public ConfiguredModel ToSettings() => new(Id, Provider?.Id ?? Guid.Empty,
            Name?.Trim() ?? "", ModelId?.Trim() ?? "");
    }
}

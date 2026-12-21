using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Glint.Services;

namespace Glint.Windows;

internal partial class SettingsWindow : Window
{
    private static readonly VoiceChoice[] VoiceChoices =
    [
        new(VoiceModel.DarianPico, "Darian Pico"),
        new(VoiceModel.DarianNano, "Darian Nano"),
        new(VoiceModel.DarianClear, "Darian Clear"),
        new(VoiceModel.Kokoro, "Kokoro (about 140–150 MB)"),
    ];
    private readonly ObservableCollection<ProviderDraft> _providers = [];
    private readonly ObservableCollection<ModelDraft> _models = [];
    private readonly ToolDraft[] _tools;
    private readonly string _settingsPath;
    private ModelDraft? _defaultModel;
    private IDisposable? _defaultLabelBinding;

    public event Action<ModelSettings, EndpointInfo>? SettingsSaved;

    public SettingsWindow() : this(ModelSettings.FilePath) { }

    internal SettingsWindow(string settingsPath, PromptTimers? timers = null)
    {
        _settingsPath = settingsPath;
        _tools = BuiltinTools.Create(timers).Select(tool => new ToolDraft(tool)).ToArray();
        InitializeComponent();
        Opened += (_, _) => this.ExcludeFromCapture();
        Closed += (_, _) => ClearModelLookup();
        Closed += (_, _) => _googleOperation?.Cancel();
        RefreshGoogleConnection();
        ProviderList.ItemsSource = _providers;
        ModelList.ItemsSource = _models;
        ModelProviderBox.ItemsSource = _providers;
        VoiceModelBox.ItemsSource = VoiceChoices;
        AppearanceSettings? appearance = null;

        try
        {
            var settings = ModelSettings.Load(_settingsPath);
            appearance = settings.Appearance;
            var voice = settings.Voice ?? VoiceSettings.Default;
            VoiceEnabled.IsChecked = voice.Enabled;
            VoiceRate.Value = voice.RatePercent;
            VoiceModelBox.SelectedItem = VoiceChoices.Single(choice => choice.Model == voice.Model);
            LoadSpecialistSettings(settings);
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

        InitializeAppearance(appearance);
        InitializeSpecialists();
        ToolList.ItemsSource = _tools;
        ProviderList.SelectedIndex = _providers.Count > 0 ? 0 : -1;
        ModelList.SelectedItem = _defaultModel ?? _models.FirstOrDefault();
        RefreshLists();
        RefreshDefault();
    }

    private void OnPanelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (AppearancePanel is null || VoicePanel is null || ProvidersPanel is null || ModelsPanel is null ||
            ToolsPanel is null || SpecialistsPanel is null || SkillsPanel is null || PanelScroll is null) return;
        var selected = Navigation.SelectedItem;
        AppearancePanel.IsVisible = selected is null || selected == AppearanceNav;
        VoicePanel.IsVisible = selected == VoiceNav;
        ToolsPanel.IsVisible = selected == ToolsNav;
        ProvidersPanel.IsVisible = selected == ProvidersNav;
        ModelsPanel.IsVisible = selected == ModelsNav;
        SpecialistsPanel.IsVisible = selected == SpecialistsNav;
        SkillsPanel.IsVisible = selected == SkillsNav;
        PanelScroll.Offset = default;
        if (SpecialistsPanel.IsVisible) RefreshSpecialists();
        if (SkillsPanel.IsVisible) RefreshUserSkills();
    }

    private void OnProviderSelected(object? sender, SelectionChangedEventArgs e)
    {
        ClearModelLookup();
        if (ProviderEditor.DataContext is ProviderDraft previous) previous.PropertyChanged -= OnProviderChanged;
        ProviderEditor.DataContext = ProviderList.SelectedItem;
        if (ProviderList.SelectedItem is ProviderDraft current) current.PropertyChanged += OnProviderChanged;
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

    private void OnSetDefaultEffort(object? sender, RoutedEventArgs e)
    {
        if (ModelList.SelectedItem is ModelDraft model && sender is Button { DataContext: EffortDraft effort })
            model.SetDefaultEffort(effort);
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
            var dexterUrl = DexterUrl;
            if (dexterUrl is null ? DexterToggle.IsChecked == true : !DexterClient.TryParseUrl(dexterUrl, out _))
            {
                Navigation.SelectedItem = SpecialistsNav;
                DexterUrlBox.Focus();
                Status.Text = dexterUrl is null ? "Enter a Dexter server URL to enable Dexter." : InvalidDexterUrl;
                return;
            }
            var previous = ModelSettings.Load(_settingsPath);
            var appearance = ReadAppearance(validate: true);
            var settings = new ModelSettings(_providers.Select(provider => provider.ToSettings(newKeys)).ToArray(),
                _models.Select(model => model.ToSettings()).ToArray(), _defaultModel?.Id)
            {
                DisabledTools = ReadDisabledTools(previous),
                Appearance = appearance,
                Voice = new(VoiceEnabled.IsChecked == true,
                    decimal.ToInt32(VoiceRate.Value ?? VoiceSettings.Default.RatePercent),
                    (VoiceModelBox.SelectedItem as VoiceChoice)?.Model ?? VoiceSettings.Default.Model),
                DexterUrl = dexterUrl,
                DexterProtectedKey = SaveDexterKey(newKeys),
            };
            var endpoint = settings.ResolveEndpoint();
            settings.Save(_settingsPath);
            saved = true;
            var retainedKeys = settings.Providers.Select(provider => provider.ProtectedKey).Append(settings.DexterProtectedKey);
            var oldKeys = previous.Providers.Select(provider => provider.ProtectedKey).Append(previous.DexterProtectedKey);
            foreach (var key in oldKeys.Except(retainedKeys)) ProviderKey.Delete(key);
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

    private string[] ReadDisabledTools(ModelSettings previous)
    {
        var knownTools = _tools.Select(tool => tool.Name).Append(ModelDelegation.ToolName).Append(DexterClient.ToolName);
        var disabled = (previous.DisabledTools ?? []).Except(knownTools)
            .Concat(_tools.Where(tool => !tool.IsEnabled).Select(tool => tool.Name)).ToList();
        if (DelegationToggle.IsChecked != true) disabled.Add(ModelDelegation.ToolName);
        if (DexterToggle.IsChecked != true) disabled.Add(DexterClient.ToolName);
        return disabled.ToArray();
    }

    private sealed class ToolDraft(ToolSpec tool)
    {
        public string Name => tool.Name;
        public string Description => tool.Description;
        public bool IsEnabled { get; set; } = true;
    }

    private sealed record VoiceChoice(VoiceModel Model, string Label)
    {
        public override string ToString() => Label;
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
        private string? _newKey;
        private readonly string _savedUrl = provider.BaseUrl;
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
        public string? NewKey
        {
            get => _newKey;
            set
            {
                if (_newKey == value) return;
                _newKey = value;
                Notify(nameof(NewKey));
            }
        }
        public string KeyHint => _protectedKey is not null ? "Saved key · enter replacement" : "Enter an API key";

        public void ClearKey()
        {
            _protectedKey = null;
            NewKey = null;
            Notify(nameof(NewKey));
            Notify(nameof(KeyHint));
        }

        private string? SavedKey()
        {
            if (_protectedKey is not null && _savedUrl.TrimEnd('/') != BaseUrl?.Trim().TrimEnd('/'))
                throw new InvalidDataException($"The API address for {Name} changed. Clear the saved key or enter a new one.");
            return _protectedKey;
        }

        public string? LookupKey() => string.IsNullOrWhiteSpace(NewKey) ? ProviderKey.Unprotect(SavedKey()) : NewKey.Trim();

        public ModelProvider ToSettings(List<string> newKeyReferences)
        {
            var protectedKey = ProviderKey.Protect(NewKey?.Trim());
            if (protectedKey is not null) newKeyReferences.Add(protectedKey);
            return new ModelProvider(Id, Name?.Trim() ?? "", BaseUrl?.Trim() ?? "",
                protectedKey ?? SavedKey(), IsLocal ? LaunchCommand?.Trim() : null);
        }
    }

    private sealed class ModelDraft(ConfiguredModel model, ProviderDraft provider) : Draft(model.Name)
    {
        private ProviderDraft? _provider = provider;
        private bool _acceptsImages = model.AcceptsImages;
        private string? _specialty = model.Specialty;
        private string _contextTokensText = model.ContextTokens?.ToString() ?? "";
        public Guid Id { get; } = model.Id;
        public string ContextTokensText
        {
            get => _contextTokensText;
            set { _contextTokensText = value; Notify(nameof(ContextTokensText)); }
        }
        public ProviderDraft? Provider { get => _provider; set { _provider = value; Notify(nameof(Provider)); } }
        public string ModelId { get; set; } = model.ModelId;
        public EffortDraft[] EffortLevels { get; } = model.ThinkingEfforts.Levels
            .Select((name, level) => new EffortDraft(name, level, level == model.ThinkingEfforts.DefaultLevel))
            .ToArray();

        public void SetDefaultEffort(EffortDraft selected)
        {
            foreach (var effort in EffortLevels) effort.IsDefault = effort == selected;
        }

        public bool AcceptsImages
        {
            get => _acceptsImages;
            set { _acceptsImages = value; Notify(nameof(InputLabel)); Notify(nameof(CapabilityLabel)); }
        }
        public string? Specialty
        {
            get => _specialty;
            set { _specialty = value; Notify(nameof(CapabilityLabel)); }
        }
        public string InputLabel => AcceptsImages ? "Text and images" : "Text only";
        public string CapabilityLabel => string.IsNullOrWhiteSpace(Specialty) ? InputLabel : $"{InputLabel} · Specialist";

        public ConfiguredModel ToSettings() => new(Id, Provider?.Id ?? Guid.Empty,
            Name?.Trim() ?? "", ModelId?.Trim() ?? "")
        {
            AcceptsImages = AcceptsImages,
            // Blank leaves the context undeclared; unparseable text becomes
            // -1 so settings validation rejects the save with a clear message.
            ContextTokens = string.IsNullOrWhiteSpace(ContextTokensText) ? null
                : int.TryParse(ContextTokensText.Trim(), out var tokens) ? tokens : -1,
            Specialty = Specialty?.Trim() is { Length: > 0 } specialty ? specialty : null,
            ThinkingEfforts = new(EffortLevels.Select(effort => effort.Name?.Trim() ?? "").ToArray(),
                Array.FindIndex(EffortLevels, effort => effort.IsDefault)),
        };
    }

    private sealed class EffortDraft(string name, int level, bool isDefault) : Draft(name)
    {
        private bool _isDefault = isDefault;

        public string Shortcut => $"F{level + 1}";
        public string FieldLabel => $"{Shortcut} thinking effort";
        public string DefaultLabel => IsDefault ? "Default" : "Set as default";
        public string DefaultActionLabel => IsDefault ? $"{Shortcut} is the default" : $"Set {Shortcut} as default";
        public bool CanSetDefault => !IsDefault;
        public bool IsDefault
        {
            get => _isDefault;
            set
            {
                if (_isDefault == value) return;
                _isDefault = value;
                Notify(nameof(DefaultLabel));
                Notify(nameof(DefaultActionLabel));
                Notify(nameof(CanSetDefault));
            }
        }
    }
}

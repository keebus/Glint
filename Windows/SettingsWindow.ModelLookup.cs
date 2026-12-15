using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Glint.Services;

namespace Glint.Windows;

internal partial class SettingsWindow
{
    private CancellationTokenSource? _modelLookup;

    private void OnProviderChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProviderDraft.BaseUrl) or nameof(ProviderDraft.NewKey))
            ClearModelLookup();
    }

    private void ClearModelLookup()
    {
        _modelLookup?.Cancel();
        _modelLookup = null;
        FindModelsButton.IsEnabled = true;
        ModelLookupStatus.IsVisible = ModelLookupResults.IsVisible = false;
        FoundModels.ItemsSource = null;
    }

    private async void OnFindModels(object? sender, RoutedEventArgs e)
    {
        if (ProviderList.SelectedItem is not ProviderDraft provider) return;
        ClearModelLookup();
        var url = provider.BaseUrl?.Trim();
        ModelLookupStatus.IsVisible = true;
        if (url is null || !ModelSettings.IsValidBaseUrl(url))
        {
            ModelLookupStatus.Text = "Enter an HTTP or HTTPS base URL without credentials, query or fragment.";
            return;
        }
        using var lookup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _modelLookup = lookup;
        FindModelsButton.IsEnabled = false;
        ModelLookupStatus.Text = "Loading models…";
        try
        {
            using var client = new LlmClient(new EndpointInfo(url.TrimEnd('/'), provider.LookupKey(), ""));
            var ids = await client.ListModelsAsync(lookup.Token);
            if (_modelLookup != lookup) return;
            ModelLookupStatus.Text = ids.Length switch
            {
                0 => "No model IDs returned. You can enter an ID manually in Models.",
                1 => "Found one model.",
                _ => $"Found {ids.Length:N0} models.",
            };
            FoundModels.ItemsSource = ids;
            FoundModels.SelectedIndex = ids.Length == 0 ? -1 : 0;
            ModelLookupResults.IsVisible = ids.Length > 0;
            Dispatcher.UIThread.Post(() => ModelLookupResults.BringIntoView(), DispatcherPriority.Loaded);
        }
        catch (Exception ex) when (ex is HttpRequestException or AgentException or OperationCanceledException
            or InvalidOperationException or NotSupportedException || ModelSettings.IsReadError(ex))
        {
            if (_modelLookup == lookup)
                ModelLookupStatus.Text = ex is OperationCanceledException ? "Provider connection timed out."
                    : $"Could not load models. {Strings.Excerpt(ex.Message, 180)}";
        }
        finally
        {
            if (_modelLookup == lookup)
            {
                _modelLookup = null;
                FindModelsButton.IsEnabled = true;
            }
        }
    }

    private void OnAddFoundModel(object? sender, RoutedEventArgs e)
    {
        if (ProviderList.SelectedItem is not ProviderDraft provider || FoundModels.SelectedItem is not string id) return;
        var draft = _models.FirstOrDefault(m => m.Provider == provider && m.ModelId?.Trim() == id);
        if (draft is null)
        {
            draft = new ModelDraft(new ConfiguredModel(Guid.NewGuid(), provider.Id, id, id), provider);
            _models.Add(draft);
            RefreshLists();
        }
        Navigation.SelectedItem = ModelsNav;
        ModelList.SelectedItem = draft;
        Dispatcher.UIThread.Post(() =>
        {
            ModelNameBox.BringIntoView();
            ModelNameBox.Focus();
            ModelNameBox.SelectAll();
        }, DispatcherPriority.Loaded);
    }
}

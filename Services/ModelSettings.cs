using System.Security.Cryptography;
using System.Text.Json;

namespace Glint.Services;

internal sealed record ModelProvider(Guid Id, string Name, string BaseUrl, string? ProtectedKey,
    string? LaunchCommand = null);
internal sealed record ConfiguredModel(Guid Id, Guid ProviderId, string Name, string ModelId);

internal sealed record ModelSettings(ModelProvider[] Providers, ConfiguredModel[] Models, Guid? DefaultModelId)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    internal static readonly ModelSettings Empty = new([], [], null);

    public string[]? DisabledTools { get; init; }

    internal static string FilePath => Path.Combine(BuiltinTools.DataDirectory, "settings.json");

    internal bool IsToolEnabled(string name) => DisabledTools?.Contains(name, StringComparer.Ordinal) != true;

    internal IReadOnlyList<ToolSpec> CreateEnabledTools() =>
        BuiltinTools.Create().Where(tool => IsToolEnabled(tool.Name)).ToArray();

    internal static ModelSettings Load(string path)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<ModelSettings>(File.ReadAllText(path), Json)
                ?? throw new InvalidDataException("Settings are empty.");
            settings.Validate();
            return settings;
        }
        catch (FileNotFoundException) { return Empty; }
        catch (DirectoryNotFoundException) { return Empty; }
    }

    internal void Save(string path)
    {
        Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal EndpointInfo ResolveEndpoint()
    {
        Validate();
        if (DefaultModelId is null) return OpenCodeEndpoint.Resolve();
        var model = Models.Single(m => m.Id == DefaultModelId);
        var provider = Providers.Single(p => p.Id == model.ProviderId);
        return new EndpointInfo(provider.BaseUrl.TrimEnd('/'),
            ProviderKey.Unprotect(provider.ProtectedKey), model.ModelId)
        {
            ConfiguredModelId = model.Id,
            Launch = LocalProviderLauncher.IsLocal(provider.BaseUrl) &&
                !string.IsNullOrWhiteSpace(provider.LaunchCommand)
                    ? new ProviderLaunch(provider.Name, provider.LaunchCommand)
                    : null,
        };
    }

    internal ConfiguredModel? NextModel(Guid? currentModelId)
    {
        if (Models.Length == 0) return null;
        var index = Array.FindIndex(Models, model => model.Id == currentModelId);
        return Models[(index + 1) % Models.Length];
    }

    internal static bool IsReadError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or CryptographicException or FormatException;

    private void Validate()
    {
        if (Providers is null || Models is null)
            throw new InvalidDataException("Settings must contain provider and model lists.");

        var providers = new HashSet<Guid>();
        foreach (var provider in Providers)
        {
            if (provider is null || provider.Id == Guid.Empty || !providers.Add(provider.Id))
                throw new InvalidDataException("Each provider must have a unique ID.");
            if (string.IsNullOrWhiteSpace(provider.Name))
                throw new InvalidDataException("Enter a name for each provider.");
            if (!Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var url) ||
                url.Scheme is not ("http" or "https") || url.Host.Length == 0 ||
                url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0)
                throw new InvalidDataException($"Enter an HTTP or HTTPS API base URL for {provider.Name}, without credentials, a query, or a fragment.");
        }

        var models = new HashSet<Guid>();
        var modelIds = new HashSet<(Guid Provider, string Model)>();
        foreach (var model in Models)
        {
            if (model is null || model.Id == Guid.Empty || !models.Add(model.Id) || !providers.Contains(model.ProviderId))
                throw new InvalidDataException("Choose a provider for every model.");
            if (string.IsNullOrWhiteSpace(model.Name) || string.IsNullOrWhiteSpace(model.ModelId))
                throw new InvalidDataException("Enter a name and API model ID for each model.");
            if (!modelIds.Add((model.ProviderId, model.ModelId)))
                throw new InvalidDataException($"The model ID {model.ModelId} is already listed for this provider.");
        }

        if (DefaultModelId is { } id && !models.Contains(id))
            throw new InvalidDataException("Choose a default from the configured models.");
    }
}

using System.Security.Cryptography;
using System.Text.Json;

namespace Glint.Services;

internal sealed record ModelProvider(Guid Id, string Name, string BaseUrl, string? ProtectedKey,
    string? LaunchCommand = null);
internal sealed record ConfiguredModel(Guid Id, Guid ProviderId, string Name, string ModelId)
{
    public bool AcceptsImages { get; init; } = true;
    public string? Specialty { get; init; }
    public ThinkingEfforts ThinkingEfforts { get; init; } = ThinkingEfforts.Standard;

    /// <summary>
    /// The model's declared maximum context size in tokens, as configured by
    /// the user. Null when undeclared — compaction then relies on the size
    /// the endpoint itself declares, and never guesses one.
    /// </summary>
    public int? ContextTokens { get; init; }
}

internal sealed record ModelSettings(ModelProvider[] Providers, ConfiguredModel[] Models, Guid? DefaultModelId)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    internal static readonly ModelSettings Empty = new([], [], null);

    public string[]? DisabledTools { get; init; }
    public AppearanceSettings? Appearance { get; init; }
    public VoiceSettings? Voice { get; init; }
    public string? DexterUrl { get; init; }
    public string? DexterProtectedKey { get; init; }

    internal static string FilePath => Path.Combine(BuiltinTools.DataDirectory, "settings.json");

    internal bool IsToolEnabled(string name) => DisabledTools?.Contains(name, StringComparer.Ordinal) != true;

    internal IReadOnlyList<ToolSpec> CreateEnabledTools(PromptTimers? timers = null, Guid? origin = null)
    {
        var tools = BuiltinTools.Create(timers, origin).Where(tool => IsToolEnabled(tool.Name) &&
            (tool.Name != BuiltinTools.GmailToolName || GoogleAccount.IsConnected)).ToList();
        if (IsToolEnabled("computer") && IsToolEnabled(DexterClient.ToolName) &&
            DexterClient.TryParseUrl(DexterUrl, out var dexter))
            tools.Add(DexterClient.CreateTool(dexter, DexterProtectedKey));
        return tools;
    }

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
        return ResolveEndpoint(model);
    }

    internal EndpointInfo ResolveEndpoint(ConfiguredModel model)
    {
        var provider = Providers.Single(p => p.Id == model.ProviderId);
        return new EndpointInfo(provider.BaseUrl.TrimEnd('/'),
            ProviderKey.Unprotect(provider.ProtectedKey), model.ModelId)
        {
            ConfiguredModelId = model.Id,
            AcceptsImages = model.AcceptsImages,
            ThinkingEfforts = model.ThinkingEfforts,
            ContextTokens = model.ContextTokens,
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

    internal static bool IsValidBaseUrl(string? baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var url) &&
        url.Scheme is "http" or "https" && url.Host.Length > 0 &&
        url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0;

    private void Validate()
    {
        if (Voice is { } voice)
        {
            if (voice.RatePercent is < 50 or > 200)
                throw new InvalidDataException("Set the voice speech rate between 50 and 200 percent.");
            if (!Enum.IsDefined(voice.Model))
                throw new InvalidDataException("Choose a supported voice model.");
        }
        if (DexterUrl is not null && !DexterClient.TryParseUrl(DexterUrl, out _))
            throw new InvalidDataException("Enter a Dexter ws:// or wss:// URL ending in /ws, without credentials, a query, or a fragment.");
        if (Providers is null || Models is null)
            throw new InvalidDataException("Settings must contain provider and model lists.");

        var providers = new HashSet<Guid>();
        foreach (var provider in Providers)
        {
            if (provider is null || provider.Id == Guid.Empty || !providers.Add(provider.Id))
                throw new InvalidDataException("Each provider must have a unique ID.");
            if (string.IsNullOrWhiteSpace(provider.Name))
                throw new InvalidDataException("Enter a name for each provider.");
            if (!IsValidBaseUrl(provider.BaseUrl))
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
            if (model.ThinkingEfforts?.IsValid != true)
                throw new InvalidDataException($"Enter five thinking effort names and choose a default for {model.Name}.");
            if (model.ContextTokens is { } contextTokens && contextTokens <= 0)
                throw new InvalidDataException($"Enter a positive declared context size for {model.Name}, or leave it blank.");
        }

        if (DefaultModelId is { } id && !models.Contains(id))
            throw new InvalidDataException("Choose a default from the configured models.");
    }
}

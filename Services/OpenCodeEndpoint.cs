using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Glint.Services;

/// <summary>Resolved LLM endpoint (OpenAI-compatible).</summary>
public sealed record EndpointInfo(string BaseUrl, string? ApiKey, string Model)
{
    internal ProviderLaunch? Launch { get; init; }
    internal Guid? ConfiguredModelId { get; init; }
    internal bool AcceptsImages { get; init; } = true;
    internal ThinkingEfforts ThinkingEfforts { get; init; } = ThinkingEfforts.Standard;

    /// <summary>
    /// The model's declared maximum context size in tokens (configured per
    /// model, an OpenCode <c>limit</c>, or <c>GLINT_CONTEXT_TOKENS</c>).
    /// Null when nothing declares one — the endpoint's own model metadata
    /// is consulted next, and compaction stays off rather than guessing.
    /// </summary>
    internal int? ContextTokens { get; init; }

    internal static int? DeclaredFromEnvironment() =>
        int.TryParse(Environment.GetEnvironmentVariable("GLINT_CONTEXT_TOKENS"), out var tokens) &&
        tokens > 0 ? tokens : null;
}

/// <summary>
/// Resolves the default endpoint from OpenCode's configuration:
/// %USERPROFILE%\.config\opencode\opencode.json(c) and the configured provider's auth.
/// GLINT_BASE_URL, GLINT_API_KEY and GLINT_MODEL can supply an automatic endpoint.
/// </summary>
public static partial class OpenCodeEndpoint
{
    public const string FallbackBaseUrl = "http://127.0.0.1:8080/v1";

    public static EndpointInfo Resolve()
    {
        string? baseUrl = null;
        string? apiKey = null;
        var envModel = Environment.GetEnvironmentVariable("GLINT_MODEL");
        var envUrl = Environment.GetEnvironmentVariable("GLINT_BASE_URL");
        var envKey = Environment.GetEnvironmentVariable("GLINT_API_KEY");
        string? configuredModel = null;
        int? declaredContext = null;

        foreach (var path in ConfigCandidates().Take(2))
        {
            if (TryParseJsonc(path) is not { ValueKind: JsonValueKind.Object } root) continue;
            var selection = ReadString(root, "model")?.Split('/', 2);
            if (selection is not [var providerId, var modelId]) continue;
            configuredModel ??= modelId;
            if (!root.TryGetProperty("provider", out var providers) || providers.ValueKind != JsonValueKind.Object ||
                !providers.TryGetProperty(providerId, out var provider) || provider.ValueKind != JsonValueKind.Object)
                continue;

            var options = provider.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Object
                ? opts : provider;
            baseUrl = ExpandEnv(ReadString(options, "baseURL"));
            if (string.IsNullOrWhiteSpace(baseUrl)) continue;
            if (provider.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Object &&
                models.TryGetProperty(modelId, out var entry) && entry.ValueKind == JsonValueKind.Object)
            {
                configuredModel = ReadString(entry, "id") ?? modelId;
                // OpenCode declares the window as limit.context / limit.input;
                // the usable window is the input limit capped by the context limit.
                if (entry.TryGetProperty("limit", out var limit) && limit.ValueKind == JsonValueKind.Object)
                {
                    var context = ReadInt(limit, "context");
                    var input = ReadInt(limit, "input");
                    declaredContext = context is not null && input is not null
                        ? Math.Min(context.Value, input.Value)
                        : context ?? input;
                }
            }
            else configuredModel = modelId;

            // Credentials only follow the configured endpoint or an explicit key override.
            if (string.IsNullOrWhiteSpace(envUrl) || envUrl.TrimEnd('/') == baseUrl.TrimEnd('/'))
                apiKey = ExpandEnv(ReadString(options, "apiKey")) ?? TryReadAuthKey(providerId);
            break;
        }

        // The config's declared limit belongs to the config's model at the
        // config's endpoint — it must not leak onto an endpoint the
        // environment overrides to a different model or URL.
        string? configBaseUrl = baseUrl;
        string? configModel = configuredModel;
        if (!string.IsNullOrWhiteSpace(envUrl)) baseUrl = envUrl;
        if (!string.IsNullOrWhiteSpace(envKey)) apiKey = envKey;

        bool configMatches =
            (string.IsNullOrWhiteSpace(envModel) || envModel == configModel) &&
            (string.IsNullOrWhiteSpace(envUrl) ||
                (configBaseUrl is not null && envUrl.TrimEnd('/') == configBaseUrl.TrimEnd('/')));

        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = FallbackBaseUrl;
        return new EndpointInfo(baseUrl.TrimEnd('/'),
            string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
            string.IsNullOrWhiteSpace(envModel) ? configuredModel ?? "default" : envModel)
        {
            // An explicit environment declaration wins over the config's.
            ContextTokens = EndpointInfo.DeclaredFromEnvironment() ??
                            (configMatches ? declaredContext : null),
        };
    }

    private static int? ReadInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n > 0
            ? n : null;

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static IEnumerable<string> ConfigCandidates()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var configDir = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(configDir))
            configDir = Path.Combine(home, ".config");

        var dataDir = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(dataDir))
            dataDir = Path.Combine(home, ".local", "share");

        foreach (var name in new[] { "opencode.json", "opencode.jsonc" })
            yield return Path.Combine(configDir, "opencode", name);

        yield return Path.Combine(dataDir, "opencode", "auth.json");
    }

    private static string? TryReadAuthKey(string providerId)
    {
        foreach (var path in ConfigCandidates().Skip(2))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (!doc.RootElement.TryGetProperty(providerId, out var entry)) continue;
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (entry.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String)
                    return ExpandEnv(key.GetString());
                if (entry.TryGetProperty("accessToken", out var tok) && tok.ValueKind == JsonValueKind.String)
                    return ExpandEnv(tok.GetString());
            }
            catch
            {
                // ignore malformed files
            }
        }
        return null;
    }

    private static JsonElement? TryParseJsonc(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = StripJsonc(File.ReadAllText(path));
            return JsonDocument.Parse(text).RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Removes // and /* */ comments and trailing commas (outside strings).</summary>
    private static string StripJsonc(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool inString = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < text.Length)
                {
                    sb.Append(text[i + 1]);
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (c == '"')
            {
                inString = true;
                sb.Append(c);
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i++; // skip the '/'
            }
            else if (c == ',')
            {
                // Trailing comma: drop it when the next non-whitespace character
                // closes an object/array. Done here — string-aware — because a
                // whole-text regex would also corrupt string values containing
                // ",}" or ",]".
                int j = i + 1;
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                if (j < text.Length && (text[j] == '}' || text[j] == ']'))
                    continue; // skip the comma
                sb.Append(c);
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>Expands {env:VAR} and ${VAR} references.</summary>
    private static string? ExpandEnv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        value = EnvBracesRegex().Replace(value, m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? "");
        value = EnvDollarRegex().Replace(value, m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? "");
        return value;
    }

    [GeneratedRegex(@"\{env:([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex EnvBracesRegex();

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex EnvDollarRegex();
}

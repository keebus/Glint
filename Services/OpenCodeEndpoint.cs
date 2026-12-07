using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Glint.Services;

/// <summary>Resolved LLM endpoint (OpenAI-compatible).</summary>
public sealed record EndpointInfo(string BaseUrl, string? ApiKey, string Model);

/// <summary>
/// Resolves the default endpoint from OpenCode's configuration:
/// %USERPROFILE%\.config\opencode\opencode.json(c) (provider "basalt",
/// model "qwen4-35b-a3b") plus %USERPROFILE%\.local\share\opencode\auth.json.
/// Environment variables GLINT_BASE_URL / GLINT_API_KEY / GLINT_MODEL
/// override everything.
/// </summary>
public static partial class OpenCodeEndpoint
{
    public const string ProviderId = "basalt";
    public const string ModelId = "qwen4-35b-a3b";
    public const string FallbackBaseUrl = "http://127.0.0.1:8080/v1";

    public static EndpointInfo Resolve()
    {
        string? baseUrl = null;
        string? apiKey = null;
        var model = Environment.GetEnvironmentVariable("GLINT_MODEL") ?? ModelId;

        foreach (var path in ConfigCandidates())
        {
            if (baseUrl != null) break;
            var root = TryParseJsonc(path);
            if (root is null) continue;

            if (root.Value.TryGetProperty("provider", out var providers) &&
                providers.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in providers.EnumerateObject())
                {
                    var matchesModel = p.Value.ValueKind == JsonValueKind.Object &&
                        p.Value.TryGetProperty("models", out var models) &&
                        models.ValueKind == JsonValueKind.Object &&
                        models.TryGetProperty(ModelId, out _);

                    if (!p.Name.Equals(ProviderId, StringComparison.OrdinalIgnoreCase) && !matchesModel)
                        continue;

                    if (p.Value.ValueKind != JsonValueKind.Object) continue;

                    var options = p.Value;
                    if (p.Value.TryGetProperty("options", out var opts) &&
                        opts.ValueKind == JsonValueKind.Object)
                        options = opts;

                    if (options.TryGetProperty("baseURL", out var bu) && bu.ValueKind == JsonValueKind.String)
                        baseUrl = ExpandEnv(bu.GetString());
                    if (options.TryGetProperty("apiKey", out var ak) && ak.ValueKind == JsonValueKind.String)
                        apiKey ??= ExpandEnv(ak.GetString());

                    break;
                }
            }
        }

        if (apiKey == null)
            apiKey = TryReadAuthKey();

        // Environment overrides win over everything.
        var envUrl = Environment.GetEnvironmentVariable("GLINT_BASE_URL");
        if (!string.IsNullOrWhiteSpace(envUrl)) baseUrl = envUrl;
        var envKey = Environment.GetEnvironmentVariable("GLINT_API_KEY");
        if (!string.IsNullOrWhiteSpace(envKey)) apiKey = envKey;

        baseUrl ??= FallbackBaseUrl;
        return new EndpointInfo(baseUrl.TrimEnd('/'),
            string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
            model);
    }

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

    private static string? TryReadAuthKey()
    {
        foreach (var path in ConfigCandidates().Skip(2))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (!doc.RootElement.TryGetProperty(ProviderId, out var entry)) continue;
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
            else
            {
                sb.Append(c);
            }
        }

        // Remove trailing commas before } or ].
        return TrailingCommaRegex().Replace(sb.ToString(), "$1");
    }

    [GeneratedRegex(",(\\s*[}\\]])")]
    private static partial Regex TrailingCommaRegex();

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

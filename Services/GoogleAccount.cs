using System.Net;
using System.Text.Json;

namespace Glint.Services;

internal sealed class GoogleAccount(HttpClient http)
{
    private sealed record Credentials(GoogleOAuthClient Client, string RefreshToken, string Email);

    internal static readonly GoogleAccount Default = new(new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 16 * 1024 * 1024,
    });

    private readonly GoogleOAuth _oauth = new(http);
    private readonly GmailClient _gmail = new(http);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _cachedReference;
    private GoogleAccessToken? _cachedToken;

    private static string FilePath => Path.Combine(BuiltinTools.DataDirectory, "google-account.key");
    internal static bool IsConnected => File.Exists(FilePath);

    internal async Task<string> ConnectGmailAsync(GoogleOAuthClient? client, Func<Uri, Task<bool>> openBrowser,
        CancellationToken ct)
    {
        var path = FilePath;
        var oldReference = ReadReference(path);
        var previous = oldReference is null ? null : Unprotect(oldReference);
        client ??= previous?.Client ?? await GoogleOAuthClient.LoadBundledAsync(ct);
        if (previous is not null && previous.Client.Id != client.Id)
            throw new InvalidOperationException("Disconnect Gmail before using a different OAuth client.");

        var token = await _oauth.AuthorizeAsync(client, previous?.Email, openBrowser, ct);
        if (token.RefreshToken is not { Length: > 0 } refreshToken)
            throw new InvalidOperationException("Google did not grant offline access. Reconnect Gmail and approve access.");
        var email = await _gmail.GetEmailAsync(token.Value, ct);
        if (previous is not null && !string.Equals(email, previous.Email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Select the previously connected account or disconnect Gmail before switching accounts.");

        await _gate.WaitAsync(ct);
        try
        {
            if (ReadReference(path) != oldReference)
                throw new InvalidOperationException("The Gmail connection changed. Open Settings and try again.");
            var reference = Save(path, new(client, refreshToken, email));
            _cachedReference = reference;
            _cachedToken = token;
            ProviderKey.Delete(oldReference);
            return email;
        }
        finally { _gate.Release(); }
    }

    internal async Task DisconnectAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var path = FilePath;
            var reference = ReadReference(path);
            if (reference is null) return;
            await _oauth.RevokeAsync(Unprotect(reference).RefreshToken, ct);
            File.Delete(path);
            _cachedReference = null;
            _cachedToken = null;
            ProviderKey.Delete(reference);
        }
        finally { _gate.Release(); }
    }

    internal Task<string> SearchAsync(string query, int limit, string? pageToken, CancellationToken ct) =>
        WithGmailAsync((access, cancel) => _gmail.SearchAsync(access, query, limit, pageToken, cancel), ct);

    internal Task<string> ReadThreadAsync(string id, int offset, int limit, CancellationToken ct) =>
        WithGmailAsync((access, cancel) => _gmail.ReadThreadAsync(access, id, offset, limit, cancel), ct);

    private async Task<string> WithGmailAsync(Func<string, CancellationToken, Task<string>> read, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var path = FilePath;
            var reference = ReadReference(path) ?? throw new InvalidOperationException("Connect Gmail under Google services at the bottom of Settings → Tools.");
            var token = await GetAccessAsync(reference, ct);
            string result;
            try { result = await read(token.Value, ct); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                _cachedToken = null;
                token = await GetAccessAsync(reference, ct);
                result = await read(token.Value, ct);
            }
            if (ReadReference(path) != reference)
                throw new InvalidOperationException("The Gmail connection changed. Retry with the current account.");
            return result;
        }
        finally { _gate.Release(); }
    }

    private async Task<GoogleAccessToken> GetAccessAsync(string reference, CancellationToken ct)
    {
        if (_cachedReference == reference && _cachedToken is { } cached &&
            cached.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1)) return cached;
        var credentials = Unprotect(reference);
        var token = await _oauth.RefreshAsync(credentials.Client, credentials.RefreshToken, ct);
        _cachedReference = reference;
        return _cachedToken = token;
    }

    private static Credentials Unprotect(string reference)
    {
        var json = ProviderKey.Unprotect(reference);
        return json is null ? throw new InvalidDataException("The Gmail connection is empty.") :
            JsonSerializer.Deserialize<Credentials>(json) ?? throw new InvalidDataException("The Gmail connection is invalid.");
    }

    private static string? ReadReference(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string Save(string path, Credentials credentials)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var reference = ProviderKey.Protect(JsonSerializer.Serialize(credentials))!;
        try
        {
            File.WriteAllText(temporary, reference);
            File.Move(temporary, path, overwrite: true);
            return reference;
        }
        catch
        {
            ProviderKey.Delete(reference);
            throw;
        }
        finally { File.Delete(temporary); }
    }
}

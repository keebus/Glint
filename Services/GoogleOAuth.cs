using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace Glint.Services;

internal sealed record GoogleOAuthClient(string Id, string? Secret)
{
    private const string BundledResource = "Glint.GoogleOAuthClient.json";

    internal static bool HasBundledClient => typeof(GoogleOAuthClient).Assembly.GetManifestResourceInfo(BundledResource) is not null;

    internal static async Task<GoogleOAuthClient> LoadBundledAsync(CancellationToken ct)
    {
        using var stream = typeof(GoogleOAuthClient).Assembly.GetManifestResourceStream(BundledResource)
            ?? throw new InvalidOperationException("This build needs a Google Desktop OAuth client to connect Gmail.");
        return await ImportAsync(stream, ct);
    }

    internal static async Task<GoogleOAuthClient> ImportAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var bytes = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(bytes, ct)) > 0)
        {
            if (buffer.Length + read > 64 * 1024)
                throw new InvalidDataException("The OAuth client file is too large.");
            buffer.Write(bytes, 0, read);
        }
        using var json = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("installed", out var client) ||
            GoogleOAuth.Value(client, "client_id") is not { Length: > 0 } id ||
            !id.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal))
            throw new InvalidDataException("Choose a Google OAuth client JSON for a Desktop app.");

        return new(id, GoogleOAuth.Value(client, "client_secret"));
    }
}

internal sealed record GoogleAccessToken(string Value, DateTimeOffset ExpiresAt, string? RefreshToken);

internal sealed class GoogleOAuth(HttpClient http)
{
    internal const string GmailScope = "https://www.googleapis.com/auth/gmail.readonly";

    internal async Task<GoogleAccessToken> AuthorizeAsync(GoogleOAuthClient client,
        string? email, Func<Uri, Task<bool>> openBrowser, CancellationToken ct)
    {
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var redirect = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/oauth2/callback");
        var parameters = Query(
            ("client_id", client.Id), ("redirect_uri", redirect.AbsoluteUri), ("scope", GmailScope),
            ("response_type", "code"), ("state", state), ("code_challenge", challenge),
            ("code_challenge_method", "S256"), ("access_type", "offline"),
            ("prompt", email is null ? "consent select_account" : "consent"));
        if (email is not null) parameters += "&" + Query(("login_hint", email));
        var url = new Uri("https://accounts.google.com/o/oauth2/v2/auth?" + parameters);

        if (!await openBrowser(url)) throw new InvalidOperationException("Could not open the Google sign-in page.");

        string code;
        try { code = await ReceiveCodeAsync(listener, redirect, state, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Google sign-in timed out. Connect Gmail again to retry.");
        }
        finally { listener.Stop(); }

        return await ExchangeAsync(client, ct, ("grant_type", "authorization_code"),
            ("code", code), ("code_verifier", verifier), ("redirect_uri", redirect.AbsoluteUri));
    }

    internal Task<GoogleAccessToken> RefreshAsync(GoogleOAuthClient client, string refreshToken, CancellationToken ct) =>
        ExchangeAsync(client, ct, ("grant_type", "refresh_token"), ("refresh_token", refreshToken));

    internal async Task RevokeAsync(string refreshToken, CancellationToken ct)
    {
        using var form = new FormUrlEncodedContent([new("token", refreshToken)]);
        using var response = await http.PostAsync("https://oauth2.googleapis.com/revoke", form, ct);
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            using var json = await ReadJsonAsync(response, ct);
            if (Value(json.RootElement, "error") is "invalid_token" or "invalid_grant") return;
        }
        throw new InvalidOperationException($"Google could not revoke access (HTTP {(int)response.StatusCode}).");
    }

    private async Task<GoogleAccessToken> ExchangeAsync(GoogleOAuthClient client, CancellationToken ct,
        params (string Key, string Value)[] parameters)
    {
        var fields = parameters.Select(p => new KeyValuePair<string, string>(p.Key, p.Value)).ToList();
        fields.Add(new("client_id", client.Id));
        if (!string.IsNullOrEmpty(client.Secret)) fields.Add(new("client_secret", client.Secret));
        using var form = new FormUrlEncodedContent(fields);
        using var response = await http.PostAsync("https://oauth2.googleapis.com/token", form, ct);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                using var error = await ReadJsonAsync(response, ct);
                if (Value(error.RootElement, "error") == "invalid_grant")
                    throw new InvalidOperationException("Google authorization expired or was revoked. Reconnect Gmail in Settings.");
            }
            throw new InvalidOperationException($"Google authorization failed (HTTP {(int)response.StatusCode}). Check your OAuth client and try again.");
        }

        using var json = await ReadJsonAsync(response, ct);
        var token = json.RootElement;
        if (Value(token, "scope") is { } scope && scope.Trim() != GmailScope)
            throw new InvalidOperationException("Google did not return a Gmail-only read grant. Use a dedicated OAuth client for Glint.");
        if (Value(token, "access_token") is not { Length: > 0 } access ||
            !token.TryGetProperty("expires_in", out var expires) || expires.ValueKind != JsonValueKind.Number ||
            !expires.TryGetInt32(out int seconds) || seconds <= 0)
            throw new InvalidDataException("Google returned an invalid access token response.");
        return new(access, DateTimeOffset.UtcNow.AddSeconds(seconds), Value(token, "refresh_token"));
    }

    private static async Task<string> ReceiveCodeAsync(TcpListener listener, Uri redirect, string state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(4));
            var stream = client.GetStream();
            try
            {
                var target = await ReadRequestTargetAsync(stream, requestTimeout.Token);
                if (target is null || !target.StartsWith(redirect.AbsolutePath + "?", StringComparison.Ordinal)) continue;
                var query = HttpUtility.ParseQueryString(target[redirect.AbsolutePath.Length..]);
                if (!string.Equals(query["state"], state, StringComparison.Ordinal))
                {
                    await ReplyAsync(stream, false, "This sign-in link has expired. Use the latest Google sign-in tab.", requestTimeout.Token);
                    continue;
                }

                var code = query["code"];
                bool approved = query["error"] is null && !string.IsNullOrEmpty(code);
                try
                {
                    await ReplyAsync(stream, true, approved ? "Return to Glint to finish connecting Gmail."
                        : "Gmail access was declined. You can close this tab.", requestTimeout.Token);
                }
                catch (IOException) { } // The browser can close after submitting its response.
                if (approved) return code!;
                throw new InvalidOperationException("Google sign-in did not grant Gmail access.");
            }
            catch (IOException) { ct.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var bytes = new byte[8192];
        int length = 0;
        while (length < bytes.Length)
        {
            int count = await stream.ReadAsync(bytes.AsMemory(length), ct);
            if (count == 0) break;
            length += count;
            if (bytes.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0) continue;
            int lineEnd = bytes.AsSpan(0, length).IndexOf("\r\n"u8);
            var line = Encoding.ASCII.GetString(bytes, 0, lineEnd).Split(' ');
            return line is ["GET", var target, "HTTP/1.1" or "HTTP/1.0"] ? target : null;
        }
        return null;
    }

    private static Task ReplyAsync(NetworkStream stream, bool okay, string message, CancellationToken ct)
    {
        var status = okay ? "200 OK" : "400 Bad Request";
        return stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\n" +
            $"Cache-Control: no-store\r\nConnection: close\r\nContent-Length: {message.Length}\r\n\r\n{message}"), ct).AsTask();
    }

    internal static string Query(params (string Key, string Value)[] fields) =>
        string.Join('&', fields.Select(field => $"{field.Key}={Uri.EscapeDataString(field.Value)}"));

    internal static string? Value(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }
}

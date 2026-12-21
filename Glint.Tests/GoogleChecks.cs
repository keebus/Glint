using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Glint.Services;

internal static class GoogleChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var handler = new GoogleStub();
        using var google = new HttpClient(handler);
        using var browser = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var json = new MemoryStream("""
            {"installed":{"client_id":"glint-test.apps.googleusercontent.com","client_secret":"local-test-secret"}}
            """u8.ToArray());
        var client = await GoogleOAuthClient.ImportAsync(json, ct);
        Task? callback = null;

        Task<bool> OpenBrowser(Uri url)
        {
            var args = HttpUtility.ParseQueryString(url.Query);
            var redirect = new Uri(args["redirect_uri"]!);
            check(url.Host == "accounts.google.com" && args["scope"] == GoogleOAuth.GmailScope &&
                redirect.IsLoopback && args["code_challenge_method"] == "S256", "Google sign-in requests Gmail read-only with loopback PKCE");
            handler.Challenge = args["code_challenge"];
            callback = CompleteAsync(redirect, args["state"]!);
            return Task.FromResult(true);
        }

        async Task CompleteAsync(Uri redirect, string state)
        {
            using var invalid = await browser.GetAsync(redirect + "?state=wrong&code=wrong", ct);
            if (invalid.StatusCode != HttpStatusCode.BadRequest) throw new Exception("OAuth accepted a mismatched state.");
            using var valid = await browser.GetAsync(redirect + "?state=" + state + "&code=test-code", ct);
            valid.EnsureSuccessStatusCode();
        }

        // DPAPI needs no system keychain prompt. Other platforms still exercise OAuth and Gmail parsing.
        if (OperatingSystem.IsWindows())
        {
            var account = new GoogleAccount(google);
            var email = await account.ConnectGmailAsync(GoogleOAuthClient.HasBundledClient ? null : client, OpenBrowser, ct);
            await callback!;
            var settings = ModelSettings.Empty;
            check(email == "reader@example.test" && GoogleAccount.IsConnected &&
                settings.CreateEnabledTools().Any(tool => tool.Name == "gmail") &&
                !(settings with { DisabledTools = ["gmail"] }).CreateEnabledTools().Any(tool => tool.Name == "gmail") &&
                !File.ReadAllText(Path.Combine(BuiltinTools.DataDirectory, "google-account.key")).Contains("test-refresh"),
                "Connected Gmail credentials are protected and the tool respects Settings");

            var nextProcess = new GoogleAccount(google);
            string matches = await nextProcess.SearchAsync("from:test+alias@example.test", 2, "page+2", ct);
            string thread = await nextProcess.ReadThreadAsync("abc123", 1, 1, ct);
            check(matches.Contains("abc123") && matches.Contains("Next page_token: more") && handler.Refreshes == 1 &&
                thread.Contains("messages 2–2 of 3") && thread.Contains("Next offset: 2") &&
                thread.Contains("Subject: HTML-only mail") && thread.Contains("Invoice & receipt") && !thread.Contains("hidden script"),
                "Gmail refreshes once and returns paginated search and decoded thread results");
            await account.DisconnectAsync(ct);
            check(!GoogleAccount.IsConnected && handler.Revoked, "Disconnect revokes and removes the Gmail grant");
        }
        else
        {
            var token = await new GoogleOAuth(google).AuthorizeAsync(client, null, OpenBrowser, ct);
            await callback!;
            var gmail = new GmailClient(google);
            var result = await gmail.ReadThreadAsync(token.Value, "abc123", 1, 1, ct);
            check(result.Contains("Invoice & receipt") && !result.Contains("hidden script"), "OAuth exchange and Gmail HTML body decoding");
        }
    }

    private sealed class GoogleStub : HttpMessageHandler
    {
        public string? Challenge { get; set; }
        public int Refreshes { get; private set; }
        public bool Revoked { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "oauth2.googleapis.com" && request.Method == HttpMethod.Post)
            {
                var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                if (uri.AbsolutePath == "/revoke" && form["token"] == "test-refresh")
                {
                    Revoked = true;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                if (form["grant_type"] == "refresh_token" && form["refresh_token"] == "test-refresh")
                {
                    Refreshes++;
                    return Json(new { access_token = "test-access", expires_in = 3600 });
                }
                var computed = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"] ?? "")));
                if (form["code"] == "test-code" && computed == Challenge)
                    return Json(new { access_token = "test-access", refresh_token = "test-refresh", expires_in = 3600, scope = GoogleOAuth.GmailScope });
                throw new Exception("Unexpected OAuth exchange.");
            }

            if (uri.Host != "gmail.googleapis.com" || request.Method != HttpMethod.Get ||
                request.Headers.Authorization?.ToString() != "Bearer test-access") throw new Exception("Unexpected Gmail request.");
            var query = HttpUtility.ParseQueryString(uri.Query);
            return uri.AbsolutePath switch
            {
                "/gmail/v1/users/me/profile" => Json(new { emailAddress = "reader@example.test" }),
                "/gmail/v1/users/me/threads" when query["q"] == "from:test+alias@example.test" && query["pageToken"] == "page+2" =>
                    Json(new { threads = new[] { new { id = "abc123", snippet = "Gmail snippet" } }, nextPageToken = "more" }),
                "/gmail/v1/users/me/threads/abc123" when query["format"] == "minimal" =>
                    Json(new { messages = new[] { new { id = "a" }, new { id = "b" }, new { id = "c" } } }),
                "/gmail/v1/users/me/messages/b" when query["format"] == "full" => Json(new
                {
                    payload = new
                    {
                        mimeType = "text/html",
                        headers = new[] { new { name = "Subject", value = "HTML-only mail" } },
                        body = new { data = Base64Url.EncodeToString("<p>Invoice &amp; receipt</p><script>hidden script</script>"u8) },
                    },
                }),
                _ => throw new Exception("Unexpected Gmail route."),
            };
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}

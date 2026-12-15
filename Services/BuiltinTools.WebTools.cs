using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Glint.Services;

public static partial class BuiltinTools
{
    // ---- shared HTTP plumbing ----

    private const string BrowserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DdgTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SearXngTimeout = TimeSpan.FromSeconds(10);
    private const int MaxSearXngResults = 5;
    private const string DefaultSearXngUrl = "http://127.0.0.1:8888";

    // One pooled client for all web tools: a per-call HttpClient churns sockets
    // (TIME_WAIT buildup) and makes timeouts inconsistent. Per-call timeouts
    // come from linked token sources instead, so a slow host ends in a clear
    // tool error — never in a cancelled run.
    private static readonly HttpClient WebHttp = CreateWebHttp();

    private static HttpClient CreateWebHttp()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseCookies = false,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 4 * 1024 * 1024,
        };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserAgent);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        return http;
    }

    // ---- fetch_url ----

    private const int MaxFetchBytes = 128 * 1024;
    private const int MaxFetchChars = 32_000;

    private static ToolSpec FetchUrl() => new()
    {
        Name = "fetch_url",
        Description = "Fetch a URL (HTTP GET/POST/…) and return status, headers and body.",
        Parameters = JsonNode.Parse("""
            {"type":"object","required":["url"],"properties":{
              "url":{"type":"string","description":"http(s) URL"},
              "method":{"type":"string","description":"HTTP method (default GET)"},
              "body":{"type":"string","description":"Request body for non-GET methods"}
            }}
            """)!,
        Describe = a => $"Fetching {Arg(a, "url", "url")}",
        Run = async (a, ct) =>
        {
            var url = StrArg(a, "url");
            if (string.IsNullOrEmpty(url) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return new ToolResult("Error: 'url' must be an absolute http(s) URL.", true);

            var method = (StrArg(a, "method") ?? "GET").ToUpperInvariant();
            var body = StrArg(a, "body");

            using var request = new HttpRequestMessage(new HttpMethod(method), uri);
            if (method != "GET" && method != "HEAD" && body != null)
                request.Content = new StringContent(body, Encoding.UTF8, "text/plain");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(FetchTimeout);

            HttpResponseMessage response;
            try
            {
                response = await WebHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // run cancelled — the runner owns it
            }
            catch (OperationCanceledException)
            {
                return new ToolResult(
                    $"Error: {url} did not answer within {FetchTimeout.TotalSeconds:0} s.", true);
            }
            catch (Exception ex)
            {
                return new ToolResult($"Error fetching {url}: {ex.Message}", true);
            }

            using (response)
            {
                var contentType = response.Content.Headers.ContentType?.ToString() ?? "(none)";
                bool textish = response.Content.Headers.ContentType is null ||
                    contentType.Contains("text/", StringComparison.OrdinalIgnoreCase) ||
                    contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                    contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
                    contentType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
                    contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase) ||
                    contentType.Contains("csv", StringComparison.OrdinalIgnoreCase) ||
                    contentType.Contains("yaml", StringComparison.OrdinalIgnoreCase);

                string bodyText;
                if (textish)
                {
                    var buf = new byte[MaxFetchBytes];
                    int total = 0;
                    try
                    {
                        await using var s = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
                        while (total < buf.Length)
                        {
                            int n = await s.ReadAsync(buf.AsMemory(total, buf.Length - total), timeoutCts.Token);
                            if (n == 0) break;
                            total += n;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw; // run cancelled — the runner owns it
                    }
                    catch (OperationCanceledException)
                    {
                        return new ToolResult(
                            $"Error: {url} stopped answering within {FetchTimeout.TotalSeconds:0} s while reading the body.", true);
                    }
                    catch (Exception ex)
                    {
                        return new ToolResult($"Error reading response body: {ex.Message}", true);
                    }

                    bodyText = Encoding.UTF8.GetString(buf, 0, total);
                    if (total >= buf.Length)
                        bodyText += "\n…[response body truncated at 128 KB]";
                    bodyText = Strings.Trunc(bodyText, MaxFetchChars);
                }
                else
                {
                    bodyText = $"(binary content: {contentType})";
                }

                var sb = new StringBuilder();
                sb.AppendLine($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
                sb.AppendLine($"URL: {response.RequestMessage?.RequestUri}");
                sb.AppendLine($"Content-Type: {contentType}");
                sb.AppendLine();
                sb.Append(bodyText);
                return new ToolResult(sb.ToString());
            }
        },
    };

    // ---- web_search ----

    private static ToolSpec WebSearch() => new()
    {
        Name = "web_search",
        Description = "Search the web and return titles, links and snippets. " +
            "Providers (both keyless): duckduckgo (default) or searxng (a self-hosted SearXNG instance). " +
            "Use fetch_url to read any result page.",
        Parameters = JsonNode.Parse("""
            {"type":"object","required":["query"],"properties":{
              "query":{"type":"string","description":"Search query"},
              "max_results":{"type":"integer","description":"Maximum results to return (default 8, max 15; searxng returns at most 5)"},
              "provider":{"type":"string","enum":["duckduckgo","searxng"],"description":"Search provider (default: duckduckgo)"}
            }}
            """)!,
        Describe = a =>
        {
            var provider = Arg(a, "provider", "");
            var q = Strings.Trunc(Arg(a, "query", "…"), 50);
            return provider.Length == 0
                ? $"Web search: “{q}”"
                : $"Web search ({provider.ToLowerInvariant()}): “{q}”";
        },
        Run = async (a, ct) =>
        {
            var query = StrArg(a, "query")?.Trim();
            if (string.IsNullOrEmpty(query))
                return new ToolResult("Error: missing 'query'.", true);

            SearchProvider provider;
            try
            {
                provider = ResolveSearchProvider(StrArg(a, "provider"));
            }
            catch (ArgumentException ex)
            {
                return new ToolResult($"Error: {ex.Message}", true);
            }

            int max = Math.Clamp(IntArg(a, "max_results", 8), 1, 15);

            return provider == SearchProvider.SearXNG
                ? await SearchSearXngAsync(query!, Math.Min(max, MaxSearXngResults), ct)
                : await SearchDuckDuckGoAsync(query!, max, ct);
        },
    };

    // ---- web search providers ----

    private enum SearchProvider { DuckDuckGo, SearXNG }

    /// <summary>
    /// Provider for one web_search call: the explicit argument wins, then
    /// GLINT_SEARCH_PROVIDER, then DuckDuckGo. Unknown names throw.
    /// </summary>
    private static SearchProvider ResolveSearchProvider(string? requested)
    {
        string source = "the 'provider' argument";
        var candidate = requested;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = Environment.GetEnvironmentVariable("GLINT_SEARCH_PROVIDER");
            source = "GLINT_SEARCH_PROVIDER";
        }
        if (string.IsNullOrWhiteSpace(candidate))
            return SearchProvider.DuckDuckGo;

        return candidate.Trim().ToLowerInvariant() switch
        {
            "duckduckgo" or "ddg" => SearchProvider.DuckDuckGo,
            "searxng" => SearchProvider.SearXNG,
            _ => throw new ArgumentException(
                $"unknown web search provider '{candidate.Trim()}' (from {source}); valid: duckduckgo, searxng"),
        };
    }

    /// <summary>Local SearXNG instance: GLINT_SEARXNG_URL, else http://127.0.0.1:8888.</summary>
    private static string ResolveSearXngUrl()
    {
        var env = Environment.GetEnvironmentVariable("GLINT_SEARXNG_URL");
        return string.IsNullOrWhiteSpace(env) ? DefaultSearXngUrl : env.Trim();
    }

    /// <summary>DuckDuckGo html search (retried once), Instant Answer API as last resort. Keyless.</summary>
    private static async Task<ToolResult> SearchDuckDuckGoAsync(string query, int max, CancellationToken ct)
    {
        // DDG's html endpoint, retried once: its anomaly pages are usually transient.
        var searchUrl = "https://html.duckduckgo.com/html/?q=" + Uri.EscapeDataString(query);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using (var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                attemptCts.CancelAfter(DdgTimeout);
                try
                {
                    var html = await WebHttp.GetStringAsync(searchUrl, attemptCts.Token);
                    var results = ParseDuckDuckGo(html);
                    if (results.Count > 0)
                        return FormatSearchResults(query, "duckduckgo", results, max);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw; // run cancelled — the runner owns it
                }
                catch
                {
                    // network hiccup or timeout — fall through to the retry / next strategy
                }
            }
            if (attempt == 1)
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        // Last resort: DuckDuckGo's Instant Answer API (different product, still keyless).
        try
        {
            using var instantCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            instantCts.CancelAfter(DdgTimeout);
            var instant = await SearchDuckDuckGoInstantAsync(query, instantCts.Token);
            if (instant.Count > 0)
                return FormatSearchResults(query, "duckduckgo instant answers", instant, max);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // best effort
        }

        return new ToolResult(
            $"Error: web search for “{query}” found nothing — DuckDuckGo is rate-limiting this machine or blocked the request. " +
            "Try again shortly, or use fetch_url on specific sites directly.",
            true);
    }

    /// <summary>
    /// SearXNG — a self-hosted metasearch engine (free, no API key). Queries the
    /// local instance's JSON endpoint: GET {base}/search?q=…&amp;format=json.
    /// Fails with a clear error when the instance is down, slow, or missing the
    /// json output format — it never silently switches providers.
    /// </summary>
    private static async Task<ToolResult> SearchSearXngAsync(string query, int max, CancellationToken ct)
    {
        var baseUrl = ResolveSearXngUrl();
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
            return new ToolResult($"Error: GLINT_SEARXNG_URL is not a valid http(s) URL: “{baseUrl}”.", true);

        var requestUrl = baseUri.AbsoluteUri.TrimEnd('/') +
            "/search?q=" + Uri.EscapeDataString(query) + "&format=json";

        ct.ThrowIfCancellationRequested();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SearXngTimeout);

        string json;
        try
        {
            using var response = await WebHttp.GetAsync(requestUrl, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
                return new ToolResult(DescribeSearXngStatus(baseUrl, (int)response.StatusCode), true);
            json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // genuine cancellation — the runner owns it
        }
        catch (OperationCanceledException)
        {
            // The per-call timeout fired (the caller's token is untouched).
            return new ToolResult(
                $"Error: SearXNG at {baseUrl} did not answer within {SearXngTimeout.TotalSeconds:0} s — " +
                "is the instance running and reachable?", true);
        }
        catch (HttpRequestException ex)
        {
            return new ToolResult(
                $"Error: SearXNG at {baseUrl} is unavailable ({ex.Message}). " +
                "Check that the instance is running and reachable from this machine.", true);
        }

        List<(string Title, string Url, string Snippet)> results;
        try
        {
            results = ParseSearXng(json);
        }
        catch (JsonException)
        {
            return new ToolResult(
                $"Error: SearXNG at {baseUrl} did not return JSON — enable the json format in its " +
                "settings.yml (search: formats: [html, json]) and restart it.", true);
        }

        return results.Count == 0
            ? new ToolResult(
                $"Error: SearXNG at {baseUrl} returned no results for “{query}” — the query may simply " +
                "not match, or SearXNG's engines are unreachable (test the instance with your VPN on).", true)
            : FormatSearchResults(query, "searxng", results.Take(max).ToList(), max);
    }

    private static string DescribeSearXngStatus(string baseUrl, int status) => status switch
    {
        403 => $"Error: SearXNG at {baseUrl} rejected the JSON search (HTTP 403). Enable the json " +
               "output format in its settings.yml: search → formats: [html, json], then restart it.",
        _ => $"Error: SearXNG at {baseUrl} returned HTTP {status} for this search.",
    };

    /// <summary>Parses SearXNG's /search?format=json payload: results[].title / .url / .content.</summary>
    private static List<(string Title, string Url, string Snippet)> ParseSearXng(string json)
    {
        var results = new List<(string, string, string)>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("results", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            static string Field(JsonElement o, string name) =>
                o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString() ?? ""
                    : "";

            var url = Field(item, "url").Trim();
            if (url.Length == 0) continue;

            var title = StripTags(Field(item, "title"));
            if (title.Length == 0) title = url;

            var snippet = StripTags(Field(item, "content"));
            if (snippet.Length == 0) snippet = StripTags(Field(item, "snippet"));

            results.Add((title, url, snippet));
        }
        return results;
    }

    // ---- web search parsing ----

    /// <summary>Strip tags, decode entities, collapse whitespace.</summary>
    private static string StripTags(string html)
    {
        var text = Regex.Replace(html, "<[^>]+>", " ");
        text = System.Net.WebUtility.HtmlDecode(text);
        return Regex.Replace(text, "\\s+", " ").Trim();
    }

    /// <summary>DDG result links are redirects like //duckduckgo.com/l/?uddg=&lt;encoded&gt;&amp;rut=…; unwrap them.</summary>
    private static string DecodeDdgRedirect(string href)
    {
        if (href.StartsWith("//", StringComparison.Ordinal))
            href = "https:" + href;

        var m = Regex.Match(href, "[?&]uddg=([^&]+)", RegexOptions.IgnoreCase);
        if (m.Success)
            return Uri.UnescapeDataString(m.Groups[1].Value);

        return href.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? href : "";
    }

    private static List<(string Title, string Url, string Snippet)> ParseDuckDuckGo(string html)
    {
        var results = new List<(string, string, string)>();
        var anchorRx = new Regex("<a\\b[^>]*>.*?</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var openTagRx = new Regex("<a\\b[^>]*>", RegexOptions.IgnoreCase);
        var hrefRx = new Regex("\\bhref=\"([^\"]*)\"", RegexOptions.IgnoreCase);
        var snippetRx = new Regex("<a\\b[^>]*class=\"result__snippet\"[^>]*>.*?</a>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

        foreach (Match m in anchorRx.Matches(html))
        {
            var openTag = openTagRx.Match(m.Value);
            if (!openTag.Success ||
                !openTag.Value.Contains("result__a", StringComparison.OrdinalIgnoreCase))
                continue;

            var hm = hrefRx.Match(openTag.Value);
            if (!hm.Success) continue;
            var url = DecodeDdgRedirect(System.Net.WebUtility.HtmlDecode(hm.Groups[1].Value));
            if (string.IsNullOrEmpty(url)) continue;

            var title = StripTags(m.Value);
            if (string.IsNullOrEmpty(title)) continue;

            string snippet = "";
            var sm = snippetRx.Match(html, m.Index + m.Length);
            if (sm.Success && sm.Index - (m.Index + m.Length) < 4000)
                snippet = StripTags(sm.Value);

            results.Add((title, url, snippet));
        }
        return results;
    }

    /// <summary>DuckDuckGo's Instant Answer API — keyless JSON, used when html search is rate-limited.</summary>
    private static async Task<List<(string Title, string Url, string Snippet)>> SearchDuckDuckGoInstantAsync(
        string query, CancellationToken ct)
    {
        var results = new List<(string Title, string Url, string Snippet)>();
        var json = await WebHttp.GetStringAsync(
            "https://api.duckduckgo.com/?q=" + Uri.EscapeDataString(query) + "&format=json&no_html=1", ct);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string Str(string name) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? ""
                : "";

        var body = Str("AbstractText");
        if (string.IsNullOrWhiteSpace(body)) body = Str("Definition");
        if (string.IsNullOrWhiteSpace(body)) body = Str("Answer");

        if (!string.IsNullOrWhiteSpace(body))
        {
            var title = Str("Heading");
            if (string.IsNullOrWhiteSpace(title)) title = query;
            results.Add((title, Str("AbstractURL"), body));
        }

        if (root.TryGetProperty("RelatedTopics", out var rel) && rel.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in rel.EnumerateArray())
            {
                if (results.Count >= 6) break;
                if (t.TryGetProperty("Topics", out var nested) && nested.ValueKind == JsonValueKind.Array)
                {
                    foreach (var n in nested.EnumerateArray())
                    {
                        if (results.Count >= 6) break;
                        AddInstantTopic(results, n);
                    }
                }
                else
                {
                    AddInstantTopic(results, t);
                }
            }
        }

        return results;
    }

    private static void AddInstantTopic(List<(string Title, string Url, string Snippet)> results, JsonElement t)
    {
        if (!t.TryGetProperty("Text", out var txt) || txt.ValueKind != JsonValueKind.String) return;
        if (!t.TryGetProperty("FirstURL", out var fu) || fu.ValueKind != JsonValueKind.String) return;
        var url = fu.GetString();
        if (string.IsNullOrWhiteSpace(url)) return;
        results.Add((Strings.Trunc(txt.GetString() ?? "", 90), url!, ""));
    }

    private static ToolResult FormatSearchResults(string query, string provider,
        List<(string Title, string Url, string Snippet)> results, int max)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Web search “{query}” via {provider} — {results.Count} result(s):");
        sb.AppendLine();
        int i = 1;
        foreach (var r in results.Take(max))
        {
            sb.AppendLine($"{i}. {r.Title}");
            sb.AppendLine($"   {r.Url}");
            if (!string.IsNullOrWhiteSpace(r.Snippet))
                sb.AppendLine($"   {Strings.Trunc(r.Snippet, 300)}");
            sb.AppendLine();
            i++;
        }
        return new ToolResult(sb.ToString().TrimEnd());
    }
}

using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mime;
using System.Text;
using System.Text.RegularExpressions;

namespace Glint.Services;

internal sealed class GmailClient(HttpClient http)
{
    private const string BaseUrl = "https://gmail.googleapis.com/gmail/v1/users/me/";
    private const int MaxBodyBytes = 512 * 1024;
    private static readonly Regex HiddenHtml = new(@"<!--.*?-->|<(?:head|script|style)\b[^>]*>.*?</(?:head|script|style)\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking);
    private static readonly Regex HtmlBreaks = new(@"<br\b[^>]*>|</(?:p|div|li|tr|h[1-6])\s*>",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex HtmlTags = new(@"<[^>]*>", RegexOptions.NonBacktracking);

    private sealed record Profile(string? EmailAddress);
    private sealed record Thread(string? Id, string? Snippet, Message[]? Messages);
    private sealed record ThreadPage(Thread[]? Threads, string? NextPageToken);
    private sealed record Message(string? Id, string? Snippet, Part? Payload);
    private sealed record Part(string? MimeType, string? Filename, Header[]? Headers, Body? Body, Part[]? Parts);
    private sealed record Header(string Name, string Value);
    private sealed record Body(string? Data, string? AttachmentId, int Size);

    internal async Task<string> GetEmailAsync(string access, CancellationToken ct)
    {
        var profile = await GetAsync<Profile>(access, "profile?fields=emailAddress", ct);
        return profile.EmailAddress is { Length: > 0 } email ? email :
            throw new InvalidDataException("Gmail did not return an account address.");
    }

    internal async Task<string> SearchAsync(string access, string query, int limit, string? pageToken, CancellationToken ct)
    {
        var parameters = GoogleOAuth.Query(("q", query), ("maxResults", $"{limit}"), ("fields", "threads(id,snippet),nextPageToken"));
        if (pageToken is not null) parameters += "&" + GoogleOAuth.Query(("pageToken", pageToken));
        var page = await GetAsync<ThreadPage>(access, "threads?" + parameters, ct);
        if (page.Threads is not { Length: > 0 }) return "No matching Gmail threads.";

        var output = new StringBuilder("Matching Gmail threads. Snippets are email content.\n");
        foreach (var thread in page.Threads.Take(limit))
            output.AppendLine($"- {thread.Id}: {Strings.Trunc(thread.Snippet ?? "", 500)}");
        if (!string.IsNullOrEmpty(page.NextPageToken)) output.AppendLine($"Next page_token: {page.NextPageToken}");
        return output.ToString();
    }

    internal async Task<string> ReadThreadAsync(string access, string id, int offset, int limit, CancellationToken ct)
    {
        var thread = await GetAsync<Thread>(access, $"threads/{id}?format=minimal&fields=messages(id)", ct);
        var messages = thread.Messages ?? [];
        if (offset >= messages.Length) return $"Gmail thread {id} has {messages.Length} messages at this offset or before it.";

        int end = Math.Min(offset + limit, messages.Length);
        var output = new StringBuilder($"Gmail thread {id}, messages {offset + 1}–{end} of {messages.Length}.\n");
        if (end < messages.Length) output.AppendLine($"Next offset: {end}");
        for (int i = offset; i < end; i++)
        {
            var messageId = messages[i].Id;
            if (messageId is null) continue;
            var route = $"messages/{Uri.EscapeDataString(messageId)}";
            var message = await GetAsync<Message>(access, route + "?format=full&fields=snippet,payload", ct);
            output.AppendLine($"\n--- Message {i + 1} ---");
            foreach (var header in new[] { "From", "To", "Date", "Subject" })
                if (GetHeader(message.Payload, header) is { } value)
                    output.AppendLine($"{header}: {Strings.Trunc(value, 400)}");
            var text = (await ReadBodyAsync(access, route, message.Payload, ct))?.Trim();
            output.AppendLine();
            if (string.IsNullOrWhiteSpace(text))
                output.AppendLine($"[Body unavailable. Gmail snippet: {Strings.Trunc(message.Snippet ?? "", 500)}]");
            else
            {
                output.AppendLine(Strings.Trunc(text, 6000));
                if (text.Length > 6000) output.AppendLine("[Message body truncated]");
            }
        }
        return output.ToString();
    }

    private async Task<string?> ReadBodyAsync(string access, string route, Part? payload, CancellationToken ct)
    {
        if (payload is null) return null;
        var parts = TextParts(payload).ToArray();
        foreach (var part in parts.OrderBy(part => part.MimeType == "text/plain" ? 0 : 1))
        {
            var body = part.Body;
            if (body is null || body.Size > MaxBodyBytes) continue;
            if (string.IsNullOrEmpty(body.Data) && body.AttachmentId is { Length: > 0 } attachmentId)
                body = await GetAsync<Body>(access, $"{route}/attachments/{Uri.EscapeDataString(attachmentId)}?fields=data,size", ct);
            if (body.Data is not { Length: > 0 } data || data.Length > (MaxBodyBytes + 2) / 3 * 4) continue;
            string text;
            try { text = Decode(part, Base64Url.DecodeFromChars(data)); }
            catch (FormatException) { continue; }
            if (part.MimeType == "text/html")
                text = WebUtility.HtmlDecode(HtmlTags.Replace(HtmlBreaks.Replace(HiddenHtml.Replace(text, ""), "\n"), ""));
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return null;
    }

    private static IEnumerable<Part> TextParts(Part part)
    {
        if (!string.IsNullOrEmpty(part.Filename) ||
            GetHeader(part, "Content-Disposition")?.TrimStart().StartsWith("attachment", StringComparison.OrdinalIgnoreCase) == true)
            yield break;
        if (part.MimeType is "text/plain" or "text/html") yield return part;
        if (part.MimeType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true && part.Parts is { } children)
            foreach (var child in children)
                foreach (var text in TextParts(child)) yield return text;
    }

    private static string? GetHeader(Part? part, string name) =>
        part?.Headers?.FirstOrDefault(header => string.Equals(header.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static string Decode(Part part, byte[] bytes)
    {
        var encoding = Encoding.UTF8;
        if (GetHeader(part, "Content-Type") is { } contentType)
        {
            try
            {
                if (new ContentType(contentType).CharSet is { Length: > 0 } charset)
                    encoding = CodePagesEncodingProvider.Instance.GetEncoding(charset) ?? Encoding.GetEncoding(charset);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException) { }
        }
        return encoding.GetString(bytes);
    }

    private async Task<T> GetAsync<T>(string access, string route, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var message = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Gmail rejected authorization. Reconnect Gmail in Settings.",
                HttpStatusCode.Forbidden => "Gmail denied access. Check that the Gmail API is enabled and read-only access was granted.",
                HttpStatusCode.NotFound => "The Gmail resource could not be found in the connected account.",
                HttpStatusCode.TooManyRequests => "Gmail rate-limited the request. Try again shortly.",
                _ => $"Gmail request failed (HTTP {(int)response.StatusCode}).",
            };
            throw new HttpRequestException(message, null, response.StatusCode);
        }
        return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new InvalidDataException("Gmail returned an empty response.");
    }
}

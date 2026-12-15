using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Glint.Services;

public sealed class AgentException : Exception
{
    public AgentException(string message) : base(message) { }
}

public sealed record ToolCall(string Id, string Name, string Arguments);

/// <summary>
/// Real generation stats of one model turn: the server-reported completion
/// token count (usage chunk of the stream) and the measured wall time of the
/// request. Null when the endpoint doesn't report usage.
/// </summary>
public sealed record TurnStats(int CompletionTokens, TimeSpan Elapsed)
{
    /// <summary>Server-reported input tokens of the request, when reported.</summary>
    public int? PromptTokens { get; init; }

    /// <summary>Server-reported total tokens of the request, when reported.</summary>
    public int? TotalTokens { get; init; }

    /// <summary>
    /// Tokens the request occupied in the model's context window (input +
    /// output), as last reported by the server — the anchor context
    /// compaction measures against between rounds.
    /// </summary>
    public int? ActiveTokens =>
        TotalTokens is > 0 ? TotalTokens
        : PromptTokens is > 0 ? PromptTokens.Value + CompletionTokens
        : null;

    /// <summary>Generated tokens per second of wall time.</summary>
    public double TokensPerSecond =>
        Elapsed.TotalSeconds > 0 ? CompletionTokens / Elapsed.TotalSeconds : 0;
}

/// <summary>
/// One model turn. <see cref="Reasoning"/> carries the full thinking-block
/// text of the turn (empty when the endpoint sends none) — the GUI drops it,
/// debug mode logs it. <see cref="Stats"/> carries the turn's real generation
/// measurement (null when the endpoint doesn't report usage).
/// </summary>
public sealed record AssistantTurn(string Content, IReadOnlyList<ToolCall> ToolCalls,
    string Reasoning = "", TurnStats? Stats = null);

/// <summary>An image sent to the model as a multimodal content part.</summary>
public sealed record ImageAttachment(byte[] Data, string MimeType)
{
    // The session history is re-serialized on every request round, and every
    // screenshot rides in all later rounds — encode the data URL once.
    private string? _dataUrl;

    public string DataUrl =>
        _dataUrl ??= $"data:{MimeType};base64,{Convert.ToBase64String(Data)}";
}

/// <summary>A chat message in the agent's conversation.</summary>
public sealed class ChatMessage
{
    public string Role { get; }
    public string? Content { get; }
    public string? ToolCallId { get; }
    public IReadOnlyList<ToolCall>? ToolCalls { get; }

    /// <summary>Images carried as extra content parts (user messages only).</summary>
    public IReadOnlyList<ImageAttachment>? Images { get; }

    private ChatMessage(string role, string? content, string? toolCallId,
        IReadOnlyList<ToolCall>? toolCalls, IReadOnlyList<ImageAttachment>? images = null)
    {
        Role = role;
        Content = content;
        ToolCallId = toolCallId;
        ToolCalls = toolCalls;
        Images = images;
    }

    public static ChatMessage Of(string role, string content) => new(role, content, null, null);

    public static ChatMessage Assistant(string? content, IReadOnlyList<ToolCall> toolCalls) =>
        new("assistant", string.IsNullOrWhiteSpace(content) ? null : content, null,
            toolCalls.Count > 0 ? toolCalls : null);

    public static ChatMessage ToolResult(string toolCallId, string content) =>
        new("tool", content, toolCallId, null);

    /// <summary>
    /// A user message with text plus images (OpenAI-style multipart content).
    /// Tool results are text-only on the wire, so screenshots produced by a
    /// tool ride in a user message right after it.
    /// </summary>
    public static ChatMessage UserContent(string text, ImageAttachment image) =>
        UserContent(text, [image]);

    internal static ChatMessage UserContent(string text, IReadOnlyList<ImageAttachment> images) =>
        new("user", text, null, null, images);

    internal ChatMessageDto ToDto(bool acceptsImages) => new()
    {
        Role = Role,
        Content = acceptsImages && Images is { Count: > 0 } ? BuildContentParts(Content, Images) : Content,
        ToolCallId = ToolCallId,
        ToolCalls = ToolCalls?.Select(c => new ToolCallDto
        {
            Id = c.Id,
            Function = new FunctionCallDto { Name = c.Name, Arguments = c.Arguments },
        }).ToList(),
    };

    private static object BuildContentParts(string? text, IReadOnlyList<ImageAttachment> images)
    {
        var parts = new List<object>();
        if (!string.IsNullOrEmpty(text))
            parts.Add(new { type = "text", text });
        foreach (var img in images)
            parts.Add(new { type = "image_url", image_url = new { url = img.DataUrl } });
        return parts;
    }
}

/// <summary>
/// OpenAI-compatible chat completions client with SSE streaming and
/// incremental tool-call assembly. Works with llama.cpp server, LM Studio,
/// Ollama's OpenAI endpoint, etc.
/// </summary>
public sealed class LlmClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly EndpointInfo _ep;
    internal EndpointInfo Endpoint => _ep;

    public LlmClient(EndpointInfo ep)
    {
        _ep = ep;
        _http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        if (!string.IsNullOrEmpty(ep.ApiKey))
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Bearer {ep.ApiKey}");
    }

    private readonly object _contextGate = new();
    private int? _contextWindow;
    private bool _contextWindowTried;

    /// <summary>
    /// The model's declared context window, read from the endpoint's model
    /// metadata when it exposes one (llama.cpp's <c>meta.n_ctx</c>, vLLM's
    /// <c>max_model_len</c>, the <c>context_length</c> / <c>context_window</c>
    /// fields hosted OpenAI-compatible APIs return, …). Queried once per
    /// client and cached; null when the endpoint declares nothing. This is
    /// the only context size compaction trusts — Glint never guesses one.
    /// </summary>
    public async Task<int?> GetContextWindowAsync(CancellationToken ct)
    {
        lock (_contextGate)
        {
            if (_contextWindowTried) return _contextWindow;
        }

        var window = await FetchContextWindowAsync(ct);
        lock (_contextGate)
        {
            _contextWindow = window;
            _contextWindowTried = true;
        }
        return window;
    }

    private async Task<int?> FetchContextWindowAsync(CancellationToken ct)
    {
        // Single-model route first (llama.cpp answers here), then the list.
        if (await FetchModelJsonAsync($"{_ep.BaseUrl}/models/{Uri.EscapeDataString(_ep.Model)}", ct)
            is { } single && ReadContextTokens(UnwrapModel(single)) is { } declared)
            return declared;

        if (await FetchModelJsonAsync($"{_ep.BaseUrl}/models", ct) is { } list)
        {
            foreach (var entry in UnwrapModels(list))
            {
                if (entry.ValueKind == JsonValueKind.Object &&
                    entry.TryGetProperty("id", out var id) &&
                    id.ValueKind == JsonValueKind.String &&
                    string.Equals(id.GetString(), _ep.Model, StringComparison.Ordinal) &&
                    ReadContextTokens(entry) is { } listed)
                    return listed;
            }
        }
        return null;
    }

    private async Task<JsonElement?> FetchModelJsonAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            // Clone so the element stays valid after the response/document is disposed.
            return (await response.Content.ReadFromJsonAsync<JsonElement>(timeout.Token)).Clone();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
    }

    private static JsonElement UnwrapModel(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("data", out var data) &&
        data.ValueKind == JsonValueKind.Object
            ? data : root;

    private static IEnumerable<JsonElement> UnwrapModels(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root.EnumerateArray();
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Array)
            return data.EnumerateArray();
        return [];
    }

    /// <summary>
    /// Reads a declared context size from one model-metadata object, in
    /// precedence order: the window fields hosted APIs advertise, then
    /// llama.cpp's <c>meta.n_ctx</c>, then an OpenCode-style
    /// <c>limit.context</c> / <c>limit.input</c> (input capped by context).
    /// </summary>
    private static int? ReadContextTokens(JsonElement model)
    {
        if (model.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in new[]
                 {
                     "context_length", "context_window", "max_context_length",
                     "max_context_window", "max_model_len", "n_ctx",
                     "context_tokens", "max_context_tokens",
                 })
            if (ReadTokenField(model, name) is { } tokens) return tokens;

        if (model.TryGetProperty("meta", out var meta) &&
            meta.ValueKind == JsonValueKind.Object)
            foreach (var name in new[] { "n_ctx", "context_length", "context_window" })
                if (ReadTokenField(meta, name) is { } tokens) return tokens;

        if (model.TryGetProperty("limit", out var limit) &&
            limit.ValueKind == JsonValueKind.Object)
        {
            var context = ReadTokenField(limit, "context");
            var input = ReadTokenField(limit, "input");
            return context is not null && input is not null ? Math.Min(context.Value, input.Value)
                : context ?? input;
        }
        return null;
    }

    private static int? ReadTokenField(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var tokens) && tokens > 0
            ? tokens : null;

    public async Task<AssistantTurn> ChatAsync(
        List<ChatMessage> messages,
        IReadOnlyList<ToolSpec> tools,
        Action<string>? onDelta,
        Action<string>? onReasoning,
        CancellationToken ct,
        string? reasoningEffort = "low")
    {
        var sw = Stopwatch.StartNew(); // real wall time of the whole request

        var payload = new ChatRequest
        {
            Model = _ep.Model,
            ReasoningEffort = reasoningEffort,
            Stream = true,
            StreamOptions = new StreamOptionsDto(), // final usage chunk: real token counts
            ToolChoice = tools.Count > 0 ? "auto" : null,
            Tools = tools.Count > 0 ? tools.Select(t => t.ToDto()).ToList() : null,
            Messages = messages.Select(m => m.ToDto(_ep.AcceptsImages)).ToList(),
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, _ep.BaseUrl + "/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, Json), Encoding.UTF8, "application/json"),
        };

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            string body;
            try { body = await response.Content.ReadAsStringAsync(ct); }
            catch { body = ""; }
            throw new AgentException(
                $"LLM endpoint ({_ep.BaseUrl}) returned HTTP {(int)response.StatusCode} — {Strings.Trunc(body, 300)}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new SortedDictionary<int, ToolCallBuilder>();
        int? completionTokens = null, promptTokens = null, totalTokens = null;

        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") break;

            JsonDocument doc;
            try { doc = JsonDocument.Parse(data); }
            catch { continue; }

            using (doc)
            {
                // The usage chunk (stream_options.include_usage) arrives at the
                // end with empty choices — read it before the choices guard.
                if (completionTokens is null && promptTokens is null &&
                    doc.RootElement.TryGetProperty("usage", out var usage) &&
                    usage.ValueKind == JsonValueKind.Object)
                {
                    // prompt_tokens anchors compaction's context accounting;
                    // completion_tokens drives the tok/s footer.
                    if (usage.TryGetProperty("completion_tokens", out var ctok) &&
                        ctok.ValueKind == JsonValueKind.Number && ctok.TryGetInt32(out var c))
                        completionTokens = c;
                    if (usage.TryGetProperty("prompt_tokens", out var ptok) &&
                        ptok.ValueKind == JsonValueKind.Number && ptok.TryGetInt32(out var p))
                        promptTokens = p;
                    if (usage.TryGetProperty("total_tokens", out var ttok) &&
                        ttok.ValueKind == JsonValueKind.Number && ttok.TryGetInt32(out var t))
                        totalTokens = t;
                }

                if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                    choices.ValueKind != JsonValueKind.Array ||
                    choices.GetArrayLength() == 0)
                    continue;

                var choice = choices[0];
                if (!choice.TryGetProperty("delta", out var delta)) continue;

                if (TryString(delta, "content", out var text) && !string.IsNullOrEmpty(text))
                {
                    content.Append(text);
                    onDelta?.Invoke(text);
                }

                if (TryString(delta, "reasoning_content", out var rd) ||
                    TryString(delta, "reasoning", out rd))
                {
                    if (!string.IsNullOrEmpty(rd))
                    {
                        reasoning.Append(rd);
                        onReasoning?.Invoke(rd);
                    }
                }

                if (delta.TryGetProperty("tool_calls", out var toolCalls) &&
                    toolCalls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in toolCalls.EnumerateArray())
                    {
                        int index = tc.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number
                            ? ix.GetInt32()
                            : calls.Count;

                        if (!calls.TryGetValue(index, out var builder))
                            calls[index] = builder = new ToolCallBuilder();

                        if (tc.TryGetProperty("id", out var id) &&
                            id.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrEmpty(id.GetString()))
                            builder.Id = id.GetString()!;

                        if (tc.TryGetProperty("function", out var fn))
                        {
                            if (fn.TryGetProperty("name", out var nm) &&
                                nm.ValueKind == JsonValueKind.String &&
                                !string.IsNullOrEmpty(nm.GetString()))
                                builder.Name = nm.GetString()!;

                            if (fn.TryGetProperty("arguments", out var ar) &&
                                ar.ValueKind == JsonValueKind.String)
                                builder.Arguments.Append(ar.GetString());
                        }
                    }
                }
            }
        }

        var result = calls.Values
            .Where(b => !string.IsNullOrEmpty(b.Name))
            .Select(b => new ToolCall(b.Id, b.Name, b.Arguments.ToString()))
            .ToList();

        sw.Stop();
        TurnStats? stats = completionTokens is > 0 || promptTokens is > 0 || totalTokens is > 0
            ? new TurnStats(completionTokens ?? 0, sw.Elapsed)
            {
                PromptTokens = promptTokens is > 0 ? promptTokens : null,
                TotalTokens = totalTokens is > 0 ? totalTokens : null,
            }
            : null;

        return new AssistantTurn(content.ToString(), result, reasoning.ToString(), stats);
    }

    public void Dispose() => _http.Dispose();

    private static bool TryString(JsonElement obj, string property, out string? value)
    {
        value = null;
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(property, out var v) &&
            v.ValueKind == JsonValueKind.String)
        {
            value = v.GetString();
            return true;
        }
        return false;
    }

    private sealed class ToolCallBuilder
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public StringBuilder Arguments { get; } = new();
    }
}

// ---- Wire DTOs ----

sealed class ChatRequest
{
    [JsonPropertyName("model")] public string Model { get; init; } = "";
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; init; } // set per-request
    [JsonPropertyName("messages")] public List<ChatMessageDto> Messages { get; init; } = new();
    [JsonPropertyName("tools")] public List<ToolSpecDto>? Tools { get; init; }
    [JsonPropertyName("tool_choice")] public string? ToolChoice { get; init; }
    [JsonPropertyName("stream")] public bool Stream { get; init; } = true;

    /// <summary>Asks the endpoint for the final usage chunk (real token counts).</summary>
    [JsonPropertyName("stream_options")] public StreamOptionsDto? StreamOptions { get; init; }
}

sealed class StreamOptionsDto
{
    [JsonPropertyName("include_usage")] public bool IncludeUsage { get; init; } = true;
}

sealed class ChatMessageDto
{
    [JsonPropertyName("role")] public string Role { get; init; } = "";

    /// <summary>String content, or a list of multipart content parts (text + image_url).</summary>
    [JsonPropertyName("content")] public object? Content { get; init; }

    [JsonPropertyName("tool_calls")] public List<ToolCallDto>? ToolCalls { get; init; }
    [JsonPropertyName("tool_call_id")] public string? ToolCallId { get; init; }
}

sealed class ToolCallDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("type")] public string Type { get; init; } = "function";
    [JsonPropertyName("function")] public FunctionCallDto Function { get; init; } = new();
}

sealed class FunctionCallDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("arguments")] public string Arguments { get; init; } = "";
}

sealed class ToolSpecDto
{
    [JsonPropertyName("type")] public string Type { get; init; } = "function";
    [JsonPropertyName("function")] public ToolFunctionDto Function { get; init; } = new();
}

sealed class ToolFunctionDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("description")] public string Description { get; init; } = "";
    [JsonPropertyName("parameters")] public JsonNode? Parameters { get; init; }
}

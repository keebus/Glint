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

public sealed record AssistantTurn(string Content, IReadOnlyList<ToolCall> ToolCalls);

/// <summary>An image sent to the model as a multimodal content part.</summary>
public sealed record ImageAttachment(byte[] Data, string MimeType)
{
    public string DataUrl => $"data:{MimeType};base64,{Convert.ToBase64String(Data)}";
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
        new("user", text, null, null, [image]);

    internal ChatMessageDto ToDto() => new()
    {
        Role = Role,
        Content = Images is { Count: > 0 } ? BuildContentParts(Content, Images) : Content,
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
public sealed class LlmClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly EndpointInfo _ep;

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

    public async Task<AssistantTurn> ChatAsync(
        List<ChatMessage> messages,
        IReadOnlyList<ToolSpec> tools,
        Action<string>? onDelta,
        Action<string>? onReasoning,
        CancellationToken ct,
        string reasoningEffort = "medium")
    {
        var payload = new ChatRequest
        {
            Model = _ep.Model,
            ReasoningEffort = reasoningEffort,
            Stream = true,
            ToolChoice = tools.Count > 0 ? "auto" : null,
            Tools = tools.Count > 0 ? tools.Select(t => t.ToDto()).ToList() : null,
            Messages = messages.Select(m => m.ToDto()).ToList(),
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
        var calls = new SortedDictionary<int, ToolCallBuilder>();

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

                if (TryString(delta, "reasoning_content", out var reasoning) ||
                    TryString(delta, "reasoning", out reasoning))
                {
                    if (!string.IsNullOrEmpty(reasoning)) onReasoning?.Invoke(reasoning);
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

        return new AssistantTurn(content.ToString(), result);
    }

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
    [JsonPropertyName("reasoning_effort")] public string ReasoningEffort { get; init; } = "medium"; // set per-request
    [JsonPropertyName("messages")] public List<ChatMessageDto> Messages { get; init; } = new();
    [JsonPropertyName("tools")] public List<ToolSpecDto>? Tools { get; init; }
    [JsonPropertyName("tool_choice")] public string? ToolChoice { get; init; }
    [JsonPropertyName("stream")] public bool Stream { get; init; } = true;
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

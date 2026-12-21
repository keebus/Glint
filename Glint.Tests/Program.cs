using System.Text;
using System.Text.Json;
using Glint.Services;

// Offline service regressions. Use real tools only inside this process's fresh directory.
var root = Directory.CreateTempSubdirectory("GlintTests-");
Environment.SetEnvironmentVariable("GLINT_DATA_DIR", root.FullName);
Environment.SetEnvironmentVariable("GLINT_MEMORY", null);
BuiltinTools.Configure(root.FullName);
var tools = BuiltinTools.Create().ToDictionary(t => t.Name);
int passed = 0;
void Check(bool ok, string description)
{
    if (!ok) throw new Exception("FAIL " + description);
    Console.WriteLine("PASS " + description);
    passed++;
}

Task<ToolResult> Run(string name, object args) =>
    tools[name].Run(JsonSerializer.SerializeToElement(args), CancellationToken.None);

try
{
    if (args.Contains("--ui"))
    {
        UiChecks.Run(Check);
        return;
    }

    var file = Path.Combine(root.FullName, "note.txt");
    File.WriteAllText(file, "first\r\nsecond\r\nlast\r\n", Encoding.UTF8);
    Check((await Run("list_directory", new { })).Text.Contains("note.txt"), "default directory");
    Check((await Run("read_file", new { path = file, offset = 2 })).Text.EndsWith("second\nlast"), "offset without limit");
    Check((await Run("read_file", new { path = file, limit = 1 })).Text.EndsWith("2 more lines]"), "bounded line range");
    Check(!ModelSettings.Empty.CreateEnabledTools().Any(tool => tool.Name == "gmail") &&
        (await Run("gmail", new { action = "read_thread", thread_id = "../profile" })).IsError,
        "Gmail requires a connection and rejects invalid thread IDs");
    await GoogleChecks.RunAsync(Check);
    Check((await Run("edit_file", new { path = file, old_string = "first" })).IsError, "missing replacement cannot delete text");
    var edit = await Run("edit_file", new { path = file, old_string = "first\nsecond", new_string = "one\ntwo" });
    Check(!edit.IsError && File.ReadAllText(file) == "one\r\ntwo\r\nlast\r\n" &&
        File.ReadAllBytes(file).AsSpan().StartsWith(Encoding.UTF8.Preamble), "edit preserves CRLF and BOM");
    Check(!(await Run("write_file", new { path = "sub/empty.txt", content = "" })).IsError, "create nested file");
    Check(!(await Run("read_file", new { path = "sub/empty.txt" })).IsError, "read empty file");
    await Run("write_file", new { path = "obj/ignore.txt", content = "last" });
    var glob = await Run("glob", new { pattern = "**/*.txt" });
    Check(glob.Text.Contains("sub/empty.txt") && glob.Text.Contains("note.txt") && !glob.Text.Contains("ignore.txt"), "glob prunes build folders");
    var search = await Run("search", new { pattern = "LAST", include = "*.txt" });
    Check(search.Text.Contains("note.txt:3") && !search.Text.Contains("ignore.txt"), "recursive search defaults");
    var shell = await BuiltinTools.ExecuteShellAsync(OperatingSystem.IsWindows()
        ? "'x' * 100000; [Console]::Error.WriteLine('diagnostic')"
        : "printf '%0100000d' 1; echo diagnostic >&2", root.FullName, default);
    Check(!shell.IsError && shell.Text.Length < 25000 && shell.Text.Contains("…") && shell.Text.Contains("diagnostic"),
        "large shell output is bounded and both pipes drain");

    var timers = new PromptTimers();
    var now = DateTimeOffset.UtcNow;
    var repeat = timers.Add(null, "repeat", now, TimeSpan.FromSeconds(5));
    timers.Add(null, "once", now.AddSeconds(-1), null);
    Check(timers.TakeDue(now)?.Prompt == "once" && timers.TakeDue(now.AddSeconds(12))?.Id == repeat.Id &&
        timers.List().Single().DueAt == now.AddSeconds(15) && timers.Cancel(repeat.Id), "timer ordering, skipped ticks and cancellation");
    Check(!new PromptSubmission("$5 budget", []).IsCommand, "scheduled text cannot trigger shell mode");
    var schedule = BuiltinTools.Create(timers).Single(tool => tool.Name == "schedule_prompt");
    Check((await schedule.Run(JsonSerializer.SerializeToElement(new { prompt = "!!!", delay_seconds = 5 }), default)).IsError,
        "reject empty timer prompts");
    Environment.SetEnvironmentVariable("GLINT_LOG", "env.log");
    Check(Cli.Parse(["--log", "explicit.log", "hello"]).LogPath == "explicit.log", "explicit log path wins");
    Check(Cli.Parse(["--", "--hello"]).Prompt == "--hello", "literal CLI options after double dash");

    var configPath = Path.Combine(root.FullName, "opencode");
    Directory.CreateDirectory(configPath);
    Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", root.FullName);
    foreach (var name in new[] { "GLINT_CONTEXT_TOKENS", "GLINT_MODEL", "GLINT_API_KEY", "GLINT_BASE_URL" })
        Environment.SetEnvironmentVariable(name, null);
    File.WriteAllText(Path.Combine(configPath, "opencode.jsonc"), """
        { "model": "demo/small", "provider": { "demo": {
          "options": { "baseURL": "https://example.invalid/v1", "apiKey": "stub", /* trailing */ },
          "models": { "small": { "limit": { "context": 8192, "input": 4096 } } }
        } } }
        """);
    var automatic = OpenCodeEndpoint.Resolve();
    Check(automatic.ContextTokens == 4096 && automatic.ApiKey == "stub", "JSONC comments, trailing commas and declared limits");
    Environment.SetEnvironmentVariable("GLINT_BASE_URL", "https://other.invalid/v1");
    Check(OpenCodeEndpoint.Resolve() is { ApiKey: null, ContextTokens: null }, "credential and context isolation");

    const string batch = """
        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"pic","arguments":"{"}},{"index":1,"id":"b","function":{"name":"echo","arguments":"{}"}}]}}]}

        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"ture","arguments":"}"}}]},"finish_reason":"tool_calls"}]}

        data: [DONE]

        """;
    const string answer = """
        data: {"choices":[{"delta":{"content":"done"}}],"usage":{"completion_tokens":1}}

        data: {"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":3}}

        data: [DONE]

        """;
    var endpoint = new EndpointInfo("https://example.invalid/v1", null, "stub") { ContextTokens = 20000 };
    using var discovery = new LlmClient(endpoint, new Replies("""
        {"data":[{"id":"zeta"},{"id":"alpha"},{"id":"zeta"},{"name":"skip"}]}
        """));
    Check((await discovery.ListModelsAsync(default)).SequenceEqual(["alpha", "zeta"]), "provider IDs sorted and deduplicated");
    using var plain = new LlmClient(endpoint, new Replies("""
        {"choices":[{"message":{"content":"plain JSON"},"finish_reason":"stop"}]}
        """));
    Check((await plain.ChatAsync([], [], null, null, default)).Content == "plain JSON", "nonstreaming JSON compatibility");
    ToolSpec Stub(string name, ToolResult result) => new()
    {
        Name = name, Description = name, Parameters = new System.Text.Json.Nodes.JsonObject(),
        Describe = _ => name, Run = (_, _) => Task.FromResult(result),
    };
    var wire = new Replies(batch, answer);
    using var client = new LlmClient(endpoint, wire);
    var runner = new AgentRunner(client,
        [Stub("picture", new("image", Image: new([1], "image/png"))), Stub("echo", new("ok"))], root.FullName);
    Check(await runner.RunAsync("go", default) == "done" && runner.LastResponseStats?.ActiveTokens == 15, "last usage chunk wins");
    var history = wire.Requests.Last().GetProperty("messages").EnumerateArray().ToArray();
    var calls = history[2].GetProperty("tool_calls");
    Check(history[3].GetProperty("tool_call_id").GetString() == calls[0].GetProperty("id").GetString() &&
        !string.IsNullOrEmpty(calls[0].GetProperty("id").GetString()) &&
        history[4].GetProperty("tool_call_id").GetString() == "b" &&
        history[5].GetProperty("content")[1].GetProperty("type").GetString() == "image_url", "paired calls before screenshots");

    foreach (var (description, invalid) in new Dictionary<string, string>
    {
        ["dropped stream"] = batch.ReplaceLineEndings("\n").Split("\n\n")[0],
        ["invalid JSON"] = "data: {bad json}\n\ndata: [DONE]",
        ["in-stream error"] = "data: {\"error\":{\"message\":\"offline\"}}\n\ndata: [DONE]",
        ["token limit mid-call"] = batch.Replace("tool_calls\"}", "length\"}"),
        ["empty response"] = "data: [DONE]",
    })
    {
        using var badClient = new LlmClient(endpoint, new Replies(invalid));
        bool rejected = false;
        try { await badClient.ChatAsync([], [], null, null, default); }
        catch (AgentException) { rejected = true; }
        Check(rejected, "reject " + description);
    }

    const string call = """
        data: {"choices":[{"delta":{"tool_calls":[{"function":{"name":"large","arguments":"{}"}}]}}]}

        data: [DONE]
        """;
    var rollback = new Replies(answer, call, call, answer, "data: {\"error\":\"offline\"}", answer);
    using var historyClient = new LlmClient(endpoint, rollback);
    var conversation = new AgentRunner(historyClient, [Stub("large", new(new string('x', 32000)))], root.FullName);
    await conversation.RunAsync("first", default);
    try { await conversation.RunAsync("discard me", default); }
    catch (AgentException) { }
    await conversation.RunAsync("continue", default);
    var restored = rollback.Requests.Last().GetProperty("messages");
    Check(rollback.Requests[4].ToString().Contains("Context compacted:") &&
        restored.GetArrayLength() == 4 && restored[1].GetProperty("content").GetString() == "first" &&
        restored[3].GetProperty("content").GetString() == "continue", "failed run rolls back even after compaction");

    using var cancellation = new CancellationTokenSource();
    var interrupted = new Replies(answer, call, call, answer, answer, answer);
    using var cancellable = new LlmClient(endpoint, interrupted);
    var interruptedRun = new AgentRunner(cancellable, [Stub("large", new(new string('x', 32000)))], root.FullName);
    await interruptedRun.RunAsync("original", default);
    interruptedRun.DeltaText += _ => cancellation.Cancel();
    bool cancelled = false;
    try { await interruptedRun.RunAsync("cancel me", cancellation.Token); }
    catch (OperationCanceledException) { cancelled = true; }
    await interruptedRun.RunAsync("continue", default);
    var resumed = interrupted.Requests.Last().GetProperty("messages");
    Check(cancelled && interrupted.Requests[4].ToString().Contains("Context compacted:") &&
        resumed.GetArrayLength() == 4 && resumed[1].GetProperty("content").GetString() == "original",
        "cancelled stream restores pre-compaction conversation");
    Console.WriteLine($"{passed} checks passed.");
}
finally { root.Delete(recursive: true); }

sealed class Replies(params string[] replies) : HttpMessageHandler
{
    public List<JsonElement> Requests { get; } = [];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request.Content is null ? default :
            JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync(ct)));
        var body = replies[Requests.Count - 1];
        return new HttpResponseMessage
        {
            Content = new StringContent(body, Encoding.UTF8, body.StartsWith('{') ? "application/json" : "text/event-stream"),
        };
    }
}

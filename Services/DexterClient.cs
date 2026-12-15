using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Glint.Services.DexterWire;
using Packet = System.Collections.Generic.Dictionary<string, object?>;

namespace Glint.Services;

internal static class DexterClient
{
    internal const string ToolName = "dexter";
    internal const string Description = "Delegate one mouse gesture in a visible desktop or browser window to Dexter-1.";
    internal const string LocalAddress = "ws://127.0.0.1:8765/ws";
    internal const string KeyVariable = "GLINT_DEXTER_API_KEY";
    private const int ProtocolVersion = 106;
    private const int GestureTimeoutSeconds = 12;

    internal static bool TryParseUrl(string? value, [NotNullWhen(true)] out Uri? address) =>
        Uri.TryCreate(value, UriKind.Absolute, out address) && address.Scheme is "ws" or "wss" &&
        address.Host.Length > 0 && address.AbsolutePath == "/ws" && address.UserInfo.Length == 0 &&
        address.Query.Length == 0 && address.Fragment.Length == 0;

    internal static ToolSpec CreateTool(Uri address, string? protectedKey) => new()
    {
        Name = ToolName,
        UsesDesktop = true,
        Description = Description + " Give a concrete instruction such as 'Drag the volume slider to 75%'. " +
            "Dexter sees live frames of the target window and can move, click, double-click, right-click, drag or scroll. " +
            "Bring the window into view first. Use the computer tool for keyboard input and verify the outcome before continuing.",
        Parameters = JsonNode.Parse("""
            {"type":"object","required":["instruction"],"additionalProperties":false,"properties":{
              "instruction":{"type":"string","maxLength":500,"description":"One short, concrete mouse instruction."},
              "window":{"type":"string","description":"Visible window title substring. Uses the foreground window by default."}
            }}
            """)!,
        Describe = _ => "Delegating mouse gesture to Dexter-1…",
        Run = async (args, ct) =>
        {
            var instruction = ReadString(args, "instruction");
            if (string.IsNullOrEmpty(instruction) || instruction.Length > 500)
                return new ToolResult("Error: provide one mouse instruction of up to 500 characters.", true);
            var window = ReadString(args, "window");
            if (string.IsNullOrEmpty(window)) window = null;

            using var socket = new ClientWebSocket();

            using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            setup.CancelAfter(TimeSpan.FromSeconds(30));
            var wire = new DexterWire(socket);
            try
            {
                var config = await ConnectAsync(socket, wire, address, ProviderKey.Unprotect(protectedKey), setup.Token);

                using var desktop = new DexterDesktop(window);
                var view = new Packet { ["x"] = 0, ["y"] = 0, ["w"] = desktop.Width, ["h"] = desktop.Height };
                await wire.SendAsync("view", new() { ["display"] = view, ["wanted"] = view }, setup.Token);
                var capture = Get<Packet>(await wire.ExpectAsync("view_set", setup.Token), "capture");
                if (view.Any(field => Get<int>(capture, field.Key) != (int)field.Value!))
                    return new ToolResult("Error: this Dexter server does not support the requested capture size.", true);

                await wire.SendAsync("warmup", new() { ["frame"] = desktop.Frame() }, setup.Token);
                await wire.ExpectAsync("warmup_done", setup.Token);
                var id = Guid.NewGuid().ToString("N");
                await wire.SendAsync("session_begin", new() { ["session_id"] = id }, setup.Token);
                CheckSession(await wire.ExpectAsync("session_ready", setup.Token), id);
                await wire.SendAsync("instruction", new()
                {
                    ["session_id"] = id, ["text"] = instruction, ["frame_id"] = 0,
                }, setup.Token);

                var status = await PlayAsync(wire, desktop, config, id, ct);
                using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
                end.CancelAfter(TimeSpan.FromSeconds(2));
                await wire.SendAsync("session_end", new() { ["session_id"] = id }, end.Token);
                CheckSession(await wire.ExpectAsync("session_ended", end.Token), id);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, end.Token);
                return status == "complete"
                    ? new ToolResult("Dexter reported the gesture complete. Verify the result before continuing.")
                    : new ToolResult("Dexter reported that it could not finish the gesture. Check what changed before trying again.", true);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new ToolResult("Dexter timed out. Check the target window before trying again.", true);
            }
        },
    };

    internal static async Task TestConnectionAsync(Uri address, string? key, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        await ConnectAsync(socket, new DexterWire(socket), address, key, ct);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
    }

    private static async Task<Packet> ConnectAsync(ClientWebSocket socket, DexterWire wire, Uri address,
        string? key, CancellationToken ct)
    {
        key ??= Environment.GetEnvironmentVariable(KeyVariable);
        if (!string.IsNullOrEmpty(key)) socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        await socket.ConnectAsync(address, ct);
        await wire.SendAsync("config", new()
        {
            ["protocol_version"] = ProtocolVersion,
            ["package_version"] = "0.1.0",
            // Version 106 recognizes macos and linux (its generic PC client identifier).
            ["platform"] = OperatingSystem.IsMacOS() ? "macos" : "linux",
            ["features"] = Array.Empty<string>(),
        }, ct);
        var config = await wire.ExpectAsync("server_config", ct);
        if (Get<int>(config, "protocol_version") != ProtocolVersion ||
            Get<string>(Get<Packet>(config, "combine"), "name") != "play_steps")
            throw new InvalidDataException("This server does not support Dexter protocol 106 with step playback.");
        return config;
    }

    private static async Task<string> PlayAsync(DexterWire wire, DexterDesktop desktop, Packet config,
        string id, CancellationToken ct)
    {
        int hz = Get<int>(config, "control_hz");
        int stride = Get<int>(Get<Packet>(config, "image_schedule"), "request_stride");
        var play = Get<Packet>(config, "play");
        double button = Number(play.GetValueOrDefault("button_threshold"));
        double scroll = Number(play.GetValueOrDefault("scroll_threshold"));
        double gain = Number(play.GetValueOrDefault("scroll_gain"));
        if (hz is < 1 or > 60 || stride is < 1 or > 60 || button is < 0 or > 1 ||
            scroll is <= 0 or > 1 || gain is < 0 or > 10)
            throw new InvalidDataException("Invalid Dexter playback settings.");

        using var gesture = CancellationTokenSource.CreateLinkedTokenSource(ct);
        gesture.CancelAfter(TimeSpan.FromSeconds(GestureTimeoutSeconds));
        var token = gesture.Token;
        Task<Packet>? pending = null;
        var clock = Stopwatch.StartNew();
        double[][] rows = [];
        int row = 0, lastFrame = -1, lastRequest = -stride;
        string status = "none";

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int frame = Math.Max(lastFrame + 1, (int)(clock.Elapsed.TotalSeconds * hz));
                if (pending is { IsCompleted: true })
                {
                    var actions = await pending;
                    pending = null;
                    CheckSession(actions, id);
                    if (Get<int>(actions, "read_frame_id") != lastRequest)
                        throw new InvalidDataException("Dexter returned an action for a different frame.");

                    var packetRows = Get<object?[]>(actions, "rows");
                    if (packetRows.Length is < 1 or > 32)
                        throw new InvalidDataException("Invalid Dexter action batch size.");
                    rows = packetRows.Select(value => value is object?[] { Length: 5 } values
                        ? values.Select(Number).ToArray() : throw new InvalidDataException("Invalid Dexter pointer state.")).ToArray();
                    status = actions.GetValueOrDefault("step_status") as string ?? "none";
                    if (status is not ("none" or "complete" or "impossible"))
                        throw new InvalidDataException("Invalid Dexter gesture status.");
                    row = 0;
                }

                if (row < rows.Length)
                {
                    token.ThrowIfCancellationRequested();
                    desktop.Apply(rows[row++], button, scroll, gain);
                    if (row == rows.Length && status != "none") return status;
                }

                bool request = pending is null && row == rows.Length && frame - lastRequest >= stride;
                var state = desktop.CursorState();
                var jpeg = desktop.Frame();
                await wire.SendAsync("obs", new()
                {
                    ["session_id"] = id, ["frame"] = jpeg, ["state"] = state, ["frame_id"] = frame,
                    ["t"] = (double)frame / hz, ["request"] = request,
                }, token);
                if (request)
                {
                    lastRequest = frame;
                    pending = wire.ExpectAsync("actions", token);
                }

                lastFrame = frame;
                var delay = TimeSpan.FromSeconds((double)(frame + 1) / hz) - clock.Elapsed;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
            }
        }
        finally
        {
            gesture.Cancel();
            try { desktop.ReleaseButtons(); }
            finally
            {
                if (pending is not null)
                    try { await pending; }
                    catch (Exception) when (token.IsCancellationRequested) { } // observe the outstanding receive
            }
        }
    }

    private static void CheckSession(Packet packet, string id)
    {
        if (Get<string>(packet, "session_id") != id)
            throw new InvalidDataException("Dexter returned a reply for a different session.");
    }

    private static string? ReadString(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
}

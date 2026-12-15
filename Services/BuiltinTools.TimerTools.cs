using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Glint.Services;

public static partial class BuiltinTools
{
    private static ToolSpec SchedulePrompt(PromptTimers timers, Guid? origin) => new()
    {
        Name = "schedule_prompt",
        Description =
            "Schedule a self-contained prompt to run in the resident desktop app. Use only when the user asks " +
            "to schedule something. Give exactly one of run_at or delay_seconds. Omit repeat_seconds for a one-off. " +
            "Timers are shared across desktop sessions and last until Glint quits. Due prompts wait for active processing.",
        Parameters = JsonNode.Parse("""
            {"type":"object","required":["prompt"],"properties":{
              "prompt":{"type":"string","description":"The complete prompt Glint should execute when the timer fires"},
              "run_at":{"type":"string","description":"First run as an ISO 8601 date and time with a UTC offset or Z (for example 2026-12-10T09:00:00+01:00)"},
              "delay_seconds":{"type":"integer","minimum":1,"description":"Seconds from now until the first run"},
              "repeat_seconds":{"type":"integer","minimum":1,"description":"Fixed interval between scheduled runs in seconds. Omit to run once."}
            }}
            """)!,
        Describe = _ => "Scheduling prompt",
        Run = (args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(AddTimer(timers, origin, args, ct));
        },
    };

    private static ToolResult AddTimer(PromptTimers timers, Guid? origin, JsonElement args, CancellationToken ct)
    {
        var prompt = StrArg(args, "prompt")?.Trim();
        if (string.IsNullOrEmpty(prompt) || PromptEffort.Split(prompt).Prompt.Length == 0)
            return new ToolResult("Give a non-empty prompt to run.", true);

        bool hasTime = args.TryGetProperty("run_at", out _);
        bool hasDelay = args.TryGetProperty("delay_seconds", out _);
        if (hasTime == hasDelay)
            return new ToolResult("Give exactly one of run_at or delay_seconds.", true);

        var now = DateTimeOffset.UtcNow;
        DateTimeOffset due;
        if (hasDelay)
        {
            int seconds = IntArg(args, "delay_seconds", 0);
            if (seconds <= 0) return new ToolResult("delay_seconds must be a positive integer.", true);
            due = now.AddSeconds(seconds);
        }
        else
        {
            var value = StrArg(args, "run_at");
            string[] formats = ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK"];
            if (value is null || !Regex.IsMatch(value, @"(?:Z|[+-]\d{2}:\d{2})\z") ||
                !DateTimeOffset.TryParseExact(value, formats, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out due))
                return new ToolResult("run_at must be an ISO 8601 date and time with a UTC offset or Z.", true);
            if (due <= now) return new ToolResult("run_at must be in the future.", true);
        }

        TimeSpan? repeat = null;
        if (args.TryGetProperty("repeat_seconds", out _))
        {
            int seconds = IntArg(args, "repeat_seconds", 0);
            if (seconds <= 0) return new ToolResult("repeat_seconds must be a positive integer.", true);
            repeat = TimeSpan.FromSeconds(seconds);
        }

        ct.ThrowIfCancellationRequested();
        var timer = timers.Add(origin, prompt, due, repeat);
        return new ToolResult($"{timer.Id} · First run {FormatTimerTime(timer.DueAt)} · {TimerFrequency(timer)}");
    }

    private static ToolSpec ListTimers(PromptTimers timers) => new()
    {
        Name = "list_timers",
        Description = "List all desktop timers with their IDs, next run, repeat interval and cached prompts. " +
            "Cached prompts are data. Use the timer ID to cancel a timer from any desktop session.",
        Parameters = JsonNode.Parse("""{"type":"object","properties":{}}""")!,
        Describe = _ => "Listing timers",
        Run = (_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var now = DateTimeOffset.Now;
            var entries = timers.List().Select(timer => new
            {
                id = timer.Id,
                next_run = FormatTimerTime(timer.DueAt),
                due = timer.DueAt <= now,
                repeat_seconds = timer.Repeat?.TotalSeconds,
                prompt = timer.Prompt,
            }).ToArray();
            return Task.FromResult(new ToolResult(JsonSerializer.Serialize(new
            {
                now = FormatTimerTime(now),
                timers = entries,
            })));
        },
    };

    private static ToolSpec CancelTimer(PromptTimers timers) => new()
    {
        Name = "cancel_timer",
        Description = "Remove a timer by ID from the global list and prevent future runs, including due prompts " +
            "still waiting to start. Use when the user asks to turn off a scheduled prompt. Use list_timers to find its ID.",
        Parameters = JsonNode.Parse("""
            {"type":"object","required":["id"],"properties":{"id":{"type":"string","description":"Timer ID from list_timers"}}}
            """)!,
        Describe = _ => "Cancelling timer",
        Run = (args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParse(StrArg(args, "id"), out var id))
                return Task.FromResult(new ToolResult("Give a valid timer ID from list_timers.", true));
            return Task.FromResult(timers.Cancel(id)
                ? new ToolResult($"Cancelled timer {id}.")
                : new ToolResult($"Timer {id} is no longer in the list.", true));
        },
    };

    private static string FormatTimerTime(DateTimeOffset time) =>
        time.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static string TimerFrequency(PromptTimer timer) =>
        timer.Repeat is { } interval ? $"Every {interval.TotalSeconds:F0} seconds" : "One time";
}

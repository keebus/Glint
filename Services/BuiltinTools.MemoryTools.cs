using System.Text.Json.Nodes;

namespace Glint.Services;

public static partial class BuiltinTools
{
    // ---- remember / forget — the memory skills (backed by MemoryStore) ----

    private static ToolSpec Remember() => new()
    {
        Name = "remember",
        Description =
            "Store a brief note in long-term memory (memory.md), which is auto-loaded into every future conversation. " +
            "Use when the user explicitly asks you to remember something ('remember that…', 'keep in mind…'). " +
            "The entry must be brief — a few sentences max — and is stored as a single line. " +
            "Never store secrets or anything the user did not explicitly ask you to remember.",
        Parameters = JsonNode.Parse("""
            {"type":"object","required":["text"],"properties":{
              "text":{"type":"string","description":"The note to remember: brief, a few sentences max"}
            }}
            """)!,
        Describe = a => $"Remembering: {Strings.Summarize(Arg(a, "text", ""), 60)}",
        Run = async (a, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var text = StrArg(a, "text");
            if (string.IsNullOrWhiteSpace(text))
                return new ToolResult("Error: remember needs a 'text' argument.", true);

            try
            {
                var result = MemoryStore.Add(text!);
                return result.Outcome == MemoryStore.AddOutcome.Duplicate
                    ? new ToolResult($"Already in memory — nothing added: {result.Entry}")
                    : new ToolResult($"Remembered: {result.Entry}");
            }
            catch (Exception ex)
            {
                return new ToolResult($"Error storing memory: {ex.Message}", true);
            }
        },
    };

    private static ToolSpec Forget() => new()
    {
        Name = "forget",
        Description =
            "Remove memory entries from long-term memory (memory.md). Use when the user asks you to forget something. " +
            "The query matches entries as a case-insensitive substring — pass a distinctive phrase from the entry you want gone.",
        Parameters = JsonNode.Parse("""
            {"type":"object","required":["query"],"properties":{
              "query":{"type":"string","description":"Phrase matching the memory entry (or entries) to forget"}
            }}
            """)!,
        Describe = a => $"Forgetting: {Arg(a, "query")}",
        Run = async (a, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var query = StrArg(a, "query");
            if (string.IsNullOrWhiteSpace(query))
                return new ToolResult("Error: forget needs a 'query' argument.", true);

            try
            {
                var removed = MemoryStore.Remove(query!);
                if (removed.Count == 0)
                {
                    // Guide the model back: show what is actually stored so it
                    // can retry with a matching phrase (or report there is none).
                    var current = MemoryStore.Entries();
                    var list = current.Count == 0
                        ? " Memory is empty."
                        : " Current memory:\n" + string.Join("\n", current.Select(e => "- " + e));
                    return new ToolResult($"No memory entry matches \"{query}\".{list}");
                }

                return new ToolResult(removed.Count == 1
                    ? $"Forgot: {removed[0]}"
                    : $"Forgot {removed.Count} entries:\n" + string.Join("\n", removed.Select(e => "- " + e)));
            }
            catch (Exception ex)
            {
                return new ToolResult($"Error removing memory: {ex.Message}", true);
            }
        },
    };
}

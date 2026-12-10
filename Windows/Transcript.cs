using Glint.Services;

namespace Glint.Windows;

internal sealed record TranscriptExchange(string Prompt, string Response, TurnStats? Stats, RunActivity Activity)
{
    public string Markdown => string.Join("\n\n",
        Activity.Entries.OfType<SteeringUpdate>().Select(update => $"❯ {update.Text}")
            .Prepend($"❯ {Prompt}").Append(Response));
}

internal sealed class RunActivity
{
    private readonly List<RunActivityEntry> _entries = [];
    public IReadOnlyList<RunActivityEntry> Entries => _entries;
    public bool IsExpanded { get; set; }

    public void Record(ToolActivity step)
    {
        // The runner executes tools one at a time and publishes start before finish.
        if (step.State == ToolActivityState.Running) _entries.Add(step);
        else _entries[^1] = step;
    }

    public void RecordUpdate(string text)
    {
        if (!string.IsNullOrWhiteSpace(text)) _entries.Add(new AssistantUpdate(text));
    }

    public void RecordSteering(string text) => _entries.Add(new SteeringUpdate(text));
}

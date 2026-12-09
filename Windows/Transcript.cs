using Glint.Services;

namespace Glint.Windows;

internal sealed record TranscriptExchange(string Prompt, string Response, TurnStats? Stats, RunActivity Activity)
{
    public string Markdown => $"❯ {Prompt}\n\n{Response}";
}

internal sealed class RunActivity
{
    private readonly List<ToolActivity> _steps = [];
    public IReadOnlyList<ToolActivity> Steps => _steps;
    public bool IsExpanded { get; set; }

    public void Record(ToolActivity step)
    {
        // The runner executes tools one at a time and publishes start before finish.
        if (step.State == ToolActivityState.Running) _steps.Add(step);
        else _steps[^1] = step;
    }
}

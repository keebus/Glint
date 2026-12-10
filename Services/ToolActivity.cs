namespace Glint.Services;

internal enum ToolActivityState { Running, Completed, Failed, Interrupted }

internal abstract record RunActivityEntry;

internal sealed record AssistantUpdate(string Text) : RunActivityEntry;
internal sealed record SteeringUpdate(string Text) : RunActivityEntry;

internal sealed record ToolActivity(string Label, ToolActivityState State, string? Detail = null) : RunActivityEntry
{
    public static ToolActivity Finished(string label, ToolResult result) =>
        new(label, result.IsError ? ToolActivityState.Failed : ToolActivityState.Completed,
            Strings.Excerpt(result.Text, 240));
}

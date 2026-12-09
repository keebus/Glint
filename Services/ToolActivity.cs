namespace Glint.Services;

internal enum ToolActivityState { Running, Completed, Failed, Interrupted }

internal sealed record ToolActivity(string Label, ToolActivityState State, string? Detail = null)
{
    public static ToolActivity Finished(string label, ToolResult result) =>
        new(label, result.IsError ? ToolActivityState.Failed : ToolActivityState.Completed,
            Strings.Excerpt(result.Text, 240));
}

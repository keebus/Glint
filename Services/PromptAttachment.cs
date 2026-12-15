namespace Glint.Services;

internal sealed record PromptAttachment(string Name, string? Text = null, ImageAttachment? Image = null);

internal sealed record PromptSubmission(string Text, IReadOnlyList<PromptAttachment> Attachments,
    int? EffortLevel = null, bool IsCommand = false)
{
    // Only the interactive composer's explicit command mode can launch a shell.
    // A scheduled prompt or ordinary text that starts with a dollar sign is data.
    public string Message => IsCommand ? "$ " + Text.Trim() : Text;

    public string DisplayText => Attachments.Count == 0 ? Message
        : Message + "\n\nAttachments: " + string.Join(", ", Attachments.Select(file => file.Name));
}

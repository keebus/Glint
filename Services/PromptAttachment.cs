namespace Glint.Services;

internal sealed record PromptAttachment(string Name, string? Text = null, ImageAttachment? Image = null);

internal sealed record PromptSubmission(string Text, IReadOnlyList<PromptAttachment> Attachments, int? EffortLevel = null)
{
    public string Message => Text.StartsWith('$') ? "$ " + Text[1..].Trim() : Text;

    public string DisplayText => Attachments.Count == 0 ? Message
        : Message + "\n\nAttachments: " + string.Join(", ", Attachments.Select(file => file.Name));
}

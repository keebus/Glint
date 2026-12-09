namespace Glint.Services;

internal sealed record PromptAttachment(string Name, string? Text = null, ImageAttachment? Image = null);

internal sealed record PromptSubmission(string Text, IReadOnlyList<PromptAttachment> Attachments);

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Glint.Services;

namespace Glint.Windows;

public partial class PromptView : UserControl
{
    internal event Action<PromptSubmission>? Submitted;
    internal event Action? ContentSizeChanged;

    private readonly EffortMarker _effort;
    private readonly ComposerAttachments _attachments;
    internal bool IsPickingFiles => _attachments.IsPickingFiles;
    internal int? SelectedEffortLevel => _effort.SelectedLevel;

    internal void SetThinkingEfforts(ThinkingEfforts efforts) => _effort.SetThinkingEfforts(efforts);

    public PromptView()
    {
        InitializeComponent();
        _effort = new EffortMarker(Input, EffortIcon, this);
        _attachments = new ComposerAttachments(Input, AttachButton, AttachmentList, AttachmentError);
        _attachments.Changed += () => ContentSizeChanged?.Invoke();
        Input.TextChanged += (_, _) => ContentSizeChanged?.Invoke();
        Input.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
            e.Handled = true;
            Submit();
        }, RoutingStrategies.Tunnel);
    }

    public void FocusInput() => Input.Focus();

    internal void SetModelNotice(string? message)
    {
        ModelNotice.Text = message;
        ModelNotice.IsVisible = message is not null;
        ContentSizeChanged?.Invoke();
    }

    public void Reset()
    {
        Input.Text = "";
        _effort.Reset();
        _attachments.Clear();
    }

    private void Submit()
    {
        if (_attachments.GetSubmission(_effort) is { } submission)
        {
            _attachments.Clear();
            Submitted?.Invoke(submission);
        }
    }
}

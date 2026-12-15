using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace Glint.Windows;

// TextBoxAutomationPeer exposes Text through its value pattern even when PasswordChar is set.
internal sealed class ApiKeyTextBox : TextBox
{
    protected override Type StyleKeyOverride => typeof(TextBox);

    protected override AutomationPeer OnCreateAutomationPeer() => new ApiKeyPeer(this);

    private sealed class ApiKeyPeer(ApiKeyTextBox owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;
        protected override string GetClassNameCore() => nameof(TextBox);
    }
}

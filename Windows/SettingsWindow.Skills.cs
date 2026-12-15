using Avalonia.Controls;
using Avalonia.Interactivity;
using Glint.Services;

namespace Glint.Windows;

internal partial class SettingsWindow
{
    private void OnRefreshUserSkills(object? sender, RoutedEventArgs e) => RefreshUserSkills();

    private void RefreshUserSkills()
    {
        var selected = (UserSkillList.SelectedItem as SkillStore.Skill)?.Name;
        IReadOnlyList<SkillStore.Skill> skills = [];
        string empty = "No user skills saved yet.";
        try { skills = SkillStore.List(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { empty = ex.Message; }
        UserSkillList.ItemsSource = skills;
        UserSkillList.IsVisible = skills.Count > 0;
        NoUserSkills.IsVisible = skills.Count == 0;
        NoUserSkills.Text = empty;
        UserSkillList.SelectedItem = skills.FirstOrDefault(skill => skill.Name == selected) ?? skills.FirstOrDefault();
    }

    private void OnUserSkillSelected(object? sender, SelectionChangedEventArgs e)
    {
        UserSkillPreview.IsVisible = UserSkillList.SelectedItem is SkillStore.Skill;
        UserSkillText.Text = null;
        if (UserSkillList.SelectedItem is not SkillStore.Skill skill) return;
        try
        {
            var text = File.ReadAllText(skill.Path).ReplaceLineEndings("\n");
            int header = text.IndexOf("\n---\n", StringComparison.Ordinal);
            UserSkillText.Text = (header < 0 ? text : text[(header + 5)..]).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { UserSkillText.Text = ex.Message; }
    }
}

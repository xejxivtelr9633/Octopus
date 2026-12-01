using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using Octopus.App.Plugins.Settings;

namespace Octopus.App.Settings.Skills;

public sealed partial class SkillsPageView : UserControl
{
    public SkillsPageView()
    {
        InitializeComponent();
    }

    private void OnSkillRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual visual &&
            (visual.FindAncestorOfType<TKCode.Arc.Button>(includeSelf: true) is not null ||
             visual.FindAncestorOfType<Avalonia.Controls.Button>(includeSelf: true) is not null))
        {
            return;
        }
        if (sender is Control { DataContext: SkillListItemViewModel item } &&
            DataContext is SkillsSettingsViewModel vm)
        {
            vm.OpenSkillEditorCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnStarterCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Control { DataContext: SkillStarterTemplate template } &&
            DataContext is SkillsSettingsViewModel vm)
        {
            vm.StartFromTemplateCommand.Execute(template);
            e.Handled = true;
        }
    }

    private void OnTargetCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual visual &&
            (visual.FindAncestorOfType<TKCode.Arc.Checkbox>(includeSelf: true) is not null ||
             visual.FindAncestorOfType<ToggleButton>(includeSelf: true) is not null))
        {
            return;
        }
        if (sender is Control { DataContext: SkillTargetRowViewModel row })
        {
            row.IsSelected = !row.IsSelected;
            e.Handled = true;
        }
    }

    private void OnConflictCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Control { Tag: string strategy } &&
            DataContext is SkillsSettingsViewModel vm)
        {
            vm.SelectConflictStrategyCommand.Execute(strategy);
            e.Handled = true;
        }
    }
}

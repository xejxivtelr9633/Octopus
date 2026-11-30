using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Services;
using Octopus.App.Settings.Sandboxes;
using Octopus.App.Shell;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Sidebar;

public partial class ProjectChipView : UserControl
{
    public ProjectChipView() => InitializeComponent();

    /// <summary>Shows where a dragged square would go: into a group with this one, or before or after it.</summary>
    public void ShowDropMark(DropMark mark)
    {
        IntoMark.IsVisible = mark == DropMark.Into;
        BeforeLine.IsVisible = mark == DropMark.Before;
        AfterLine.IsVisible = mark == DropMark.After;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not ProjectChipViewModel chip)
        {
            return;
        }
        if (chip.IconKind is { } kind)
        {
            ChipIcon.Kind = kind;
        }
        MenuFactory.Attach(ChipButton, ContextMenuEntriesOf(chip));
    }

    public static List<MenuFactory.Entry> ContextMenuEntriesOf(ProjectChipViewModel chip)
    {
        var layout = AppHost.Services.GetService(typeof(WorkbenchLayoutService)) as WorkbenchLayoutService;
        bool Allowed(string id) => layout?.IsProjectMenuItemVisible(id) ?? true;

        var entries = new List<MenuFactory.Entry>();
        if (Allowed(WorkbenchLayoutService.ProjectMenuEdit))
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.RenameProject), chip.RenameCommand, Glyph: ArcIcons.Pencil));
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.ChangeProjectIcon), chip.ChangeIconCommand, Glyph: ArcIcons.Image));
        }
        if (Allowed(WorkbenchLayoutService.ProjectMenuGroup))
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.MoveToGroup), null, Glyph: ArcIcons.Folder) { Children = GroupMenuOf(chip) });
        }
        if (chip.CanConfigureSandbox)
        {
            entries.Add(new(SandboxText.Get("沙盒配置…", "Sandbox…"), chip.ConfigureSandboxCommand, Glyph: Lucide.Geometry(LucideIconKind.Box)));
        }
        if (chip.HasAgentAccounts)
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.ProjectAgentAccountsMenu), null, Glyph: ArcIcons.Sparkles)
            {
                Children = AgentAccountsMenuOf(chip),
            });
        }
        if (Allowed(WorkbenchLayoutService.ProjectMenuOpenFolder))
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.RevealInFileManager), chip.RevealCommand, Glyph: ArcIcons.FolderOpen));
        }
        if (chip.CanToggleHidden && Allowed(WorkbenchLayoutService.ProjectMenuHide))
        {
            entries.Add(new(
                AppLangResources.Get(chip.IsHidden ? AppLangResourceKind.UnhideProject : AppLangResourceKind.HideProject),
                chip.ToggleHiddenCommand,
                Glyph: Lucide.Geometry(chip.IsHidden ? LucideIconKind.Eye : LucideIconKind.EyeOff)));
        }

        if (AppHost.Services.GetService(typeof(PluginMenus)) is PluginMenus pluginMenus)
        {
            var projectService = AppHost.Services.GetService(typeof(IProjectService)) as IProjectService;
            var project = projectService?.Projects.FirstOrDefault(p => p.Id == chip.Id);
            var firstPlugin = true;
            foreach (var entry in pluginMenus.GetEntries(PluginMenus.SidebarProjectContext))
            {
                if (!Allowed(entry.FullId)) continue;
                var captured = entry;
                var iconKind = UiIcons.Parse(captured.Icon) ?? LucideIconKind.Puzzle;
                entries.Add(new MenuFactory.Entry(
                    captured.Title,
                    new RelayCommand(() => pluginMenus.Execute(captured, project)),
                    SeparatorBefore: firstPlugin && entries.Count > 0,
                    Glyph: Lucide.Geometry(iconKind)));
                firstPlugin = false;
            }
        }

        if (Allowed(WorkbenchLayoutService.ProjectMenuRemove))
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.RemoveProject), chip.RemoveCommand, IsDestructive: true, SeparatorBefore: entries.Count > 0, Glyph: ArcIcons.Trash2));
        }
        return entries;
    }

    public static List<MenuFactory.Entry> AgentAccountsMenuOf(ProjectChipViewModel chip)
    {
        return chip.AgentAccounts.Select(agent => new MenuFactory.Entry(agent.AgentName, null, Glyph: ArcIcons.Sparkles)
        {
            Children = agent.Options.Select((opt, idx) => new MenuFactory.Entry(
                opt.Label,
                chip.SetAgentAccountCommand,
                SeparatorBefore: opt.SeparatorBefore || idx == 1)
            {
                CommandParameter = new ProjectAgentAccountSelection(agent.AgentId, opt.AccountId),
                IsChecked = opt.IsChecked,
            }).ToList(),
        }).ToList();
    }

    /// <summary>"No group", every group (the project's own one checked), then "New group…".</summary>
    public static List<MenuFactory.Entry> GroupMenuOf(ProjectChipViewModel chip)
    {
        var entries = new List<MenuFactory.Entry>
        {
            new(AppLangResources.Get(AppLangResourceKind.NoGroup), chip.MoveToGroupCommand) { IsChecked = chip.GroupId is null },
        };
        entries.AddRange(chip.Groups.Select(g =>
            new MenuFactory.Entry(g.Name, chip.MoveToGroupCommand) { CommandParameter = g.Id, IsChecked = g.Id == chip.GroupId }));
        entries.Add(new(AppLangResources.Get(AppLangResourceKind.NewGroupMenu), chip.NewGroupCommand, SeparatorBefore: true, Glyph: ArcIcons.Plus));
        return entries;
    }
}

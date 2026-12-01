using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Settings.Shortcuts;
using Octopus.App.Shell;
using Octopus.App.Shell.Keymap;
using Octopus.App.Shell.QuickJump;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using TKCode.Arc.Localization;
using Xunit;

namespace Octopus.App.Tests.Shell;

public class QuickJumpTests
{
    private static Project AddProject(string name, out string dir)
    {
        dir = Directory.CreateTempSubdirectory("octopus-qj-" + name + "-").FullName;
        return AppHost.Get<IProjectService>().AddProject(dir, name);
    }

    [Fact]
    public void Keymaps_register_QuickOpen_and_CommandPalette_and_expose_them_in_ShortcutCatalog()
    {
        var mac = new MacAppKeymap();
        var win = new DefaultAppKeymap();

        var macQuickOpen = new KeyEventArgs { Key = Key.P, KeyModifiers = KeyModifiers.Meta };
        var macPalette = new KeyEventArgs { Key = Key.P, KeyModifiers = KeyModifiers.Meta | KeyModifiers.Shift };
        Assert.Equal(AppCommand.QuickOpen, mac.Match(macQuickOpen));
        Assert.Equal(AppCommand.CommandPalette, mac.Match(macPalette));
        Assert.Equal("⌘P", mac.Hint(AppCommand.QuickOpen));
        Assert.Equal("⇧⌘P", mac.Hint(AppCommand.CommandPalette));

        var winQuickOpen = new KeyEventArgs { Key = Key.P, KeyModifiers = KeyModifiers.Control };
        var winPalette = new KeyEventArgs { Key = Key.P, KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift };
        Assert.Equal(AppCommand.QuickOpen, win.Match(winQuickOpen));
        Assert.Equal(AppCommand.CommandPalette, win.Match(winPalette));
        Assert.Equal("Ctrl+P", win.Hint(AppCommand.QuickOpen));
        Assert.Equal("Ctrl+Shift+P", win.Hint(AppCommand.CommandPalette));

        var macCatalog = ShortcutCatalog.For(mac);
        var winCatalog = ShortcutCatalog.For(win);
        Assert.Contains(macCatalog, e => e.Combos.Any(c => c.SequenceEqual(["⌘", "P"])));
        Assert.Contains(macCatalog, e => e.Combos.Any(c => c.SequenceEqual(["⌘", "⇧", "P"])));
        Assert.Contains(winCatalog, e => e.Combos.Any(c => c.SequenceEqual(["Ctrl", "P"])));
        Assert.Contains(winCatalog, e => e.Combos.Any(c => c.SequenceEqual(["Ctrl", "Shift", "P"])));
    }

    [AvaloniaFact, FreshApp]
    public void Shell_executes_QuickOpen_and_CommandPalette_and_switches_modes_via_prefix()
    {
        var shell = AppHost.Get<ShellViewModel>();

        shell.Execute(AppCommand.QuickOpen);
        Assert.True(shell.QuickJump.IsOpen);
        Assert.False(shell.QuickJump.IsCommandMode);
        Assert.Equal("", shell.QuickJump.Query);

        // Typing '>' dynamically transitions into Command Palette mode.
        shell.QuickJump.Query = ">sidebar";
        Assert.True(shell.QuickJump.IsCommandMode);
        Assert.Equal("sidebar", shell.QuickJump.EffectiveQuery);
        Assert.NotEmpty(shell.QuickJump.Results);
        Assert.All(shell.QuickJump.Results, hit => Assert.Equal(QuickJumpHitKind.Command, hit.Kind));

        // Removing '>' transitions back to entity & file mode.
        shell.QuickJump.Query = "";
        Assert.False(shell.QuickJump.IsCommandMode);

        // CommandPalette command opens directly in '>' mode.
        shell.Execute(AppCommand.CommandPalette);
        Assert.True(shell.QuickJump.IsOpen);
        Assert.True(shell.QuickJump.IsCommandMode);
        Assert.Equal(">", shell.QuickJump.Query);
    }

    [AvaloniaFact, FreshApp]
    public async Task QuickOpen_searches_files_sessions_prioritizing_waiting_working_projects_groups_bots_and_hosts()
    {
        var previousLang = ArcLanguage.Current;
        ArcLanguage.Set(LanguageTags.EnUS);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var activity = AppHost.Get<IItemActivityService>();
            var bots = AppHost.Get<IBotService>();
            var devices = AppHost.Get<DeviceSwitcherViewModel>();
            var fileIndex = AppHost.Get<IWorkspaceFileIndex>();
            var shell = AppHost.Get<ShellViewModel>();

            var p1 = AddProject("AlphaRepo", out var p1Dir);
            var p2 = AddProject("BetaRepo", out _);
            var srcDir = Path.Combine(p1Dir, "src");
            Directory.CreateDirectory(srcDir);
            var targetFile = Path.Combine(srcDir, "QuickTargetFile.cs");
            await File.WriteAllTextAsync(targetFile, "// target");
            await fileIndex.WarmAsync(p1Dir);

            var group = projects.AddGroup("PlatformGroup", [p2.Id]);
            projects.SetExpandedGroup(null);

            var bot = bots.CreateBot(new NewBotRequest("ReviewBot", "claude", "#6366F1", null, "Code reviewer"));

            // Add idle, working, and waiting sessions across projects.
            var idleItem = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Idle Shell" };
            var workingItem = new ProjectItem { Kind = ProjectItemKind.Agent, Title = "Working Agent" };
            var waitingItem = new ProjectItem { Kind = ProjectItemKind.Agent, Title = "Waiting Agent" };
            projects.AddItem(p1, idleItem, activate: true);
            projects.AddItem(p1, workingItem, activate: false);
            projects.AddItem(p2, waitingItem, activate: false);
            projects.SetCurrent(p1.Id);

            activity.ReportStatus(workingItem.Id, ItemActivity.Working);
            activity.ReportStatus(waitingItem.Id, ItemActivity.Waiting);

            devices.Rebuild();

            // 1. Empty query prioritizes Waiting / Working sessions ahead of Idle sessions.
            shell.Execute(AppCommand.QuickOpen);
            var sessionHits = shell.QuickJump.Results.Where(r => r.Kind == QuickJumpHitKind.Session).ToList();
            Assert.True(sessionHits.Count >= 3);
            var waitingIndex = sessionHits.FindIndex(h => h.Title == "Waiting Agent");
            var workingIndex = sessionHits.FindIndex(h => h.Title == "Working Agent");
            var idleIndex = sessionHits.FindIndex(h => h.Title == "Idle Shell");
            Assert.True(waitingIndex >= 0 && workingIndex >= 0 && idleIndex >= 0);
            Assert.True(waitingIndex < workingIndex);
            Assert.True(workingIndex < idleIndex);

            // Executing Waiting Agent activates that session and switches to its project.
            sessionHits[waitingIndex].ExecuteCommand.Execute(null);
            Assert.False(shell.QuickJump.IsOpen);
            Assert.Equal(p2.Id, projects.Current?.Id);
            Assert.Equal(waitingItem.Id, p2.ActiveItemId);

            // Switch back to p1 and search current project file.
            projects.SetCurrent(p1.Id);
            shell.Execute(AppCommand.QuickOpen);
            shell.QuickJump.Query = "QuickTargetFile";
            var fileHit = Assert.Single(shell.QuickJump.Results, r => r.Kind == QuickJumpHitKind.File);
            Assert.Equal("QuickTargetFile.cs", fileHit.Title);
            fileHit.ExecuteCommand.Execute(null);
            Assert.False(shell.QuickJump.IsOpen);
            Assert.Contains(p1.Items, i => i.Kind == ProjectItemKind.File && string.Equals(i.FilePath, targetFile, StringComparison.Ordinal));

            // 2. Search Project Group and execute.
            shell.Execute(AppCommand.QuickOpen);
            shell.QuickJump.Query = "PlatformGroup";
            var groupHit = Assert.Single(shell.QuickJump.Results, r => r.Kind == QuickJumpHitKind.Group);
            groupHit.ExecuteCommand.Execute(null);
            Assert.Equal(group.Id, projects.ExpandedGroupId);

            // 3. Search Bot and execute -> switches into Bot mode and selects bot.
            shell.Execute(AppCommand.QuickOpen);
            shell.QuickJump.Query = "ReviewBot";
            var botHit = Assert.Single(shell.QuickJump.Results, r => r.Kind == QuickJumpHitKind.Bot);
            botHit.ExecuteCommand.Execute(null);
            Assert.True(bots.IsBotMode);
            Assert.Equal(bot.Id, bots.CurrentBot?.Id);

            // 4. Search Host and execute -> exits Bot mode and selects local host.
            shell.Execute(AppCommand.QuickOpen);
            shell.QuickJump.Query = devices.CurrentDevice.Name;
            var hostHit = shell.QuickJump.Results.First(r => r.Kind == QuickJumpHitKind.Host);
            hostHit.ExecuteCommand.Execute(null);
            Assert.False(bots.IsBotMode);
            Assert.Equal(DeviceKeys.Local, projects.ActiveDeviceKey);
        }
        finally
        {
            ArcLanguage.Set(previousLang);
        }
    }

    [AvaloniaFact, FreshApp]
    public void CommandMode_executes_app_commands_switch_project_and_settings_sections()
    {
        var previousLang = ArcLanguage.Current;
        ArcLanguage.Set(LanguageTags.EnUS);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var shell = AppHost.Get<ShellViewModel>();
            var p1 = AddProject("FirstProj", out _);
            var p2 = AddProject("SecondProj", out _);
            projects.SetCurrent(p1.Id);

            string? requestedSection = null;
            shell.SettingsRequested += (_, section) => requestedSection = section;

            // Toggle sidebar via command palette.
            var wasCollapsed = shell.IsSidebarCollapsed;
            shell.Execute(AppCommand.CommandPalette);
            shell.QuickJump.Query = ">Toggle Sidebar";
            Assert.True(shell.QuickJump.ExecuteSelected());
            Assert.False(shell.QuickJump.IsOpen);
            Assert.Equal(!wasCollapsed, shell.IsSidebarCollapsed);

            // Toggle right panel via command palette.
            var wasRightOpen = shell.IsRightPanelOpen;
            shell.Execute(AppCommand.CommandPalette);
            shell.QuickJump.Query = ">Toggle Right Panel";
            Assert.True(shell.QuickJump.ExecuteSelected());
            Assert.Equal(!wasRightOpen, shell.IsRightPanelOpen);

            // Switch project via command palette.
            shell.Execute(AppCommand.CommandPalette);
            shell.QuickJump.Query = ">Switch Project: SecondProj";
            Assert.True(shell.QuickJump.ExecuteSelected());
            Assert.Equal(p2.Id, projects.Current?.Id);

            // Open specific settings section via command palette.
            shell.Execute(AppCommand.CommandPalette);
            shell.QuickJump.Query = ">Settings: Keyboard Shortcuts";
            Assert.True(shell.QuickJump.ExecuteSelected());
            Assert.Equal("shortcuts", requestedSection);

            // New terminal via command palette.
            var countBefore = p2.Items.Count;
            shell.Execute(AppCommand.CommandPalette);
            shell.QuickJump.Query = ">New Terminal";
            Assert.True(shell.QuickJump.ExecuteSelected());
            Assert.Equal(countBefore + 1, p2.Items.Count);
        }
        finally
        {
            ArcLanguage.Set(previousLang);
        }
    }

    [AvaloniaFact, FreshApp]
    public void QuickJumpOverlay_supports_keyboard_navigation_Enter_and_Escape_in_ShellView()
    {
        var previousLang = ArcLanguage.Current;
        ArcLanguage.Set(LanguageTags.EnUS);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            AddProject("One", out _);
            AddProject("Two", out _);

            var shell = AppHost.Get<ShellViewModel>();
            var shellView = new ShellView { DataContext = shell };
            var window = new Window { Width = 1280, Height = 800, Content = shellView };
            window.Show();
            Frames.Pump();

            var overlay = shellView.GetVisualDescendants().OfType<QuickJumpOverlay>().Single();
            var queryBox = overlay.FindControl<TextBox>("QueryBox")!;

            shell.Execute(AppCommand.CommandPalette);
            Frames.Pump();

            Assert.True(shell.QuickJump.IsOpen);
            Assert.True(overlay.IsEffectivelyVisible);
            Assert.True(queryBox.IsFocused);
            Assert.Equal(1, queryBox.SelectionStart);
            Assert.Equal(1, queryBox.SelectionEnd);

            // Arrow Down / Up moves selection across command results.
            Assert.Equal(0, shell.QuickJump.SelectedIndex);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Frames.Pump();
            Assert.Equal(1, shell.QuickJump.SelectedIndex);

            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Frames.Pump();
            Assert.Equal(0, shell.QuickJump.SelectedIndex);

            // Escape closes overlay.
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Frames.Pump();
            Assert.False(shell.QuickJump.IsOpen);
            Assert.False(overlay.IsEffectivelyVisible);

            // Enter executes selected command (Toggle Sidebar).
            var beforeSidebar = shell.IsSidebarCollapsed;
            shell.Execute(AppCommand.CommandPalette);
            shell.QuickJump.Query = ">Toggle Sidebar";
            Frames.Pump();
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Frames.Pump();
            Assert.False(shell.QuickJump.IsOpen);
            Assert.Equal(!beforeSidebar, shell.IsSidebarCollapsed);

            window.Close();
        }
        finally
        {
            ArcLanguage.Set(previousLang);
        }
    }
}

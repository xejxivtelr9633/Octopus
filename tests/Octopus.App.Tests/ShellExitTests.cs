using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>What closing the main window does: ask once, save the projects, end every terminal (design 06 section 5.6).</summary>
public class ShellExitTests
{
    private static (MainWindow Window, FakeTerminalConnectionFactory Terminals) OpenWithTerminal(string? foreground)
    {
        var terminals = AppHost.Get<FakeTerminalConnectionFactory>();
        terminals.Foreground = foreground;
        var window = new MainWindow();
        window.Show();
        AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-exit-").FullName);
        AppHost.Get<IItemOpener>().OpenTerminal();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return (window, terminals);
    }

    private static async Task PumpUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(condition(), "the condition did not become true in time");
    }

    [AvaloniaFact]
    public async Task Closing_saves_the_projects_and_ends_every_terminal_without_asking_when_only_shells_run()
    {
        var (window, terminals) = OpenWithTerminal(foreground: null);
        await PumpUntil(() => terminals.Connections.Count > 0);
        var store = AppHost.Get<RecordingProjectStore>();
        var savesBefore = store.Saves;
        var item = AppHost.Get<IProjectService>().Current!.Items.Single();

        window.Close();
        await PumpUntil(() => !window.IsVisible);

        Assert.True(store.Saves > savesBefore, "the projects were not flushed");
        Assert.All(terminals.Connections, c => Assert.True(c.IsEnded, "a terminal connection was left open"));
        Assert.Null(AppHost.Get<ITabContentRegistry>().Find(item.Id));
        Assert.Equal(0, AppHost.Get<FakeDialogService>().Asked);
    }

    [AvaloniaFact]
    public async Task Ending_everything_waits_for_the_terminals_that_a_closed_project_already_started_to_release()
    {
        var (window, terminals) = OpenWithTerminal(foreground: null);
        await PumpUntil(() => terminals.Connections.Count > 0);
        var projects = AppHost.Get<IProjectService>();

        // Removing the project releases its tabs in the background; shutting down right after must still see them end.
        projects.RemoveProject(projects.Current!.Id);
        await AppHost.Get<ShellViewModel>().ShutDownAsync();

        Assert.All(terminals.Connections, c => Assert.True(c.IsEnded));
        window.Close();
    }

    [AvaloniaFact]
    public async Task Closing_with_tray_prompt_minimizes_and_remembers_choice()
    {
        var (window, terminals) = OpenWithTerminal(foreground: null);
        await PumpUntil(() => terminals.Connections.Count > 0);
        var tray = AppHost.Get<TrayService>();
        var dialogs = AppHost.Get<FakeDialogService>();
        var settings = AppHost.Get<Octopus.Storage.ISettingsStore>();
        tray.ForceIconAvailableForTesting = true;
        try
        {
            Assert.True(tray.AsksOnClose);

            // Cancel keeps the window visible and terminals alive.
            dialogs.CloseWindowPrompt = new CloseWindowPromptResult(CloseWindowDecision.Cancel, RememberChoice: false);
            await window.HandleTrayCloseAsync(tray);
            Assert.Equal(1, dialogs.CloseWindowPromptAsked);
            Assert.True(window.IsVisible);
            Assert.All(terminals.Connections, c => Assert.False(c.IsEnded));

            // Minimize to tray with RememberChoice hides the window, keeps terminals running, and saves the setting.
            dialogs.CloseWindowPrompt = new CloseWindowPromptResult(CloseWindowDecision.MinimizeToTray, RememberChoice: true);
            await window.HandleTrayCloseAsync(tray);
            Assert.Equal(2, dialogs.CloseWindowPromptAsked);
            Assert.False(window.IsVisible);
            Assert.All(terminals.Connections, c => Assert.False(c.IsEnded));
            Assert.Equal(Octopus.Core.Settings.TrayCloseActions.MinimizeToTray, settings.Current.Tray.CloseAction);
            Assert.True(settings.Current.Tray.CloseToTray);
            Assert.True(tray.HidesOnClose);

            // Next close hides directly without prompting again.
            window.Show();
            await window.HandleTrayCloseAsync(tray);
            Assert.Equal(2, dialogs.CloseWindowPromptAsked);
            Assert.False(window.IsVisible);
        }
        finally
        {
            tray.ForceIconAvailableForTesting = false;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Closing_with_tray_prompt_quit_shuts_down_and_remembers_choice()
    {
        var (window, terminals) = OpenWithTerminal(foreground: null);
        await PumpUntil(() => terminals.Connections.Count > 0);
        var tray = AppHost.Get<TrayService>();
        var dialogs = AppHost.Get<FakeDialogService>();
        var settings = AppHost.Get<Octopus.Storage.ISettingsStore>();
        tray.ForceIconAvailableForTesting = true;
        try
        {
            dialogs.CloseWindowPrompt = new CloseWindowPromptResult(CloseWindowDecision.Quit, RememberChoice: true);
            await window.HandleTrayCloseAsync(tray);
            await PumpUntil(() => !window.IsVisible);

            Assert.Equal(1, dialogs.CloseWindowPromptAsked);
            Assert.All(terminals.Connections, c => Assert.True(c.IsEnded));
            Assert.Equal(Octopus.Core.Settings.TrayCloseActions.Quit, settings.Current.Tray.CloseAction);
            Assert.False(settings.Current.Tray.CloseToTray);
            Assert.False(tray.AsksOnClose);
            Assert.False(tray.HidesOnClose);
        }
        finally
        {
            tray.ForceIconAvailableForTesting = false;
        }
    }

    [AvaloniaFact]
    public async Task Custom_caption_close_button_asks_then_remembers_minimize()
    {
        var (window, terminals) = OpenWithTerminal(foreground: null);
        await PumpUntil(() => terminals.Connections.Count > 0);
        var tray = AppHost.Get<TrayService>();
        var dialogs = AppHost.Get<FakeDialogService>();
        var settings = AppHost.Get<Octopus.Storage.ISettingsStore>();
        tray.ForceIconAvailableForTesting = true;
        try
        {
            Assert.True(tray.AsksOnClose);
            dialogs.CloseWindowPrompt = new CloseWindowPromptResult(CloseWindowDecision.MinimizeToTray, RememberChoice: true);

            window.RequestUserClose();
            await PumpUntil(() => !window.IsVisible);

            Assert.Equal(1, dialogs.CloseWindowPromptAsked);
            Assert.All(terminals.Connections, c => Assert.False(c.IsEnded));
            Assert.Equal(Octopus.Core.Settings.TrayCloseActions.MinimizeToTray, settings.Current.Tray.CloseAction);
            Assert.True(settings.Current.Tray.CloseToTray);

            window.Show();
            window.RequestUserClose();
            await PumpUntil(() => !window.IsVisible);

            Assert.Equal(1, dialogs.CloseWindowPromptAsked);
            Assert.All(terminals.Connections, c => Assert.False(c.IsEnded));
        }
        finally
        {
            tray.ForceIconAvailableForTesting = false;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Close_prompt_remembers_when_the_checkbox_is_clicked()
    {
        var window = new Window { Width = 600, Height = 400 };
        window.Show();
        window.UpdateLayout();
        try
        {
            var windows = new WindowAccessor { Window = window };
            var dialogs = new DialogService(windows, AppHost.Get<IPickerService>(), AppHost.Get<Octopus.Ssh.ISshHostCatalog>());

            var answer = dialogs.AskCloseWindowActionAsync();
            await PumpUntil(() => window.GetVisualDescendants().OfType<ToggleButton>().Any());
            window.UpdateLayout();

            var remember = window.GetVisualDescendants().OfType<ToggleButton>().Single();
            var point = remember.TranslatePoint(new Avalonia.Point(remember.Bounds.Width / 2, remember.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(remember.IsChecked == true);

            var minimize = window.GetVisualDescendants().OfType<Avalonia.Controls.Button>()
                .First(b => b.Content as string == AppLangResources.Get(AppLangResourceKind.ClosePromptMinimize));
            minimize.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));

            var result = await answer;
            Assert.Equal(CloseWindowDecision.MinimizeToTray, result.Decision);
            Assert.True(result.RememberChoice);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Custom_caption_close_button_triggers_tray_minimize_instead_of_quitting()
    {
        var (window, terminals) = OpenWithTerminal(foreground: null);
        await PumpUntil(() => terminals.Connections.Count > 0);
        var tray = AppHost.Get<TrayService>();
        var settings = AppHost.Get<Octopus.Storage.ISettingsStore>();
        settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = Octopus.Core.Settings.TrayCloseActions.MinimizeToTray;
            s.Tray.CloseToTray = true;
        });
        tray.ForceIconAvailableForTesting = true;
        try
        {
            Assert.True(tray.HidesOnClose);

            // Simulates clicking the custom Windows/Linux caption X button (CaptionButtonsView.OnClose).
            window.RequestUserClose();
            await PumpUntil(() => !window.IsVisible);

            // Window is hidden to tray, NOT shut down: terminals remain running and the window can be shown again.
            Assert.All(terminals.Connections, c => Assert.False(c.IsEnded));
            window.Show();
            Assert.True(window.IsVisible);
        }
        finally
        {
            tray.ForceIconAvailableForTesting = false;
            window.Close();
        }
    }
}

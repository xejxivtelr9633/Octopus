using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Account;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Launcher;
using Octopus.App.Onboarding;
using Octopus.App.Plugins.Marketplace;
using Octopus.App.RunConfigs;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// The parts of the shell that most sessions never show are built on first use (<see cref="DeferredContent"/>): a hidden
/// control still costs its styles, resources and bindings, about 7 MB of managed memory at start-up for these.
/// </summary>
public class DeferredContentTests
{
    [AvaloniaFact]
    public void The_content_is_built_once_the_first_time_it_is_realized()
    {
        var built = 0;
        var realized = 0;
        var host = new DeferredContent
        {
            DataContext = "context",
            ContentTemplate = new FuncDataTemplate<object>((_, _) =>
            {
                built++;
                return new TextBlock();
            }),
        };
        host.Realized += (_, _) => realized++;
        var window = new Window { Content = host };
        window.Show();
        try
        {
            Assert.Null(host.Content);
            Assert.Equal(0, built);

            host.IsRealized = true;
            var content = Assert.IsType<TextBlock>(host.Content);
            Assert.Same(host, content.GetVisualParent());
            Assert.Equal("context", content.DataContext);

            // Turning the flag off and on again, or asking again, keeps the same content.
            host.IsRealized = false;
            host.IsRealized = true;
            Assert.Same(content, host.Realize());
            Assert.Equal(1, built);
            Assert.Equal(1, realized);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void A_template_set_after_the_flag_still_builds()
    {
        var host = new DeferredContent { IsRealized = true };
        Assert.Null(host.Content);

        host.ContentTemplate = new FuncDataTemplate<object>((_, _) => new Border());

        Assert.IsType<Border>(host.Content);
    }

    [AvaloniaFact, FreshApp]
    public void The_shell_builds_its_rarely_shown_parts_only_when_they_open()
    {
        // With a project the setup guide does not open by itself.
        AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-deferred-").FullName);
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var shell = window.GetVisualDescendants().OfType<ShellView>().Single();
            var model = Assert.IsType<ShellViewModel>(shell.DataContext);
            var built = shell.GetLogicalDescendants().ToList();
            Assert.Empty(built.OfType<OnboardingView>());
            Assert.Empty(built.OfType<PluginMarketplaceWorkspaceView>());
            Assert.Empty(built.OfType<PluginMarketplaceSidebarView>());
            Assert.Empty(built.OfType<BotPanelView>());
            Assert.Empty(built.OfType<BotRightPanelView>());
            Assert.Empty(built.OfType<BotGroupRightPanelView>());
            Assert.Empty(built.OfType<AccountSignInOverlay>());
            Assert.Empty(built.OfType<LauncherMenu>());
            Assert.Empty(built.OfType<RunConfigsView>());
            Assert.Empty(built.OfType<DeviceSwitcherView>());

            model.Onboarding!.Open();
            Dispatcher.UIThread.RunJobs();

            var guide = Assert.Single(window.GetVisualDescendants().OfType<OnboardingView>());
            Assert.Same(model.Onboarding, guide.DataContext);
            Assert.True(guide.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }
}

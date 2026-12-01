using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.Core.Plugins;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ThemeLifecycleTests
{
    [AvaloniaFact]
    public void Disposing_the_host_clears_theme_state_and_cancels_pending_theme_notifications()
    {
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Dark));
        var themes = AppHost.Get<PluginThemes>();
        themes.Register("test.lifecycle", "custom", JsonNode.Parse("""{"colors":{"Accent":"#642CC2","AccentForeground":"#FFFFFF"}}"""), "Lifecycle");
        themes.Choose(ThemeAppearance.Dark, "test.lifecycle/custom");
        themes.Apply();
        Assert.NotNull(PluginThemes.ActiveComposed);
        var notifications = 0;
        void Changed(object? sender, EventArgs args) => notifications++;
        PluginThemes.ActiveEffectsChanged += Changed;
        try
        {
            // Register/Choose/Apply left queued work. Reset must cancel it, unsubscribe the manager
            // and clear composed values before another isolated app or host can read them.
            AppHost.Reset();
            var next = AppHost.Get<PluginThemes>();
            // Drain old callbacks after a new host has reused the same manager. No disposed
            // host may notify it; live appearance changes can also synchronize corner geometry.
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, notifications);
            Assert.Null(PluginThemes.ActiveComposed);
            Assert.Null(PluginThemes.CurrentEffects);

            ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));
            Dispatcher.UIThread.RunJobs();
            Assert.True(notifications > 0);
            notifications = 0;
            next.Apply();
            Dispatcher.UIThread.RunJobs();
            Assert.True(notifications > 0);
            notifications = 0;
            AppHost.Reset();
            ArcTheme.Apply(b => b.Appearance(ArcAppearance.Dark));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, notifications);
            Assert.Null(PluginThemes.ActiveComposed);
        }
        finally { PluginThemes.ActiveEffectsChanged -= Changed; }
    }
}

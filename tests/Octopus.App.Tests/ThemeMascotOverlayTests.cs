using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.Core.Plugins;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Storage;
using SkiaSharp;
using SkiaSharp.Skottie;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ThemeMascotOverlayTests
{
    [Fact]
    public void Native_skottie_renders_original_fixture_and_ignores_external_images()
    {
        using var builder = Animation.CreateBuilder();
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "floating-circle.json"));
        using var data = SKData.CreateCopy(System.Text.Encoding.UTF8.GetBytes(json));
        using var animation = builder.Build(data);
        Assert.NotNull(animation);
        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        animation.SeekFrameTime(0);
        animation.Render(canvas, SKRect.Create(100, 100));
        var start = bitmap.GetPixel(50, 80);
        canvas.Clear(SKColors.Transparent);
        animation.SeekFrameTime(1);
        animation.Render(canvas, SKRect.Create(100, 100));
        Assert.True(start.Alpha > 0);
        Assert.Equal(0, bitmap.GetPixel(50, 80).Alpha);
        // An image asset cannot cause a file or network lookup without a resource provider.
        var images = JsonNode.Parse(json)!;
        images["assets"] = JsonNode.Parse("""[{"id":"missing","w":10,"h":10,"u":"https://invalid.example/","p":"image.png"}]""");
        var imageLayer = images["layers"]![0]!.DeepClone();
        imageLayer["ty"] = 2;
        imageLayer["ind"] = 2;
        imageLayer["refId"] = "missing";
        imageLayer.AsObject().Remove("shapes");
        images["layers"]!.AsArray().Add(imageLayer);
        using var imageData = SKData.CreateCopy(System.Text.Encoding.UTF8.GetBytes(images.ToJsonString()));
        using var withImages = builder.Build(imageData);
        Assert.NotNull(withImages);
        canvas.Clear(SKColors.Transparent);
        withImages.SeekFrameTime(0);
        withImages.Render(canvas, SKRect.Create(100, 100));
        Assert.True(bitmap.GetPixel(50, 62).Alpha > 0);
    }

    private static (PluginThemes Themes, string Directory) InstallTheme()
    {
        PluginThemes.UpdateWindowGlassRuntime(false, true, false, false);
        var paths = AppHost.Get<PluginPaths>();
        const string id = "test.mascot";
        var directory = paths.PackageDirectoryOf(id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), """
            {"schema":1,"id":"test.mascot","name":"Mascot test","version":"1.0.0","engines":{"api":0},
             "contributes":{"themes":[{"id":"test.mascot.pet","label":"Pet","appearance":"light","path":"theme.json"}]}}
            """);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "floating-circle.json"), Path.Combine(directory, "pet.json"));
        void WriteTheme(double idle) => File.WriteAllText(Path.Combine(directory, "theme.json"),
            """{"effects":{"mascot":{"lottie":"pet.json","idleSpeed":SPEED}}}""".Replace("SPEED", idle.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        WriteTheme(0.6);
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord { Enabled = true, Source = PluginSource.File, Version = "1.0.0" });
        AppHost.Get<IPluginCatalog>().Refresh();
        var package = AppHost.Get<IPluginCatalog>().Find(id);
        Assert.NotNull(package);
        Assert.True(package.Status == PluginStatus.Enabled, string.Join("; ", package.Issues.Select(i => i.Message)));
        var themes = AppHost.Get<PluginThemes>();
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));
        themes.Choose(ThemeAppearance.Light, "test.mascot/test.mascot.pet");
        themes.Apply();
        return (themes, directory);
    }

    [AvaloniaFact]
    public void Theme_changes_visibility_detach_and_zero_speed_stop_the_timer()
    {
        var (themes, directory) = InstallTheme();
        var overlay = new ThemeMascotOverlay();
        var panel = new Panel { Children = { overlay } };
        var window = new Window { Width = 400, Height = 200, Content = panel };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(PluginThemes.CurrentMascotAsset);
        Assert.True(overlay.IsTimerRunning);
        Assert.False(overlay.IsHitTestVisible);
        panel.IsVisible = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(overlay.IsTimerRunning);
        panel.IsVisible = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(overlay.IsTimerRunning);
        window.Content = null;
        Assert.False(overlay.IsTimerRunning);
        window.Content = panel;
        Assert.True(overlay.IsTimerRunning);
        File.WriteAllText(Path.Combine(directory, "theme.json"), """{"effects":{"mascot":{"lottie":"pet.json","idleSpeed":0}}}""");
        themes.Apply();
        Assert.False(overlay.IsTimerRunning);
        overlay.IsAgentWorking = true;
        Assert.True(overlay.IsTimerRunning);
        themes.Choose(ThemeAppearance.Light, null);
        themes.Apply();
        Assert.False(overlay.IsTimerRunning);
        Assert.Null(PluginThemes.CurrentMascotAsset);
        window.Close();
    }

    [AvaloniaFact]
    public void Reduced_motion_stops_animation_and_resuming_motion_restarts_it()
    {
        InstallTheme();
        var overlay = new ThemeMascotOverlay();
        var window = new Window { Width = 400, Height = 200, Content = overlay };
        window.Show();
        try
        {
            Frames.Pump();
            Assert.True(overlay.IsTimerRunning);
            PluginThemes.UpdateWindowGlassRuntime(false, true, false, true);
            Assert.False(overlay.IsTimerRunning);
            overlay.IsAgentWorking = true;
            Assert.False(overlay.IsTimerRunning);
            PluginThemes.UpdateWindowGlassRuntime(false, true, false, false);
            Assert.True(overlay.IsTimerRunning);
        }
        finally
        {
            window.Close();
            PluginThemes.UpdateWindowGlassRuntime(false, true, false, false);
            Assert.False(overlay.IsTimerRunning);
        }
    }

    [AvaloniaFact]
    public async Task Real_composer_binding_tracks_a_turn_and_removes_mascot_on_theme_switch()
    {
        var (themes, _) = InstallTheme();
        var done = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = session => session.PromptHandler = (_, _, _, ct) => done.Task.WaitAsync(ct);
        AppHost.Get<ISettingsStore>().Update(settings => settings.Agents.DefaultSurface = AgentSurface.Gui);
        var project = AppHost.Get<IProjectService>().AddProject(Path.GetTempPath(), "Mascot rendering test");
        var item = AppHost.Get<IItemOpener>().OpenAgent("opencode")!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 720, Content = view };
        window.Show();
        try
        {
            Assert.True(Frames.Until(() => vm.State == AgentGuiState.Ready));
            var overlay = Assert.Single(view.GetVisualDescendants().OfType<ThemeMascotOverlay>());
            Assert.True(overlay.IsTimerRunning);
            Assert.False(overlay.IsAgentWorking);
            var evidence = Environment.GetEnvironmentVariable("OCTOPUS_MASCOT_EVIDENCE");
            void Save(string name)
            {
                if (string.IsNullOrEmpty(evidence)) return;
                Directory.CreateDirectory(evidence);
                Frames.Save(window, Path.Combine(evidence, name));
            }
            Save("idle-headless.png");
            vm.InputText = "Exercise the working animation";
            var send = vm.SendPromptAsync();
            Assert.True(Frames.Until(() => overlay.IsAgentWorking));
            Save("working-headless.png");
            themes.Choose(ThemeAppearance.Light, null);
            themes.Apply();
            Assert.False(overlay.IsTimerRunning);
            Assert.Null(PluginThemes.CurrentMascotAsset);
            Save("no-mascot-headless.png");
            done.SetResult(new AcpPromptResult { StopReason = "end_turn" });
            await send;
        }
        finally
        {
            done.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            window.Close();
            await view.CloseAsync();
            vm.Dispose();
        }
    }

}

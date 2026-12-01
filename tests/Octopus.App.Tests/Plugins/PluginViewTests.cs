using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Services;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using Xunit;

namespace Octopus.App.Tests.Plugins;

/// <summary>The app side of plugins: the renderer, a plugin view tab end to end, indicators and color themes.</summary>
public sealed class PluginViewTests
{
    private sealed class RecordingSink : IUiEventSink
    {
        public List<(string Handler, string Args)> Fired { get; } = [];
        public List<string> Commands { get; } = [];
        public void Fire(string handlerId, JsonArray args) => Fired.Add((handlerId, args.ToJsonString()));
        public void ExecuteCommand(string commandId, JsonArray args) => Commands.Add(commandId);
        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }

    private static JsonObject Tree(string text, string? key = null) => JsonNode.Parse($$"""
        { "t": "Column", "p": { "gap": 2 }, "c": [
          { "t": "Text", "p": { "value": "{{text}}" } },
          { "t": "Input", "k": "{{key ?? "name"}}", "p": { "value": "start", "onChange": { "$h": "r/1:onChange" } } },
          { "t": "Button", "p": { "label": "Go", "onClick": { "$h": "r/2:onClick" } } },
          { "t": "Mystery", "p": {} }
        ] }
        """)!.AsObject();

    [AvaloniaFact]
    public void Renderer_KeepsControlsAcrossRenders_AndRoutesEvents()
    {
        var sink = new RecordingSink();
        var renderer = new UiRenderer(sink);
        var first = renderer.Render(Tree("one"), null);
        var window = new Window { Content = first };
        window.Show();
        var input = first.GetLogicalDescendants().OfType<Input>().Single();
        input.Text = "typed";

        var second = renderer.Render(Tree("two"), first);
        Frames.Pump();
        // Same control: the typing survives a re-render whose value did not change rev (design 05 §2).
        Assert.Same(first, second);
        Assert.Same(input, second.GetLogicalDescendants().OfType<Input>().Single());
        Assert.Equal("typed", input.Text);
        Assert.Contains(second.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "two");

        second.GetLogicalDescendants().OfType<TKCode.Arc.Button>().Single(b => Equals(b.Content, "Go"))
            .RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Assert.Contains(sink.Fired, f => f.Handler == "r/2:onClick");
        // An unknown component shows a placeholder instead of failing the whole view.
        Assert.Contains(second.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text?.Contains("Mystery") == true);
        window.Close();
    }

    [AvaloniaFact]
    public void Renderer_ANewKey_GivesANewControl()
    {
        var renderer = new UiRenderer(new RecordingSink());
        var first = renderer.Render(Tree("one", key: "a"), null);
        var input = first.GetLogicalDescendants().OfType<Input>().Single();
        var second = renderer.Render(Tree("one", key: "b"), first);
        Assert.NotSame(input, second.GetLogicalDescendants().OfType<Input>().Single());
    }

    private static JsonObject Node(string json) => JsonNode.Parse(json)!.AsObject();

    [AvaloniaFact]
    public void Renderer_DoesNotApplyUnchangedProperties_Again()
    {
        var renderer = new UiRenderer(new RecordingSink());
        var first = renderer.Render(Node("""{ "t": "Link", "p": { "label": "Docs" } }"""), null);
        var window = new Window { Content = first };
        window.Show();
        // The link builds its label on each update: the same label object means the update was skipped.
        var label = ((TKCode.Arc.Button)first).Content;
        renderer.Render(Node("""{ "t": "Link", "p": { "label": "Docs" } }"""), first);
        Assert.Same(label, ((TKCode.Arc.Button)first).Content);
        renderer.Render(Node("""{ "t": "Link", "p": { "label": "Help" } }"""), first);
        Assert.Equal("Help", Assert.IsType<TextBlock>(((TKCode.Arc.Button)first).Content).Text);
        window.Close();
    }

    [AvaloniaFact]
    public void Renderer_KeepsTokenBindingsThatStay_AndReleasesTheOthers()
    {
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));
        var renderer = new UiRenderer(new RecordingSink());
        var column = (Border)renderer.Render(Node("""{ "t": "Column", "p": { "background": "surface" }, "c": [ { "t": "Text", "p": { "value": "a", "variant": "mono", "color": "accent" } } ] }"""), null);
        var window = new Window { Content = column };
        window.Show();
        Frames.Pump();
        var text = column.GetLogicalDescendants().OfType<SelectableTextBlock>().Single();
        Assert.NotNull(column.Background);
        Assert.True(text.IsSet(TextBlock.FontFamilyProperty));
        var accent = text.Foreground;

        // Another value, same tokens: the bindings stay and still give the token's value.
        renderer.Render(Node("""{ "t": "Column", "p": { "background": "surface", "gap": 1 }, "c": [ { "t": "Text", "p": { "value": "b", "variant": "mono", "color": "accent" } } ] }"""), column);
        Frames.Pump();
        Assert.Equal("b", text.Text);
        Assert.Equal(accent, text.Foreground);

        // Tokens no longer asked for are released: no background, the default font, another color.
        renderer.Render(Node("""{ "t": "Column", "p": {}, "c": [ { "t": "Text", "p": { "value": "b", "color": "danger" } } ] }"""), column);
        Frames.Pump();
        Assert.Null(column.Background);
        Assert.False(text.IsSet(TextBlock.FontFamilyProperty));
        Assert.Equal(Token(ArcDesignTokenKind.Danger), (text.Foreground as Avalonia.Media.ISolidColorBrush)?.Color);
        window.Close();
    }

    [AvaloniaFact]
    public void Renderer_LeavesGridDefinitionsAlone_WhenTheyDoNotChange()
    {
        var renderer = new UiRenderer(new RecordingSink());
        var column = (Border)renderer.Render(Node("""{ "t": "Column", "c": [ { "t": "Text", "p": { "value": "a" } }, { "t": "Text", "p": { "value": "b" } } ] }"""), null);
        var grid = (Grid)column.Child!;
        var row = grid.RowDefinitions[0];
        renderer.Render(Node("""{ "t": "Column", "c": [ { "t": "Text", "p": { "value": "c" } }, { "t": "Text", "p": { "value": "d" } } ] }"""), column);
        Assert.Same(row, grid.RowDefinitions[0]);
        renderer.Render(Node("""{ "t": "Column", "c": [ { "t": "Text", "p": { "value": "c", "grow": 1 } }, { "t": "Text", "p": { "value": "d" } } ] }"""), column);
        Assert.Equal(new GridLength(1, GridUnitType.Star), grid.RowDefinitions[0].Height);
    }

    [AvaloniaFact]
    public void Split_KeepsDraggedSizesAndPanes_UntilItsShapeChanges()
    {
        var renderer = new UiRenderer(new RecordingSink());
        const string two = """{ "t": "Split", "c": [ { "t": "Text", "p": { "value": "%1" } }, { "t": "Text", "p": { "value": "%2" } } ] }""";
        var split = (Grid)renderer.Render(Node(two.Replace("%1", "a").Replace("%2", "b")), null);
        var splitter = split.Children.OfType<GridSplitter>().Single();
        var pane = split.Children.OfType<SelectableTextBlock>().First();
        // As if the user dragged the splitter.
        split.ColumnDefinitions[0].Width = new GridLength(3, GridUnitType.Star);

        renderer.Render(Node(two.Replace("%1", "c").Replace("%2", "d")), split);
        Assert.Equal(new GridLength(3, GridUnitType.Star), split.ColumnDefinitions[0].Width);
        Assert.Same(splitter, split.Children.OfType<GridSplitter>().Single());
        Assert.Same(pane, split.Children.OfType<SelectableTextBlock>().First());
        Assert.Equal("c", pane.Text);

        // A pane of another type takes the old one's place.
        renderer.Render(Node("""{ "t": "Split", "c": [ { "t": "Text", "p": { "value": "c" } }, { "t": "Badge", "p": { "text": "x" } } ] }"""), split);
        Assert.Equal(3, split.Children.Count);
        Assert.Equal(2, Grid.GetColumn(split.Children.OfType<Badge>().Single()));

        // A third pane lays the split out again.
        renderer.Render(Node("""{ "t": "Split", "c": [ { "t": "Text" }, { "t": "Text" }, { "t": "Text" } ] }"""), split);
        Assert.Equal(5, split.ColumnDefinitions.Count);
        Assert.Equal(2, split.Children.OfType<GridSplitter>().Count());
    }

    [AvaloniaFact]
    public void Progress_Height_SizesTheTrackWithoutClipping()
    {
        var renderer = new UiRenderer(new RecordingSink());
        var progress = (Progress)renderer.Render(Node("""{ "t": "Progress", "p": { "value": 0.25, "height": 4 } }"""), null);
        var window = new Window { Width = 300, Height = 100, Content = new StackPanel { Children = { progress } } };
        window.Show();
        Frames.Pump();

        var track = progress.GetVisualDescendants().OfType<Control>().Single(c => c.Name == Progress.TrackPart);
        Assert.True(double.IsNaN(progress.Height));
        Assert.Equal(4, track.Bounds.Height);
        Assert.Equal(4, progress.Bounds.Height);

        // Removing height restores Arc's default track height (7px) instead of staying clipped at 4px.
        renderer.Render(Node("""{ "t": "Progress", "p": { "value": 0.25 } }"""), progress);
        Frames.Pump();
        Assert.Equal(7, track.Bounds.Height);
        Assert.Equal(7, progress.Bounds.Height);

        // With a label, numeric height thins only the track so the label above it is not clipped.
        renderer.Render(Node("""{ "t": "Progress", "p": { "value": 0.25, "label": "5h", "height": 4 } }"""), progress);
        Frames.Pump();
        Assert.Equal(4, track.Bounds.Height);
        Assert.True(progress.Bounds.Height > track.Bounds.Height);
        window.Close();
    }

    private sealed class RecordingSurface : IPluginSurface
    {
        public List<JsonNode?> Trees { get; } = [];
        public void Update(JsonNode? tree) => Trees.Add(tree);
    }

    [AvaloniaFact]
    public void Workbench_RendersOnlyTheLatestTree_WhenSeveralWait()
    {
        var workbench = AppHost.Get<PluginWorkbench>();
        var surface = new RecordingSurface();
        workbench.Attach("test.coalesce", "v1", surface);
        try
        {
            workbench.PostTree("test.coalesce", "v1", Node("""{ "n": 1 }"""));
            workbench.PostTree("test.coalesce", "v1", Node("""{ "n": 2 }"""));
            workbench.PostTree("test.coalesce", "v1", Node("""{ "n": 3 }"""));
            Frames.Pump();
            Assert.Equal(["""{"n":3}"""], surface.Trees.Select(t => t!.ToJsonString()));

            // Once that render ran, a new tree gets a render of its own.
            workbench.PostTree("test.coalesce", "v1", Node("""{ "n": 4 }"""));
            Frames.Pump();
            Assert.Equal(2, surface.Trees.Count);
        }
        finally
        {
            workbench.Detach("test.coalesce", "v1", surface);
        }
    }

    private const string CounterPlugin = """
        import { commands, indicators, ui, views } from 'octopus';
        export function activate(ctx) {
          let count = 0;
          ctx.subscriptions.push(views.register('test.counter.main', {
            open: view => ({
              render: () => ui.column({ gap: 2 }, [
                ui.text(`count ${count}`),
                ui.button({ label: 'Add', onClick: () => { count++; view.invalidate(); view.setTitle(`Counter ${count}`); } }),
              ]),
              getState: () => ({ count }),
            }),
          }));
          const indicator = indicators.create('test.counter.status');
          indicator.update({ text: 'ready', level: 'warning' });
          ctx.subscriptions.push(indicator);
        }
        """;

    private static async Task<(PluginManager Manager, Project Project)> InstallAsync(string id, string main, string contributes)
    {
        var paths = AppHost.Get<PluginPaths>();
        var directory = paths.PackageDirectoryOf(id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            { "schema": 1, "id": "{{id}}", "name": "{{id}}", "version": "1.0.0", "engines": { "api": 0 }, "main": "main.js",
              "contributes": {{contributes}} }
            """);
        File.WriteAllText(Path.Combine(directory, "main.js"), main);
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord { Enabled = true, Source = PluginSource.File, Version = "1.0.0" });
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        return (manager, project);
    }

    [AvaloniaFact]
    public async Task ViewTab_Opens_Renders_HandlesClicks_AndKeepsItsState()
    {
        var (manager, project) = await InstallAsync("test.counter", CounterPlugin, """
            { "views": [ { "id": "test.counter.main", "title": "Counter", "launcher": true, "singleton": "project" } ],
              "indicators": [ { "id": "test.counter.status", "title": "Status" } ] }
            """);
        var workbench = AppHost.Get<PluginWorkbench>();
        var (host, view) = workbench.FindView("test.counter.main")!.Value;
        var item = workbench.OpenView(host, view)!;
        // A project singleton: opening it again shows the same tab.
        Assert.Same(item, workbench.OpenView(host, view));
        Assert.Contains(workbench.LauncherViews, v => v.View.Id == "test.counter.main");

        var tab = new PluginViewTab(project, item, workbench, AppHost.Get<IProjectService>());
        var window = new Window { Content = tab, Width = 800, Height = 600 };
        window.Show();
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "count 0")), "The view did not render.");

        tab.GetLogicalDescendants().OfType<TKCode.Arc.Button>().Single(b => Equals(b.Content, "Add"))
            .RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "count 1")), "The click did not re-render.");
        Assert.True(Frames.Until(() => item.Title == "Counter 1"), "setTitle did not reach the tab.");

        // The indicator the plugin created is in the strip with its text.
        var indicators = AppHost.Get<PluginIndicators>();
        Assert.True(Frames.Until(() => indicators.Items.Any(i => i.Id == "test.counter.status" && i.Text == "ready")));

        var close = tab.CloseAsync();
        Assert.True(Frames.Until(() => close.IsCompleted));
        await close;
        Assert.Equal("""{"count":1}""", item.ViewState);
        window.Close();
        _ = manager;
    }

    [AvaloniaFact]
    public async Task ViewTab_WithoutItsPlugin_SaysSo()
    {
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        await AppHost.Get<PluginManager>().StartAsync();
        var item = new ProjectItem { Kind = ProjectItemKind.Plugin, ViewId = "gone.view", Title = "Gone" };
        AppHost.Get<IProjectService>().AddItem(project, item);
        var tab = new PluginViewTab(project, item, AppHost.Get<PluginWorkbench>(), AppHost.Get<IProjectService>());
        var window = new Window { Content = tab };
        window.Show();
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<EmptyState>().Any()));
        window.Close();
    }

    [AvaloniaFact]
    public async Task Themes_ApplyTheChosenColors_AndRefuseUnreadableOnes()
    {
        var (_, _) = await InstallAsync("test.theme", "export function activate() {}", """
            { "themes": [
                { "id": "test.theme.red", "label": "Red", "appearance": "light", "path": "red.json" },
                { "id": "test.theme.bad", "label": "Bad", "appearance": "light", "path": "bad.json" } ] }
            """);
        var directory = AppHost.Get<PluginPaths>().PackageDirectoryOf("test.theme");
        File.WriteAllText(Path.Combine(directory, "red.json"), """{ "schema": 1, "colors": { "Background": "#fff0f0", "Surface": "#ffe0e0" } }""");
        File.WriteAllText(Path.Combine(directory, "bad.json"), """{ "schema": 1, "colors": { "Foreground": "#fefefe", "Background": "#ffffff" } }""");
        AppHost.Get<Octopus.Plugins.Catalog.IPluginCatalog>().Refresh();
        var themes = AppHost.Get<PluginThemes>();
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));

        themes.Choose(ThemeAppearance.Light, "test.theme/test.theme.red");
        themes.Apply();
        Assert.Null(themes.Problem);
        Assert.Equal(Avalonia.Media.Color.Parse("#fff0f0"), Token(ArcDesignTokenKind.Background));

        themes.Choose(ThemeAppearance.Light, "test.theme/test.theme.bad");
        themes.Apply();
        Assert.NotNull(themes.Problem);
        // Refused: the previous colors stay.
        Assert.Equal(Avalonia.Media.Color.Parse("#fff0f0"), Token(ArcDesignTokenKind.Background));

        themes.Choose(ThemeAppearance.Light, null);
        themes.Apply();
        Assert.NotEqual(Avalonia.Media.Color.Parse("#fff0f0"), Token(ArcDesignTokenKind.Background));
    }

    [AvaloniaFact]
    public async Task Themes_ApplyLiquidGlass_ConvertsAlphaHex_AndSyncsTerminalOpacity()
    {
        var (_, _) = await InstallAsync("test.glass", "export function activate() {}", """
            { "themes": [
                { "id": "test.glass.light", "label": "Glass Light", "appearance": "light", "path": "glass-light.json" } ] }
            """);
        var directory = AppHost.Get<PluginPaths>().PackageDirectoryOf("test.glass");
        File.WriteAllText(Path.Combine(directory, "glass-light.json"), """
            {
              "schema": 1,
              "appearance": "light",
              "corners": 0.95,
              "colors": { "Background": "#F8FAFED9", "Surface": "#FFFFFFCC", "Foreground": "#1D1D1F" },
              "workbench": {
                "window.background": "#00000000",
                "sideBar.background": "#FFFFFF54",
                "workspace.background": "#FFFFFF66",
                "capsule.background": "#FFFFFF24",
                "input.background": "#FFFFFF20",
                "settings.background": "#FFFFFF70"
              },
              "chrome": {
                "layout": "floating-islands",
                "islandMargin": 8,
                "islandRadius": 16,
                "composerRadius": 20
              },
              "effects": {
                "glass": {
                  "backdrop": "vibrancy",
                  "material": "liquid",
                  "tintOpacity": 0.58,
                  "workspaceOpacity": 0.80,
                  "terminalOpacity": 0.90,
                  "specularRim": { "enabled": true, "intensity": 0.78, "pointerFollow": true }
                }
              }
            }
            """);
        AppHost.Get<Octopus.Plugins.Catalog.IPluginCatalog>().Refresh();
        var themes = AppHost.Get<PluginThemes>();
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));

        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: true, windowActive: true, reduceTransparency: false, reduceMotion: false);
        themes.Choose(ThemeAppearance.Light, "test.glass/test.glass.light");
        themes.Apply();
        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: false, windowActive: true, reduceTransparency: false, reduceMotion: false);
        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: true, windowActive: true, reduceTransparency: false, reduceMotion: false);
        Assert.Null(themes.Problem);
        Assert.Equal(Avalonia.Media.Color.FromArgb(0xD9, 0xF8, 0xFA, 0xFE), Token(ArcDesignTokenKind.Background));
        Assert.NotNull(PluginThemes.CurrentGlass);
        Assert.Equal(0.90, Octopus.Terminal.Avalonia.TerminalPalettes.BackgroundOpacityFor(dark: false), 3);
        Assert.Equal(Avalonia.Media.Color.FromArgb(0, 0, 0, 0), ThemeResource("OctopusThemeWindowBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0x54, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeSideBarBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeWorkspaceBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeCapsuleBackground"));
        Assert.Equal(new Avalonia.CornerRadius(16), Avalonia.Application.Current!.Resources["OctopusThemeIslandCornerRadius"]);
        Assert.Equal(new Avalonia.CornerRadius(20), Avalonia.Application.Current!.Resources["OctopusThemeComposerCornerRadius"]);
        var expectedTopInset = OperatingSystem.IsMacOS() ? 0 : 8;
        Assert.Equal(new Avalonia.Thickness(0, expectedTopInset, 14, 0), Avalonia.Application.Current!.Resources["OctopusThemeTopRightMargin"]);
        Assert.Equal(new Avalonia.Thickness(8, expectedTopInset, 0, 0), Avalonia.Application.Current!.Resources["OctopusThemeCollapsedLeadMargin"]);

        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: false, windowActive: true, reduceTransparency: false, reduceMotion: false);
        Assert.Equal(Avalonia.Media.Color.FromArgb(0x94, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeSideBarBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeWorkspaceBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeCapsuleBackground"));

        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: false, windowActive: true, reduceTransparency: true, reduceMotion: false);
        Assert.Equal(Avalonia.Media.Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeInputBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeSettingsBackground"));

        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: false, windowActive: true, reduceTransparency: false, reduceMotion: false);
        themes.Choose(ThemeAppearance.Light, null);
        themes.Apply();
        Assert.Null(PluginThemes.CurrentGlass);
        Assert.Equal(1.0, Octopus.Terminal.Avalonia.TerminalPalettes.BackgroundOpacityFor(dark: false), 3);
        Assert.Equal(new Avalonia.CornerRadius(0), Avalonia.Application.Current!.Resources["OctopusThemeIslandCornerRadius"]);
        Assert.Equal(new Avalonia.CornerRadius(10), Avalonia.Application.Current!.Resources["OctopusThemeComposerCornerRadius"]);
    }

    [AvaloniaFact]
    public async Task PluginsPage_RendersProposalBCards_AndSkillDialogView()
    {
        var json = """
        {
          "total": 2,
          "page": 1,
          "pageSize": 24,
          "items": [
            {
              "plugin": {
                "id": "cowork.device-login",
                "publisherSlug": "cowork",
                "publisherName": "CoWork",
                "publisherVerified": false,
                "name": "CoWork Device Login",
                "localizedNameZh": "CoWork 设备登录",
                "description": "Device login",
                "localizedDescriptionZh": "通过设备码登录一键配置客户端。",
                "category": "agent",
                "tags": ["auth", "cli"],
                "downloads": 1248,
                "featured": true,
                "latestVersion": "1.0.2",
                "updatedAt": "2026-11-25T00:00:00Z"
              },
              "latest": {
                "pluginId": "cowork.device-login",
                "version": "1.0.2",
                "apiVersion": 0,
                "permissions": ["net.hosts", "secrets"],
                "riskLevel": "high",
                "packageSize": 47104,
                "sha256": "abc",
                "downloadUrl": "https://example.test/cowork.octoplugin",
                "reviewStatus": "approved",
                "submittedAt": "2026-11-25T00:00:00Z",
                "publishedAt": "2026-11-25T00:00:00Z"
              }
            },
            {
              "plugin": {
                "id": "octopus.server-monitor",
                "publisherSlug": "octopus",
                "publisherName": "Octopus",
                "publisherVerified": true,
                "name": "Server Monitor",
                "localizedNameZh": "服务器监控",
                "description": "Live monitor",
                "localizedDescriptionZh": "实时监控服务器指标。",
                "category": "utility",
                "tags": ["monitor"],
                "icon": "lucide:activity",
                "downloads": 3890,
                "featured": true,
                "latestVersion": "1.0.0",
                "updatedAt": "2026-11-25T00:00:00Z"
              },
              "latest": {
                "pluginId": "octopus.server-monitor",
                "version": "1.0.0",
                "apiVersion": 0,
                "permissions": [],
                "riskLevel": "low",
                "packageSize": 38912,
                "sha256": "def",
                "downloadUrl": "https://example.test/monitor.octoplugin",
                "reviewStatus": "approved",
                "submittedAt": "2026-11-25T00:00:00Z",
                "publishedAt": "2026-11-25T00:00:00Z"
              }
            }
          ]
        }
        """;

        using var http = new System.Net.Http.HttpClient(new StubMarketHandler(json));
        var vm = new Octopus.App.Plugins.Settings.PluginsSettingsViewModel(
            AppHost.Get<Octopus.Plugins.Catalog.IPluginCatalog>(),
            AppHost.Get<IPluginStateStore>(),
            AppHost.Get<PluginManager>(),
            AppHost.Get<Octopus.Plugins.Packages.PluginInstaller>(),
            AppHost.Get<PluginPaths>(),
            AppHost.Get<IWindowAccessor>(),
            AppHost.Get<PluginThemes>(),
            AppHost.Get<Octopus.Plugins.Runtime.Modules.PluginConfigStore>(),
            new Octopus.Plugins.Marketplace.PluginMarketplaceClient(http),
            AppHost.Get<Octopus.Plugins.Skills.PluginSkillInstaller>(),
            AppHost.Get<ISettingsStore>(),
            AppHost.Get<IProjectService>());

        var page = new Octopus.App.Plugins.Settings.PluginsPageView { DataContext = vm };
        var window = new Window { Width = 960, Height = 720, Content = page };
        window.Show();
        Frames.Pump();

        // Top segmented control has only Installed & Marketplace (Authoring Skill is now a standalone modal button).
        var tabControl = page.GetLogicalDescendants().OfType<SegmentedControl>().First();
        Assert.Equal(2, tabControl.Items.Count);

        vm.ActiveTab = "marketplace";
        await vm.RefreshMarketplaceCommand.ExecuteAsync(null);
        Frames.Pump();

        Assert.Equal(2, vm.MarketItems.Count);
        Assert.Equal(2, vm.FeaturedMarketItems.Count);
        Assert.True(vm.ShowFeaturedSection);

        // Filtering narrows items and hides Featured banner while filtering.
        vm.MarketCategory = "agent";
        Frames.Pump();
        Assert.Single(vm.MarketItems);
        Assert.False(vm.ShowFeaturedSection);
        vm.ResetMarketFiltersCommand.Execute(null);
        Assert.Equal(2, vm.MarketItems.Count);
        Assert.True(vm.ShowFeaturedSection);

        // Verify Skill modal view and Detail modal view instantiate & bind cleanly.
        var skillView = new Octopus.App.Plugins.Settings.PluginSkillDialogView { DataContext = vm };
        window.Content = skillView;
        Frames.Pump();
        Assert.Equal(4, vm.SelectedSkillTargetCount);
        vm.SkillTargets[0].IsSelected = false;
        Assert.Equal(3, vm.SelectedSkillTargetCount);

        var detailView = new Octopus.App.Plugins.Settings.MarketplacePluginDetailView { DataContext = vm.MarketItems[0] };
        window.Content = detailView;
        Frames.Pump();

        window.Close();
        vm.Dispose();
    }

    [AvaloniaFact]
    public async Task PluginRowView_ConstrainsLongDescriptionWithinSummaryColumn()
    {
        var paths = AppHost.Get<PluginPaths>();
        var dir = paths.PackageDirectoryOf("test.longdesc");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), """
            {
              "schema": 1,
              "id": "test.longdesc",
              "name": "主题集",
              "description": "经典开发者主题（Catppuccin Mocha/Latte、Tokyo Night/Day、Dracula、Nord、Gruvbox Dark、Rosé Pine Dawn），完整覆盖界面、终端 ANSI 16 色、代码高亮与语义配色。",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js"
            }
            """);
        File.WriteAllText(Path.Combine(dir, "main.js"), "export function activate() {}");
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins["test.longdesc"] = new PluginRecord { Enabled = false, Source = PluginSource.File, Version = "1.0.0" });
        AppHost.Get<Octopus.Plugins.Catalog.IPluginCatalog>().Refresh();

        using var http = new System.Net.Http.HttpClient(new StubMarketHandler("""{"total":0,"page":1,"pageSize":24,"items":[]}"""));
        var vm = new Octopus.App.Plugins.Settings.PluginsSettingsViewModel(
            AppHost.Get<Octopus.Plugins.Catalog.IPluginCatalog>(),
            AppHost.Get<IPluginStateStore>(),
            AppHost.Get<PluginManager>(),
            AppHost.Get<Octopus.Plugins.Packages.PluginInstaller>(),
            paths,
            AppHost.Get<IWindowAccessor>(),
            AppHost.Get<PluginThemes>(),
            AppHost.Get<Octopus.Plugins.Runtime.Modules.PluginConfigStore>(),
            new Octopus.Plugins.Marketplace.PluginMarketplaceClient(http),
            AppHost.Get<Octopus.Plugins.Skills.PluginSkillInstaller>(),
            AppHost.Get<ISettingsStore>(),
            AppHost.Get<IProjectService>());

        var rowVm = Assert.Single(vm.Installed, r => r.Id == "test.longdesc");
        var rowView = new Octopus.App.Plugins.Settings.PluginRowView { DataContext = rowVm };
        var window = new Window { Width = 760, Height = 200, Content = rowView };
        window.Show();
        Frames.Pump();

        var summaryButton = rowView.GetVisualDescendants().OfType<Avalonia.Controls.Button>().First(b => b.Classes.Contains("row"));
        var toggle = rowView.GetVisualDescendants().OfType<SegmentedControl>().First();
        var innerGrid = Assert.IsType<Grid>(summaryButton.Content);

        Assert.True(summaryButton.Bounds.Width > 0);
        Assert.True(innerGrid.Bounds.X >= 0, $"Inner summary grid shifted left off-bounds: X={innerGrid.Bounds.X}");
        Assert.True(innerGrid.Bounds.Width <= summaryButton.Bounds.Width + 0.5, $"Inner summary grid overflowed summary button: {innerGrid.Bounds.Width} > {summaryButton.Bounds.Width}");
        Assert.True(summaryButton.Bounds.Right <= toggle.Bounds.X + 0.5, $"Summary button overlapped enable toggle: {summaryButton.Bounds.Right} > {toggle.Bounds.X}");

        window.Close();
        vm.Dispose();
        await Task.CompletedTask;
    }

    [AvaloniaTheory]
    [InlineData(ArcAppearance.Light)]
    [InlineData(ArcAppearance.Dark)]
    public void MarketplaceSidebar_IconContainer_UsesSurfaceInsteadOfControlFill(ArcAppearance appearance)
    {
        ArcTheme.Apply(b => b.Appearance(appearance).Accent(ArcAccentPreset.Neutral));
        Octopus.App.Appearance.WorkbenchThemeResources.Apply(Application.Current, null);
        Frames.Pump();

        Assert.Equal(Token(ArcDesignTokenKind.Surface), ThemeResource("OctopusThemeInputBackground"));
        Assert.NotEqual(Token(ArcDesignTokenKind.ControlFill), ThemeResource("OctopusThemeInputBackground"));

        var marketplace = AppHost.Get<Octopus.App.Plugins.Marketplace.PluginMarketplaceViewModel>();
        var dummyEntry = new Octopus.Plugins.Marketplace.MarketplaceCatalogEntry(
            new Octopus.Plugins.Marketplace.MarketplacePluginSummary(
                Id: "test.sidebar.icon",
                PublisherSlug: "octopus",
                PublisherName: "Octopus",
                PublisherVerified: true,
                Name: "Sidebar Icon Test",
                LocalizedNameZh: null,
                Description: "Verifies icon container contrast",
                LocalizedDescriptionZh: null,
                Category: "utility",
                Tags: [],
                Icon: "zap",
                Homepage: null,
                License: "MIT",
                Downloads: 10,
                Featured: false,
                LatestVersion: "1.0.0",
                UpdatedAt: DateTime.UtcNow),
            new Octopus.Plugins.Marketplace.MarketplacePluginVersion(
                PluginId: "test.sidebar.icon",
                Version: "1.0.0",
                ApiVersion: 0,
                OctopusRange: null,
                Permissions: [],
                RiskLevel: "low",
                PackageSize: 1024,
                Sha256: new string('a', 64),
                DownloadUrl: "https://octoterm.si/plugins/test.sidebar.icon.zip",
                ReviewStatus: "approved",
                Changelog: null,
                SubmissionNotes: null,
                SubmittedAt: DateTime.UtcNow,
                PublishedAt: DateTime.UtcNow));
        var marketRow = new Octopus.App.Plugins.Settings.MarketplacePluginRowViewModel(dummyEntry, installedVersion: null, localIconBitmap: null);
        marketplace.Plugins.MarketItems.Add(marketRow);
        var sidebar = new Octopus.App.Plugins.Marketplace.PluginMarketplaceSidebarView { DataContext = marketplace };
        var window = new Window { Width = 320, Height = 640, Content = sidebar };
        window.Show();
        Frames.Pump();
        try
        {
            var iconContainers = sidebar.GetVisualDescendants()
                .OfType<Avalonia.Controls.Button>()
                .Where(b => b.Classes.Contains("ext-sidebar-row"))
                .Select(row => row.GetVisualDescendants().OfType<Border>()
                    .First(b => Math.Abs(b.Width - 28) < 0.1 && Math.Abs(b.Height - 28) < 0.1))
                .ToList();

            Assert.NotEmpty(iconContainers);
            var expectedBg = Token(ArcDesignTokenKind.Surface);
            var expectedBorder = Token(ArcDesignTokenKind.BorderSubtle);
            var expectedIconFg = Token(ArcDesignTokenKind.AccentStrong);
            Assert.NotEqual(expectedBg, expectedIconFg);

            foreach (var box in iconContainers)
            {
                var bg = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(box.Background).Color;
                var border = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(box.BorderBrush).Color;
                var icon = box.GetVisualDescendants().OfType<TKCode.Arc.Icons.Lucide.LucideIcon>().Single();
                var fg = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(icon.Foreground).Color;
                Assert.Equal(expectedBg, bg);
                Assert.Equal(expectedBorder, border);
                Assert.Equal(expectedIconFg, fg);
                Assert.NotEqual(bg, fg);
            }
        }
        finally
        {
            window.Close();
            marketplace.Plugins.MarketItems.Remove(marketRow);
            Octopus.App.Appearance.WorkbenchThemeResources.Apply(Application.Current, null);
        }
    }

    private sealed class StubMarketHandler(string json) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
    }

    private static Avalonia.Media.Color? Token(ArcDesignTokenKind kind)
    {
        Application.Current!.TryGetResource(ArcDesignTokens.Key(kind), Application.Current.ActualThemeVariant, out var value);
        return value switch
        {
            Avalonia.Media.ISolidColorBrush brush => brush.Color,
            Avalonia.Media.Color color => color,
            _ => null,
        };
    }

    private static Avalonia.Media.Color? ThemeResource(string key) =>
        ((Avalonia.Media.ISolidColorBrush)Application.Current!.Resources[key]!).Color;
}

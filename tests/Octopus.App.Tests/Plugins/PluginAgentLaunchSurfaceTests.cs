using Avalonia.Headless.XUnit;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Terminals;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Plugins;

/// <summary>Real plugin-host coverage for explicit local agent surface launches.</summary>
public sealed class PluginAgentLaunchSurfaceTests
{
    private static string LaunchMain(string body) => $$"""
        import { agents } from 'octopus';
        export async function activate() {
          const supported = typeof agents.launchOnSurface === 'function';
          console.log('capability:' + supported);
        {{body}}
        }
        """;

    private static async Task<(PluginManager Manager, PluginHost Host)> InstallLaunchingPluginAsync(
        string id,
        string body,
        bool grantLaunch = true)
    {
        var paths = AppHost.Get<PluginPaths>();
        var directory = paths.PackageDirectoryOf(id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            { "schema": 1, "id": "{{id}}", "name": "{{id}}", "version": "1.0.0", "engines": { "api": 0 }, "main": "main.js", "activation": ["onStartup"],
              "permissions": { "agents": { "launch": true } } }
            """);
        File.WriteAllText(Path.Combine(directory, "main.js"), LaunchMain(body));
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
            Grants = grantLaunch ? new Dictionary<string, string> { ["agents.launch"] = "granted" } : [],
        });
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var host = manager.Find(id) ?? throw new InvalidOperationException($"The plugin {id} did not start.");
        return (manager, host);
    }

    private static Project LocalProject()
    {
        var directory = Directory.CreateTempSubdirectory("octopus-launch-surface-").FullName;
        return AppHost.Get<IProjectService>().AddProject(directory);
    }

    private static string LogText(PluginHost host) => string.Join('\n', host.Log.Select(e => e.Text));

    [AvaloniaFact]
    public async Task LaunchOnSurface_Gui_CreatesRealAcpGuiItemWithModelEffortAndPrompt()
    {
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Terminal);
        Assert.IsType<ItemOpener>(AppHost.Get<IItemOpener>());
        Assert.Contains(AppHost.Get<PluginManager>().Router.Modules, module => module is WorkbenchModule);
        var project = LocalProject();
        const string body = """
          if (!supported) {
            const legacyId = await agents.launch('claude', { surface: 'gui', model: 'opus', effort: 'high', prompt: 'surface proof' });
            console.log('legacy:' + legacyId);
          } else {
            try {
              const itemId = await agents.launchOnSurface('claude', { surface: 'gui', model: 'opus', effort: 'high', prompt: 'surface proof' });
              console.log('launched:' + itemId);
            } catch (e) {
              console.log('error:' + e.code + ':' + e.message);
            }
          }
          """;

        var (_, host) = await InstallLaunchingPluginAsync("test.launchsurface.gui", body);

        var item = Assert.Single(project.Items);
        Assert.Equal(ProjectItemKind.Agent, item.Kind);
        Assert.Equal(AgentSurface.Gui, item.Surface);
        Assert.Equal(AgentSurface.Gui, item.Launch?.Surface);
        Assert.Equal("opus", item.Launch?.Model);
        Assert.Equal("high", item.Launch?.Effort);
        Assert.Equal("surface proof", item.Launch?.Prompt);
        Assert.Contains("capability:true", LogText(host));
        Assert.Contains("launched:" + item.Id, LogText(host));

        var registry = AppHost.Get<ITabContentRegistry>();
        Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        await registry.ReleaseAsync(item.Id);
    }

    [AvaloniaFact]
    public async Task LaunchOnSurface_Terminal_CreatesRealTerminalItemEvenWhenGuiIsDefault()
    {
        var project = LocalProject();
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        const string body = """
          if (!supported) {
            console.log('error:MissingApi');
          } else {
            try {
              const itemId = await agents.launchOnSurface('claude', { surface: 'terminal', model: 'sonnet', prompt: 'terminal proof' });
              console.log('launched:' + itemId);
            } catch (e) {
              console.log('error:' + e.code + ':' + e.message);
            }
          }
          """;

        var (_, host) = await InstallLaunchingPluginAsync("test.launchsurface.terminal", body);

        var item = Assert.Single(project.Items);
        Assert.Equal(AgentSurface.Terminal, item.Surface);
        Assert.Equal(AgentSurface.Terminal, item.Launch?.Surface);
        Assert.Equal("sonnet", item.Launch?.Model);
        Assert.Equal("terminal proof", item.Launch?.Prompt);
        Assert.Contains("launched:" + item.Id, LogText(host));

        var registry = AppHost.Get<ITabContentRegistry>();
        Assert.IsType<TerminalTabView>(registry.GetOrCreate(project, item));
        await registry.ReleaseAsync(item.Id);
    }

    [AvaloniaFact]
    public async Task OrdinaryLaunch_IgnoresUnexpectedSurfaceAndKeepsDefaultSurfaceAndExistingOptions()
    {
        var project = LocalProject();
        const string body = """
          try {
            const itemId = await agents.launch('claude', { surface: 'gui', model: 'opus', effort: 'high', prompt: 'ordinary proof' });
            console.log('ordinary:' + itemId);
          } catch (e) {
            console.log('error:' + e.code + ':' + e.message);
          }
          """;

        var (_, host) = await InstallLaunchingPluginAsync("test.launchsurface.ordinary", body);

        var item = Assert.Single(project.Items);
        Assert.Equal(AgentSurface.Terminal, item.Surface);
        Assert.Null(item.Launch?.Surface);
        Assert.Equal("opus", item.Launch?.Model);
        Assert.Equal("high", item.Launch?.Effort);
        Assert.Equal("ordinary proof", item.Launch?.Prompt);
        Assert.Contains("ordinary:" + item.Id, LogText(host));
    }

    [AvaloniaFact]
    public async Task LaunchOnSurface_RejectsInvalidSurfaceBeforeCreatingAnItem()
    {
        var project = LocalProject();
        const string body = """
          if (!supported) {
            console.log('error:MissingApi');
          } else {
            try {
              await agents.launchOnSurface('claude', { surface: 'window', model: 'opus' });
              console.log('unexpected-launch');
            } catch (e) {
              console.log('error:' + e.code + ':' + e.message);
            }
          }
          """;

        var (_, host) = await InstallLaunchingPluginAsync("test.launchsurface.invalid", body);

        Assert.Empty(project.Items);
        Assert.Contains("error:InvalidArgument:\"surface\" must be \"gui\" or \"terminal\".", LogText(host));
        Assert.DoesNotContain("unexpected-launch", LogText(host));
    }

    [AvaloniaFact]
    public async Task LaunchOnSurface_RejectsGuiForAgentWithoutAcpBeforeCreatingAnItem()
    {
        var project = LocalProject();
        const string body = """
          if (!supported) {
            console.log('error:MissingApi');
          } else {
            try {
              await agents.launchOnSurface('aider', { surface: 'gui' });
              console.log('unexpected-launch');
            } catch (e) {
              console.log('error:' + e.code + ':' + e.message);
            }
          }
          """;

        var (_, host) = await InstallLaunchingPluginAsync("test.launchsurface.noacp", body);

        Assert.Empty(project.Items);
        Assert.Contains("error:Unsupported", LogText(host));
        Assert.DoesNotContain("unexpected-launch", LogText(host));
    }

    [AvaloniaFact]
    public async Task LaunchOnSurface_RejectsGuiInLocalSandboxWithoutAcpStdioBeforeCreatingAnItem()
    {
        var project = LocalProject();
        const string profileId = "apple-container-test";
        AppHost.Get<ISandboxStore>().Update(d =>
        {
            d.Profiles.Add(new SandboxProfile { Id = profileId, Name = "Apple Container", ProviderKind = SandboxProviderKind.AppleContainer });
            d.DefaultProfileId = profileId;
        });
        AppHost.Get<IProjectService>().SetProjectSandbox(project.Id, new ProjectSandboxConfig { Enabled = true, ProfileId = profileId });
        const string body = """
          if (!supported) {
            console.log('error:MissingApi');
          } else {
            try {
              await agents.launchOnSurface('claude', { surface: 'gui', model: 'opus' });
              console.log('unexpected-launch');
            } catch (e) {
              console.log('error:' + e.code + ':' + e.message);
            }
          }
          """;

        var (_, host) = await InstallLaunchingPluginAsync("test.launchsurface.sandboxgui", body);

        Assert.Empty(project.Items);
        Assert.Contains("error:Unsupported", LogText(host));
        Assert.DoesNotContain("unexpected-launch", LogText(host));
    }

    [AvaloniaFact]
    public async Task LaunchOnSurface_RefusesSshProjectWithoutCreatingAnItem()
    {
        var project = AppHost.Get<IProjectService>().AddProject("/srv/project", sshHost: "prod");
        const string body = """
          if (!supported) {
            console.log('error:MissingApi');
          } else {
            try {
              await agents.launchOnSurface('claude', { surface: 'terminal', model: 'opus' });
              console.log('unexpected-launch');
            } catch (e) {
              console.log('error:' + e.code + ':' + e.message);
            }
          }
          """;

        var (_, host) = await InstallLaunchingPluginAsync("test.launchsurface.ssh", body);

        Assert.Empty(project.Items);
        Assert.Contains("error:Unsupported", LogText(host));
        Assert.DoesNotContain("unexpected-launch", LogText(host));
    }

    [AvaloniaFact]
    public async Task LaunchOnSurface_RefusesRemoteProjectWithoutCreatingAnItem()
    {
        var project = AppHost.Get<IProjectService>().AddRemoteProject("peer-1", "remote-project-1", "/srv/project", "Remote");
        const string body = """
          if (!supported) {
            console.log('error:MissingApi');
          } else {
            try {
              await agents.launchOnSurface('claude', { surface: 'gui', model: 'opus' });
              console.log('unexpected-launch');
            } catch (e) {
              console.log('error:' + e.code + ':' + e.message);
            }
          }
          """;

        var (_, host) = await InstallLaunchingPluginAsync("test.launchsurface.remote", body);

        Assert.Empty(project.Items);
        Assert.Contains("error:Unsupported", LogText(host));
        Assert.DoesNotContain("unexpected-launch", LogText(host));
    }

    [AvaloniaFact]
    public async Task LaunchOnSurface_UsesExistingAgentsLaunchPermission()
    {
        var project = LocalProject();
        const string body = """
          if (!supported) {
            console.log('error:MissingApi');
          } else {
            try {
              await agents.launchOnSurface('claude', { surface: 'terminal' });
              console.log('unexpected-launch');
            } catch (e) {
              console.log('error:' + e.code + ':' + e.message);
            }
          }
          """;

        var (_, host) = await InstallLaunchingPluginAsync("test.launchsurface.denied", body, grantLaunch: false);

        Assert.Empty(project.Items);
        Assert.Contains("error:PermissionDenied", LogText(host));
        Assert.DoesNotContain("unexpected-launch", LogText(host));
    }
}

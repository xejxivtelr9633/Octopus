using System.Text.Json;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Shipping-path cases from the C4 CLI review: legacy user files and profile command replacements.</summary>
public sealed class CollabCliMcpCompatibilityTests
{
    private static string WriteLegacyUserDefinition(IAgentCatalog catalog, IAppPaths paths, string id)
    {
        var builtIn = catalog.Find(id)!;
        var clone = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(builtIn, AgentJsonContext.Default.AgentDefinition),
            AgentJsonContext.Default.AgentDefinition)!;
        clone.Name = $"Personal {builtIn.Name}";
        clone.CliMcp = null;

        var directory = Directory.CreateDirectory(Path.Combine(paths.DataDirectory, "agents"));
        var file = Path.Combine(directory.FullName, $"{id}.json");
        File.WriteAllText(file, JsonSerializer.Serialize(clone, AgentJsonContext.Default.AgentDefinition));
        catalog.Reload();
        return file;
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("claude")]
    [InlineData("codex")]
    public void Legacy_name_only_user_definition_keeps_its_private_attachment(string id)
    {
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var userFile = WriteLegacyUserDefinition(catalog, paths, id);
        var projectDir = Directory.CreateTempSubdirectory("octopus-legacy-").FullName;
        var forwarderDir = Directory.CreateTempSubdirectory("octopus-legacy-fwd-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var definition = catalog.Find(id)!;
            Assert.True(definition.IsCustom);
            Assert.Null(definition.CliMcp);

            var forwarder = Path.Combine(forwarderDir, "octopus-signal");
            File.WriteAllText(forwarder, "");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(projectDir);
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = id, Title = id, Surface = AgentSurface.Terminal };
            projects.AddItem(project, item);

            var server = AppHost.Get<CollabMcpServer>();
            Assert.True(server.Start());

            using var launch = AppHost.Get<IItemLaunchService>().PlanLaunch(project, item, allowResume: false, leaseId: $"legacy-{id}");
            var line = string.Join(" ", launch.Spec.Arguments);
            if (id == "claude")
            {
                Assert.Contains("--mcp-config", line, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("mcp_servers.octopus_collab.command=", line, StringComparison.Ordinal);
                Assert.Contains("mcp_servers.octopus_collab.env_vars=", line, StringComparison.Ordinal);
            }

            var token = launch.Spec.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.False(string.IsNullOrWhiteSpace(token));
            Assert.Equal(1, server.GetActiveLeaseCount(item.Id));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { File.Delete(userFile); } catch (IOException) { }
            catalog.Reload();
            try { Directory.Delete(projectDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(forwarderDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Recognized_command_spellings_attach_and_a_custom_declaration_works()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-spelling-").FullName;
        try
        {
            var forwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(forwarder, "");

            var claudeItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude" };
            var claude = injector.Plan(catalog.Find("claude")!, claudeItem, forwarder, "/opt/homebrew/bin/claude");
            Assert.NotNull(claude);
            Assert.Equal("--mcp-config", claude!.Arguments[0]);

            var codexItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Codex" };
            var codex = injector.Plan(catalog.Find("codex")!, codexItem, forwarder, @"C:\Users\me\AppData\Roaming\npm\codex.cmd");
            Assert.NotNull(codex);
            Assert.Contains(codex!.Arguments, a => a.Contains("mcp_servers.octopus_collab.command=", StringComparison.Ordinal));

            var custom = new AgentDefinition
            {
                Id = "custom-claude",
                Name = "Custom Claude",
                Detect = new AgentDetect { Executables = ["my-claude"] },
                CliMcp = new AgentCliMcpCapability { Mode = AgentCliMcpModes.ClaudeConfig },
            };
            var customItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = custom.Id, Title = "Custom Claude" };
            var customAttach = injector.Plan(custom, customItem, forwarder, "my-claude");
            Assert.NotNull(customAttach);
            Assert.Equal("--mcp-config", customAttach!.Arguments[0]);

            injector.CleanupItem(claudeItem.Id);
            injector.CleanupItem(codexItem.Id);
            injector.CleanupItem(customItem.Id);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Missing_unrelated_and_explicitly_disabled_routes_do_not_lease()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var paths = AppHost.Get<IAppPaths>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-disabled-").FullName;
        try
        {
            var forwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(forwarder, "");

            var claude = catalog.Find("claude")!;
            var claudeItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude" };
            var cursorItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "cursor", Title = "Cursor" };

            Assert.Null(injector.Plan(claude, claudeItem, forwarder, null));
            Assert.Null(injector.Plan(claude, claudeItem, forwarder, "/usr/bin/true"));
            Assert.Null(injector.Plan(catalog.Find("cursor")!, cursorItem, forwarder, "/usr/bin/true"));
            Assert.Equal(0, server.GetActiveLeaseCount(claudeItem.Id));
            Assert.Equal(0, server.GetActiveLeaseCount(cursorItem.Id));

            var root = Path.Combine(paths.CacheDirectory, "collab-mcp");
            Assert.False(Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any());

            var unsupported = new AgentDefinition
            {
                Id = "claude",
                Name = "Claude with an explicit unsupported route",
                Detect = new AgentDetect { Executables = ["claude"] },
                CliMcp = new AgentCliMcpCapability { Mode = AgentCliMcpModes.Unsupported },
            };
            Assert.Null(injector.Plan(unsupported, claudeItem, forwarder, "claude"));

            var unknown = new AgentDefinition
            {
                Id = "claude",
                Name = "Claude with an unknown route",
                Detect = new AgentDetect { Executables = ["claude"] },
                CliMcp = new AgentCliMcpCapability { Mode = "claudeConfigV2" },
            };
            Assert.Null(injector.Plan(unknown, claudeItem, forwarder, "claude"));

            var changed = new AgentDefinition
            {
                Id = "claude",
                Name = "Claude with a changed executable",
                Detect = new AgentDetect { Executables = ["my-claude"] },
            };
            Assert.Null(injector.Plan(changed, claudeItem, forwarder, "my-claude"));
            Assert.Equal(0, server.GetActiveLeaseCount(claudeItem.Id));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("cursor")]
    [InlineData("claude")]
    [InlineData("codex")]
    public void Unrelated_profile_command_gets_no_lease_or_attachment(string id)
    {
        var paths = AppHost.Get<IAppPaths>();
        var projectDir = Directory.CreateTempSubdirectory("octopus-replaced-").FullName;
        var forwarderDir = Directory.CreateTempSubdirectory("octopus-replaced-fwd-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            AppHost.Get<ISettingsStore>().Current.Agents.Profiles[id] = new AgentProfile { Command = "/usr/bin/true" };

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(projectDir);
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = id, Title = id, Surface = AgentSurface.Terminal };
            projects.AddItem(project, item);

            var forwarder = Path.Combine(forwarderDir, "octopus-signal");
            File.WriteAllText(forwarder, "");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);

            var server = AppHost.Get<CollabMcpServer>();
            Assert.True(server.Start());

            using var launch = AppHost.Get<IItemLaunchService>().PlanLaunch(project, item, allowResume: false, leaseId: $"replaced-{id}");
            Assert.Contains("/usr/bin/true", string.Join(" ", launch.Spec.Arguments), StringComparison.Ordinal);
            Assert.False(launch.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            Assert.Equal(0, server.GetActiveLeaseCount(item.Id));

            var root = Path.Combine(paths.CacheDirectory, "collab-mcp");
            Assert.False(Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(projectDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(forwarderDir, recursive: true); } catch (IOException) { }
        }
    }
}

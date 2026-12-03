using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Plugins;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class PluginProjectsApiTests
{
    [AvaloniaFact, FreshApp]
    public async Task GroupsAndAppearanceFollowTheDesktopStoreAndNotifyPlugins()
    {
        var projects = AppHost.Get<IProjectService>();
        var local = projects.AddProject("/tmp/local", "API");
        var ungrouped = projects.AddProject("/tmp/ungrouped", "API tools", activate: false);
        var ssh = projects.AddProject("/srv/ssh-worker", "SSH Worker", sshHost: "prod", activate: false);
        var synced = projects.SyncRemoteHost(
            "host",
            [new RemoteProjectSnapshot("remote-id", "/srv/worker", "Worker", "#654321", "pixel:t-rex", null, null, "rg-1")],
            [new RemoteProjectGroupSnapshot("rg-1", "Host group", "#0EA5E9", false)]);
        var remote = synced.ProjectsByRemoteId["remote-id"];
        var remoteGroup = Assert.Single(projects.Groups, g => g.RemoteHost == "host" && g.RemoteId == "rg-1");
        var group = projects.AddGroup("Cross-device", [local.Id, ssh.Id]);
        var empty = projects.AddGroup("Empty");
        projects.SetGroupColor(empty.Id, null);
        projects.SetProjectAppearance(local.Id, "#123456", "BookOpen", "private-thumbnail.png");
        projects.SetProjectAppearance(ungrouped.Id, null, "data:image/png;base64,AAAA", null);
        projects.SetCurrent(local.Id);

        const string allowed = "test.projects-allowed";
        const string denied = "test.projects-denied";
        Install(allowed, true);
        Install(denied, false);
        var manager = AppHost.Get<PluginManager>();
        var ct = TestContext.Current.CancellationToken;
        await manager.StartAsync();

        async Task<JsonObject> Read(string plugin = allowed) =>
            (await manager.ExecuteCommandAsync($"{plugin}.read", cancellationToken: ct))!.AsObject();

        var initial = await Read();
        Assert.Equal("2.1.0", initial["engine"]!.GetValue<string>());
        Assert.Equal(local.Id, initial["current"]!["id"]!.GetValue<string>());
        Assert.False(initial["current"]!.AsObject().ContainsKey("icon"));
        var all = initial["projects"]!.AsArray();
        var localInfo = Find(all, local.Id);
        Assert.Equal("#123456", localInfo["color"]!.GetValue<string>());
        Assert.Equal("lucide:BookOpen", localInfo["icon"]!.GetValue<string>());
        Assert.False(localInfo.ContainsKey("image"));
        Assert.DoesNotContain("private-thumbnail.png", localInfo.ToJsonString(), StringComparison.Ordinal);
        var remoteInfo = Find(all, remote.Id);
        Assert.Equal("remote", remoteInfo["locationKind"]!.GetValue<string>());
        Assert.Equal("#654321", remoteInfo["color"]!.GetValue<string>());
        Assert.Equal("pixel:t-rex", remoteInfo["icon"]!.GetValue<string>());
        Assert.False(Find(all, ungrouped.Id).ContainsKey("icon"));

        var groups = initial["groups"]!.AsArray();
        Assert.Equal([remoteGroup.Id, group.Id, empty.Id], groups.Select(g => g!["id"]!.GetValue<string>()));
        Assert.Equal("Host group", groups[0]!["name"]!.GetValue<string>());
        Assert.Equal([remote.Id], Members(groups[0]!));
        Assert.Equal("Cross-device", groups[1]!["name"]!.GetValue<string>());
        Assert.Equal(group.Color, groups[1]!["color"]!.GetValue<string>());
        Assert.False(groups[1]!["mergeWorkspaces"]!.GetValue<bool>());
        Assert.Equal([local.Id, ssh.Id], Members(groups[1]!));
        Assert.Null(groups[2]!["color"]);
        Assert.Empty(Members(groups[2]!));
        Assert.Empty(initial["events"]!.AsArray());

        projects.SetExpandedGroup(group.Id);
        Assert.Empty((await Read())["events"]!.AsArray());
        projects.RenameGroup(group.Id, "Renamed");
        projects.SetGroupColor(group.Id, "#112233");
        projects.SetGroupMergeWorkspaces(group.Id, true);
        projects.MoveGroup(empty.Id, group.Id, after: false);
        projects.MoveProject(ssh.Id, local.Id, after: false);
        projects.MoveProjectToGroup(ungrouped.Id, group.Id);
        projects.SetProjectAppearance(local.Id, "#223344", null, "replacement.png");

        var updated = await Read();
        var updatedGroups = updated["groups"]!.AsArray();
        Assert.Equal([remoteGroup.Id, empty.Id, group.Id], updatedGroups.Select(g => g!["id"]!.GetValue<string>()));
        var changed = updatedGroups[2]!;
        Assert.Equal("Renamed", changed["name"]!.GetValue<string>());
        Assert.Equal("#112233", changed["color"]!.GetValue<string>());
        Assert.True(changed["mergeWorkspaces"]!.GetValue<bool>());
        Assert.Equal([ssh.Id, local.Id, ungrouped.Id], Members(changed));
        var events = updated["events"]!.AsArray();
        Assert.Equal(7, events.Count);
        var changedProject = Find(events[^1]!.AsArray(), local.Id);
        Assert.Equal("#223344", changedProject["color"]!.GetValue<string>());
        Assert.False(changedProject.ContainsKey("icon"));

        projects.RemoveProject(ungrouped.Id);
        var afterProjectRemoval = await Read();
        Assert.Equal([ssh.Id, local.Id], Members(afterProjectRemoval["groups"]![2]!));
        Assert.Single(afterProjectRemoval["events"]!.AsArray());

        projects.RemoveGroup(group.Id);
        var added = projects.AddGroup("Added after startup", [local.Id]);
        var afterRemoval = await Read();
        var finalGroups = afterRemoval["groups"]!.AsArray();
        Assert.Equal([remoteGroup.Id, empty.Id, added.Id], finalGroups.Select(g => g!["id"]!.GetValue<string>()));
        Assert.Equal([local.Id], Members(finalGroups[2]!));
        Assert.Equal(2, afterRemoval["events"]!.AsArray().Count);
        Assert.Equal(3, afterRemoval["projects"]!.AsArray().Count);

        var blocked = await Read(denied);
        Assert.Equal("PermissionDenied", blocked["groups"]!.GetValue<string>());
        Assert.Equal("PermissionDenied", blocked["projects"]!.GetValue<string>());
        Assert.Equal(local.Id, blocked["current"]!["id"]!.GetValue<string>());
        Assert.False(blocked["current"]!.AsObject().ContainsKey("icon"));
        Assert.Empty(blocked["events"]!.AsArray());
    }

    private static JsonObject Find(JsonArray projects, string id) =>
        projects.Single(p => p!["id"]!.GetValue<string>() == id)!.AsObject();

    private static IEnumerable<string> Members(JsonNode group) =>
        group["projectIds"]!.AsArray().Select(id => id!.GetValue<string>());

    private static void Install(string id, bool grantProjects)
    {
        var directory = AppHost.Get<PluginPaths>().PackageDirectoryOf(id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            {
              "schema": 1,
              "id": "{{id}}",
              "name": "{{id}}",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.1.0" },
              "main": "main.js",
              "activation": ["onStartup"],
              "permissions": { "projects": { "access": "read", "optional": true } },
              "contributes": { "commands": [{ "id": "{{id}}.read", "title": "Read projects" }] }
            }
            """);
        File.WriteAllText(Path.Combine(directory, "main.js"), $$"""
            import { commands, env, projects } from 'octopus';

            export function activate(ctx) {
              const events = [];
              const read = async fn => {
                try { return await fn(); } catch (e) { return e.code; }
              };
              ctx.subscriptions.push(projects.onDidChangeProjects(value => events.push(value)));
              ctx.subscriptions.push(commands.register('{{id}}.read', async () => ({
                engine: env.engineVersion,
                current: projects.current,
                projects: await read(projects.all),
                groups: await read(projects.groups),
                events: events.splice(0),
              })));
            }
            """);
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
            Grants = grantProjects ? new Dictionary<string, string> { ["projects"] = "read" } : [],
        });
    }
}

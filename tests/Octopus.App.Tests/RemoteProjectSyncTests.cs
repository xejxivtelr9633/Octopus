using System.Buffers.Binary;
using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Files;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Settings.Remote;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using SkiaSharp;
using TKCode.Arc.Icons.Lucide;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// End-to-end verification of remote host project, project group, and appearance/icon synchronization (issue #160):
/// initial snapshot sync on pairing/connect, live workspace notifications on group and appearance mutations,
/// cached custom PNG icon transfer without redundant fetches, multi-host/local namespace isolation,
/// disconnect/reconnect resilience, legacy host fallback, and bidirectional loop prevention.
/// </summary>
public class RemoteProjectSyncTests
{
    private sealed class TempAppPaths : IAppPaths, IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("octopus-remote-sync-").FullName;
        public string DataDirectory => Path.Combine(Root, "data");
        public string CacheDirectory => Path.Combine(Root, "cache");
        public string ProjectsFile => Path.Combine(DataDirectory, "projects.json");
        public string SettingsFile => Path.Combine(DataDirectory, "settings.json");

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }

    private sealed class CountingHostWorkspace(IHostWorkspace inner) : IHostWorkspace
    {
        private int _iconFetchCount;
        private int _listProjectsCount;

        public int IconFetchCount => Volatile.Read(ref _iconFetchCount);
        public int ListProjectsCount => Volatile.Read(ref _listProjectsCount);
        public Func<Func<Task<IReadOnlyList<ProjectMessage>>>, Task<IReadOnlyList<ProjectMessage>>>? OnListProjectsAsync { get; set; }
        public Func<string, Func<Task<IReadOnlyList<ItemMessage>>>, Task<IReadOnlyList<ItemMessage>>>? OnListItemsAsync { get; set; }
        public Func<string, Func<Task<ProjectIconMessage?>>, Task<ProjectIconMessage?>>? OnGetProjectIconAsync { get; set; }
        public Func<CreateProjectGroupMessage, Func<Task<ProjectGroupMessage>>, Task<ProjectGroupMessage>>? OnCreateProjectGroupAsync { get; set; }

        public HostInfoMessage Info => inner.Info;
        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync()
        {
            Interlocked.Increment(ref _listProjectsCount);
            return OnListProjectsAsync is { } hook ? hook(() => inner.ListProjectsAsync()) : inner.ListProjectsAsync();
        }
        public Task<IReadOnlyList<ProjectGroupMessage>> ListProjectGroupsAsync() => inner.ListProjectGroupsAsync();
        public Task<ProjectGroupMessage> CreateProjectGroupAsync(CreateProjectGroupMessage request) =>
            OnCreateProjectGroupAsync is { } hook ? hook(request, () => inner.CreateProjectGroupAsync(request)) : inner.CreateProjectGroupAsync(request);
        public Task<ProjectGroupMessage> UpdateProjectGroupAsync(UpdateProjectGroupMessage request) => inner.UpdateProjectGroupAsync(request);
        public Task DeleteProjectGroupAsync(string groupId) => inner.DeleteProjectGroupAsync(groupId);
        public Task SetProjectGroupAsync(string projectId, string? groupId) => inner.SetProjectGroupAsync(projectId, groupId);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => inner.CreateProjectAsync(request);
        public Task<ProjectIconMessage?> GetProjectIconAsync(string projectId)
        {
            Interlocked.Increment(ref _iconFetchCount);
            return OnGetProjectIconAsync is { } hook ? hook(projectId, () => inner.GetProjectIconAsync(projectId)) : inner.GetProjectIconAsync(projectId);
        }
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) =>
            OnListItemsAsync is { } hook ? hook(projectId, () => inner.ListItemsAsync(projectId)) : inner.ListItemsAsync(projectId);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => inner.CreateItemAsync(request);
        public Task RemoveItemAsync(string itemId) => inner.RemoveItemAsync(itemId);
        public Task RenameItemAsync(string itemId, string? title) => inner.RenameItemAsync(itemId, title);
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => inner.ListAgentsAsync();
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) =>
            inner.AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink);
        public Task RestartAsync(string itemId) => inner.RestartAsync(itemId);
        public Task<string> ResolveAsync(string path) => inner.ResolveAsync(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => inner.ListAsync(directory);
        public Task<bool> ExistsAsync(string path) => inner.ExistsAsync(path);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => inner.ReadAsync(path, offset, length);
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => inner.WriteAsync(path, upload, data, last);
        public Task CreateFileAsync(string path) => inner.CreateFileAsync(path);
        public Task CreateDirectoryAsync(string path) => inner.CreateDirectoryAsync(path);
        public Task RenameAsync(string path, string newPath) => inner.RenameAsync(path, newPath);
        public Task DeleteAsync(string path, bool isDirectory) => inner.DeleteAsync(path, isDirectory);
        public Task<IDisposable> WatchAsync(string folder, Action changed) => inner.WatchAsync(folder, changed);
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => inner.BrowseFolderAsync(request);
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => inner.BrowseCreateDirectoryAsync(request);
        public Task<string> GitAsync(string method, string arguments) => inner.GitAsync(method, arguments);
        public event Action? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public event Action<ItemMessage>? ItemChanged { add => inner.ItemChanged += value; remove => inner.ItemChanged -= value; }
    }

    private sealed class SimulatedHost : IAsyncDisposable
    {
        public TempAppPaths Paths { get; } = new();
        public DeviceIdentity Identity { get; } = DeviceIdentity.Create();
        public ProjectIconStore Icons { get; }
        public ProjectService Projects { get; }
        public TerminalSessionRegistry Sessions { get; } = new();
        public HostWorkspace InnerWorkspace { get; }
        public CountingHostWorkspace Workspace { get; }
        public RemoteHostService Service { get; }
        public string Name { get; }
        public bool Reachable { get; set; } = true;

        public SimulatedHost(string name = "Studio", HelloMessage? hello = null)
        {
            Name = name;
            Icons = new ProjectIconStore(Paths);
            Projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
            InnerWorkspace = new HostWorkspace(
                Projects,
                AppHost.Get<IItemLaunchService>(),
                AppHost.Get<ITerminalConnectionFactory>(),
                Sessions,
                AppHost.Get<ITabContentRegistry>(),
                AppHost.Get<IItemActivityService>(),
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IShellResolver>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
                AppHost.Get<Octopus.Git.IGitService>(),
                AppHost.Get<PathComparer>(),
                icons: Icons);
            Workspace = new CountingHostWorkspace(InnerWorkspace);
            Service = new RemoteHostService(
                Identity,
                () => new DeviceDescription(name, DeviceKind.Desktop),
                new PairedPeerStore(null),
                Workspace,
                hello ?? RemoteHostRuntime.Hello);
        }

        public Task<IMessageTransport> Dial(Uri address, CancellationToken cancellationToken)
        {
            if (!Reachable) throw new IOException("Connection refused.");
            var (device, host) = InMemoryTransport.CreatePair();
            _ = Service.ServeAsync(host);
            return Task.FromResult<IMessageTransport>(device);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            InnerWorkspace.Dispose();
            await Sessions.CloseAllAsync();
            Identity.Dispose();
            Paths.Dispose();
        }
    }

    private static string WriteSolidPng(SKColor color)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("octopus-sync-img-").FullName, "icon.png");
        using var bmp = new SKBitmap(128, 128);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(color);
        }
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private static async Task<T> Wait<T>(Task<T> task, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!task.IsCompleted && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        return await task;
    }

    private static Task Wait(Task task, int milliseconds = 8000) => Wait(task.ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }), milliseconds);

    private static async Task Until(Func<bool> done, string what, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!done() && Environment.TickCount64 < end)
        {
            Frames.Pump();
            await Task.Delay(5);
        }
        Assert.True(done(), what);
    }

    private static async Task<(RemoteHostsSettingsViewModel Page, string HostId)> PairViaSettingsAsync(SimulatedHost host, string address = "192.168.1.5")
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        runtime.Dial = host.Dial;
        var page = ActivatorUtilities.CreateInstance<RemoteHostsSettingsViewModel>(AppHost.Services);
        host.Service.OpenPairing(TimeSpan.FromMinutes(5));
        page.Target = address;
        page.PairCommand.Execute(null);
        await Until(() => host.Service.PairingRequests.Count == 1 && page.HasSas, "both sides show the SAS code");
        host.Service.PairingRequests[0].Allow();
        await Wait(page.Pairing);
        host.Service.ClosePairing();
        return (page, host.Identity.Id);
    }

    [AvaloniaFact, FreshApp]
    public async Task Pairing_immediately_syncs_existing_host_projects_groups_and_appearance_without_waiting_for_changes()
    {
        await using var host = new SimulatedHost("DesktopA");
        var alphaDir = Directory.CreateTempSubdirectory("octopus-host-alpha-").FullName;
        var betaDir = Directory.CreateTempSubdirectory("octopus-host-beta-").FullName;
        var gammaDir = Directory.CreateTempSubdirectory("octopus-host-gamma-").FullName;

        var alpha = host.Projects.AddProject(alphaDir, "Alpha");
        host.Projects.SetProjectAppearance(alpha.Id, "#10B981", "Rocket", null);
        host.Projects.AddItem(alpha, new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "pwsh" });

        var beta = host.Projects.AddProject(betaDir, "Beta");
        var betaPicture = await host.Icons.ImportAsync(beta.Id, WriteSolidPng(SKColors.Crimson));
        Assert.NotNull(betaPicture);
        host.Projects.SetProjectAppearance(beta.Id, "#0EA5E9", null, betaPicture);

        var gamma = host.Projects.AddProject(gammaDir, "Gamma");
        host.Projects.SetProjectAppearance(gamma.Id, "#F59E0B", "pixel:t-rex", null);

        var coreGroup = host.Projects.AddGroup("Core", [alpha.Id, gamma.Id]);
        host.Projects.SetGroupColor(coreGroup.Id, "#6366F1");
        host.Projects.SetGroupMergeWorkspaces(coreGroup.Id, true);

        // Pair from Desktop B's Remote Hosts page without making ANY subsequent change on Desktop A.
        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var projects = AppHost.Get<IProjectService>();
        var rail = AppHost.Get<ProjectRailViewModel>();
        var clientIcons = (ProjectIconStore)AppHost.Get<IProjectIconStore>();

        await Until(
            () => projects.Projects.Count(p => p.RemoteHost == hostId) == 3
                && projects.Groups.Any(g => g.RemoteHost == hostId && g.RemoteId == coreGroup.Id)
                && projects.Projects.FirstOrDefault(p => p.RemoteHost == hostId && p.RemoteId == beta.Id)?.Image is not null,
            "existing projects, groups, and custom picture sync immediately upon pairing");

        Assert.Equal("这里有 3 个项目", Assert.Single(page.Hosts).ProjectsText);

        var syncedGroup = Assert.Single(projects.Groups, g => g.RemoteHost == hostId);
        Assert.Equal((coreGroup.Id, "Core", "#6366F1", true), (syncedGroup.RemoteId, syncedGroup.Name, syncedGroup.Color, syncedGroup.MergeWorkspaces));

        var syncedAlpha = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == alpha.Id);
        Assert.Equal(("Alpha", alphaDir, "#10B981", "Rocket", syncedGroup.Id), (syncedAlpha.Name, syncedAlpha.Path, syncedAlpha.Color, syncedAlpha.Icon, syncedAlpha.GroupId));
        Assert.Single(syncedAlpha.Items, i => i.Title == "pwsh");

        var syncedBeta = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == beta.Id);
        Assert.Null(syncedBeta.GroupId);
        Assert.NotNull(syncedBeta.Image);
        Assert.True(clientIcons.Exists(syncedBeta.Image));

        var syncedGamma = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == gamma.Id);
        Assert.Equal(("#F59E0B", "pixel:t-rex", syncedGroup.Id), (syncedGamma.Color, syncedGamma.Icon, syncedGamma.GroupId));

        // Switch Desktop B's rail to Desktop A and verify chips, folder, icons, and custom picture bitmap.
        projects.SetActiveDevice(DeviceKeys.Remote(hostId));
        Assert.Equal(3, rail.Chips.Count);
        var betaChip = Assert.Single(rail.Entries.OfType<ProjectChipViewModel>());
        Assert.Equal(syncedBeta.Id, betaChip.Id);
        Assert.True(betaChip.HasImage);

        var folder = Assert.Single(rail.Entries.OfType<ProjectGroupViewModel>());
        Assert.Equal((syncedGroup.Id, "Core", "#6366F1", true), (folder.Id, folder.Name, folder.Color, folder.MergeWorkspaces));
        Assert.Equal([syncedAlpha.Id, syncedGamma.Id], folder.Chips.Select(c => c.Id));
        Assert.True(folder.Chips[0].ShowIcon);
        Assert.Equal(LucideIconKind.Rocket, folder.Chips[0].IconKind);
        Assert.Equal(Color.Parse("#10B981"), Assert.IsAssignableFrom<ISolidColorBrush>(folder.Chips[0].Background).Color);
        Assert.True(folder.Chips[1].ShowPixel);
        Assert.Equal("t-rex", folder.Chips[1].Pixel!.Name);
    }

    [AvaloniaFact, FreshApp]
    public async Task Host_group_create_update_move_and_delete_sync_live_via_workspace_notifications()
    {
        await using var host = new SimulatedHost("DesktopA");
        var p1 = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-g1-").FullName, "One");
        var p2 = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-g2-").FullName, "Two");

        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var projects = AppHost.Get<IProjectService>();
        var rail = AppHost.Get<ProjectRailViewModel>();

        // Local project should remain unaffected and never see remote groups.
        var local = projects.AddProject(Directory.CreateTempSubdirectory("octopus-local-").FullName, "LocalOnly");

        await Until(() => projects.Projects.Count(p => p.RemoteHost == hostId) == 2, "initial host projects synced");

        // 1. Create a brand-new empty group on the host -> triggers workspace/changed and appears on remote rail only.
        var createdGroup = host.Projects.AddGroup("Backend");
        await Until(() => projects.Groups.Any(g => g.RemoteHost == hostId && g.RemoteId == createdGroup.Id), "new empty host group synced");
        Assert.Empty(rail.Entries.OfType<ProjectGroupViewModel>()); // Still viewing Local device -> no leak.

        projects.SetActiveDevice(DeviceKeys.Remote(hostId));
        Assert.Single(rail.Entries.OfType<ProjectGroupViewModel>(), g => g.Name == "Backend");

        // 2. Move p1 into Backend on the host -> synced live.
        host.Projects.MoveProjectToGroup(p1.Id, createdGroup.Id);
        await Until(() =>
        {
            var g = projects.Groups.FirstOrDefault(x => x.RemoteHost == hostId && x.RemoteId == createdGroup.Id);
            var mp1 = projects.Projects.FirstOrDefault(x => x.RemoteHost == hostId && x.RemoteId == p1.Id);
            return g is not null && mp1?.GroupId == g.Id;
        }, "project moved into group synced live");
        var folder = Assert.Single(rail.Entries.OfType<ProjectGroupViewModel>());
        Assert.Single(folder.Chips, c => c.Name == "One");

        // 3. Rename, recolor, and toggle MergeWorkspaces on the host -> synced live.
        host.Projects.RenameGroup(createdGroup.Id, "Platform");
        host.Projects.SetGroupColor(createdGroup.Id, "#0EA5E9");
        host.Projects.SetGroupMergeWorkspaces(createdGroup.Id, true);
        await Until(() =>
        {
            var g = projects.Groups.FirstOrDefault(x => x.RemoteHost == hostId && x.RemoteId == createdGroup.Id);
            return g is { Name: "Platform", Color: "#0EA5E9", MergeWorkspaces: true };
        }, "group rename/color/mergeWorkspaces synced live");

        // 4. Move p1 out of the group on the host -> synced live.
        host.Projects.MoveProjectToGroup(p1.Id, null);
        await Until(() => projects.Projects.Single(x => x.RemoteHost == hostId && x.RemoteId == p1.Id).GroupId is null, "project ungrouped synced live");

        // 5. Delete the last group on the host -> synced live (empty Groups list removes mirrored group).
        host.Projects.RemoveGroup(createdGroup.Id);
        await Until(() => projects.Groups.All(g => g.RemoteHost != hostId), "deleted last host group removed on client");
        Assert.Empty(rail.Entries.OfType<ProjectGroupViewModel>());
        Assert.Equal(2, rail.Chips.Count);
        Assert.NotNull(projects.Projects.SingleOrDefault(p => p.Id == local.Id));
        Assert.Equal(p2.Name, projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == p2.Id).Name);
    }

    [AvaloniaFact, FreshApp]
    public async Task Host_appearance_changes_and_custom_icon_cache_reuse_sync_live()
    {
        await using var host = new SimulatedHost("DesktopA");
        var hostProj = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-appear-").FullName, "App");

        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var projects = AppHost.Get<IProjectService>();
        var rail = AppHost.Get<ProjectRailViewModel>();
        var clientIcons = (ProjectIconStore)AppHost.Get<IProjectIconStore>();

        await Until(() => projects.Projects.Any(p => p.RemoteHost == hostId && p.RemoteId == hostProj.Id), "project synced");
        projects.SetActiveDevice(DeviceKeys.Remote(hostId));
        Project Mirrored() => projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == hostProj.Id);

        // 1. Color + Lucide icon update.
        host.Projects.SetProjectAppearance(hostProj.Id, "#EF4444", "Flame", null);
        await Until(() => Mirrored() is { Color: "#EF4444", Icon: "Flame", Image: null }, "color and Lucide icon synced");
        Assert.Equal(LucideIconKind.Flame, Assert.Single(rail.Chips).IconKind);

        // 2. Pixel icon update.
        host.Projects.SetProjectAppearance(hostProj.Id, "#8B5CF6", "pixel:snail", null);
        await Until(() => Mirrored() is { Color: "#8B5CF6", Icon: "pixel:snail", Image: null }, "pixel icon synced");
        Assert.True(Assert.Single(rail.Chips).ShowPixel);

        // 3. Custom PNG picture A -> fetched once and cached locally.
        var picA = await host.Icons.ImportAsync(hostProj.Id, WriteSolidPng(SKColors.Crimson));
        Assert.NotNull(picA);
        host.Projects.SetProjectAppearance(hostProj.Id, "#8B5CF6", "pixel:snail", picA);
        await Until(() => Mirrored().Image is { Length: > 0 }, "custom picture A synced");
        var cachedA = Mirrored().Image!;
        Assert.True(clientIcons.Exists(cachedA));
        Assert.True(Assert.Single(rail.Chips).HasImage);
        Assert.Equal(1, host.Workspace.IconFetchCount);

        // Trigger an unrelated workspace change (group creation) -> cached picture A must NOT be re-fetched!
        var group = host.Projects.AddGroup("TriggerResync");
        await Until(() => projects.Groups.Any(g => g.RemoteHost == hostId && g.RemoteId == group.Id), "unrelated resync completed");
        Assert.Equal(1, host.Workspace.IconFetchCount);
        Assert.Equal(cachedA, Mirrored().Image);

        // 4. Replace picture A with picture B -> picture B fetched, old cached picture A pruned from disk.
        var picB = await host.Icons.ImportAsync(hostProj.Id, WriteSolidPng(SKColors.RoyalBlue));
        Assert.NotNull(picB);
        host.Projects.SetProjectAppearance(hostProj.Id, "#8B5CF6", "pixel:snail", picB);
        await Until(() => Mirrored().Image is { Length: > 0 } current && current != cachedA, "custom picture B synced");
        var cachedB = Mirrored().Image!;
        Assert.True(clientIcons.Exists(cachedB));
        await Until(() => !clientIcons.Exists(cachedA), "stale cached picture A is pruned");
        Assert.Equal(2, host.Workspace.IconFetchCount);

        // 5. Clear custom picture -> falls back to icon and prunes cached picture B.
        host.Projects.SetProjectAppearance(hostProj.Id, "#14B8A6", "Rocket", null);
        await Until(() => Mirrored() is { Image: null, Color: "#14B8A6", Icon: "Rocket" }, "clearing picture synced");
        await Until(() => !clientIcons.Exists(cachedB), "cleared cached picture B is pruned");
        var chip = Assert.Single(rail.Chips);
        Assert.False(chip.HasImage);
        Assert.True(chip.ShowIcon);
        Assert.Equal(LucideIconKind.Rocket, chip.IconKind);
    }

    [AvaloniaFact, FreshApp]
    public async Task Reconcile_isolates_local_and_multiple_remote_hosts_without_overwriting_same_name_or_path()
    {
        await using var hostA = new SimulatedHost("HostA");
        await using var hostB = new SimulatedHost("HostB");
        var sharedDir = Directory.CreateTempSubdirectory("octopus-shared-path-").FullName;

        // Identical project name, path, and group name across Local, HostA, and HostB.
        var projects = AppHost.Get<IProjectService>();
        var rail = AppHost.Get<ProjectRailViewModel>();
        var localProj = projects.AddProject(sharedDir, "Octopus");
        projects.SetProjectAppearance(localProj.Id, "#EF4444", "Heart", null);
        var localGroup = projects.AddGroup("Work", [localProj.Id]);

        var projA = hostA.Projects.AddProject(sharedDir, "Octopus");
        hostA.Projects.SetProjectAppearance(projA.Id, "#10B981", "Rocket", null);
        var groupA = hostA.Projects.AddGroup("Work", [projA.Id]);

        var projB = hostB.Projects.AddProject(sharedDir, "Octopus");
        hostB.Projects.SetProjectAppearance(projB.Id, "#0EA5E9", "Flame", null);
        var groupB = hostB.Projects.AddGroup("Work", [projB.Id]);

        // Route dials by host address to hostA or hostB.
        var runtime = AppHost.Get<RemoteClientRuntime>();
        runtime.Dial = (uri, ct) => uri.Host == "192.168.1.10" ? hostA.Dial(uri, ct) : hostB.Dial(uri, ct);

        using var page = ActivatorUtilities.CreateInstance<RemoteHostsSettingsViewModel>(AppHost.Services);
        async Task<string> PairHost(SimulatedHost h, string ip)
        {
            h.Service.OpenPairing(TimeSpan.FromMinutes(5));
            page.Target = ip;
            page.PairCommand.Execute(null);
            await Until(() => h.Service.PairingRequests.Count == 1 && page.HasSas, $"SAS for {h.Name}");
            h.Service.PairingRequests[0].Allow();
            await Wait(page.Pairing);
            h.Service.ClosePairing();
            return h.Identity.Id;
        }

        var idA = await PairHost(hostA, "192.168.1.10");
        var idB = await PairHost(hostB, "192.168.1.20");

        await Until(
            () => projects.Projects.Any(p => p.RemoteHost == idA)
                && projects.Projects.Any(p => p.RemoteHost == idB),
            "both remote hosts synced");

        // All three "Octopus" projects and all three "Work" groups coexist without collisions or overwrites.
        Assert.Equal(3, projects.Projects.Count);
        Assert.Equal(3, projects.Groups.Count);
        Assert.Equal(("#EF4444", "Heart", localGroup.Id), (localProj.Color, localProj.Icon, localProj.GroupId));

        var mirrorA = projects.Projects.Single(p => p.RemoteHost == idA);
        var mirrorB = projects.Projects.Single(p => p.RemoteHost == idB);
        var mirrorGroupA = projects.Groups.Single(g => g.RemoteHost == idA);
        var mirrorGroupB = projects.Groups.Single(g => g.RemoteHost == idB);

        Assert.NotEqual(localProj.Id, mirrorA.Id);
        Assert.NotEqual(mirrorA.Id, mirrorB.Id);
        Assert.NotEqual(localGroup.Id, mirrorGroupA.Id);
        Assert.NotEqual(mirrorGroupA.Id, mirrorGroupB.Id);
        Assert.Equal(("#10B981", "Rocket", mirrorGroupA.Id), (mirrorA.Color, mirrorA.Icon, mirrorA.GroupId));
        Assert.Equal(("#0EA5E9", "Flame", mirrorGroupB.Id), (mirrorB.Color, mirrorB.Icon, mirrorB.GroupId));
        Assert.Equal(groupA.Id, mirrorGroupA.RemoteId);
        Assert.Equal(groupB.Id, mirrorGroupB.RemoteId);

        // Rail isolation across Local, HostA, and HostB.
        projects.SetActiveDevice(DeviceKeys.Local);
        Assert.Equal(localGroup.Id, Assert.Single(rail.Entries.OfType<ProjectGroupViewModel>()).Id);
        Assert.Equal(localProj.Id, Assert.Single(rail.Chips).Id);

        projects.SetActiveDevice(DeviceKeys.Remote(idA));
        Assert.Equal(mirrorGroupA.Id, Assert.Single(rail.Entries.OfType<ProjectGroupViewModel>()).Id);
        Assert.Equal(mirrorA.Id, Assert.Single(rail.Chips).Id);

        projects.SetActiveDevice(DeviceKeys.Remote(idB));
        Assert.Equal(mirrorGroupB.Id, Assert.Single(rail.Entries.OfType<ProjectGroupViewModel>()).Id);
        Assert.Equal(mirrorB.Id, Assert.Single(rail.Chips).Id);

        // Removing project on HostA only removes HostA's mirror, never Local or HostB.
        hostA.Projects.RemoveProject(projA.Id);
        await Until(() => projects.Projects.All(p => p.RemoteHost != idA), "HostA project removed");
        Assert.Contains(projects.Projects, p => p.Id == localProj.Id);
        Assert.Contains(projects.Projects, p => p.Id == mirrorB.Id);
    }

    [AvaloniaFact, FreshApp]
    public async Task Disconnect_preserves_state_and_reconnect_catches_up_without_losing_icons_or_groups()
    {
        await using var host = new SimulatedHost("DesktopA");
        var keep = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-keep-").FullName, "Keep");
        var pic = await host.Icons.ImportAsync(keep.Id, WriteSolidPng(SKColors.MediumSeaGreen));
        host.Projects.SetProjectAppearance(keep.Id, "#10B981", null, pic);
        var drop = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-drop-").FullName, "Drop");
        var origGroup = host.Projects.AddGroup("AlphaGroup", [keep.Id]);

        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var projects = AppHost.Get<IProjectService>();
        var clientIcons = (ProjectIconStore)AppHost.Get<IProjectIconStore>();

        await Until(
            () => projects.Projects.Count(p => p.RemoteHost == hostId) == 2
                && projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == keep.Id).Image is not null,
            "initial sync finished with cached icon");
        var cachedIconBeforeDrop = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == keep.Id).Image!;
        Assert.Equal(1, host.Workspace.IconFetchCount);

        // Disconnect explicitly -> mirrored projects, groups, and cached icon must stay intact offline.
        await Wait(runtime.DisconnectAsync(hostId));
        Assert.Equal(RemoteHostState.Disconnected, runtime.StateOf(hostId));
        Assert.Equal(2, projects.Projects.Count(p => p.RemoteHost == hostId));
        Assert.Single(projects.Groups, g => g.RemoteHost == hostId && g.RemoteId == origGroup.Id);
        Assert.True(clientIcons.Exists(cachedIconBeforeDrop));

        // While offline, mutate host state: remove Drop, add Added, create BetaGroup, move Added into BetaGroup, rename AlphaGroup.
        host.Projects.RemoveProject(drop.Id);
        host.Projects.RenameGroup(origGroup.Id, "AlphaRenamed");
        var added = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-added-").FullName, "Added");
        host.Projects.SetProjectAppearance(added.Id, "#EC4899", "Sparkles", null);
        var betaGroup = host.Projects.AddGroup("BetaGroup", [added.Id]);

        // Reconnect -> automatically catches up on all changes while reusing the cached PNG icon (no redundant fetch).
        await Wait(runtime.ConnectAsync(hostId));
        await Until(
            () => projects.Projects.Count(p => p.RemoteHost == hostId) == 2
                && projects.Projects.All(p => p.RemoteId != drop.Id)
                && projects.Projects.Any(p => p.RemoteHost == hostId && p.RemoteId == added.Id)
                && projects.Groups.Any(g => g.RemoteHost == hostId && g.RemoteId == betaGroup.Id),
            "reconnect reconciled additions, removals, and group updates");

        var syncedKeep = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == keep.Id);
        var syncedAdded = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == added.Id);
        var syncedOrigGroup = projects.Groups.Single(g => g.RemoteHost == hostId && g.RemoteId == origGroup.Id);
        var syncedBetaGroup = projects.Groups.Single(g => g.RemoteHost == hostId && g.RemoteId == betaGroup.Id);

        Assert.Equal("AlphaRenamed", syncedOrigGroup.Name);
        Assert.Equal(syncedOrigGroup.Id, syncedKeep.GroupId);
        Assert.Equal(cachedIconBeforeDrop, syncedKeep.Image);
        Assert.Equal(1, host.Workspace.IconFetchCount); // Cache hit across disconnect/reconnect!
        Assert.Equal(("#EC4899", "Sparkles", syncedBetaGroup.Id), (syncedAdded.Color, syncedAdded.Icon, syncedAdded.GroupId));
    }

    [AvaloniaFact, FreshApp]
    public async Task Legacy_host_without_project_groups_or_icons_capabilities_syncs_projects_cleanly()
    {
        var legacyHello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "1.0.2000",
            Capabilities =
            [
                RemoteMethods.CapabilityWorkspace,
                RemoteMethods.CapabilityFiles,
                RemoteMethods.CapabilityGit,
            ],
        };
        await using var host = new SimulatedHost("LegacyHost", legacyHello);
        var p = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-legacy-").FullName, "LegacyApp");
        var pic = await host.Icons.ImportAsync(p.Id, WriteSolidPng(SKColors.Orange));
        host.Projects.SetProjectAppearance(p.Id, "#F59E0B", "Rocket", pic);

        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var projects = AppHost.Get<IProjectService>();

        await Until(() => projects.Projects.Any(x => x.RemoteHost == hostId && x.RemoteId == p.Id), "legacy host project synced");
        var synced = projects.Projects.Single(x => x.RemoteHost == hostId);
        Assert.Equal(("LegacyApp", "#F59E0B", "Rocket"), (synced.Name, synced.Color, synced.Icon));
        Assert.Null(synced.Image); // CapabilityProjectIcons not negotiated -> never called project/icon.
        Assert.Equal(0, host.Workspace.IconFetchCount);
    }

    [AvaloniaFact, FreshApp]
    public void Host_workspace_does_not_notify_on_mirrored_remote_project_or_group_sync()
    {
        var projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var sessions = new TerminalSessionRegistry();
        using var hostWorkspace = new HostWorkspace(
            projects,
            AppHost.Get<IItemLaunchService>(),
            AppHost.Get<ITerminalConnectionFactory>(),
            sessions,
            AppHost.Get<ITabContentRegistry>(),
            AppHost.Get<IItemActivityService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            AppHost.Get<IShellResolver>(),
            AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
            AppHost.Get<Octopus.Git.IGitService>(),
            AppHost.Get<PathComparer>());

        var notifications = 0;
        hostWorkspace.Changed += () => notifications++;

        // Syncing mirrored remote projects & groups must NOT trigger HostWorkspace.Changed (prevents bidirectional loops).
        projects.SyncRemoteHost(
            "peer-host-1",
            [new RemoteProjectSnapshot("r-1", "/remote/app", "App", "#10B981", "Rocket", null, null, "rg-1")],
            [new RemoteProjectGroupSnapshot("rg-1", "Core", "#6366F1", false)]);
        Assert.Equal(0, notifications);

        // Local group and appearance mutations MUST trigger HostWorkspace.Changed.
        var local = projects.AddProject(Directory.CreateTempSubdirectory("octopus-local-notify-").FullName, "Local");
        Assert.True(notifications > 0);
        notifications = 0;

        var localGroup = projects.AddGroup("LocalGroup", [local.Id]);
        Assert.Equal(1, notifications);

        projects.RenameGroup(localGroup.Id, "LocalGroupRenamed");
        Assert.Equal(2, notifications);

        projects.SetProjectAppearance(local.Id, "#0EA5E9", "Flame", null);
        Assert.Equal(3, notifications);
    }

    [AvaloniaFact, FreshApp]
    public async Task Client_remote_group_mutations_propagate_to_host_and_oversized_icons_are_rejected()
    {
        await using var host = new SimulatedHost("DesktopA");
        var p1 = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-c2h-1-").FullName, "One");
        var hostGroup = host.Projects.AddGroup("FromHost");

        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var projects = AppHost.Get<IProjectService>();
        var clientIcons = (ProjectIconStore)AppHost.Get<IProjectIconStore>();

        await Until(
            () => projects.Projects.Any(p => p.RemoteHost == hostId && p.RemoteId == p1.Id)
                && projects.Groups.Any(g => g.RemoteHost == hostId && g.RemoteId == hostGroup.Id),
            "initial host state synced");

        var mirroredProj = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == p1.Id);
        var mirroredGroup = projects.Groups.Single(g => g.RemoteHost == hostId && g.RemoteId == hostGroup.Id);

        // Move mirrored project into mirrored group on Client B -> propagates to Host A.
        projects.MoveProjectToGroup(mirroredProj.Id, mirroredGroup.Id);
        await Until(() => p1.GroupId == hostGroup.Id, "client MoveProjectToGroup propagated to host");

        // Rename mirrored group on Client B -> propagates to Host A.
        projects.RenameGroup(mirroredGroup.Id, "RenamedFromClient");
        await Until(() => hostGroup.Name == "RenamedFromClient", "client RenameGroup propagated to host");

        // Oversized or non-image payloads are rejected by ProjectIconStore.SaveBytes.
        var validName = ProjectIconStore.RemoteFileName(hostId, "test.png");
        Assert.False(clientIcons.SaveBytes(validName, new byte[ProjectIconStore.MaxStoredBytes + 1]));
        Assert.False(clientIcons.SaveBytes(validName, "not-a-png"u8.ToArray()));
        Assert.False(clientIcons.Exists(validName));
    }

    // ---- B1: single-flight sync hang, coalescing, and cancellation ----

    [AvaloniaFact, FreshApp]
    public async Task SyncHostAsync_on_unconnected_host_completes_repeatedly_and_ImportHostProjectsAsync_honors_cancellation()
    {
        var remote = AppHost.Get<RemoteProjects>();

        // Repro for B1: calling SyncHostAsync on an unconnected host twice previously hung forever on the second call.
        await Wait(remote.SyncHostAsync("ghost-host"), milliseconds: 3000);
        await Wait(remote.SyncHostAsync("ghost-host"), milliseconds: 3000);
        await Wait(remote.SyncHostAsync("ghost-host"), milliseconds: 3000);

        // Already-canceled token throws OperationCanceledException immediately.
        using (var preCanceled = new CancellationTokenSource())
        {
            preCanceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => remote.ImportHostProjectsAsync("ghost-host", preCanceled.Token));
        }

        // Mid-flight cancellation during sync cancels caller cleanly without breaking subsequent syncs.
        await using var host = new SimulatedHost("DesktopCancel");
        host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-cancel-").FullName, "Alpha");
        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var projects = AppHost.Get<IProjectService>();
        await Until(() => projects.Projects.Any(p => p.RemoteHost == hostId), "initial sync completed");

        var enteredList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Workspace.OnListProjectsAsync = async next =>
        {
            enteredList.TrySetResult();
            await releaseList.Task.ConfigureAwait(false);
            return await next().ConfigureAwait(false);
        };

        using var midFlightCts = new CancellationTokenSource();
        var importTask = remote.ImportHostProjectsAsync(hostId, midFlightCts.Token);
        await Wait(enteredList.Task);
        midFlightCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait(importTask, milliseconds: 3000));

        // Release the blocked RPC and confirm subsequent sync still works normally.
        host.Workspace.OnListProjectsAsync = null;
        releaseList.TrySetResult();
        host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-cancel2-").FullName, "Beta");
        await Wait(remote.SyncHostAsync(hostId));
        await Until(() => projects.Projects.Count(p => p.RemoteHost == hostId) == 2, "subsequent sync recovers after canceled import");
    }

    [AvaloniaFact, FreshApp]
    public async Task Repeated_workspace_changed_notifications_coalesce_without_hanging_and_sync_latest_state()
    {
        await using var host = new SimulatedHost("DesktopCoalesce");
        var first = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-coal-1-").FullName, "First");
        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var projects = AppHost.Get<IProjectService>();
        var remote = AppHost.Get<RemoteProjects>();

        await Until(() => projects.Projects.Any(p => p.RemoteHost == hostId && p.RemoteId == first.Id), "initial sync done");
        var baselineListCalls = host.Workspace.ListProjectsCount;

        var firstBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var intercepted = 0;
        host.Workspace.OnListProjectsAsync = async next =>
        {
            if (Interlocked.Increment(ref intercepted) == 1)
            {
                firstBlocked.TrySetResult();
                await releaseFirst.Task.ConfigureAwait(false);
            }
            return await next().ConfigureAwait(false);
        };

        // Trigger one sync that blocks, then enqueue 5 more overlapping sync triggers while host mutates.
        var t1 = remote.SyncHostAsync(hostId);
        await Wait(firstBlocked.Task);
        var extraTasks = new List<Task>();
        for (var i = 0; i < 5; i++)
        {
            host.Projects.RenameProject(first.Id, $"Name-{i}");
            extraTasks.Add(remote.SyncHostAsync(hostId));
        }

        releaseFirst.TrySetResult();
        await Wait(t1);
        await Wait(Task.WhenAll(extraTasks));

        await Until(() => projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == first.Id).Name == "Name-4", "latest coalesced state synced");
        // Overlapping notifications coalesce into at most one trailing pass (2 RPCs total, not 6).
        Assert.InRange(host.Workspace.ListProjectsCount - baselineListCalls, 1, 3);
    }

    // ---- B2: honest mirrored remote project mutation semantics ----

    [AvaloniaFact, FreshApp]
    public async Task Mirrored_remote_project_blocks_misleading_local_mutations_preserves_cached_icon_and_allows_local_hide()
    {
        await using var host = new SimulatedHost("DesktopB2");
        var alpha = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-b2-a-").FullName, "Alpha");
        var pic = await host.Icons.ImportAsync(alpha.Id, WriteSolidPng(SKColors.SeaGreen));
        Assert.NotNull(pic);
        host.Projects.SetProjectAppearance(alpha.Id, "#10B981", null, pic);
        var beta = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-b2-b-").FullName, "Beta");
        var g1 = host.Projects.AddGroup("GroupOne");
        var g2 = host.Projects.AddGroup("GroupTwo");

        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var projects = AppHost.Get<IProjectService>();
        var rail = AppHost.Get<ProjectRailViewModel>();
        var panel = AppHost.Get<ProjectPanelViewModel>();
        var dialogs = AppHost.Get<FakeDialogService>();
        var clientIcons = (ProjectIconStore)AppHost.Get<IProjectIconStore>();
        var remote = AppHost.Get<RemoteProjects>();

        // Also create a local project & group to test cross-host drop rejection.
        var localProj = projects.AddProject(Directory.CreateTempSubdirectory("octopus-b2-local-").FullName, "Local");
        var localGroup = projects.AddGroup("LocalGroup");

        await Until(
            () => projects.Projects.Count(p => p.RemoteHost == hostId) == 2
                && projects.Groups.Count(g => g.RemoteHost == hostId) == 2
                && projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == alpha.Id).Image is not null,
            "initial sync with icon and groups finished");

        var mirroredAlpha = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == alpha.Id);
        var mirroredBeta = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == beta.Id);
        var mirroredG1 = projects.Groups.Single(g => g.RemoteHost == hostId && g.RemoteId == g1.Id);
        var mirroredG2 = projects.Groups.Single(g => g.RemoteHost == hostId && g.RemoteId == g2.Id);
        var cachedRemoteIcon = mirroredAlpha.Image!;
        Assert.Equal(1, host.Workspace.IconFetchCount);

        projects.SetActiveDevice(DeviceKeys.Remote(hostId));
        projects.SetCurrent(mirroredAlpha.Id);
        Frames.Pump();

        var alphaChip = rail.Chips.Single(c => c.Id == mirroredAlpha.Id);
        var g1Vm = rail.Entries.OfType<ProjectGroupViewModel>().Single(g => g.Id == mirroredG1.Id);

        // 1. Chip & group view-model affordances honestly disallow local-only mutations.
        Assert.True(alphaChip.IsRemoteHost);
        Assert.False(alphaChip.CanEditMetadata);
        Assert.False(alphaChip.CanRemove);
        Assert.False(alphaChip.CanMoveUp);
        Assert.False(alphaChip.CanMoveDown);
        Assert.False(alphaChip.RenameCommand.CanExecute(null));
        Assert.False(alphaChip.ChangeIconCommand.CanExecute(null));
        Assert.False(alphaChip.RemoveCommand.CanExecute(null));
        Assert.True(alphaChip.CanToggleHidden);
        Assert.True(g1Vm.IsRemoteHost);
        Assert.False(g1Vm.CanMoveUp);
        Assert.False(g1Vm.CanMoveDown);

        // 2. Context menu hides Rename, Change Icon, Remove, Move Up/Down while keeping Move to Group and Hide.
        var menu = ProjectChipView.ContextMenuEntriesOf(alphaChip);
        Assert.DoesNotContain(menu, e => e.Header == AppLangResources.Get(AppLangResourceKind.RenameProject));
        Assert.DoesNotContain(menu, e => e.Header == AppLangResources.Get(AppLangResourceKind.ChangeProjectIcon));
        Assert.DoesNotContain(menu, e => e.Header == AppLangResources.Get(AppLangResourceKind.RemoveProject));
        Assert.Contains(menu, e => e.Header == AppLangResources.Get(AppLangResourceKind.MoveToGroup));
        Assert.Contains(menu, e => e.Header == AppLangResources.Get(AppLangResourceKind.HideProject));

        // 3. Inline project panel rename is disabled for mirrored remote projects.
        Assert.False(panel.CanRenameProject);
        Assert.False(panel.CommitProjectRename(mirroredAlpha.Id, "ClientRenamed"));
        Assert.Equal("Alpha", mirroredAlpha.Name);

        // 4. Codex sidebar popover hides Edit Project and Remove Project for mirrored remote projects.
        var codex = ActivatorUtilities.CreateInstance<CodexSidebarViewModel>(AppHost.Services);
        codex.PrepareProjectPopover(new CodexProjectNodeViewModel(mirroredAlpha, isCurrent: true, isExpanded: false, [], _ => { }, _ => { }));
        Assert.DoesNotContain(codex.ActiveProjectMenuActions, a => a.Id == WorkbenchLayoutService.ProjectMenuEdit);
        Assert.DoesNotContain(codex.ActiveProjectMenuActions, a => a.Id == WorkbenchLayoutService.ProjectMenuRemove);
        Assert.Contains(codex.ActiveProjectMenuActions, a => a.Id == WorkbenchLayoutService.ProjectMenuHide);

        // 5. Attempting blocked mutations through service & rail leaves state intact and never deletes/orphans icons.
        var iconFilesBefore = Directory.GetFiles(clientIcons.Directory).OrderBy(f => f, StringComparer.Ordinal).ToList();
        dialogs.Answer = true;
        dialogs.Appearance = new ProjectAppearanceChoice("#EF4444", "Flame", null);
        dialogs.NameAnswer = "ShouldNotBeCreated";

        projects.RenameProject(mirroredAlpha.Id, "ClientRenamed");
        projects.SetProjectColor(mirroredAlpha.Id, "#EF4444");
        projects.SetProjectAppearance(mirroredAlpha.Id, "#EF4444", "Flame", null);
        projects.RemoveProject(mirroredAlpha.Id);
        projects.MoveProject(mirroredBeta.Id, mirroredAlpha.Id, after: false);
        projects.MoveGroup(mirroredG2.Id, mirroredG1.Id, after: false);
        rail.DropProjectNextTo(mirroredBeta.Id, mirroredAlpha.Id, after: false);
        Assert.False(rail.MoveProjectStep(mirroredBeta.Id, -1));
        Assert.False(rail.MoveGroupStep(mirroredG2.Id, -1));
        rail.DropGroupNextTo(mirroredG2.Id, mirroredG1.Id, after: false);
        // Cross-host drops must be no-ops without creating groups or unhiding.
        await rail.DropOnProjectAsync(mirroredAlpha.Id, localProj.Id);
        rail.DropOnGroup(mirroredAlpha.Id, localGroup.Id);

        Assert.Contains(projects.Projects, p => p.Id == mirroredAlpha.Id);
        Assert.Equal(("Alpha", "#10B981", cachedRemoteIcon, null), (mirroredAlpha.Name, mirroredAlpha.Color, mirroredAlpha.Image, mirroredAlpha.GroupId));
        Assert.Equal([mirroredAlpha.Id, mirroredBeta.Id], projects.Projects.Where(p => p.RemoteHost == hostId).Select(p => p.Id).ToList());
        Assert.Equal([mirroredG1.Id, mirroredG2.Id], projects.Groups.Where(g => g.RemoteHost == hostId).Select(g => g.Id).ToList());
        Assert.True(clientIcons.Exists(cachedRemoteIcon));
        Assert.Equal(iconFilesBefore, Directory.GetFiles(clientIcons.Directory).OrderBy(f => f, StringComparer.Ordinal).ToList());

        // 6. Local-only Hide works honestly and persists across subsequent host syncs without re-downloading icons.
        projects.SetProjectHidden(mirroredAlpha.Id, true);
        Assert.True(mirroredAlpha.IsHidden);
        await Wait(remote.SyncHostAsync(hostId));
        Assert.True(mirroredAlpha.IsHidden);
        Assert.Equal(cachedRemoteIcon, mirroredAlpha.Image);
        Assert.Equal(1, host.Workspace.IconFetchCount);
    }

    // ---- B3: removed remote project cleanup without an open dock controller ----

    private sealed class RecordingTabContentRegistry(ITabContentRegistry inner) : ITabContentRegistry
    {
        public List<string> ReleasedIds { get; } = [];
        public Control GetOrCreate(Project project, ProjectItem item) => inner.GetOrCreate(project, item);
        public Control GetOrCreateDiff(DiffTabRequest request) => inner.GetOrCreateDiff(request);
        public ITabContent? Find(string itemId) => inner.Find(itemId);
        public void Detach(string itemId) => inner.Detach(itemId);
        public Func<Task>? CaptureForRelease(string itemId) => inner.CaptureForRelease(itemId);
        public Task WaitForReleaseAsync(string itemId) => inner.WaitForReleaseAsync(itemId);
        public Task ReleaseAsync(string itemId)
        {
            ReleasedIds.Add(itemId);
            return inner.ReleaseAsync(itemId);
        }
        public Task ReleaseAllAsync() => inner.ReleaseAllAsync();
        public Task<bool> AnyRunningChildAsync() => inner.AnyRunningChildAsync();
        public Task<bool> AnyUnsavedChangesAsync() => inner.AnyUnsavedChangesAsync();
    }

    [AvaloniaFact, FreshApp]
    public async Task Host_deleting_remote_project_without_open_controller_releases_sessions_and_notifies_collab_parents()
    {
        await using var host = new SimulatedHost("DesktopB3");
        var stay = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-b3-stay-").FullName, "Stay");
        var gone = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-b3-gone-").FullName, "Gone");

        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var projects = AppHost.Get<IProjectService>();
        var collab = AppHost.Get<ICollabCoordinator>();

        // Keep ActiveDeviceKey on Local with a local parent agent so WorkspaceViewModel NEVER opens a controller for Gone.
        var localProj = projects.AddProject(Directory.CreateTempSubdirectory("octopus-b3-local-").FullName, "Local");
        var parentAgent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent" };
        projects.AddItem(localProj, parentAgent);

        // Add an agent item on the host's Gone project whose ParentItemId points to our surviving local parent.
        var goneChild = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "RemoteChild", ParentItemId = parentAgent.Id };
        host.Projects.AddItem(gone, goneChild);

        await Until(
            () => projects.Projects.Any(p => p.RemoteHost == hostId && p.RemoteId == gone.Id && p.Items.Any(i => i.Id == goneChild.Id)),
            "remote project and child item synced while staying on Local device");
        Assert.Equal(DeviceKeys.Local, projects.ActiveDeviceKey);

        // Attach a WorkspaceViewModel with a recording registry (no controller exists for Gone) and listen to collab/project events.
        var recordingRegistry = new RecordingTabContentRegistry(AppHost.Get<ITabContentRegistry>());
        var workspace = new WorkspaceViewModel(
            projects,
            recordingRegistry,
            AppHost.Get<IItemOpener>(),
            AppHost.Get<CloseConfirmation>(),
            AppHost.Get<EmptyStateViewModel>(),
            AppHost.Get<IItemActivityService>());
        Assert.Equal(localProj.Id, projects.Current?.Id);

        var removedProjectEvents = new List<ProjectChangedEventArgs>();
        projects.Changed += (_, e) =>
        {
            if (e.Kind == ProjectChangeKind.Projects && e.Project is not null && projects.Projects.All(p => p.Id != e.Project.Id))
            {
                removedProjectEvents.Add(e);
            }
        };
        var collabChangedIds = new List<string?>();
        collab.Changed += id => collabChangedIds.Add(id);

        // Delete Gone on the host -> sync must emit Gone individually, release its item via WorkspaceViewModel,
        // and trigger CollabCoordinator cleanup + surviving parent notification.
        var mirroredGone = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == gone.Id);
        // Cross-computer delegation records the local parent on the client's mirrored item.
        mirroredGone.Items.Single(i => i.Id == goneChild.Id).ParentItemId = parentAgent.Id;
        host.Projects.RemoveProject(gone.Id);

        await Until(() => projects.Projects.All(p => p.Id != mirroredGone.Id), "deleted remote project removed on client");
        Assert.Contains(projects.Projects, p => p.RemoteHost == hostId && p.RemoteId == stay.Id);

        var evt = Assert.Single(removedProjectEvents);
        Assert.Same(mirroredGone, evt.Project);
        Assert.Equal(hostId, evt.RemoteHost);
        Assert.Contains(goneChild.Id, recordingRegistry.ReleasedIds);
        Assert.Contains(goneChild.Id, collabChangedIds);
        Assert.Contains(parentAgent.Id, collabChangedIds);
    }

    // ---- B4: image decompression bomb, corrupt/oversized icon rejection, and negative caching ----

    /// <summary>
    /// Builds a valid, spec-compliant 1-bit grayscale PNG of <paramref name="width"/> x <paramref name="height"/>
    /// all-zero pixels (~33 KiB compressed for 16000x16000) without allocating a gigabyte bitmap in memory.
    /// </summary>
    private static byte[] CreateZeroPngBomb(int width, int height)
    {
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 1; // 1-bit depth
        ihdr[9] = 0; // grayscale
        WritePngChunk(png, "IHDR"u8, ihdr);

        byte[] compressed;
        using (var idatStream = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idatStream, CompressionLevel.Fastest, leaveOpen: true))
            {
                var rowBytes = 1 + ((width + 7) / 8); // filter byte + packed 1-bit scanline
                var zeroRow = new byte[rowBytes];
                for (var y = 0; y < height; y++)
                {
                    zlib.Write(zeroRow, 0, zeroRow.Length);
                }
            }
            compressed = idatStream.ToArray();
        }
        WritePngChunk(png, "IDAT"u8, compressed);
        WritePngChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WritePngChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        output.Write(type);
        output.Write(data);

        var crc = ComputeCrc32(type, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        var crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, first);
        crc = UpdateCrc32(crc, second);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return crc;
    }

    private static byte[] CreateTruncatedCorruptPng()
    {
        var validPath = WriteSolidPng(SKColors.Red);
        var validBytes = File.ReadAllBytes(validPath);
        // Keep signature + IHDR + start of IDAT, truncate before end so header parses as 128x128 but decode fails.
        return validBytes[..Math.Min(validBytes.Length - 20, 64)];
    }

    [AvaloniaFact, FreshApp]
    public async Task Malicious_decompression_bomb_corrupt_and_oversized_icons_are_rejected_through_sync_and_negative_cached()
    {
        var bombPng = CreateZeroPngBomb(16000, 16000);
        Assert.InRange(bombPng.Length, 1024, ProjectIconStore.MaxStoredBytes);
        using (var probeStream = new MemoryStream(bombPng, writable: false))
        using (var probeCodec = SKCodec.Create(probeStream))
        {
            Assert.NotNull(probeCodec);
            Assert.Equal((16000, 16000), (probeCodec.Info.Width, probeCodec.Info.Height));
        }

        var corruptPng = CreateTruncatedCorruptPng();
        var oversizedBytes = new byte[RemoteMethods.ProjectIconMaxBytes + 64];

        await using var host = new SimulatedHost("DesktopB4");
        var pBomb = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-b4-bomb-").FullName, "Bomb");
        var pCorrupt = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-b4-corrupt-").FullName, "Corrupt");
        var pOver = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-b4-over-").FullName, "Over");

        host.Projects.SetProjectAppearance(pBomb.Id, "#10B981", null, "bomb-v1.png");
        host.Projects.SetProjectAppearance(pCorrupt.Id, "#0EA5E9", null, "corrupt-v1.png");
        host.Projects.SetProjectAppearance(pOver.Id, "#F59E0B", null, "over-v1.png");

        var serveRealIcons = false;
        host.Workspace.OnGetProjectIconAsync = (projectId, next) =>
        {
            if (serveRealIcons) return next();
            if (projectId == pBomb.Id)
            {
                return Task.FromResult<ProjectIconMessage?>(new ProjectIconMessage { Image = "bomb-v1.png", Data = Convert.ToBase64String(bombPng) });
            }
            if (projectId == pCorrupt.Id)
            {
                return Task.FromResult<ProjectIconMessage?>(new ProjectIconMessage { Image = "corrupt-v1.png", Data = Convert.ToBase64String(corruptPng) });
            }
            if (projectId == pOver.Id)
            {
                return Task.FromResult<ProjectIconMessage?>(new ProjectIconMessage { Image = "over-v1.png", Data = Convert.ToBase64String(oversizedBytes) });
            }
            return next();
        };

        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var projects = AppHost.Get<IProjectService>();
        var clientIcons = (ProjectIconStore)AppHost.Get<IProjectIconStore>();
        var remote = AppHost.Get<RemoteProjects>();

        await Until(() => projects.Projects.Count(p => p.RemoteHost == hostId) == 3 && host.Workspace.IconFetchCount == 3, "all three malicious icons attempted once");
        await Wait(remote.LastSync);

        // All three malicious payloads must be rejected: no cached files written and no Image set on mirrored projects.
        foreach (var rp in projects.Projects.Where(p => p.RemoteHost == hostId))
        {
            Assert.Null(rp.Image);
        }
        Assert.False(clientIcons.Exists(ProjectIconStore.RemoteFileName(hostId, "bomb-v1.png")));
        Assert.False(clientIcons.Exists(ProjectIconStore.RemoteFileName(hostId, "corrupt-v1.png")));
        Assert.False(clientIcons.Exists(ProjectIconStore.RemoteFileName(hostId, "over-v1.png")));

        // Negative caching: repeated workspace/changed events MUST NOT re-fetch the rejected bad icons!
        var triggerGroup = host.Projects.AddGroup("Trigger1");
        await Until(() => projects.Groups.Any(g => g.RemoteHost == hostId && g.RemoteId == triggerGroup.Id), "trigger sync 1 completed");
        host.Projects.RenameGroup(triggerGroup.Id, "Trigger2");
        await Until(() => projects.Groups.Any(g => g.RemoteHost == hostId && g.Name == "Trigger2"), "trigger sync 2 completed");
        await Wait(remote.SyncHostAsync(hostId));
        Assert.Equal(3, host.Workspace.IconFetchCount);

        // Replacing a bad icon with a new valid image key (256x256 PNG) fetches immediately and re-encodes to bounded 128x128 PNG.
        serveRealIcons = true;
        var largeValidPath = Path.Combine(Directory.CreateTempSubdirectory("octopus-b4-valid-").FullName, "valid-256.png");
        using (var bmp = new SKBitmap(256, 256))
        {
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(SKColors.DodgerBlue);
            using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(largeValidPath, data.ToArray());
        }
        var validName = "valid-v2.png";
        Directory.CreateDirectory(host.Icons.Directory);
        File.Copy(largeValidPath, Path.Combine(host.Icons.Directory, validName));
        host.Projects.SetProjectAppearance(pBomb.Id, "#10B981", null, validName);

        await Until(() => projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == pBomb.Id).Image is not null, "replacement valid icon fetched and cached");
        Assert.Equal(4, host.Workspace.IconFetchCount);
        var cachedValid = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == pBomb.Id).Image!;
        using (var codec = SKCodec.Create(Path.Combine(clientIcons.Directory, cachedValid)))
        {
            Assert.NotNull(codec);
            Assert.Equal((ProjectIconStore.ThumbnailSize, ProjectIconStore.ThumbnailSize), (codec.Info.Width, codec.Info.Height));
        }

        // Direct store defense-in-depth: SaveBytes and Load both reject decompression bombs.
        Assert.False(clientIcons.SaveBytes("direct-bomb.png", bombPng));
        Assert.False(clientIcons.SaveBytes("direct-corrupt.png", corruptPng));
        var tamperedName = "tampered-bomb.png";
        File.WriteAllBytes(Path.Combine(clientIcons.Directory, tamperedName), bombPng);
        Assert.Null(clientIcons.Load(tamperedName));
        Assert.False(clientIcons.Exists(tamperedName));
    }

    // ---- Related correctness fixes: malformed project/list, bounded ListItemsAsync concurrency, client-created group race/offline ----

    [AvaloniaFact, FreshApp]
    public async Task Malformed_project_list_with_null_projects_does_not_wipe_existing_mirrors()
    {
        await using var host = new SimulatedHost("DesktopMalformed");
        var keep = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-malformed-").FullName, "KeepMe");
        var hostGroup = host.Projects.AddGroup("KeepGroup", [keep.Id]);

        var (page, hostId) = await PairViaSettingsAsync(host);
        using var pageScope = page;
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var projects = AppHost.Get<IProjectService>();
        var remote = AppHost.Get<RemoteProjects>();

        await Until(
            () => projects.Projects.Any(p => p.RemoteHost == hostId && p.RemoteId == keep.Id)
                && projects.Groups.Any(g => g.RemoteHost == hostId && g.RemoteId == hostGroup.Id),
            "initial valid sync completed");

        // Disconnect and reconnect against a buggy host using the same identity that replies with {"projects": null}.
        await Wait(runtime.DisconnectAsync(hostId));

        var malformedServed = 0;
        var malformedCts = new CancellationTokenSource();
        runtime.Dial = (_, _) =>
        {
            var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
            _ = Task.Run(async () =>
            {
                var channel = await SecureChannel.AcceptAsync(
                    hostTransport,
                    host.Identity,
                    new DeviceDescription("DesktopMalformed", DeviceKind.Desktop),
                    new AcceptAnyPolicy(),
                    malformedCts.Token).ConfigureAwait(false);
                var conn = new RemoteConnection(channel);
                var json = RemoteJsonContext.Default;
                RemoteHello.Answer(conn, RemoteHostRuntime.Hello);
                conn.Handle(RemoteMethods.HostInfo, json.Nothing, json.HostInfoMessage, (_, _) => Task.FromResult(host.Workspace.Info));
                conn.Handle(RemoteMethods.AgentCatalog, json.Nothing, json.AgentListMessage, (_, _) => Task.FromResult(new AgentListMessage()));
                conn.Handle(RemoteMethods.ProjectList, json.Nothing, json.ProjectListMessage, (_, _) =>
                {
                    Interlocked.Increment(ref malformedServed);
                    return Task.FromResult(new ProjectListMessage { Projects = null!, Groups = null });
                });
                conn.Start();
            });
            return Task.FromResult<IMessageTransport>(clientTransport);
        };

        try
        {
            await Wait(runtime.ConnectAsync(hostId));
            await Wait(remote.SyncHostAsync(hostId));
            Assert.True(Volatile.Read(ref malformedServed) >= 1);

            // Existing mirrored project and group must remain untouched rather than wiped.
            Assert.Single(projects.Projects, p => p.RemoteHost == hostId && p.RemoteId == keep.Id);
            Assert.Single(projects.Groups, g => g.RemoteHost == hostId && g.RemoteId == hostGroup.Id);
        }
        finally
        {
            malformedCts.Cancel();
            await Wait(runtime.DisconnectAsync(hostId));
        }
    }

    private sealed class AcceptAnyPolicy : IAcceptPolicy
    {
        public AcceptDecision Decide(PeerOffer offer) => AcceptDecision.Accept;
    }

    [AvaloniaFact, FreshApp]
    public async Task ListItemsAsync_concurrency_is_bounded_during_host_sync()
    {
        await using var host = new SimulatedHost("DesktopBounded");
        for (var i = 0; i < 12; i++)
        {
            var p = host.Projects.AddProject(Directory.CreateTempSubdirectory($"octopus-bound-{i}-").FullName, $"Proj{i}");
            host.Projects.AddItem(p, new ProjectItem { Kind = ProjectItemKind.Terminal, Title = $"sh-{i}" });
        }

        var currentInFlight = 0;
        var peakInFlight = 0;
        var totalListItemCalls = 0;
        host.Workspace.OnListItemsAsync = async (_, next) =>
        {
            Interlocked.Increment(ref totalListItemCalls);
            var active = Interlocked.Increment(ref currentInFlight);
            while (true)
            {
                var prev = Volatile.Read(ref peakInFlight);
                if (active <= prev || Interlocked.CompareExchange(ref peakInFlight, active, prev) == prev) break;
            }
            try
            {
                await Task.Delay(25).ConfigureAwait(false);
                return await next().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref currentInFlight);
            }
        };

        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var projects = AppHost.Get<IProjectService>();

        await Until(
            () => projects.Projects.Count(p => p.RemoteHost == hostId) == 12
                && projects.Projects.Where(p => p.RemoteHost == hostId).All(p => p.Items.Count == 1),
            "all 12 projects and their items synced");

        Assert.True(Volatile.Read(ref totalListItemCalls) >= 12);
        Assert.InRange(Volatile.Read(ref peakInFlight), 1, RemoteProjects.MaxConcurrentItemFetches);
    }

    [AvaloniaFact, FreshApp]
    public async Task Client_created_remote_group_survives_online_sync_race_and_offline_reconnect()
    {
        await using var host = new SimulatedHost("DesktopGroupRace");
        var p1 = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-gr-1-").FullName, "One");
        var p2 = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-gr-2-").FullName, "Two");

        var (page, hostId) = await PairViaSettingsAsync(host);
        using var _ = page;
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var projects = AppHost.Get<IProjectService>();

        await Until(() => projects.Projects.Count(p => p.RemoteHost == hostId) == 2, "initial host projects synced");
        var mirroredP1 = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == p1.Id);
        var mirroredP2 = projects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == p2.Id);

        // 1. Online race: delay the CreateProjectGroupAsync response AFTER the host creates the group (and fires workspace/changed)
        // so workspace/changed reaches the client before the RPC response returns.
        host.Workspace.OnCreateProjectGroupAsync = async (_, next) =>
        {
            var created = await next().ConfigureAwait(false);
            await Task.Delay(120).ConfigureAwait(false);
            return created;
        };

        var onlineGroup = projects.AddGroup("OnlineCreated", [mirroredP1.Id]);
        await Until(
            () => host.Projects.Groups.Any(g => g.Name == "OnlineCreated")
                && !string.IsNullOrWhiteSpace(onlineGroup.RemoteId),
            "online client-created remote group bound its RemoteId");
        await Wait(AppHost.Get<RemoteProjects>().LastSync);

        // Exactly one group exists on host and client, with no duplicate and p1 in it.
        var hostOnlineGroup = Assert.Single(host.Projects.Groups, g => g.Name == "OnlineCreated");
        var clientOnlineGroup = Assert.Single(projects.Groups, g => g.RemoteHost == hostId && g.Name == "OnlineCreated");
        Assert.Equal(hostOnlineGroup.Id, clientOnlineGroup.RemoteId);
        Assert.Equal(clientOnlineGroup.Id, mirroredP1.GroupId);
        Assert.Equal(hostOnlineGroup.Id, p1.GroupId);

        // 2. Offline creation: disconnect, create a new remote group on the client, then reconnect -> pushed to host, never lost!
        host.Workspace.OnCreateProjectGroupAsync = null;
        await Wait(runtime.DisconnectAsync(hostId));
        Assert.Equal(RemoteHostState.Disconnected, runtime.StateOf(hostId));

        var offlineGroup = projects.AddGroup("OfflineCreated", [mirroredP2.Id]);
        Assert.Equal(hostId, offlineGroup.RemoteHost);
        Assert.Null(offlineGroup.RemoteId);
        Assert.Equal(offlineGroup.Id, mirroredP2.GroupId);

        await Wait(runtime.ConnectAsync(hostId));
        await Until(
            () => host.Projects.Groups.Any(g => g.Name == "OfflineCreated")
                && !string.IsNullOrWhiteSpace(offlineGroup.RemoteId),
            "offline client-created remote group flushed to host on reconnect");

        var hostOfflineGroup = Assert.Single(host.Projects.Groups, g => g.Name == "OfflineCreated");
        var clientOfflineGroup = Assert.Single(projects.Groups, g => g.RemoteHost == hostId && g.Name == "OfflineCreated");
        Assert.Equal(hostOfflineGroup.Id, clientOfflineGroup.RemoteId);
        Assert.Equal(clientOfflineGroup.Id, mirroredP2.GroupId);
        Assert.Equal(hostOfflineGroup.Id, p2.GroupId);
    }
}

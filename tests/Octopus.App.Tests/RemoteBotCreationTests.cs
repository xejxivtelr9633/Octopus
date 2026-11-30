using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public sealed partial class RemoteBotCreationTests
{
    [AvaloniaFact]
    public async Task Open_dialog_updates_after_host_agents_arrive_and_uses_only_that_hosts_models()
    {
        var workspace = new Workspace { DelayAgents = true };
        await using var peer = await Peer.ConnectAsync(workspace);
        using var dialog = new NewBotDialogViewModel(AppHost.Get<IAgentCatalog>(), new FakeAgentScanner("claude", "codex"),
            AppHost.Get<ISettingsStore>(), hostOptions: [new SelectOption("local", "Local"), new SelectOption(DeviceKeys.Remote(peer.Identity.Id), "Host")],
            initialHostKey: DeviceKeys.Remote(peer.Identity.Id), remoteHosts: peer.Runtime);
        var window = new Window { Width = 540, Height = 800, Content = new NewBotDialogView { DataContext = dialog } };
        window.Show();
        try
        {
            Assert.Empty(dialog.AgentOptions);
            Assert.False(dialog.CanCreate);
            workspace.AgentsReady.TrySetResult(workspace.Agents);
            await Until(() => dialog.AgentOptions.Count == 2);
            Assert.Equal("remote-a", dialog.SelectedAgentId);
            Assert.DoesNotContain(dialog.AgentOptions, option => Equals(option.Value, "claude"));
            Assert.DoesNotContain(dialog.AgentOptions, option => Equals(option.Value, "terminal"));
            Assert.Contains(dialog.ModelOptions, option => Equals(option.Value, "host-model-a"));
            Assert.Contains(dialog.ModelOptions, option => Equals(option.Value, "host-profile-model"));
            var modelSelect = ((NewBotDialogView)window.Content!).FindControl<Octopus.App.Common.SearchableSelect>("ModelSelect")!;
            Assert.True(modelSelect.IsEffectivelyVisible);
            Assert.True(modelSelect.Bounds.Height > 0);
            dialog.SelectedModelId = "host-model-a";
            Assert.Equal("host-model-a", dialog.BuildRequest().Model);
            dialog.SelectedAgentId = "remote-b";
            Assert.Equal("", dialog.SelectedModelId);
            Assert.DoesNotContain(dialog.ModelOptions, option => Equals(option.Value, "host-model-a"));
            Assert.Contains(dialog.ModelOptions, option => Equals(option.Value, "host-model-b"));
            dialog.SelectedModelId = NewBotDialogViewModel.CustomModelOption;
            Assert.False(dialog.CanCreate);
            dialog.CustomModelId = "provider/custom-model";
            Assert.True(dialog.CanCreate);
            Assert.Equal("provider/custom-model", dialog.BuildRequest().Model);
            Assert.Equal("remote-b", dialog.BuildRequest().AgentId);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_host_creates_with_model_via_import_and_verifies_its_share_link_even_when_empty(bool hasExistingBot)
    {
        var workspace = new Workspace();
        if (hasExistingBot) workspace.Bots.Add(new BotMessage { Id = "existing", Name = "Existing" });
        await using var peer = await Peer.ConnectAsync(workspace);
        var created = await RemoteBotCreation.CreateAsync(peer.Client,
            new NewBotRequest("Remote Bot", "remote-b", "#123456", "pr", "Review changes", DeviceKeys.Remote(peer.Identity.Id), Model: "host-model-b"),
            TestContext.Current.CancellationToken);
        Assert.Empty(workspace.Creations);
        Assert.Empty(workspace.Updates);
        var payload = Assert.Single(workspace.Imports);
        Assert.Equal(("Remote Bot", "remote-b", "host-model-b", "#123456", "pr", "Review changes"),
            (payload.Name, payload.AgentId, payload.Model, payload.Color, payload.TemplateId, payload.SoulMarkdown));
        Assert.Null(payload.MemoryMarkdown);
        Assert.Null(payload.SetupNotes);
        Assert.Empty(payload.Connectors);
        Assert.Equal(0, created.SettingsVersion);
        Assert.Null(created.Model);
        Assert.Equal("host-model-b", SharedBotSnapshot.ToDefinition(peer.Identity.Id, created).Model);
        var refreshed = (await peer.Client.ListBotsAsync(TestContext.Current.CancellationToken)).Single(bot => bot.Id == created.Id);
        Assert.Equal("host-model-b", SharedBotSnapshot.ToDefinition(peer.Identity.Id, refreshed).Model);
        Assert.Empty(AppHost.Get<IBotService>().Bots);
    }

    [AvaloniaFact]
    public async Task Host_that_fails_to_persist_imported_model_reports_partial_creation_without_retrying_or_updating()
    {
        var workspace = new Workspace { IgnoreModelWrites = true };
        await using var peer = await Peer.ConnectAsync(workspace);
        var error = await Assert.ThrowsAsync<RemoteBotCreationException>(() => RemoteBotCreation.CreateAsync(peer.Client,
            new NewBotRequest("Remote Bot", "remote-a", "#123456", "blank", null, DeviceKeys.Remote(peer.Identity.Id), Model: "host-model-a"),
            TestContext.Current.CancellationToken));
        Assert.Equal("created", error.Created.Id);
        Assert.Contains("已在主机创建", error.Message);
        Assert.Null(Assert.Single(workspace.Bots).Model);
        Assert.Single(workspace.Imports);
        Assert.Empty(workspace.Creations);
        Assert.Empty(workspace.Updates);
        Assert.Empty(AppHost.Get<IBotService>().Bots);
    }

    [AvaloniaFact]
    public async Task Host_advertising_atomic_model_creation_uses_create_without_import_or_settings_patch()
    {
        var workspace = new Workspace { ModernHost = true };
        await using var peer = await Peer.ConnectAsync(workspace);
        var created = await RemoteBotCreation.CreateAsync(peer.Client,
            new NewBotRequest("Modern", "remote-b", "#123456", "blank", null, Model: "host-model-b"), TestContext.Current.CancellationToken);
        Assert.Equal("host-model-b", Assert.Single(workspace.Creations).Model);
        Assert.Equal("host-model-b", created.Model);
        Assert.Empty(workspace.Imports);
        Assert.Empty(workspace.Updates);
    }

    [AvaloniaFact]
    public async Task Empty_legacy_host_can_follow_its_default_with_the_original_create_method()
    {
        var workspace = new Workspace();
        await using var peer = await Peer.ConnectAsync(workspace);
        var created = await RemoteBotCreation.CreateAsync(peer.Client,
            new NewBotRequest("Default", "remote-b", "#123456", "blank", null), TestContext.Current.CancellationToken);
        Assert.Null(Assert.Single(workspace.Creations).Model);
        Assert.Null(SharedBotSnapshot.ModelOf(created));
        Assert.Empty(workspace.Imports);
        Assert.Empty(workspace.Updates);
    }

    [AvaloniaFact]
    public async Task Invalid_remote_selection_shows_the_original_dialog_before_any_bot_is_created()
    {
        var workspace = new Workspace();
        await using var peer = await Peer.ConnectAsync(workspace);
        var dialogs = (FakeDialogService)AppHost.Get<IDialogService>();
        dialogs.NextBotRequest = new NewBotRequest("Invalid", "terminal", "#123456", "blank", null, DeviceKeys.Remote(peer.Identity.Id));
        var shared = AppHost.Get<SharedBotsViewModel>();
        await shared.ShowNewBotDialogAsync(null, peer.Identity.Id);
        Assert.Null(shared.SelectedBot);
        Assert.Contains("图形智能体", dialogs.LastDescription);
        Assert.Empty(workspace.Bots);
        Assert.Empty(workspace.Creations);
        Assert.Empty(workspace.Imports);
    }

    [AvaloniaFact]
    public async Task Legacy_right_panel_displays_saved_model_from_share_link_with_host_choices_and_no_custom_sentinel()
    {
        var workspace = new Workspace();
        workspace.AddBot("remote-b", "saved-custom-model");
        await using var peer = await Peer.ConnectAsync(workspace);
        var shared = AppHost.Get<SharedBotsViewModel>();
        await Until(() => shared.Bots.Any(bot => bot.HostId == peer.Identity.Id));
        var panel = AppHost.Get<BotRightPanelViewModel>();
        panel.UseSharedBots(shared, null);
        shared.SelectedBot = shared.Bots.Single(bot => bot.HostId == peer.Identity.Id);
        Assert.Equal("saved-custom-model", panel.SelectedModelId);
        Assert.False(panel.CanChangeExtendedSettings);
        Assert.Equal(new[] { "", "host-model-b", "saved-custom-model" }, panel.ModelOptions.Select(option => option.Value));
        Assert.DoesNotContain(panel.ModelOptions, option => Equals(option.Value, NewBotDialogViewModel.CustomModelOption));
    }

    [AvaloniaFact]
    public async Task Current_host_saves_create_model_and_uses_it_for_the_home_chat()
    {
        var host = AppHost.Get<HostWorkspace>();
        var bots = AppHost.Get<IBotService>();
        AppHost.Get<ISettingsStore>().Update(settings => settings.Agents.Profiles["claude"] = new Octopus.Core.Agents.AgentProfile { Model = "host-profile-model" });
        Assert.Equal("host-profile-model", (await host.ListAgentsAsync()).Single(agent => agent.Id == "claude").DefaultModel);
        var created = await host.CreateBotAsync(new CreateBotMessage { Name = "Model choice", AgentId = "claude", Model = "host-picked-model" });
        var saved = bots.Bots.Single(bot => bot.Id == created.Id);
        Assert.Equal("host-picked-model", saved.Model);
        Assert.Equal("host-picked-model", created.Model);
        Assert.Equal("host-picked-model", bots.GetBackingProject(saved).Items.Single(item => item.Id == saved.HomeChatId).Launch?.Model);
        bots.DeleteBot(saved.Id);
    }

    [AvaloniaFact]
    public async Task Legacy_import_path_sets_the_home_model_before_launch_and_preserves_normal_new_bot_defaults()
    {
        var host = AppHost.Get<HostWorkspace>();
        var bots = AppHost.Get<IBotService>();
        var request = new NewBotRequest("Template choice", "claude", "#123456", "pr", "Review changes", Model: "host-picked-model");
        var created = await host.ImportBotAsync(new ImportBotMessage { ShareLink = BotShareCodec.Encode(RemoteBotCreation.BuildLegacyPayload(request, request.Model!)) });
        var saved = bots.Bots.Single(bot => bot.Id == created.Id);
        var defaults = new BotDefinition();
        Assert.Equal("host-picked-model", saved.Model);
        Assert.Equal("host-picked-model", bots.GetBackingProject(saved).Items.Single(item => item.Id == saved.HomeChatId).Launch?.Model);
        Assert.Equal((request.Name, request.AgentId, request.Color, request.TemplateId, request.Soul),
            (saved.Name, saved.AgentId, saved.Color, saved.TemplateId, saved.Soul));
        Assert.Equal((defaults.LookAroundEnabled, defaults.LookAroundIntervalHours, defaults.TidyUpMemoryEnabled, defaults.StaleAfterDays, defaults.PermissionMode, defaults.WhoCanAsk),
            (saved.LookAroundEnabled, saved.LookAroundIntervalHours, saved.TidyUpMemoryEnabled, saved.StaleAfterDays, saved.PermissionMode, saved.WhoCanAsk));
        Assert.Empty(saved.Connectors);
        Assert.Null(saved.SetupNotes);
        bots.DeleteBot(saved.Id);
    }

    [AvaloniaFact]
    public void Host_without_model_metadata_still_offers_follow_host_instead_of_local_models()
    {
        var choices = NewBotDialogViewModel.BuildRemoteModelSelectOptions(new AgentMessage { Id = "remote-only" });
        Assert.Equal("", Assert.Single(choices).Value);
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            Frames.Pump();
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        Frames.Pump();
        Assert.True(condition());
    }

    private sealed class Peer : IAsyncDisposable
    {
        private readonly RemoteHostService _service;
        public DeviceIdentity Identity { get; } = DeviceIdentity.Create();
        public RemoteClientRuntime Runtime { get; } = AppHost.Get<RemoteClientRuntime>();
        public RemoteHostClient Client => Runtime.ClientOf(Identity.Id)!;
        private Peer(Workspace workspace, DeviceIdentity controller)
        {
            var devices = new PairedPeerStore(null);
            devices.Add(controller.PublicKey, new DeviceDescription("Controller", DeviceKind.Desktop));
            var hello = workspace.ModernHost ? RemoteHostRuntime.Hello : new HelloMessage
            {
                // The old host exposes neither bot.create-model nor Model/SettingsVersion in its Bot DTOs.
                Capabilities = [RemoteMethods.CapabilityBots, RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityAcpGui],
            };
            _service = new RemoteHostService(Identity, () => new DeviceDescription("Remote", DeviceKind.Desktop), devices, workspace, hello);
            var previousDial = Runtime.Dial;
            var addressHost = Identity.Id + ".invalid";
            Runtime.Dial = (address, ct) =>
            {
                if (address.Host != addressHost) return previousDial(address, ct);
                var (device, host) = InMemoryTransport.CreatePair();
                _ = _service.ServeAsync(host);
                return Task.FromResult<IMessageTransport>(device);
            };
            Runtime.Hosts.Add(Identity.PublicKey, new DeviceDescription("Remote", DeviceKind.Desktop), [$"ws://{addressHost}/"]);
        }
        public static async Task<Peer> ConnectAsync(Workspace workspace)
        {
            var peer = new Peer(workspace, await AppHost.Get<RemoteIdentityProvider>().GetAsync());
            var connected = peer.Runtime.ConnectAsync(peer.Identity.Id);
            await Until(() => connected.IsCompleted);
            await connected;
            return peer;
        }
        public async ValueTask DisposeAsync()
        {
            await Runtime.DisconnectAsync(Identity.Id);
            await _service.DisposeAsync();
            Identity.Dispose();
        }
    }

    private sealed class Workspace : IHostWorkspace
    {
        public bool DelayAgents { get; init; }
        public bool IgnoreModelWrites { get; init; }
        public bool ModernHost { get; init; }
        public TaskCompletionSource<IReadOnlyList<AgentMessage>> AgentsReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<AgentMessage> Agents { get; set; } =
        [
            new AgentMessage { Id = "remote-a", Name = "Remote A", IsDefault = true, SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui, DefaultModel = "host-profile-model", Models = [new AgentChoiceMessage { Id = "host-model-a", Label = "Host model A" }] },
            new AgentMessage { Id = "remote-b", Name = "Remote B", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui, AllowCustomModel = true, Models = [new AgentChoiceMessage { Id = "host-model-b", Label = "Host model B" }] },
            new AgentMessage { Id = "terminal", Name = "Terminal", SupportsAcp = true, DefaultSurface = ItemSurfaces.Terminal },
        ];
        public List<CreateBotMessage> Creations { get; } = [];
        public List<UpdateBotMessage> Updates { get; } = [];
        public List<BotSharePayload> Imports { get; } = [];
        public List<BotMessage> Bots { get; } = [];
        public HostInfoMessage Info => new() { Name = "Remote", Os = "linux" };
        public event Action? Changed;
        public event Action? AgentCatalogChanged;
        public void NotifyAgentsChanged() => AgentCatalogChanged?.Invoke();
        public void NotifyWorkspaceChanged() => Changed?.Invoke();
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }
        private int _agentCalls;
        public int AgentCalls => Volatile.Read(ref _agentCalls);
        public int BotListCalls { get; private set; }
        public Func<int, Task<IReadOnlyList<AgentMessage>>>? ReadAgents { get; set; }
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync()
        {
            var call = Interlocked.Increment(ref _agentCalls);
            return ReadAgents?.Invoke(call) ?? (DelayAgents ? AgentsReady.Task : Task.FromResult(Agents));
        }
        public Task<IReadOnlyList<BotMessage>> ListBotsAsync()
        {
            BotListCalls++;
            return Task.FromResult<IReadOnlyList<BotMessage>>(Bots);
        }
        public Task<BotMessage> CreateBotAsync(CreateBotMessage request)
        {
            Creations.Add(request);
            return Task.FromResult(AddBot(request.AgentId!, ModernHost ? request.Model : null, request.Name));
        }
        public BotMessage AddBot(string agent, string? model, string name = "Existing")
        {
            var bot = new BotMessage
            {
                Id = "created",
                Name = name,
                AgentId = agent,
                SettingsVersion = ModernHost ? 1 : 0,
                Model = ModernHost ? model : null,
                ShareLink = BotShareCodec.Encode(new BotSharePayload { Name = name, AgentId = agent, Model = model }),
            };
            Bots.Add(bot);
            return bot;
        }
        public Task<BotMessage> ImportBotAsync(ImportBotMessage request)
        {
            Assert.True(BotShareCodec.TryDecodeString(request.ShareLink, out var payload, out _));
            Imports.Add(payload!);
            return Task.FromResult(AddBot(payload!.AgentId, IgnoreModelWrites ? null : payload.Model, payload.Name));
        }
        public Task<BotMessage> UpdateBotAsync(UpdateBotMessage request)
        {
            Updates.Add(request);
            var bot = Bots.Single(b => b.Id == request.BotId);
            if (request.AgentId is not null) bot.AgentId = request.AgentId;
            if (ModernHost && !IgnoreModelWrites && request.Model is not null) bot.Model = request.Model;
            return Task.FromResult(bot);
        }
        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => throw new NotSupportedException();
        public Task RenameItemAsync(string itemId, string? title) => throw new NotSupportedException();
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => throw new NotSupportedException();
        public Task<string> ResolveAsync(string path) => throw new NotSupportedException();
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string path) => throw new NotSupportedException();
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => throw new NotSupportedException();
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => throw new NotSupportedException();
        public Task CreateFileAsync(string path) => throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path) => throw new NotSupportedException();
        public Task RenameAsync(string path, string newPath) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool isDirectory) => throw new NotSupportedException();
        public Task<IDisposable> WatchAsync(string folder, Action changed) => throw new NotSupportedException();
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> GitAsync(string method, string arguments) => throw new NotSupportedException();
    }
}

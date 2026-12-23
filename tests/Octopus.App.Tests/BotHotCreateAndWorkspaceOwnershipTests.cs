using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Live;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Runtime;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotHotCreateAndWorkspaceOwnershipTests
{
    [Fact]
    public async Task BotCreate_hot_loads_immediately_scaffolds_home_registers_schedules_and_is_addressable()
    {
        using var env = CreateEnv();
        var botEvents = new List<BotChangedEventArgs>();
        env.Bots.Changed += (_, e) => botEvents.Add(e);

        var coordinator = env.Bots.CreateBot(new NewBotRequest(
            Name: "Coordinator",
            AgentId: "claude",
            Color: "#4F46E5",
            TemplateId: "blank",
            Soul: "Coordinates workers."));
        var coordinatorChat = coordinator.Chats[0];
        var customDir = Directory.CreateTempSubdirectory("octopus-bot-wd-").FullName;
        try
        {
            botEvents.Clear();
            var createResult = await env.Mcp.CallOnUiAsync(
                coordinatorChat.Id,
                "bot_create",
                new JsonObject
                {
                    ["name"] = "Analyst",
                    ["agent_id"] = "codex",
                    ["soul"] = "Produces concise reports.",
                    ["working_directory"] = customDir,
                    ["group"] = "Reports",
                    ["model"] = "gpt-5",
                    ["provider_id"] = "openai-main",
                    ["permission_mode"] = PermissionModes.AcceptEdits,
                });

            Assert.False(IsError(createResult), createResult.ToJsonString());
            var payload = ParsePayload(createResult);

            var analystId = payload["bot_id"]?.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(analystId));
            Assert.Equal("Analyst", payload["name"]?.GetValue<string>());
            Assert.Equal("codex", payload["agent_id"]?.GetValue<string>());
            Assert.Equal(Path.GetFullPath(customDir), payload["workspace"]?.GetValue<string>());
            Assert.Equal(1, payload["creation_depth"]?.GetValue<int>());
            Assert.Equal(coordinator.Id, payload["created_by_bot_id"]?.GetValue<string>());
            Assert.Equal(BotGroupPermissionModes.AcceptEdits, payload["permission_mode"]?.GetValue<string>());
            Assert.Equal("openai-main", payload["provider_id"]?.GetValue<string>());
            Assert.Equal("gpt-5", payload["model"]?.GetValue<string>());
            Assert.Equal("Reports", payload["group"]?.GetValue<string>());

            var analyst = Assert.Single(env.Bots.Bots, b => string.Equals(b.Id, analystId, StringComparison.Ordinal));
            Assert.Equal(analyst.HomeChatId, payload["home_chat_id"]?.GetValue<string>());
            Assert.Equal("provider:openai-main", analyst.BackendRef);
            Assert.Equal(coordinator.Id, analyst.CreatedByBotId);
            Assert.Equal(1, analyst.CreationDepth);

            // Default activate=false keeps focus on the caller bot.
            Assert.Equal(coordinator.Id, env.Bots.CurrentBot?.Id);

            // BotHomeManager scaffolded the new bot's home folder immediately.
            var homePath = env.Bots.GetHomePath(analyst);
            Assert.True(File.Exists(Path.Combine(homePath, "SOUL.md")));
            Assert.True(File.Exists(Path.Combine(homePath, "MEMORY.md")));
            Assert.True(File.Exists(Path.Combine(homePath, "AGENTS.md")));
            Assert.True(File.Exists(Path.Combine(homePath, "CLAUDE.md")));
            Assert.True(File.Exists(Path.Combine(homePath, "bot.json")));
            Assert.True(Directory.Exists(Path.Combine(homePath, "memory")));
            Assert.True(Directory.Exists(Path.Combine(homePath, "skills")));

            // BotService.Changed fired immediately for the new bot.
            Assert.Contains(botEvents, e => e.Kind == BotChangeKind.Bots && string.Equals(e.Bot?.Id, analyst.Id, StringComparison.Ordinal));

            // BotScheduler registered built-in schedules right away without restart.
            Assert.Contains(analyst.Schedules, static s => s.Kind == BotScheduleKinds.LookAround);
            Assert.Contains(analyst.Schedules, static s => s.Kind == BotScheduleKinds.MemoryMaintenance);

            // bot_list immediately includes the new bot.
            var listResult = await env.Mcp.CallOnUiAsync(coordinatorChat.Id, "bot_list", new JsonObject());
            Assert.False(IsError(listResult));
            var listText = ExtractText(listResult);
            Assert.Contains("Analyst", listText, StringComparison.Ordinal);
            Assert.Contains(analyst.Id, listText, StringComparison.Ordinal);

            // New bot's own home chat is immediately usable as a caller without restarting MCP.
            var analystList = await env.Mcp.CallOnUiAsync(analyst.HomeChatId!, "bot_list", new JsonObject());
            Assert.False(IsError(analystList), analystList.ToJsonString());

            // Immediately addressable via bot_send_message without restart.
            env.Mcp.DeliverCrossBotOverride = (_, _, _) => Task.FromResult(true);
            var sendResult = await env.Mcp.CallOnUiAsync(
                coordinatorChat.Id,
                "bot_send_message",
                new JsonObject
                {
                    ["target_bot"] = "Analyst",
                    ["message"] = "Run initial health check.",
                });
            Assert.False(IsError(sendResult), sendResult.ToJsonString());
            var sendPayload = ParsePayload(sendResult);
            Assert.Equal(analyst.Id, sendPayload["target_bot_id"]?.GetValue<string>());
            Assert.Equal(Path.GetFullPath(customDir), sendPayload["workspace"]?.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(customDir))
            {
                Directory.Delete(customDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BotCreate_enforces_recursion_depth_duplicate_name_total_cap_and_validation_guards()
    {
        using var env = CreateEnv(installedAgents: ["claude", "codex"]);
        var botA = env.Bots.CreateBot(new NewBotRequest("BotA", "claude", "#4F46E5", "blank", "Root"));
        Assert.Equal(0, botA.CreationDepth);

        // A (0) -> B (1) allowed.
        var resB = await env.Mcp.CallOnUiAsync(botA.HomeChatId!, "bot_create", new JsonObject { ["name"] = "BotB", ["agent_id"] = "codex" });
        Assert.False(IsError(resB), resB.ToJsonString());
        var botB = env.Bots.Bots.Single(b => b.Name == "BotB");
        Assert.Equal(1, botB.CreationDepth);
        Assert.Equal(botA.Id, botB.CreatedByBotId);

        // B (1) -> C (2) allowed (at MaxBotCreationDepth).
        var resC = await env.Mcp.CallOnUiAsync(botB.HomeChatId!, "bot_create", new JsonObject { ["name"] = "BotC" });
        Assert.False(IsError(resC), resC.ToJsonString());
        var botC = env.Bots.Bots.Single(b => b.Name == "BotC");
        Assert.Equal(BotScheduleMcpServer.MaxBotCreationDepth, botC.CreationDepth);
        Assert.Equal(botB.Id, botC.CreatedByBotId);

        // C (2) -> D rejected due to recursion depth cap.
        var resD = await env.Mcp.CallOnUiAsync(botC.HomeChatId!, "bot_create", new JsonObject { ["name"] = "BotD" });
        Assert.True(IsError(resD));
        Assert.Contains("depth", ExtractText(resD), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(env.Bots.Bots, b => b.Name == "BotD");

        // Duplicate name rejected (case-insensitive).
        var dup = await env.Mcp.CallOnUiAsync(botA.HomeChatId!, "bot_create", new JsonObject { ["name"] = "botb" });
        Assert.True(IsError(dup));
        Assert.Contains("already exists", ExtractText(dup), StringComparison.OrdinalIgnoreCase);

        // Unknown agent_id rejected.
        var unknownAgent = await env.Mcp.CallOnUiAsync(
            botA.HomeChatId!,
            "bot_create",
            new JsonObject { ["name"] = "UnknownAgentBot", ["agent_id"] = "no-such-agent" });
        Assert.True(IsError(unknownAgent));
        Assert.Contains("Unknown agent_id", ExtractText(unknownAgent), StringComparison.OrdinalIgnoreCase);

        // Known catalog agent not present in populated scanner rejected.
        var uninstalled = await env.Mcp.CallOnUiAsync(
            botA.HomeChatId!,
            "bot_create",
            new JsonObject { ["name"] = "UninstalledBot", ["agent_id"] = "gemini" });
        Assert.True(IsError(uninstalled));
        Assert.Contains("not installed", ExtractText(uninstalled), StringComparison.OrdinalIgnoreCase);

        // Blank explicit agent_id rejected.
        var blankAgent = await env.Mcp.CallOnUiAsync(
            botA.HomeChatId!,
            "bot_create",
            new JsonObject { ["name"] = "BlankAgentBot", ["agent_id"] = "   " });
        Assert.True(IsError(blankAgent));

        // Non-existent working_directory rejected.
        var missingDir = Path.Combine(env.Session.Paths.Home, "does-not-exist-dir");
        var badDir = await env.Mcp.CallOnUiAsync(
            botA.HomeChatId!,
            "bot_create",
            new JsonObject { ["name"] = "BadDirBot", ["working_directory"] = missingDir });
        Assert.True(IsError(badDir));
        Assert.Contains("does not exist", ExtractText(badDir), StringComparison.OrdinalIgnoreCase);

        // Invalid permission_mode rejected.
        var badPerm = await env.Mcp.CallOnUiAsync(
            botA.HomeChatId!,
            "bot_create",
            new JsonObject { ["name"] = "BadPermBot", ["permission_mode"] = "yolo-mode" });
        Assert.True(IsError(badPerm));
        Assert.Contains("permission_mode", ExtractText(badPerm), StringComparison.OrdinalIgnoreCase);

        // Total bots cap (50) enforced.
        while (env.Bots.Bots.Count < 50)
        {
            env.Bots.CreateBot(new NewBotRequest($"Filler{env.Bots.Bots.Count}", "claude", "#4F46E5", "blank", ""));
        }
        var overCap = await env.Mcp.CallOnUiAsync(botA.HomeChatId!, "bot_create", new JsonObject { ["name"] = "OverCapBot" });
        Assert.True(IsError(overCap));
        Assert.Contains("50", ExtractText(overCap), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BotSendMessage_hosts_working_chat_in_target_bot_workspace_with_provenance_and_reopens_closed_chat()
    {
        using var env = CreateEnv();
        var bot1Dir = Directory.CreateTempSubdirectory("octopus-bot1-").FullName;
        var bot2Dir = Directory.CreateTempSubdirectory("octopus-bot2-").FullName;
        try
        {
            var bot1 = env.Bots.CreateBot(new NewBotRequest("Planner", "claude", "#4F46E5", "blank", "Plans.", WorkingDirectory: bot1Dir));
            var bot2 = env.Bots.CreateBot(new NewBotRequest("Builder", "codex", "#16A34A", "blank", "Builds.", WorkingDirectory: bot2Dir));
            var bot1InitialChats = bot1.Chats.Select(c => c.Id).ToList();
            var bot1Backing = env.Bots.GetBackingProject(bot1);
            var bot1InitialBackingIds = bot1Backing.Items.Select(i => i.Id).ToList();

            var fakeBridge = new FakeCollabBridge(bot2Dir, "Turn 1: Completed nightly build (all green).");
            env.SessionHost.RegisterBridge(fakeBridge);

            var chatEvents = new List<BotChangedEventArgs>();
            env.Bots.Changed += (_, e) => chatEvents.Add(e);

            var sendResult = await env.Mcp.CallOnUiAsync(
                bot1.HomeChatId!,
                "bot_send_message",
                new JsonObject
                {
                    ["target_bot"] = "Builder",
                    ["message"] = "Run the release build.",
                    ["wait_for_reply"] = true,
                    ["timeout_seconds"] = 5,
                });

            Assert.False(IsError(sendResult), sendResult.ToJsonString());
            var payload = ParsePayload(sendResult);
            var targetChatId = payload["chat_id"]?.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(targetChatId));
            Assert.True(payload["delivered"]?.GetValue<bool>());
            Assert.True(payload["is_open"]?.GetValue<bool>());
            Assert.True(payload["waited"]?.GetValue<bool>());
            Assert.False(payload["timed_out"]?.GetValue<bool>());
            Assert.Contains("Completed nightly build", payload["reply_summary"]?.GetValue<string>(), StringComparison.Ordinal);

            // Working chat lives strictly inside Bot2's chats & backing project / working directory.
            Assert.Equal(bot1InitialChats, bot1.Chats.Select(c => c.Id).ToList());
            Assert.Equal(bot1InitialBackingIds, bot1Backing.Items.Select(i => i.Id).ToList());

            var targetChat = Assert.Single(bot2.Chats, c => string.Equals(c.Id, targetChatId, StringComparison.Ordinal));
            Assert.True(targetChat.IsOpen);
            Assert.Equal(bot1.Id, targetChat.DelegatedFromBotId);
            Assert.Equal("Planner", targetChat.DelegatedFromBotName);
            Assert.Equal(bot1.HomeChatId, targetChat.DelegatedFromChatId);

            var bot2Backing = env.Bots.GetBackingProject(bot2);
            Assert.Equal(BotService.BackingProjectPrefix + bot2.Id, bot2Backing.Id);
            var backingItem = Assert.Single(bot2Backing.Items, i => string.Equals(i.Id, targetChatId, StringComparison.Ordinal));
            Assert.Equal(bot2Dir, backingItem.WorkingDirectory);
            Assert.Contains(chatEvents, e => e.Kind == BotChangeKind.Chats && e.Bot?.Id == bot2.Id && e.Chat?.Id == targetChatId);

            // Close the chat in Bot2, then send another message with the same default title -> reuses and reopens it live.
            env.Bots.CloseChat(bot2.Id, targetChatId!);
            Assert.False(bot2.Chats.Single(c => c.Id == targetChatId).IsOpen);
            chatEvents.Clear();

            var secondSend = await env.Mcp.CallOnUiAsync(
                bot1.HomeChatId!,
                "bot_send_message",
                new JsonObject
                {
                    ["target_bot"] = bot2.Id,
                    ["message"] = "Also package symbols.",
                });
            Assert.False(IsError(secondSend), secondSend.ToJsonString());
            var secondPayload = ParsePayload(secondSend);
            Assert.Equal(targetChatId, secondPayload["chat_id"]?.GetValue<string>());
            Assert.True(secondPayload["is_open"]?.GetValue<bool>());
            var reopened = bot2.Chats.Single(c => c.Id == targetChatId);
            Assert.True(reopened.IsOpen);
            Assert.NotEqual(BotChatStatus.Closed, reopened.Status);
            Assert.Contains(chatEvents, e => e.Kind == BotChangeKind.Chats && e.Bot?.Id == bot2.Id && e.Chat?.Id == targetChatId);
            Assert.Equal(2, fakeBridge.DeliveredPrompts.Count);
            Assert.Contains(bot1.HomeChatId!, fakeBridge.DeliveredPrompts[0], StringComparison.Ordinal);

            // Persist & reload via source-generated OctopusJsonContext to guarantee NativeAOT-safe provenance serialization.
            env.BotStore.Flush();
            var botsJsonPath = Path.Combine(env.Session.Paths.DataDirectory, "bots.json");
            var roundTripped = JsonSerializer.Deserialize(
                File.ReadAllText(botsJsonPath),
                OctopusJsonContext.FileTypeInfo<BotsDocument>());
            Assert.NotNull(roundTripped);
            var persistedChat = roundTripped!.Bots.Single(b => b.Id == bot2.Id).Chats.Single(c => c.Id == targetChatId);
            Assert.Equal(bot1.Id, persistedChat.DelegatedFromBotId);
            Assert.Equal("Planner", persistedChat.DelegatedFromBotName);
            Assert.Equal(bot1.HomeChatId, persistedChat.DelegatedFromChatId);
        }
        finally
        {
            if (Directory.Exists(bot1Dir)) Directory.Delete(bot1Dir, recursive: true);
            if (Directory.Exists(bot2Dir)) Directory.Delete(bot2Dir, recursive: true);
        }
    }

    [Fact]
    public async Task BotReadChat_returns_target_status_and_summary_and_enforces_workspace_ownership()
    {
        using var env = CreateEnv();
        var bot1 = env.Bots.CreateBot(new NewBotRequest("Sender", "claude", "#4F46E5", "blank", ""));
        var bot2 = env.Bots.CreateBot(new NewBotRequest("Receiver", "codex", "#16A34A", "blank", ""));

        var bridge = new FakeCollabBridge(env.Bots.GetHomePath(bot2), "Last 3 turns summary")
        {
            IsConnected = true,
            CurrentStatusDetail = "Idle after completing task",
        };
        env.SessionHost.RegisterBridge(bridge);

        var sent = await env.Mcp.CallOnUiAsync(
            bot1.HomeChatId!,
            "bot_send_message",
            new JsonObject
            {
                ["target_bot"] = "Receiver",
                ["message"] = "Summarize open issues.",
            });
        Assert.False(IsError(sent), sent.ToJsonString());
        var targetChatId = ParsePayload(sent)["chat_id"]!.GetValue<string>();

        var read = await env.Mcp.CallOnUiAsync(
            bot1.HomeChatId!,
            "bot_read_chat",
            new JsonObject
            {
                ["target_bot"] = "Receiver",
                ["chat_id"] = targetChatId,
                ["max_turns"] = 3,
            });
        Assert.False(IsError(read), read.ToJsonString());
        var payload = ParsePayload(read);
        Assert.Equal(bot2.Id, payload["target_bot_id"]?.GetValue<string>());
        Assert.Equal("Receiver", payload["target_bot_name"]?.GetValue<string>());
        Assert.Equal(targetChatId, payload["chat_id"]?.GetValue<string>());
        Assert.Equal(BotService.BackingProjectPrefix + bot2.Id, payload["backing_project_id"]?.GetValue<string>());
        Assert.Equal(bot1.Id, payload["delegated_from_bot_id"]?.GetValue<string>());
        Assert.Equal("Sender", payload["delegated_from_bot_name"]?.GetValue<string>());
        Assert.Equal(bot1.HomeChatId, payload["delegated_from_chat_id"]?.GetValue<string>());
        Assert.Equal("Last 3 turns summary", payload["summary"]?.GetValue<string>());
        Assert.Equal(3, bridge.LastMaxTurnsRequested);
        Assert.True(payload["is_connected"]?.GetValue<bool>());
        Assert.Equal("Idle after completing task", payload["status_detail"]?.GetValue<string>());

        // Trying to read Bot1's chat under Bot2's scope is rejected.
        var crossScope = await env.Mcp.CallOnUiAsync(
            bot1.HomeChatId!,
            "bot_read_chat",
            new JsonObject
            {
                ["target_bot"] = "Receiver",
                ["chat_id"] = bot1.HomeChatId!,
            });
        Assert.True(IsError(crossScope));
        Assert.Contains("does not belong", ExtractText(crossScope), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AwBotRuntimeBridge_and_HeadlessHostWorkspace_emit_live_notifications_on_hot_create_and_cross_bot_chat()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-hot-create-live-").FullName;
        try
        {
            var services = new ServiceCollection();
            if (OperatingSystem.IsMacOS()) Octopus.Platform.MacOS.MacOSPlatformServiceCollectionExtensions.AddMacOSPlatform(services);
            else if (OperatingSystem.IsWindows()) Octopus.Platform.Windows.WindowsPlatformServiceCollectionExtensions.AddWindowsPlatform(services);
            else Octopus.Platform.Linux.LinuxPlatformServiceCollectionExtensions.AddLinuxPlatform(services);

            services.AddOctopusHeadlessRuntime();
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(new TempAppPaths(tempDir)));
            services.Replace(ServiceDescriptor.Singleton(new BotRootOptions(Path.Combine(tempDir, "home"))));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(sp => new FileSecretStore(sp.GetRequiredService<IAppPaths>())));

            await using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<ISettingsStore>().Load();

            var bots = provider.GetRequiredService<IBotService>();
            var botStore = provider.GetRequiredService<IBotStore>();
            var workspace = provider.GetRequiredService<HeadlessHostWorkspace>();
            var sidebar = new AwSidebarState();
            using var bridge = new AwBotRuntimeBridge(bots, botStore, sidebarState: sidebar);

            var bridgeNotifications = 0;
            var hostBotsNotifications = 0;
            var hostChangedNotifications = 0;
            bridge.Changed += (_, _) => bridgeNotifications++;
            workspace.BotsChanged += () => hostBotsNotifications++;
            workspace.Changed += () => hostChangedNotifications++;

            var bot1 = bots.CreateBot(new NewBotRequest("Alpha", "claude", "#4F46E5", "blank", "Root"));
            Assert.Single(bridge.Bots);
            Assert.Equal(1, sidebar.BotCount);
            Assert.True(bridgeNotifications >= 1);
            Assert.True(hostBotsNotifications >= 1);
            Assert.True(hostChangedNotifications >= 1);

            // Reset counters and verify hot-create via BotService.CreateBot (same path as bot_create).
            bridgeNotifications = 0;
            hostBotsNotifications = 0;
            hostChangedNotifications = 0;

            var bot2 = bots.CreateBot(new NewBotRequest(
                "Beta",
                "codex",
                "#16A34A",
                "blank",
                "Worker",
                Activate: false,
                CreatedByBotId: bot1.Id,
                CreationDepth: 1));
            Assert.Equal(2, bridge.Bots.Count);
            Assert.Equal(2, sidebar.BotCount);
            Assert.Contains(bridge.Bots, b => b.Id == bot2.Id);
            Assert.True(bridgeNotifications >= 1);
            Assert.True(hostBotsNotifications >= 1);
            Assert.True(hostChangedNotifications >= 1);

            // Reset counters and verify cross-bot chat creation & provenance notify both bridge and host workspace.
            bridgeNotifications = 0;
            hostBotsNotifications = 0;
            var chat = bots.CreateChat(bot2.Id, title: "From Alpha", activate: false);
            Assert.NotNull(chat);
            bots.SetChatDelegationOrigin(bot2.Id, chat!.Id, bot1.Id, bot1.Name, bot1.HomeChatId);
            Assert.True(bridgeNotifications >= 1);
            Assert.True(hostBotsNotifications >= 1);

            var liveBot2 = bridge.Bots.Single(b => b.Id == bot2.Id);
            var liveChat = liveBot2.Chats.Single(c => c.Id == chat.Id);
            Assert.True(liveChat.IsOpen);
            Assert.Equal(bot1.Id, liveChat.DelegatedFromBotId);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static TestEnv CreateEnv(IReadOnlyList<string>? installedAgents = null)
    {
        var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new FakeAgentScanner(installedAgents ?? []);
        var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var botStore = new JsonBotStore(session.Paths);
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var bots = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
        var scheduler = new BotScheduler(bots, static () => null);
        var sessionHost = new FakeRuntimeSessionHost();
        var mcp = new BotScheduleMcpServer(
            bots,
            scheduler,
            sessionHost: () => sessionHost,
            agentCatalog: () => catalog,
            agentScanner: () => scanner);
        return new TestEnv(session, botStore, bots, scheduler, sessionHost, mcp);
    }

    private static bool IsError(JsonObject result) => result["isError"]?.GetValue<bool>() == true;

    private static string ExtractText(JsonObject result) =>
        result["content"]?[0]?["text"]?.GetValue<string>() ?? string.Empty;

    private static JsonObject ParsePayload(JsonObject result) =>
        JsonNode.Parse(ExtractText(result))!.AsObject();

    private sealed class TestEnv(
        AwTestSession session,
        JsonBotStore botStore,
        BotService bots,
        BotScheduler scheduler,
        FakeRuntimeSessionHost sessionHost,
        BotScheduleMcpServer mcp) : IDisposable
    {
        public AwTestSession Session { get; } = session;
        public JsonBotStore BotStore { get; } = botStore;
        public BotService Bots { get; } = bots;
        public BotScheduler Scheduler { get; } = scheduler;
        public FakeRuntimeSessionHost SessionHost { get; } = sessionHost;
        public BotScheduleMcpServer Mcp { get; } = mcp;

        public void Dispose()
        {
            Mcp.Dispose();
            Scheduler.Dispose();
            BotStore.Dispose();
            Session.Dispose();
        }
    }

    private sealed class FakeAgentScanner(IReadOnlyList<string> installedIds) : IAgentScanner
    {
        public AgentScanResult Current { get; } = new()
        {
            Installations = [.. installedIds.Select(id => new AgentInstallation
            {
                AgentId = id,
                Path = $"/usr/local/bin/{id}",
            })],
        };

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) =>
            Current.Installations.FirstOrDefault(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class FakeRuntimeSessionHost : IRuntimeSessionHost
    {
        private FakeCollabBridge? _bridge;

        public void RegisterBridge(FakeCollabBridge bridge) => _bridge = bridge;

        public Func<Task>? CaptureForRelease(string itemId) => null;

        public ICollabSessionBridge? GetOrCreateCollabBridge(Project project, ProjectItem item)
        {
            if (_bridge is null) return null;
            _bridge.Bind(item.Id);
            return _bridge;
        }

        public ICollabSessionBridge? FindCollabBridge(string itemId) =>
            _bridge is not null && string.Equals(_bridge.ItemId, itemId, StringComparison.Ordinal) ? _bridge : null;
    }

    private sealed class FakeCollabBridge(string workingDirectory, string summary) : ICollabSessionBridge
    {
        public string ItemId { get; private set; } = string.Empty;
        public string AgentId => "codex";
        public string DisplayTitle => "Fake Bridge";
        public string WorkingDirectory { get; } = workingDirectory;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public int LastMaxTurnsRequested { get; private set; }
        public List<string> DeliveredPrompts { get; } = [];

        public void Bind(string itemId) => ItemId = itemId;

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            DeliveredPrompts.Add(promptText);
            return Task.FromResult(true);
        }

        public string ReadRecentSummary(int maxTurns = 5)
        {
            LastMaxTurnsRequested = maxTurns;
            return summary;
        }
    }

    private sealed class TempAppPaths(string root) : IAppPaths
    {
        public string DataDirectory { get; } = Path.Combine(root, "data");
        public string CacheDirectory { get; } = Path.Combine(root, "cache");
    }
}

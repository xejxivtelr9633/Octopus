using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.Core.Terminals;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileLiveRemoteTests : IDisposable
{
    private static readonly TimeSpan TimeoutLimit = TimeSpan.FromSeconds(10);
    private readonly string _tempDir;

    public MobileLiveRemoteTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "octopus-mobile-live-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task PairWithCode_EstablishesE2EChannel_AndSyncsProjectsSessionsAgentsBotsAndApprovals()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Studio Mac");
        host.OpenPairing();

        using var bridge = CreateBridge("test-pair", host);
        string? clientCode = null;
        string? eventCode = null;
        bridge.LiveWorkspace.PairingCodeReceived += (_, code) => eventCode = code;

        var peer = await bridge.LiveWorkspace.PairWithCodeAsync(
            LoopbackRemoteHost.DirectAddress,
            code => clientCode = code,
            ct);

        Assert.Equal(host.DeviceId, peer.Id);
        Assert.NotNull(clientCode);
        Assert.Equal(6, clientCode.Length);
        Assert.Equal(clientCode, eventCode);
        Assert.Equal(host.LastHostPairingCode, clientCode);
        Assert.Equal(clientCode, bridge.LiveWorkspace.ActivePairingCode);
        Assert.True(bridge.LiveWorkspace.HasPairedHosts);
        Assert.True(bridge.LiveWorkspace.MirrorsTerminals);

        var syncedHost = Assert.Single(bridge.LiveWorkspace.Hosts);
        Assert.Equal(host.DeviceId, syncedHost.Id);
        Assert.Equal("Studio Mac", syncedHost.Name);
        Assert.True(syncedHost.IsPaired);
        Assert.Equal(HostLink.Lan, syncedHost.Link);
        Assert.Equal("macOS", syncedHost.Platform);

        var project = Assert.Single(syncedHost.Projects);
        Assert.Equal("Octopus", project.Name);
        Assert.Single(project.Workspaces);
        Assert.Equal(2, project.Sessions.Count);
        Assert.Contains(syncedHost.Agents, a => a.Id == "claude" && a.SupportsAcp);
        Assert.Single(syncedHost.Bots);
        Assert.Single(syncedHost.BotGroups);
        Assert.Single(bridge.LiveWorkspace.PendingApprovals);
    }

    [Fact]
    public async Task Synced_sessions_keep_their_parent_origin_and_execution_device()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Studio Mac");
        host.AddItem(new ItemMessage
        {
            Id = "item-child",
            ProjectId = "proj-1",
            Kind = ItemKinds.Agent,
            Title = "Delegated",
            AgentId = "codex",
            ParentItemId = "item-gui-1",
            OriginDevice = "MacBook",
            OriginDeviceId = "dev-mac",
            OriginSession = "Lead",
            ExecutionHostId = "cloud-1",
            ExecutionHostName = "HK Cloud",
            ExecutionHostIsCloud = true,
            IsPinned = true,
            LastCompletedAt = DateTimeOffset.UnixEpoch,
        });
        host.OpenPairing();
        using var bridge = CreateBridge("test-nesting", host);
        await bridge.LiveWorkspace.PairWithCodeAsync(LoopbackRemoteHost.DirectAddress, static _ => { }, ct);

        var sessions = Assert.Single(Assert.Single(bridge.LiveWorkspace.Hosts).Projects).Sessions;
        var child = sessions.Single(static s => s.Id == "item-child");
        Assert.Equal(("item-gui-1", "MacBook", "dev-mac", "Lead"), (child.ParentItemId, child.OriginDevice, child.OriginDeviceId, child.OriginSession));
        Assert.True(child.IsExecutedRemotely && child.ExecutionHostIsCloud && child.IsPinned && child.HasHostTimes);
        Assert.Equal("HK Cloud", child.ExecutionHostName);
        Assert.Equal(DateTimeOffset.UnixEpoch, child.LastCompletedAt);
        Assert.Equal(2, child.HostOrderIndex);
        Assert.False(sessions.Single(static s => s.Id == "item-term-1").HasHostTimes);
    }

    [Fact]
    public async Task BeginPairingByTarget_WithQrPairingLink_PairsWithoutInteractiveCodeApproval()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("QR Workstation");
        var qrUri = host.CreateOneTimeQrPairingLink();

        using var bridge = CreateBridge("test-qr", host);
        var attempt = bridge.LiveWorkspace.BeginPairingByTarget(qrUri);

        Assert.Equal(qrUri, attempt.PairingUri);
        var paired = await attempt.Completion.WaitAsync(TimeoutLimit, ct);
        Assert.True(paired);

        var syncedHost = Assert.Single(bridge.LiveWorkspace.Hosts);
        Assert.Equal(host.DeviceId, syncedHost.Id);
        Assert.True(syncedHost.IsPaired);
        Assert.True(syncedHost.IsOnline);
    }

    [Fact]
    public async Task LiveConversation_StreamsAcpV2Deltas_SendsPrompts_AndResolvesApprovals()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("ACP Host");
        host.OpenPairing();

        using var bridge = CreateBridge("test-acp", host);
        await bridge.LiveWorkspace.PairWithCodeAsync(LoopbackRemoteHost.DirectAddress, cancellationToken: ct);

        var syncedHost = Assert.Single(bridge.LiveWorkspace.Hosts);
        var project = Assert.Single(syncedHost.Projects);
        var guiSession = project.Sessions.Single(s => s.IsGuiConversation);

        var initialEntries = await bridge.LiveWorkspace.AttachConversationAsync(guiSession, cancellationToken: ct);
        Assert.Equal(2, initialEntries.Count);
        Assert.True(initialEntries[0].IsUser);
        Assert.NotNull(initialEntries[1].Approval);

        var changedCount = 0;
        bridge.LiveWorkspace.Changed += () => Interlocked.Increment(ref changedCount);

        var sent = await bridge.LiveWorkspace.SendConversationMessageAsync(guiSession, "Run AwAUI tests", ct);
        Assert.True(sent.IsUser);
        Assert.Equal("Run AwAUI tests", host.ReceivedPrompts.Single().Text);

        await host.PushAcpV2DeltaReplyAsync(guiSession.Id, "asst-live", "All tests ", "passed!", ct);

        await WaitUntilAsync(
            () => bridge.LiveWorkspace.GetConversationEntries(guiSession)
                .Any(e => !e.IsUser && e.Markdown.Contains("All tests passed!", StringComparison.Ordinal)),
            ct);

        Assert.True(Volatile.Read(ref changedCount) > 0);

        var approval = Assert.Single(bridge.LiveWorkspace.PendingApprovals);
        await bridge.LiveWorkspace.ResolveApprovalAsync(approval, allow: true, ct);

        Assert.Empty(bridge.LiveWorkspace.PendingApprovals);
        var response = Assert.Single(host.ReceivedApprovalResponses);
        Assert.Equal(approval.Id, response.EntryId);
        Assert.Equal("allow_once", response.OptionId);
    }

    [Fact]
    public async Task LiveTerminal_Files_GitChanges_Sessions_AndBots_RoundTripOverEncryptedChannel()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Full Capability Host");
        host.OpenPairing();

        using var bridge = CreateBridge("test-full", host);
        await bridge.LiveWorkspace.PairWithCodeAsync(LoopbackRemoteHost.DirectAddress, cancellationToken: ct);

        var syncedHost = Assert.Single(bridge.LiveWorkspace.Hosts);
        var project = Assert.Single(syncedHost.Projects);

        // Session lifecycle: create -> rename -> restart -> close
        var createdSession = await bridge.LiveWorkspace.CreateSessionAsync(
            project,
            new NewSessionRequest(SessionKind.Terminal),
            ct);
        await bridge.LiveWorkspace.RenameSessionAsync(createdSession, "Build Shell", ct);
        Assert.Equal("Build Shell", createdSession.Title);
        await bridge.LiveWorkspace.RestartSessionAsync(createdSession, ct);
        Assert.Contains(createdSession.Id, host.RestartedItems);

        // Terminal mirroring: attach, receive output bytes, write input, claim & release size
        var termFactory = bridge.LiveWorkspace.OpenTerminal(createdSession);
        var termConn = termFactory.Start(new LaunchSpec("zsh", [], project.Path, new Dictionary<string, string>()), 80, 24);
        var receivedOutput = new StringBuilder();
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var outputSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pumpTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var chunk in termConn.ReadOutputAsync(readCts.Token))
                {
                    receivedOutput.Append(Encoding.UTF8.GetString(chunk.Span));
                    if (receivedOutput.ToString().Contains("hello-from-host", StringComparison.Ordinal))
                    {
                        outputSeen.TrySetResult();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, ct);

        await outputSeen.Task.WaitAsync(TimeoutLimit, ct);
        await termConn.WriteAsync(Encoding.UTF8.GetBytes("echo ok\r"), ct);
        await WaitUntilAsync(() => host.ReceivedTerminalInputs.Any(s => s.Contains("echo ok", StringComparison.Ordinal)), ct);

        await bridge.LiveWorkspace.ClaimSizeAsync(createdSession, 64, 30);
        Assert.Contains(host.ReceivedResizes, r => r.Columns == 64 && r.Rows == 30 && r.Claim);
        await bridge.LiveWorkspace.ReleaseSizeAsync(createdSession);
        Assert.True(host.ReleaseSizeCount >= 1);

        readCts.Cancel();
        await termConn.DisposeAsync();
        await pumpTask;
        bridge.LiveWorkspace.CloseTerminal(createdSession);

        await bridge.LiveWorkspace.CloseSessionAsync(createdSession, ct);
        Assert.DoesNotContain(project.Sessions, s => s.Id == createdSession.Id);

        // Files & Git changes
        var files = await bridge.LiveWorkspace.ListFilesAsync(project, cancellationToken: ct);
        Assert.Contains(files, f => f.Name == "README.md" && f.Kind == RemoteFileKind.Markdown);
        Assert.DoesNotContain(files, f => f.Name == ".git");

        var readme = await bridge.LiveWorkspace.ReadFileAsync(project, "README.md", ct);
        Assert.Equal(RemoteFileKind.Markdown, readme.Kind);
        Assert.Contains("# Octopus Live", readme.Text);

        await bridge.LiveWorkspace.SaveFileAsync(project, "README.md", "# Updated Remote", ct);
        var updatedReadme = await bridge.LiveWorkspace.ReadFileAsync(project, "README.md", ct);
        Assert.Equal("# Updated Remote", updatedReadme.Text);

        var changes = await bridge.LiveWorkspace.GetChangesAsync(project, ct);
        var change = Assert.Single(changes);
        Assert.Equal("src/Program.cs", change.Path);
        Assert.Equal(3, change.AddedLines);
        Assert.Equal(1, change.RemovedLines);

        // Bots & schedules
        var newBot = await bridge.LiveWorkspace.CreateBotAsync(syncedHost, "Nightly Guard", "claude", "# Guard soul", ct);
        Assert.Equal("Nightly Guard", newBot.Name);
        Assert.Contains(syncedHost.Bots, b => b.Id == newBot.Id);

        var schedule = syncedHost.Bots.First(b => b.Schedules.Count > 0).Schedules[0];
        await bridge.LiveWorkspace.ToggleScheduleAsync(schedule, enabled: false, ct);
        Assert.False(syncedHost.Bots.First(b => b.Id == schedule.BotId).Schedules.First(s => s.Id == schedule.Id).IsEnabled);
    }

    [Fact]
    public async Task ConnectionDrop_TransitionsHostOffline_AndReconnectResyncsWorkspaceAndConversations()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Reconnect Host");
        host.OpenPairing();

        using var bridge = CreateBridge("test-reconnect", host);
        await bridge.LiveWorkspace.PairWithCodeAsync(LoopbackRemoteHost.DirectAddress, cancellationToken: ct);

        var syncedHost = Assert.Single(bridge.LiveWorkspace.Hosts);
        var project = Assert.Single(syncedHost.Projects);
        var guiSession = project.Sessions.Single(s => s.IsGuiConversation);
        await bridge.LiveWorkspace.AttachConversationAsync(guiSession, cancellationToken: ct);

        // Push a live item/changed event from the host and confirm immediate reflection.
        await host.PushItemActivityAsync(project.Id, guiSession.Id, ItemActivities.Working, ct);
        await WaitUntilAsync(() => guiSession.Activity == SessionActivity.Working, ct);

        // Drop the active host-side connection abruptly.
        await host.DropActiveConnectionAsync();
        await WaitUntilAsync(() => syncedHost.Link == HostLink.Offline, ct);

        // Reconnect explicitly and verify both the host and attached ACP conversation recover cleanly.
        host.PostReconnectMessage = "Recovered after reconnect";
        await bridge.LiveWorkspace.ReconnectHostAsync(syncedHost.Id, ct);

        Assert.Equal(HostLink.Lan, syncedHost.Link);
        Assert.True(host.ConnectionCount >= 2);
        await WaitUntilAsync(
            () => bridge.LiveWorkspace.GetConversationEntries(guiSession)
                .Any(e => e.Markdown.Contains("Recovered after reconnect", StringComparison.Ordinal)),
            ct);
    }

    [Fact]
    public async Task MobileRemoteClientBridge_BindsToMobileHost_AndRendersInHeadlessPhoneShell()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Phone Shell Host");
        host.OpenPairing();

        using var bridge = CreateBridge("test-shell", host);
        await bridge.LiveWorkspace.PairWithCodeAsync(LoopbackRemoteHost.DirectAddress, cancellationToken: ct);

        using var session = MobileAwTestApp.Fresh();
        bridge.BindToMobileHost();
        Assert.Same(bridge.Workspace, MobileHost.Workspace);
        Assert.Same(bridge.Account, MobileHost.Account);

        using var phone = session.LaunchPhone();
        Assert.NotNull(phone.Shell);
        Assert.Single(MobileHost.Workspace.Hosts);
        Assert.Equal("Phone Shell Host", MobileHost.Workspace.Hosts[0].Name);
    }

    [Fact]
    public async Task LiveConversation_StreamingBurst_NotifiesOnlyTheConversation_AtALimitedRate_AndEndsWithTheFullText()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Streaming Host");
        host.OpenPairing();
        using var ui = new PostingDispatcher();
        using var bridge = CreateBridge("test-burst", host, ui.Post);
        var (workspace, guiSession) = await AttachGuiSessionAsync(bridge, ct);
        await host.PushAcpTextAsync(guiSession.Id, "asst", "start", ct);
        await WaitUntilAsync(() => ui.Run(() => guiSession.Activity) == SessionActivity.Working, ct);
        await ui.DrainAsync();
        var untouched = ui.Run(() => workspace.GetConversationEntries(guiSession)[0]);

        var globalChanges = 0;
        var conversationChanges = 0;
        var lastSeen = string.Empty;
        workspace.Changed += () => Interlocked.Increment(ref globalChanges);
        workspace.ConversationChanged += changed =>
        {
            Assert.Same(guiSession, changed);
            Interlocked.Increment(ref conversationChanges);
            Volatile.Write(ref lastSeen, workspace.GetConversationEntries(guiSession)[^1].Markdown);
        };

        // Longer than the 120 characters the session summary keeps, so the summary cannot be what refreshes the page.
        const int deltas = 200;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < deltas; i++)
        {
            await host.PushAcpTextAsync(guiSession.Id, "asst", $" w{i}", ct);
        }

        await WaitUntilAsync(() => Volatile.Read(ref lastSeen).EndsWith($" w{deltas - 1}", StringComparison.Ordinal), ct);
        var allowed = (watch.ElapsedMilliseconds / LiveRemoteWorkspace.ConversationPublishIntervalMs) + 2;

        Assert.InRange(Volatile.Read(ref conversationChanges), 1, allowed);
        Assert.Equal(0, Volatile.Read(ref globalChanges));
        Assert.Same(untouched, ui.Run(() => workspace.GetConversationEntries(guiSession)[0]));

        // The list pages were not told about the text, so leaving the conversation has to refresh them.
        await workspace.DetachConversationAsync(guiSession, ct);
        await WaitUntilAsync(() => Volatile.Read(ref globalChanges) > 0, ct);
    }

    [Fact]
    public async Task LiveConversation_SequenceGap_ResyncsFromASnapshot_WhenTheUiDispatcherPosts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Gap Host");
        host.OpenPairing();
        using var ui = new PostingDispatcher();
        using var bridge = CreateBridge("test-gap", host, ui.Post);
        var (workspace, guiSession) = await AttachGuiSessionAsync(bridge, ct);

        host.PostReconnectMessage = "Recovered from the snapshot";
        host.SkipAcpSequence();
        await host.PushAcpTextAsync(guiSession.Id, "asst", "after a lost update", ct);

        await WaitUntilAsync(
            () => workspace.GetConversationEntries(guiSession)
                .Any(static e => e.Markdown.Contains("Recovered from the snapshot", StringComparison.Ordinal)),
            ct);
    }

    [Fact]
    public async Task LiveConversation_ResolvedApproval_StaysResolvedWhileTheReplyStreams()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Approval Host");
        host.OpenPairing();
        using var ui = new PostingDispatcher();
        using var bridge = CreateBridge("test-approval-stream", host, ui.Post);
        var (workspace, guiSession) = await AttachGuiSessionAsync(bridge, ct);
        var approval = ui.Run(() => Assert.Single(workspace.PendingApprovals));
        await workspace.ResolveApprovalAsync(approval, allow: true, ct);

        await host.PushAcpTextAsync(guiSession.Id, "asst", "Running it now", ct);
        await WaitUntilAsync(() => workspace.GetConversationEntries(guiSession).Any(static e => e.Markdown == "Running it now"), ct);

        Assert.True(workspace.GetConversationEntries(guiSession).Single(static e => e.Approval is not null).Approval!.IsResolved);
        Assert.Empty(ui.Run(() => workspace.PendingApprovals.ToList()));
    }

    [Fact]
    public async Task ConversationDetails_ComeWithTheSnapshot_AndFollowUpdatesFieldByField()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Details Host");
        host.OpenPairing();
        host.PrepareSnapshot = static snapshot =>
        {
            snapshot.HasEarlier = true;
            snapshot.QueuedCount = 1;
            snapshot.QueuedPrompts = [new AcpQueuedPromptMessage { Id = "q-1", Text = "then lint", Attachments = ["/tmp/a.png"] }];
            snapshot.Tasks = [new AcpWorkflowTaskMessage { Id = "1", Title = "Build", Status = "in_progress" }];
            snapshot.Composer = new AcpComposerMessage
            {
                Models = [new AcpOptionMessage { Id = "opus", Label = "Opus" }, new AcpOptionMessage { Id = "sonnet", Label = "Sonnet" }],
                Model = "opus",
                ShowFastToggle = true,
                Commands = [new AcpSlashCommandMessage { Name = "deploy" }],
            };
        };
        using var ui = new PostingDispatcher();
        using var bridge = CreateBridge("test-details", host, ui.Post);
        var (workspace, session) = await AttachGuiSessionAsync(bridge, ct);

        var details = workspace.GetConversationDetails(session);
        Assert.True(details.HasEarlier);
        Assert.True(details.CanAttach);
        Assert.Equal("then lint", Assert.Single(details.Queue).Text);
        Assert.True(Assert.Single(details.Tasks).IsInProgress);
        Assert.Equal("opus", details.Choices.Model);
        Assert.False(details.Choices.FastMode);
        Assert.Null(details.Choices.ThinkingEnabled);
        Assert.Equal("/deploy", Assert.Single(details.Choices.Commands));

        // Streaming text leaves the instance alone, which is what spares the composer a repaint.
        await host.PushAcpTextAsync(session.Id, "asst", "word", ct);
        await WaitUntilAsync(() => workspace.GetConversationEntries(session).Count == 3, ct);
        Assert.Same(details, workspace.GetConversationDetails(session));

        await host.PushAcpUpdateAsync(session.Id, static u => u.Composer = new AcpComposerMessage
        {
            Models = [new AcpOptionMessage { Id = "opus", Label = "Opus" }],
            Model = "opus",
            Commands =
            [
                new AcpSlashCommandMessage { Name = "plan", Description = "Plan first", Prefix = "/" },
                new AcpSlashCommandMessage { Name = "tdd", Description = "Test driven", IsSkill = true, Prefix = "$" },
            ],
        }, ct);
        await WaitUntilAsync(() => workspace.GetConversationDetails(session).Choices.SlashCommands.Count == 2, ct);
        details = workspace.GetConversationDetails(session);
        Assert.Equal(["/plan", "$tdd"], details.Choices.Commands);
        var skill = Assert.Single(details.Choices.SlashCommands, static c => c.IsSkill);
        Assert.Equal(("tdd", "$tdd", "Test driven"), (skill.Name, skill.InsertToken, skill.Description));

        await host.PushAcpUpdateAsync(session.Id, static u => u.QueuedPrompts = [], ct);
        await WaitUntilAsync(() => workspace.GetConversationDetails(session).QueuedCount == 0, ct);
        details = workspace.GetConversationDetails(session);
        Assert.Empty(details.Queue);
        Assert.Single(details.Tasks);
        Assert.Equal("opus", details.Choices.Model);
        Assert.True(details.HasEarlier);
    }

    [Fact]
    public async Task AHostWithoutMentions_OffersNone_InsteadOfFailing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Old Host") { OmittedCapability = RemoteMethods.CapabilityAcpMentions };
        host.OpenPairing();
        using var bridge = CreateBridge("test-old-mentions", host);
        var (workspace, session) = await AttachGuiSessionAsync(bridge, ct);

        Assert.Empty(await workspace.ListMentionTargetsAsync(session, ct));

        await workspace.SendConversationMessageAsync(session, new ConversationMessage(
            "ask @Claude",
            Mentions: [new ConversationMention("agent", "claude", "@Claude", "claude")]), ct);
        Assert.Null(Assert.Single(host.ReceivedPrompts).Mentions);
    }

    [Fact]
    public async Task ConversationRequests_ReachTheHost_WithAttachmentsOptionsAndQueueActions()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Request Host") { OmittedCapability = RemoteMethods.CapabilityFileStream };
        host.OpenPairing();
        using var bridge = CreateBridge("test-requests", host);
        var (workspace, session) = await AttachGuiSessionAsync(bridge, ct);

        var progress = new List<double>();
        var bytes = Enumerable.Range(0, 100_000).Select(static i => (byte)i).ToArray();
        var path = await workspace.UploadConversationAttachmentAsync(session, "a.png", bytes, new RecordingProgress(progress), ct);
        Assert.Equal("/host/a.png", path);
        Assert.Equal(bytes, host.UploadedBytes);
        Assert.Equal(1, progress[^1]);

        await workspace.SendConversationMessageAsync(session, new ConversationMessage(
            "look @Codex（重构）",
            [path],
            Immediate: true,
            [new ConversationMention("session", "s-9", "@Codex（重构）", "codex")]), ct);
        var prompt = Assert.Single(host.ReceivedPrompts);
        Assert.Equal([path], prompt.Attachments);
        Assert.True(prompt.Immediate);
        var mention = Assert.Single(prompt.Mentions!);
        Assert.Equal(("session", "s-9", "@Codex（重构）", "codex"), (mention.Kind, mention.TargetId, mention.Text, mention.AgentId));

        // Kinds this app does not know could not be sent back, so they are not offered.
        var targets = await workspace.ListMentionTargetsAsync(session, ct);
        Assert.Equal(2, targets.Count);
        Assert.Equal(("session", "s-9", "Codex", "重构"), (targets[0].Kind, targets[0].TargetId, targets[0].Name, targets[0].Detail));
        Assert.Equal(("device-agent", "host-2/claude", "MacBook/Claude", "claude"), (targets[1].Kind, targets[1].TargetId, targets[1].Name, targets[1].AgentId));

        Assert.Equal([path], workspace.GetConversationEntries(session)[^1].Attachments);

        await workspace.SetConversationOptionAsync(session, AcpOptionKinds.Custom, "true", "verbose", ct);
        var option = Assert.Single(host.ReceivedOptions);
        Assert.Equal(("custom", "true", "verbose"), (option.Kind, option.Value, option.ConfigId));

        await workspace.ManageConversationQueueAsync(session, AcpQueueActions.MoveUp, "q-2", ct);
        var action = Assert.Single(host.ReceivedQueueActions);
        Assert.Equal(("moveUp", "q-2"), (action.Action, action.PromptId));
    }

    [Fact]
    public async Task SendingBehindARunningTurn_LeavesTheTimelineAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Queue Host");
        host.OpenPairing();
        using var bridge = CreateBridge("test-queue", host);
        var (workspace, session) = await AttachGuiSessionAsync(bridge, ct);
        await host.PushAcpTextAsync(session.Id, "asst", "working", ct);
        await WaitUntilAsync(() => session.Activity == SessionActivity.Working, ct);
        var count = workspace.GetConversationEntries(session).Count;

        await workspace.SendConversationMessageAsync(session, "next one", ct);

        Assert.Single(host.ReceivedPrompts);
        Assert.Equal(count, workspace.GetConversationEntries(session).Count);
    }

    [Fact]
    public async Task EarlierEntries_ArePrependedOnce_AndSurviveAFreshSnapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("History Host");
        host.OpenPairing();
        host.PrepareSnapshot = static snapshot => snapshot.HasEarlier = true;
        using var bridge = CreateBridge("test-history", host);
        var (workspace, session) = await AttachGuiSessionAsync(bridge, ct);

        Assert.True(await workspace.LoadEarlierConversationEntriesAsync(session, ct));

        Assert.Equal("u-1", Assert.Single(host.ReceivedHistoryRequests).BeforeId);
        Assert.Equal(["old-1", "old-2", "u-1", "appr-1"], workspace.GetConversationEntries(session).Select(static e => e.Id));
        Assert.False(workspace.GetConversationDetails(session).HasEarlier);

        // A reconnect answers with the latest entries only.
        await workspace.AttachConversationAsync(session, reconnect: true, ct);
        Assert.Equal(["old-1", "old-2", "u-1", "appr-1"], workspace.GetConversationEntries(session).Select(static e => e.Id));
        Assert.False(workspace.GetConversationDetails(session).HasEarlier);
    }

    [Fact]
    public async Task AssistantTurn_KeepsThinkingToolsAndTextInOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Blocks Host");
        host.OpenPairing();
        using var bridge = CreateBridge("test-blocks", host);
        var (workspace, session) = await AttachGuiSessionAsync(bridge, ct);

        await host.PushAcpUpdateAsync(session.Id, static u => u.Upserts =
        [
            new AcpEntryMessage
            {
                Id = "v2",
                Tools =
                [
                    new AcpToolMessage { Id = "t1", Kind = "execute", Command = "ls", Status = "failed", ExitCode = 2, Output = "nope" },
                    new AcpToolMessage { Id = "t2", Kind = "read", Path = "a.cs", Status = "in_progress" },
                ],
                Blocks =
                [
                    new AcpBlockMessage { Id = "b1", Kind = AcpBlockKinds.Thought, Text = "hmm" },
                    new AcpBlockMessage { Id = "b2", Kind = AcpBlockKinds.Tool, ToolId = "t1" },
                    new AcpBlockMessage { Id = "b3", Kind = AcpBlockKinds.Markdown, Text = "Failed." },
                ],
            },
            new AcpEntryMessage
            {
                Id = "v1",
                Thought = "older host",
                Text = "Answer",
                ErrorText = "limit",
                Plan = [new AcpPlanEntryMessage { Content = "one", Status = "completed" }],
            },
        ], ct);
        await WaitUntilAsync(() => workspace.GetConversationEntries(session).Count == 4, ct);

        var entries = workspace.GetConversationEntries(session);
        var v2 = entries.Single(static e => e.Id == "v2");
        // t2 has no block of its own; it must not vanish.
        Assert.Equal(["b1", "tool:t1", "tool:t2", "b3"], v2.Blocks!.Select(static b => b.Id));
        var failed = v2.Blocks![1].Step!;
        Assert.Equal((true, false, 2, "nope"), (failed.Failed, failed.IsRunning, failed.ExitCode!.Value, failed.Output));
        Assert.True(v2.Blocks[2].Step!.IsRunning);

        var v1 = entries.Single(static e => e.Id == "v1");
        Assert.Equal(
            [ConversationBlockKind.Thought, ConversationBlockKind.Plan, ConversationBlockKind.Markdown],
            v1.Blocks!.Select(static b => b.Kind));
        Assert.Equal("limit", v1.ErrorText);
    }

    private sealed class RecordingProgress(List<double> reports) : IProgress<double>
    {
        public void Report(double value) => reports.Add(value);
    }

    private static async Task<(LiveRemoteWorkspace Workspace, RemoteSession Session)> AttachGuiSessionAsync(
        MobileRemoteClientBridge bridge,
        CancellationToken ct)
    {
        var workspace = bridge.LiveWorkspace;
        await workspace.PairWithCodeAsync(LoopbackRemoteHost.DirectAddress, cancellationToken: ct);
        await WaitUntilAsync(() => workspace.Hosts.Count == 1 && workspace.Hosts[0].Projects.Count == 1, ct);
        var guiSession = workspace.Hosts[0].Projects[0].Sessions.Single(static s => s.IsGuiConversation);
        await workspace.AttachConversationAsync(guiSession, cancellationToken: ct);
        return (workspace, guiSession);
    }

    /// <summary>Always posts, as the platform dispatcher does on a phone, instead of running the action inline.</summary>
    private sealed class PostingDispatcher : IDisposable
    {
        private readonly BlockingCollection<Action> _queue = [];
        private readonly Thread _thread;

        public PostingDispatcher()
        {
            _thread = new Thread(() =>
            {
                foreach (var action in _queue.GetConsumingEnumerable()) action();
            })
            { IsBackground = true };
            _thread.Start();
        }

        public void Post(Action action)
        {
            // Late connection callbacks may still arrive while the test shuts down.
            if (!_queue.IsAddingCompleted) _queue.TryAdd(action);
        }

        public Task DrainAsync()
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(done.SetResult);
            return done.Task;
        }

        public T Run<T>(Func<T> read)
        {
            T value = default!;
            using var done = new ManualResetEventSlim();
            Post(() =>
            {
                value = read();
                done.Set();
            });
            Assert.True(done.Wait(TimeoutLimit));
            return value;
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeoutLimit);
        }
    }

    private MobileRemoteClientBridge CreateBridge(string subFolder, LoopbackRemoteHost host, Action<Action>? dispatchToUi = null)
    {
        var dir = Path.Combine(_tempDir, subFolder);
        Directory.CreateDirectory(dir);
        var store = new InMemoryMobileRemoteStore(dir);
        return new MobileRemoteClientBridge(
            store,
            deviceName: "Test iPhone",
            officialServer: string.Empty,
            dispatchToUi: dispatchToUi,
            dial: host.DialAsync,
            startBackgroundRefresh: false,
            localOnly: true);
    }

    [Fact]
    public async Task LiveRemoteWorkspace_BotConfig_MapsAgentProvidersAndSwitchesAgentAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new LoopbackRemoteHost("Bot Config Host");
        host.OpenPairing();

        using var bridge = CreateBridge("test-bot-config", host);
        var workspace = bridge.LiveWorkspace;
        var attempt = workspace.BeginPairingByTarget(LoopbackRemoteHost.DirectAddress);
        Assert.True(await attempt.Completion.WaitAsync(TimeoutLimit, ct));
        await WaitUntilAsync(() => workspace.Hosts.Count == 1 && workspace.Hosts[0].Bots.Count > 0, ct);

        var remoteHost = workspace.Hosts[0];
        var claudeAgent = Assert.Single(remoteHost.Agents, static a => a.Id == "claude");
        var codexAgent = Assert.Single(remoteHost.Agents, static a => a.Id == "codex");
        Assert.Equal(["cowork"], claudeAgent.Providers!.Select(static p => p.Id));
        Assert.Equal(["openai-gateway"], codexAgent.Providers!.Select(static p => p.Id));

        var bot = remoteHost.Bots[0];
        Assert.Equal("claude", bot.AgentId);

        await workspace.UpdateBotConfigAsync(bot, agentId: null, backendRef: "provider:cowork", model: "claude-opus-4-6", ct);
        Assert.Equal("provider:cowork", bot.BackendRef);
        Assert.Equal("claude-opus-4-6", bot.Model);

        // Switching agent clears previous backend/model on the host and updates bot.AgentId locally.
        await workspace.UpdateBotConfigAsync(bot, agentId: "codex", backendRef: null, model: null, ct);
        Assert.Equal("codex", bot.AgentId);
        Assert.Null(bot.BackendRef);
        Assert.Null(bot.Model);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeoutLimit;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20, cancellationToken);
        }

        Assert.True(predicate(), "Timed out waiting for live remote workspace state update.");
    }

    /// <summary>
    /// Full in-process E2E encrypted loopback host running real <see cref="SecureChannel"/> +
    /// <see cref="RemoteConnection"/> + <see cref="RemoteHello"/> over <see cref="InMemoryTransport"/>.
    /// </summary>
    private sealed class LoopbackRemoteHost : IDisposable
    {
        public const string DirectAddress = "ws://127.0.0.1:47600";

        private readonly DeviceIdentity _identity = DeviceIdentity.Create();
        private readonly LoopbackAcceptPolicy _door = new();
        private readonly string _hostName;
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        private readonly List<ItemMessage> _items = [];
        private readonly List<BotMessage> _bots = [];
        private readonly Lock _gate = new();
        private RemoteConnection? _activeConnection;
        private long _acpSequence = 1;
        private int _nextId = 10;

        public void AddItem(ItemMessage item) => _items.Add(item);

        public LoopbackRemoteHost(string hostName)
        {
            _hostName = hostName;
            _door.ApprovePairing = (_, _, code, _) =>
            {
                LastHostPairingCode = code;
                return Task.FromResult(true);
            };

            _files["/repo/octopus/README.md"] = Encoding.UTF8.GetBytes("# Octopus Live\n");

            _items.Add(new ItemMessage
            {
                Id = "item-gui-1",
                ProjectId = "proj-1",
                Kind = ItemKinds.Agent,
                Title = "ACP Refactor",
                AgentId = "claude",
                Model = "Claude Opus 4.6",
                Effort = "High",
                Activity = ItemActivities.Waiting,
                Surface = ItemSurfaces.Gui,
                IsRunning = true,
            });
            _items.Add(new ItemMessage
            {
                Id = "item-term-1",
                ProjectId = "proj-1",
                Kind = ItemKinds.Terminal,
                Title = "zsh",
                Activity = ItemActivities.Idle,
                Surface = ItemSurfaces.Terminal,
                IsRunning = true,
            });

            _bots.Add(new BotMessage
            {
                Id = "bot-1",
                Name = "Release Guardian",
                Slug = "release-guardian",
                AgentId = "claude",
                Color = "#D97757",
                SoulSummary = "Automated CI monitor",
                HomePath = "/bots/guardian",
                Channels =
                [
                    new BotChannelMessage
                    {
                        Id = "ch-1",
                        ProviderId = "slack",
                        DisplayName = "#releases",
                        Enabled = true,
                        State = "connected",
                    },
                ],
                Items =
                [
                    new BotWorkItemMessage
                    {
                        Id = "sched-1",
                        Title = "Daily Health Digest",
                        Status = "planned",
                        Meta = "09:00 daily",
                    },
                ],
            });
        }

        public string DeviceId => _identity.PublicKey.DeviceId;
        public string? LastHostPairingCode { get; private set; }
        public int ConnectionCount { get; private set; }
        public string? PostReconnectMessage { get; set; }
        public ConcurrentQueue<AcpPromptMessage> ReceivedPrompts { get; } = new();
        public ConcurrentQueue<AcpRespondMessage> ReceivedApprovalResponses { get; } = new();
        public ConcurrentQueue<AcpSetOptionMessage> ReceivedOptions { get; } = new();
        public ConcurrentQueue<AcpQueueActionMessage> ReceivedQueueActions { get; } = new();
        public ConcurrentQueue<AcpHistoryRequestMessage> ReceivedHistoryRequests { get; } = new();
        public byte[] UploadedBytes { get; private set; } = [];
        public string? OmittedCapability { get; set; }
        public Action<AcpSnapshotMessage>? PrepareSnapshot { get; set; }
        public ConcurrentQueue<string> RestartedItems { get; } = new();
        public ConcurrentQueue<string> ReceivedTerminalInputs { get; } = new();
        public ConcurrentQueue<ResizeMessage> ReceivedResizes { get; } = new();
        public int ReleaseSizeCount { get; private set; }

        public void OpenPairing() => _door.PairingOpen = true;

        public string CreateOneTimeQrPairingLink()
        {
            var token = RandomNumberGenerator.GetBytes(16);
            _door.OneTimeToken = token;
            return new PairingLink(_identity.PublicKey.DeviceId, _identity.PublicKey.Fingerprint(), token, _hostName, [DirectAddress]).ToString();
        }

        public Task<IMessageTransport> DialAsync(Uri address, CancellationToken cancellationToken)
        {
            var (clientSide, hostSide) = InMemoryTransport.CreatePair();
            _ = Task.Run(() => AcceptLoopAsync(hostSide, cancellationToken), CancellationToken.None);
            return Task.FromResult<IMessageTransport>(clientSide);
        }

        public async Task DropActiveConnectionAsync()
        {
            RemoteConnection? active;
            lock (_gate)
            {
                active = _activeConnection;
                _activeConnection = null;
            }

            if (active is not null)
            {
                await active.DisposeAsync().ConfigureAwait(false);
            }
        }

        public async Task PushItemActivityAsync(string projectId, string itemId, string activity, CancellationToken cancellationToken)
        {
            var active = _activeConnection ?? throw new InvalidOperationException("No active loopback connection.");
            var item = _items.First(i => i.Id == itemId);
            item.Activity = activity;
            await active.NotifyAsync(RemoteMethods.ItemChanged, item, RemoteJsonContext.Default.ItemMessage, cancellationToken).ConfigureAwait(false);
        }

        public async Task PushAcpV2DeltaReplyAsync(string itemId, string entryId, string part1, string part2, CancellationToken cancellationToken)
        {
            var active = _activeConnection ?? throw new InvalidOperationException("No active loopback connection.");
            var seq1 = Interlocked.Increment(ref _acpSequence);
            await active.NotifyAsync(
                RemoteMethods.AcpUpdate,
                new AcpUpdateMessage
                {
                    ItemId = itemId,
                    Sequence = seq1,
                    State = AcpStates.Working,
                    BlockDeltas =
                    [
                        new AcpBlockDeltaMessage
                        {
                            EntryId = entryId,
                            BlockId = "blk-1",
                            Kind = AcpBlockKinds.Markdown,
                            AppendText = part1,
                            IsStreaming = true,
                        },
                    ],
                },
                RemoteJsonContext.Default.AcpUpdateMessage,
                cancellationToken).ConfigureAwait(false);

            var seq2 = Interlocked.Increment(ref _acpSequence);
            await active.NotifyAsync(
                RemoteMethods.AcpUpdate,
                new AcpUpdateMessage
                {
                    ItemId = itemId,
                    Sequence = seq2,
                    State = AcpStates.Ready,
                    BlockDeltas =
                    [
                        new AcpBlockDeltaMessage
                        {
                            EntryId = entryId,
                            BlockId = "blk-1",
                            Kind = AcpBlockKinds.Markdown,
                            AppendText = part2,
                            IsStreaming = false,
                        },
                    ],
                },
                RemoteJsonContext.Default.AcpUpdateMessage,
                cancellationToken).ConfigureAwait(false);
        }

        public async Task PushAcpUpdateAsync(string itemId, Action<AcpUpdateMessage> fill, CancellationToken cancellationToken)
        {
            var active = _activeConnection ?? throw new InvalidOperationException("No active loopback connection.");
            var update = new AcpUpdateMessage { ItemId = itemId, Sequence = Interlocked.Increment(ref _acpSequence) };
            fill(update);
            await active.NotifyAsync(RemoteMethods.AcpUpdate, update, RemoteJsonContext.Default.AcpUpdateMessage, cancellationToken).ConfigureAwait(false);
        }

        public void SkipAcpSequence() => Interlocked.Increment(ref _acpSequence);

        public async Task PushAcpTextAsync(string itemId, string entryId, string text, CancellationToken cancellationToken)
        {
            var active = _activeConnection ?? throw new InvalidOperationException("No active loopback connection.");
            await active.NotifyAsync(
                RemoteMethods.AcpUpdate,
                new AcpUpdateMessage
                {
                    ItemId = itemId,
                    Sequence = Interlocked.Increment(ref _acpSequence),
                    State = AcpStates.Working,
                    BlockDeltas =
                    [
                        new AcpBlockDeltaMessage
                        {
                            EntryId = entryId,
                            BlockId = "blk-1",
                            Kind = AcpBlockKinds.Markdown,
                            AppendText = text,
                            IsStreaming = true,
                        },
                    ],
                },
                RemoteJsonContext.Default.AcpUpdateMessage,
                cancellationToken).ConfigureAwait(false);
        }

        private async Task AcceptLoopAsync(IMessageTransport hostSide, CancellationToken cancellationToken)
        {
            try
            {
                var channel = await SecureChannel.AcceptAsync(
                    hostSide,
                    _identity,
                    new DeviceDescription(_hostName, DeviceKind.Desktop),
                    _door,
                    cancellationToken).ConfigureAwait(false);

                _door.Paired.Add(channel.Peer);

                var connection = new RemoteConnection(channel);
                RegisterHandlers(connection);

                lock (_gate)
                {
                    _activeConnection = connection;
                    ConnectionCount++;
                }

                connection.Start();
            }
            catch (Exception e) when (e is IOException or HandshakeException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        private void RegisterHandlers(RemoteConnection connection)
        {
            var json = RemoteJsonContext.Default;
            var hostHello = new HelloMessage
            {
                Protocol = RemoteProtocol.Version,
                MinProtocol = RemoteProtocol.Version,
                MaxProtocol = RemoteProtocol.LatestVersion,
                AppVersion = "1.0.0-test",
                Capabilities = [.. MobileRemoteClientBridge.Hello.Capabilities.Where(c => c != OmittedCapability)],
                HostInfo = new HostInfoMessage
                {
                    Name = _hostName,
                    Os = "macos",
                    AppVersion = "1.0.0-test",
                    Home = "/Users/dev",
                },
            };

            RemoteHello.Answer(connection, hostHello, _ => { });

            connection.Handle(RemoteMethods.HostInfo, json.Nothing, json.HostInfoMessage, (_, _) =>
                Task.FromResult(hostHello.HostInfo!));

            connection.Handle(RemoteMethods.ProjectList, json.Nothing, json.ProjectListMessage, (_, _) =>
                Task.FromResult(new ProjectListMessage
                {
                    Projects =
                    [
                        new ProjectMessage
                        {
                            Id = "proj-1",
                            Name = "Octopus",
                            Path = "/repo/octopus",
                            Color = "#5B5BD6",
                            IsGitRepository = true,
                            DefaultBranch = "main",
                            Workspaces =
                            [
                                new WorkspaceMessage
                                {
                                    Id = "wt-1",
                                    Name = "main",
                                    Branch = "main",
                                    Path = "/repo/octopus",
                                },
                            ],
                        },
                    ],
                }));

            connection.Handle(RemoteMethods.ItemList, json.ProjectRefMessage, json.ItemListMessage, (req, _) =>
            {
                lock (_gate)
                {
                    return Task.FromResult(new ItemListMessage
                    {
                        Items = [.. _items.Where(i => i.ProjectId == req.ProjectId)],
                    });
                }
            });

            connection.Handle(RemoteMethods.ItemCreate, json.CreateItemMessage, json.ItemMessage, (req, _) =>
            {
                var created = new ItemMessage
                {
                    Id = $"item-{Interlocked.Increment(ref _nextId)}",
                    ProjectId = req.ProjectId,
                    Kind = req.Kind,
                    Title = req.Title ?? (req.Kind == ItemKinds.Terminal ? "Terminal" : "Agent"),
                    AgentId = req.AgentId,
                    Model = req.Model,
                    Effort = req.Effort,
                    Surface = req.Surface ?? ItemSurfaces.Terminal,
                    Activity = ItemActivities.Idle,
                    IsRunning = true,
                };
                lock (_gate)
                {
                    _items.Add(created);
                }
                return Task.FromResult(created);
            });

            connection.Handle(RemoteMethods.ItemRename, json.RenameItemMessage, json.Nothing, (req, _) =>
            {
                lock (_gate)
                {
                    var item = _items.FirstOrDefault(i => i.Id == req.ItemId);
                    if (item is not null && !string.IsNullOrWhiteSpace(req.Title))
                    {
                        item.Title = req.Title;
                    }
                }
                return Task.FromResult(new Nothing());
            });

            connection.Handle(RemoteMethods.SessionRestart, json.RestartItemMessage, json.Nothing, (req, _) =>
            {
                RestartedItems.Enqueue(req.ItemId);
                return Task.FromResult(new Nothing());
            });

            connection.Handle(RemoteMethods.ItemRemove, json.ItemRefMessage, json.Nothing, (req, _) =>
            {
                lock (_gate)
                {
                    _items.RemoveAll(i => i.Id == req.ItemId);
                }
                return Task.FromResult(new Nothing());
            });

            connection.Handle(RemoteMethods.AgentCatalog, json.AgentCatalogRequestMessage, json.AgentListMessage, (_, _) =>
                Task.FromResult(new AgentListMessage
                {
                    Agents =
                    [
                        new AgentMessage
                        {
                            Id = "claude",
                            Name = "Claude",
                            SupportsAcp = true,
                            DefaultSurface = ItemSurfaces.Gui,
                            Models = [new AgentChoiceMessage { Id = "claude-opus-4-6", Label = "Claude Opus 4.6" }],
                            Efforts = [new AgentChoiceMessage { Id = "high", Label = "High" }],
                            Providers =
                            [
                                new AgentProviderChoiceMessage
                                {
                                    Id = "cowork",
                                    Name = "CoWork Gateway",
                                    Protocol = "anthropic",
                                    Models = [new AgentProviderModelChoiceMessage { Id = "claude-opus-4-6", Label = "Claude Opus 4.6" }],
                                },
                            ],
                        },
                        new AgentMessage
                        {
                            Id = "codex",
                            Name = "Codex",
                            SupportsAcp = true,
                            DefaultSurface = ItemSurfaces.Gui,
                            Models = [new AgentChoiceMessage { Id = "gpt-5.4", Label = "GPT-5.4" }],
                            Efforts = [new AgentChoiceMessage { Id = "high", Label = "High" }],
                            Providers =
                            [
                                new AgentProviderChoiceMessage
                                {
                                    Id = "openai-gateway",
                                    Name = "OpenAI Gateway",
                                    Protocol = "openaiResponses",
                                    Models = [new AgentProviderModelChoiceMessage { Id = "gpt-5.4", Label = "GPT-5.4" }],
                                },
                            ],
                        },
                    ],
                }));

            connection.Handle(RemoteMethods.AcpPendingApprovals, json.Nothing, json.PendingApprovalListMessage, (_, _) =>
                Task.FromResult(new PendingApprovalListMessage
                {
                    Approvals =
                    [
                        new PendingApprovalMessage
                        {
                            ItemId = "item-gui-1",
                            ProjectId = "proj-1",
                            ProjectName = "Octopus",
                            SessionTitle = "ACP Refactor",
                            EntryId = "appr-1",
                            Title = "Run unit tests",
                            Detail = "dotnet test tests/Octopus.Mobile.Tests",
                            Risk = "medium",
                            Options =
                            [
                                new AcpOptionMessage { Id = "allow_once", Label = "Allow once", Detail = "allow_once" },
                                new AcpOptionMessage { Id = "reject_once", Label = "Reject", Detail = "reject_once" },
                            ],
                        },
                    ],
                }));

            connection.Handle(RemoteMethods.AcpAttach, json.AcpAttachMessage, json.AcpSnapshotMessage, (req, _) =>
            {
                var entries = new List<AcpEntryMessage>
                {
                    new()
                    {
                        Id = "u-1",
                        Kind = AcpEntryKinds.User,
                        Text = "Inspect E2E handshake",
                    },
                    new()
                    {
                        Id = "appr-1",
                        Kind = AcpEntryKinds.Permission,
                        Permission = new AcpPermissionMessage
                        {
                            Title = "Run unit tests",
                            Detail = "dotnet test tests/Octopus.Mobile.Tests",
                            Options =
                            [
                                new AcpOptionMessage { Id = "allow_once", Label = "Allow once", Detail = "allow_once" },
                                new AcpOptionMessage { Id = "reject_once", Label = "Reject", Detail = "reject_once" },
                            ],
                        },
                    },
                };

                if (!string.IsNullOrEmpty(PostReconnectMessage))
                {
                    entries.Add(new AcpEntryMessage
                    {
                        Id = "reconn-1",
                        Kind = AcpEntryKinds.Assistant,
                        Text = PostReconnectMessage,
                    });
                }

                var snapshot = new AcpSnapshotMessage
                {
                    ItemId = req.ItemId,
                    ProtocolVersion = AcpProtocolVersions.V2,
                    Sequence = Volatile.Read(ref _acpSequence),
                    State = AcpStates.Ready,
                    AgentId = "claude",
                    AgentName = "Claude",
                    Entries = entries,
                };
                PrepareSnapshot?.Invoke(snapshot);
                return Task.FromResult(snapshot);
            });

            connection.Handle(RemoteMethods.AcpDetach, json.AcpRefMessage, json.Nothing, (_, _) =>
                Task.FromResult(new Nothing()));

            connection.Handle(RemoteMethods.AcpPrompt, json.AcpPromptMessage, json.Nothing, (req, _) =>
            {
                ReceivedPrompts.Enqueue(req);
                return Task.FromResult(new Nothing());
            });

            connection.Handle(RemoteMethods.AcpRespond, json.AcpRespondMessage, json.Nothing, (req, _) =>
            {
                ReceivedApprovalResponses.Enqueue(req);
                return Task.FromResult(new Nothing());
            });

            connection.Handle(RemoteMethods.AcpSetOption, json.AcpSetOptionMessage, json.Nothing, (req, _) =>
            {
                ReceivedOptions.Enqueue(req);
                return Task.FromResult(new Nothing());
            });

            connection.Handle(RemoteMethods.AcpMentionTargets, json.AcpMentionTargetsRequestMessage, json.AcpMentionTargetsMessage, (_, _) =>
                OmittedCapability == RemoteMethods.CapabilityAcpMentions
                    ? throw new RemoteException(RemoteMethods.NotAllowed, "unknown request")
                    : Task.FromResult(new AcpMentionTargetsMessage
                    {
                        Targets =
                        [
                            new AcpMentionTargetMessage { Kind = "session", TargetId = "s-9", Name = "Codex", Detail = "重构", AgentId = "codex" },
                            new AcpMentionTargetMessage { Kind = "device-agent", TargetId = "host-2/claude", Name = "MacBook/Claude", AgentId = "claude" },
                            new AcpMentionTargetMessage { Kind = "from-the-future", TargetId = "x", Name = "X" },
                        ],
                    }));

            connection.Handle(RemoteMethods.AcpQueueAction, json.AcpQueueActionMessage, json.Nothing, (req, _) =>
            {
                ReceivedQueueActions.Enqueue(req);
                return Task.FromResult(new Nothing());
            });

            connection.Handle(RemoteMethods.AcpHistory, json.AcpHistoryRequestMessage, json.AcpHistoryMessage, (req, _) =>
            {
                ReceivedHistoryRequests.Enqueue(req);
                return Task.FromResult(new AcpHistoryMessage
                {
                    ItemId = req.ItemId,
                    Entries =
                    [
                        new AcpEntryMessage { Id = "old-1", Kind = AcpEntryKinds.User, Text = "first" },
                        new AcpEntryMessage { Id = "old-2", Text = "reply" },
                        new AcpEntryMessage { Id = "u-1", Kind = AcpEntryKinds.User, Text = "overlap" },
                    ],
                });
            });

            connection.Handle(RemoteMethods.FsUpload, json.UploadMessage, json.UploadedMessage, (req, _) =>
            {
                UploadedBytes = [.. UploadedBytes, .. Convert.FromBase64String(req.Data)];
                return Task.FromResult(new UploadedMessage { Path = req.Last ? $"/host/{req.Name}" : "" });
            });

            // Terminal mirroring handlers
            connection.Handle(RemoteMethods.SessionAttach, json.AttachMessage, json.AttachedMessage, (req, ct) =>
            {
                var banner = Encoding.UTF8.GetBytes("hello-from-host\r\n");
                var payload = new byte[8 + banner.Length];
                BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(0, 8), 0);
                banner.CopyTo(payload.AsSpan(8));

                _ = Task.Run(async () =>
                {
                    await Task.Delay(15, CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        await connection.SendDataAsync(FrameType.Output, req.Channel, payload, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException)
                    {
                    }
                }, CancellationToken.None);

                return Task.FromResult(new AttachedMessage
                {
                    Channel = req.Channel,
                    Position = 0,
                    Snapshot = SnapshotFormats.Vt,
                    Columns = req.Columns,
                    Rows = req.Rows,
                    IsRunning = true,
                    OwnsSize = req.ClaimSize,
                });
            });

            connection.Handle(RemoteMethods.SessionDetach, json.ChannelMessage, json.Nothing, (_, _) =>
                Task.FromResult(new Nothing()));

            connection.Handle(RemoteMethods.SessionResize, json.ResizeMessage, json.ResizedMessage, (req, _) =>
            {
                ReceivedResizes.Enqueue(req);
                return Task.FromResult(new ResizedMessage
                {
                    Applied = true,
                    Columns = req.Columns,
                    Rows = req.Rows,
                });
            });

            connection.Handle(RemoteMethods.SessionRelease, json.ChannelMessage, json.ResizedMessage, (_, _) =>
            {
                ReleaseSizeCount++;
                return Task.FromResult(new ResizedMessage
                {
                    Applied = true,
                    Columns = 120,
                    Rows = 40,
                });
            });

            connection.DataReceived = (header, payload) =>
            {
                if (header.Type == FrameType.Input)
                {
                    ReceivedTerminalInputs.Enqueue(Encoding.UTF8.GetString(payload.Span));
                }
            };

            // File & Git handlers
            connection.Handle(RemoteMethods.FsList, json.PathMessage, json.FileListMessage, (_, _) =>
                Task.FromResult(new FileListMessage
                {
                    Entries =
                    [
                        new FileEntryMessage { Name = ".git", Path = "/repo/octopus/.git", IsDirectory = true, IsHidden = true },
                        new FileEntryMessage { Name = "src", Path = "/repo/octopus/src", IsDirectory = true },
                        new FileEntryMessage { Name = "README.md", Path = "/repo/octopus/README.md", IsDirectory = false },
                    ],
                }));

            connection.Handle(RemoteMethods.FsReadStream, json.ReadStreamMessage, json.ReadStreamReadyMessage, (req, handlerCt) =>
            {
                var data = _files.TryGetValue(req.Path, out var existing) ? existing : [];
                _ = Task.Run(async () =>
                {
                    await Task.Delay(5, CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        if (data.Length > 0)
                        {
                            await connection.SendDataAsync(FrameType.StreamData, req.Channel, data, CancellationToken.None).ConfigureAwait(false);
                        }
                        await connection.SendDataAsync(FrameType.StreamEnd, req.Channel, new byte[] { 0 }, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException)
                    {
                    }
                }, CancellationToken.None);

                return Task.FromResult(new ReadStreamReadyMessage { Size = data.Length });
            });

            var activeWriteBuffers = new ConcurrentDictionary<uint, (string Path, MemoryStream Buffer)>();
            connection.Handle(RemoteMethods.FsWriteStream, json.WriteStreamMessage, json.Nothing, (req, _) =>
            {
                activeWriteBuffers[req.Channel] = (req.Path, new MemoryStream());
                return Task.FromResult(new Nothing());
            });

            connection.Handle(RemoteMethods.FsWriteFinish, json.ChannelMessage, json.Nothing, (req, _) =>
            {
                if (activeWriteBuffers.TryRemove(req.Channel, out var entry))
                {
                    _files[entry.Path] = entry.Buffer.ToArray();
                    entry.Buffer.Dispose();
                }
                return Task.FromResult(new Nothing());
            });

            var previousData = connection.DataReceived;
            connection.DataReceived = (header, payload) =>
            {
                if (header.Type == FrameType.StreamData && activeWriteBuffers.TryGetValue(header.Channel, out var entry))
                {
                    entry.Buffer.Write(payload.Span);
                    return;
                }
                previousData?.Invoke(header, payload);
            };

            connection.Handle(RemoteMethods.GitCall, json.CallMessage, json.CallResultMessage, (req, _) =>
            {
                var reply = req.Method switch
                {
                    "FindRepositoryRootAsync" => new LiveRemoteWorkspace.LiveGitCallReply { Text = "/repo/octopus" },
                    "GetStatusAsync" => new LiveRemoteWorkspace.LiveGitCallReply
                    {
                        Status = new LiveRemoteWorkspace.LiveGitStatusReply
                        {
                            Branch = "main",
                            Changes =
                            [
                                new LiveRemoteWorkspace.LiveGitChangeReply
                                {
                                    Path = "src/Program.cs",
                                    FullPath = "/repo/octopus/src/Program.cs",
                                    Kind = 0,
                                },
                            ],
                        },
                    },
                    "GetFileDiffAsync" => new LiveRemoteWorkspace.LiveGitCallReply
                    {
                        Diff = new LiveRemoteWorkspace.LiveGitDiffReply
                        {
                            Added = 3,
                            Removed = 1,
                            TotalLines = 2,
                            Lines =
                            [
                                new LiveRemoteWorkspace.LiveGitDiffLineReply { Text = "- old();" },
                                new LiveRemoteWorkspace.LiveGitDiffLineReply { Text = "+ live();" },
                            ],
                        },
                    },
                    _ => new LiveRemoteWorkspace.LiveGitCallReply(),
                };

                return Task.FromResult(new CallResultMessage
                {
                    Result = JsonSerializer.Serialize(reply, LiveRemoteGitJsonContext.Default.LiveGitCallReply),
                });
            });

            // Bots & Bot Groups handlers
            connection.Handle(RemoteMethods.BotList, json.Nothing, json.BotListMessage, (_, _) =>
            {
                lock (_gate)
                {
                    return Task.FromResult(new BotListMessage { Bots = [.. _bots] });
                }
            });

            connection.Handle(RemoteMethods.BotCreate, json.CreateBotMessage, json.BotMessage, (req, _) =>
            {
                var created = new BotMessage
                {
                    Id = $"bot-{Interlocked.Increment(ref _nextId)}",
                    Name = req.Name,
                    Slug = req.Name.ToLowerInvariant().Replace(' ', '-'),
                    AgentId = req.AgentId ?? "claude",
                    SoulSummary = req.Soul,
                    HomePath = "/bots/" + req.Name,
                };
                lock (_gate)
                {
                    _bots.Add(created);
                }
                return Task.FromResult(created);
            });

            connection.Handle(RemoteMethods.BotUpdate, json.UpdateBotMessage, json.BotMessage, (req, _) =>
            {
                lock (_gate)
                {
                    var bot = _bots.FirstOrDefault(b => b.Id == req.BotId)
                        ?? throw new RemoteException(RemoteMethods.NotFound, "Bot not found.");
                    var agentChanged = !string.IsNullOrWhiteSpace(req.AgentId)
                        && !string.Equals(bot.AgentId, req.AgentId.Trim(), StringComparison.OrdinalIgnoreCase);
                    if (agentChanged)
                    {
                        bot.AgentId = req.AgentId!.Trim();
                        if (req.BackendRef is null) bot.BackendRef = null;
                        if (req.Model is null) bot.Model = null;
                    }
                    if (req.BackendRef is not null)
                    {
                        bot.BackendRef = string.IsNullOrWhiteSpace(req.BackendRef) ? null : req.BackendRef.Trim();
                    }
                    if (req.Model is not null)
                    {
                        bot.Model = string.IsNullOrWhiteSpace(req.Model) ? null : req.Model.Trim();
                    }
                    if (req.IsPaused.HasValue)
                    {
                        bot.IsPaused = req.IsPaused.Value;
                    }
                    return Task.FromResult(bot);
                }
            });

            connection.Handle(RemoteMethods.BotItemUpdate, json.UpdateBotItemMessage, json.BotWorkItemMessage, (req, _) =>
            {
                lock (_gate)
                {
                    var bot = _bots.FirstOrDefault(b => b.Id == req.BotId);
                    var item = bot?.Items.FirstOrDefault(i => i.Id == req.ItemId)
                        ?? new BotWorkItemMessage { Id = req.ItemId };
                    if (req.Status is not null)
                    {
                        item.Status = req.Status;
                    }
                    return Task.FromResult(item);
                }
            });

            connection.Handle(RemoteMethods.BotGroupList, json.Nothing, json.BotGroupListMessage, (_, _) =>
                Task.FromResult(new BotGroupListMessage
                {
                    Groups =
                    [
                        new BotGroupMessageDto
                        {
                            Id = "grp-1",
                            Name = "Release Crew",
                            LatestText = "Ready for Wave 4",
                            Members = [new BotGroupMemberDto { BotId = "bot-1", BotName = "Release Guardian" }],
                        },
                    ],
                }));
        }

        public void Dispose()
        {
            _activeConnection?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _identity.Dispose();
        }

        private sealed class LoopbackAcceptPolicy : IAcceptPolicy
        {
            public HashSet<DevicePublicKey> Paired { get; } = [];
            public bool PairingOpen { get; set; }
            public byte[]? OneTimeToken { get; set; }
            public Func<DevicePublicKey, DeviceDescription, string, CancellationToken, Task<bool>>? ApprovePairing { get; set; }

            public AcceptDecision Decide(PeerOffer offer)
            {
                if (Paired.Contains(offer.Key))
                {
                    return AcceptDecision.Accept;
                }

                if (!offer.RequestsPairing)
                {
                    return AcceptDecision.Reject(HandshakeStatus.UnknownDevice);
                }

                if (OneTimeToken is { Length: > 0 } token
                    && offer.Token.Length == token.Length
                    && CryptographicOperations.FixedTimeEquals(offer.Token.Span, token))
                {
                    OneTimeToken = null;
                    return AcceptDecision.Accept;
                }

                if (!PairingOpen)
                {
                    return AcceptDecision.Reject(HandshakeStatus.PairingClosed);
                }

                var approval = ApprovePairing is not null
                    ? ApprovePairing(offer.Key, offer.Description, offer.Sas, CancellationToken.None)
                    : Task.FromResult(false);
                return AcceptDecision.AskPerson(approval);
            }
        }
    }
}

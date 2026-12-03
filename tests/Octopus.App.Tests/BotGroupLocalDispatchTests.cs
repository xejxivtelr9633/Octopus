using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Exercises the actual local view/registry/ACP bridge rather than the delivery override used by policy tests.</summary>
public sealed class BotGroupLocalDispatchTests
{
    [AvaloniaFact]
    public async Task Background_remote_handoff_creates_the_real_local_view_and_delivers_only_once()
    {
        using var fixture = new Fixture();
        fixture.Factory.ConfigureNext = session => session.PromptHandler = (s, _, _, _) =>
        {
            s.Emit(new AcpTextDeltaEvent("assistant", "Synthetic local response", null));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };
        await fixture.Groups.SendMessageAsync(fixture.Group.Id, fixture.Group.Revision, "@Remote synthetic request",
            cancellationToken: TestContext.Current.CancellationToken);
        var callback = Assert.Single(fixture.Remote.Callbacks);

        // Remote ACP completion invokes this callback on a worker, as it does over a real paired connection.
        await Task.Run(async () =>
        {
            Assert.False(Dispatcher.UIThread.CheckAccess());
            await Task.WhenAll(callback.Settled("@Local check the synthetic fixture", false, null),
                callback.Settled("@Local duplicate completion", false, null));
        }, TestContext.Current.CancellationToken);
        Assert.True(await UntilAsync(() => fixture.LocalTurn()?.Status is BotGroupTurnStatus.Completed or BotGroupTurnStatus.Failed), fixture.Diagnostic());
        var turn = Assert.IsType<BotGroupTurn>(fixture.LocalTurn());
        Assert.True(turn.Status == BotGroupTurnStatus.Completed, $"{turn.Status}: {turn.Error}");
        Assert.Equal("Synthetic local response", turn.Reply);
        var view = Assert.IsType<AgentGuiTabView>(fixture.Tabs.Find(turn.ChatId));
        var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        Assert.True(model.HasStarted);
        Assert.Single(model.Timeline.OfType<UserTurnItem>());
        Assert.Single(Assert.Single(fixture.Factory.Created).SentPrompts);
        await fixture.Tabs.ReleaseAllAsync();
    }

    [AvaloniaFact]
    public async Task Stop_before_a_background_handoff_reaches_the_UI_does_not_send_a_late_prompt()
    {
        using var fixture = new Fixture();
        await fixture.Groups.SendMessageAsync(fixture.Group.Id, fixture.Group.Revision, "@Remote synthetic request",
            cancellationToken: TestContext.Current.CancellationToken);
        var callback = Assert.Single(fixture.Remote.Callbacks);
        using var scheduled = new ManualResetEventSlim();
        var handoff = Task.Run(async () =>
        {
            try { await callback.Settled("@Local do not execute after Stop", false, null); }
            finally { scheduled.Set(); }
        }, TestContext.Current.CancellationToken);

        // Hold the real UI queue briefly while the worker schedules its delivery, then apply Stop first.
        Assert.True(scheduled.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        await fixture.Groups.StopAsync(fixture.Group.Id, cancellationToken: TestContext.Current.CancellationToken);
        await handoff;
        Assert.True(await UntilAsync(() => fixture.Store.ReadRoom(fixture.Group.Id).PendingDeliveries.Count == 0));
        Assert.Equal(BotGroupTurnStatus.Stopped, fixture.LocalTurn()?.Status);
        Assert.Empty(fixture.Factory.Created);
        await fixture.Tabs.ReleaseAllAsync();
    }

    [AvaloniaFact]
    public async Task Background_stop_cancels_a_detached_local_session_and_its_concurrent_queue_then_allows_a_new_turn()
    {
        using var fixture = new Fixture();
        var active = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Factory.ConfigureNext = session =>
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                if (s.SentPrompts.Count == 1) return active.Task;
                s.Emit(new AcpTextDeltaEvent("assistant", "New turn after Stop", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
            session.CancelHandler = _ =>
            {
                active.TrySetResult(new AcpPromptResult { StopReason = "cancelled" });
                return Task.CompletedTask;
            };
        };
        var first = await Task.Run(() => fixture.Groups.SendMessageAsync(fixture.Group.Id, fixture.Group.Revision,
            "@Local first synthetic request", cancellationToken: TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        Assert.True(await UntilAsync(() => fixture.Factory.Created.Count == 1 && fixture.Factory.Created[0].SentPrompts.Count == 1), fixture.Diagnostic());
        var chatId = Assert.Single(first.Turns).ChatId;
        var view = Assert.IsType<AgentGuiTabView>(fixture.Tabs.Find(chatId));
        var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        await Task.WhenAll(Enumerable.Range(0, 2).Select(index => Task.Run(() => fixture.Groups.SendMessageAsync(
            fixture.Group.Id, fixture.Group.Revision, $"@Local queued synthetic request {index}",
            cancellationToken: TestContext.Current.CancellationToken), TestContext.Current.CancellationToken)));
        Assert.True(await UntilAsync(() => model.QueuedPrompts.Count == 2));
        fixture.Tabs.Detach(chatId);

        await Task.Run(() => fixture.Groups.StopAsync(fixture.Group.Id, cancellationToken: TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        Assert.True(await UntilAsync(() => !model.IsTurnActive));
        var session = Assert.Single(fixture.Factory.Created);
        Assert.Equal(1, session.CancelCount);
        Assert.Empty(model.QueuedPrompts);
        Assert.Single(session.SentPrompts);
        Assert.All(fixture.Store.ReadRoom(fixture.Group.Id).Messages.SelectMany(message => message.Turns), turn => Assert.Equal(BotGroupTurnStatus.Stopped, turn.Status));

        await Task.Run(() => fixture.Groups.SendMessageAsync(fixture.Group.Id, fixture.Group.Revision,
            "@Local new request after Stop", cancellationToken: TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        Assert.True(await UntilAsync(() => fixture.LocalTurn()?.Status == BotGroupTurnStatus.Completed));
        Assert.Equal("New turn after Stop", fixture.LocalTurn()?.Reply);
        Assert.Single(fixture.Factory.Created);
        Assert.Equal(2, session.SentPrompts.Count);
        await fixture.Tabs.ReleaseAllAsync();
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Group_member_collects_a_device_task_result_in_the_originating_group_turn(bool finishBeforeDevice)
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new CollabDeviceDelegationTests.FakeDeviceHost();
        var devices = new CollabDeviceDelegationTests.FakeDevices(peer, online: true);
        var (coordinator, _, project, _) = CollabDeviceDelegationTests.Setup(devices);
        using var coordinatorLifetime = coordinator;
        CollabDeviceDelegationTests.InitRepository(project.Path);
        using var fixture = new Fixture(project.Path, coordinator);
        var group = fixture.Group;
        var chatId = group.Members.Single(m => m.BotId == fixture.Local.Id).ChatId;
        var memberAnswer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Factory.ConfigureNext = session => session.PromptHandler = async (s, prompt, _, token) =>
        {
            if (!prompt.Contains("[Octopus Bot Group:", StringComparison.Ordinal))
            {
                s.Emit(new AcpTextDeltaEvent("assistant", "Private wakeup acknowledged.", null));
                return new AcpPromptResult { StopReason = "end_turn" };
            }
            Assert.Contains("await_events", prompt, StringComparison.Ordinal);
            var answer = await memberAnswer.Task.WaitAsync(token);
            s.Emit(new AcpTextDeltaEvent("assistant", answer, null));
            return new AcpPromptResult { StopReason = "end_turn" };
        };
        try
        {
            CollabDeviceDelegationTests.SetMentionable(true);
            var original = await fixture.Groups.SendMessageAsync(group.Id, group.Revision, "@Local verify the device result", cancellationToken: ct);
            Assert.True(await UntilAsync(() => fixture.Factory.Created.Count == 1 && fixture.Factory.Created[0].SentPrompts.Count == 1));
            var tab = Assert.IsType<AgentGuiTabView>(fixture.Tabs.Find(chatId));
            var bridge = Assert.IsAssignableFrom<ICollabSessionBridge>(tab.DataContext);
            Assert.Equal(Assert.Single(original.Turns).OperationId, bridge.ActiveCollabTurn?.TaskId);
            coordinator.RegisterGuiSession(bridge);
            var response = await coordinator.CallToolAsync(chatId, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["device"] = "host-1",
                ["goal"] = "Check the fixture.",
            }, ct);
            Assert.Null(response["isError"]);
            var delegated = CollabDeviceDelegationTests.Body(response);
            Assert.Equal("running", delegated["status"]!.GetValue<string>());
            Assert.Equal(project.Path, Assert.Single(devices.Prepared).BaseDirectory);
            Assert.Equal("rw-1", Assert.Single(peer.Created).WorkspaceId);
            var task = Assert.Single(coordinator.GetTasksForItem(chatId));
            Assert.Equal(chatId, task.CallerItemId);
            const string receipt = "The fixture passed on the target computer.";
            if (finishBeforeDevice)
            {
                memberAnswer.SetResult("The device task is still running.");
                Assert.True(await UntilAsync(() => fixture.LocalTurn()?.Status == BotGroupTurnStatus.Completed));
            }
            var waiting = finishBeforeDevice ? null : coordinator.CallToolAsync(chatId, "await_events", new JsonObject
            {
                ["ids"] = new JsonArray(task.TaskId),
                ["timeout_seconds"] = 5,
            }, ct);
            coordinator.NotifyTurnCompleted(task.TargetItemId, receipt, new CollabTurnRef(task.ThreadId, task.TaskId, task.DeliveryId),
                new AcpStructuredResultMessage { Outcome = "agreed", Summary = receipt });
            if (waiting is not null)
            {
                var updates = CollabDeviceDelegationTests.Body(await waiting);
                var reported = Assert.Single(updates["tasks"]!.AsArray())!;
                Assert.Equal(receipt, reported["result"]!.GetValue<string>());
                memberAnswer.SetResult(reported["result"]!.GetValue<string>());
            }
            Assert.True(await UntilAsync(() => fixture.Store.ReadRoom(group.Id).Messages
                .Single(m => m.Id == original.Id).Turns.Any(t => t.Status == BotGroupTurnStatus.Completed && t.Reply == receipt)), fixture.Diagnostic());
            var delivered = Assert.Single(fixture.Store.ReadRoom(group.Id).Messages, m => m.Id == original.Id);
            var origin = delivered.Turns[0];
            Assert.Equal(chatId, origin.ChatId);
            Assert.Equal(bridge.LocalBotItem?.Id, origin.ChatId);
            Assert.Equal(1, delivered.Turns.Count(t => t.Reply == receipt));
            Assert.Equal(finishBeforeDevice ? 2 : 1, delivered.Turns.Count);
            if (finishBeforeDevice)
            {
                Assert.Equal("The device task is still running.", origin.Reply);
                var extra = delivered.Turns[1];
                Assert.Equal($"device-result:{origin.OperationId}:{task.TaskId}", extra.OperationId);
                Assert.Equal(origin.BotId, extra.BotId);
                Assert.Equal(origin.ChatId, extra.ChatId);
                var replay = Assert.Single(coordinator.GetGroupDeviceReceipts(chatId));
                fixture.Groups.ApplyDeviceReceipt(group.Id, null, null, chatId, replay);
                Assert.Equal(2, fixture.Store.ReadRoom(group.Id).Messages.Single(m => m.Id == original.Id).Turns.Count);
            }
            else
            {
                Assert.Single(Assert.Single(fixture.Factory.Created).SentPrompts);
            }
            Assert.Empty(fixture.Remote.Callbacks);
        }
        finally
        {
            memberAnswer.TrySetCanceled(ct);
            CollabDeviceDelegationTests.SetMentionable(false);
            await fixture.Tabs.ReleaseAllAsync();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task A_private_wakeup_cannot_settle_a_queued_group_operation_in_the_same_member_chat()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        var releaseWakeup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGroup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Factory.ConfigureNext = session => session.PromptHandler = async (s, prompt, _, token) =>
        {
            var reply = "Initial group reply";
            if (prompt == "Private collaboration wakeup")
            {
                await releaseWakeup.Task.WaitAsync(token);
                reply = "Private collaboration result";
            }
            else if (prompt.Contains("second group request", StringComparison.Ordinal))
            {
                await releaseGroup.Task.WaitAsync(token);
                reply = "Second group reply";
            }
            s.Emit(new AcpTextDeltaEvent("assistant", reply, null));
            return new AcpPromptResult { StopReason = "end_turn" };
        };
        try
        {
            var group = fixture.Group;
            await fixture.Groups.SendMessageAsync(group.Id, group.Revision, "@Local start", cancellationToken: ct);
            Assert.True(await UntilAsync(() => fixture.LocalTurn()?.Status == BotGroupTurnStatus.Completed));
            var first = Assert.IsType<BotGroupTurn>(fixture.LocalTurn());
            var tab = Assert.IsType<AgentGuiTabView>(fixture.Tabs.Find(first.ChatId));
            var bridge = Assert.IsAssignableFrom<ICollabSessionBridge>(tab.DataContext);
            Assert.True(await bridge.DeliverCollabPromptAsync("Private collaboration wakeup", threadId: "device-report", cancellationToken: ct));
            var session = Assert.Single(fixture.Factory.Created);
            Assert.True(await UntilAsync(() => session.SentPrompts.Count == 2));
            var next = await fixture.Groups.SendMessageAsync(group.Id, group.Revision, "@Local second group request", cancellationToken: ct);
            releaseWakeup.SetResult();
            Assert.True(await UntilAsync(() => session.SentPrompts.Count == 3));
            var pending = Assert.Single(fixture.Store.ReadRoom(group.Id).Messages.Single(m => m.Id == next.Id).Turns);
            Assert.True(pending.Status is BotGroupTurnStatus.Running or BotGroupTurnStatus.Queued);
            Assert.Null(pending.Reply);
            releaseGroup.SetResult();
            Assert.True(await UntilAsync(() => fixture.LocalTurn()?.Status == BotGroupTurnStatus.Completed));
            Assert.Equal("Second group reply", fixture.LocalTurn()?.Reply);
        }
        finally
        {
            releaseWakeup.TrySetCanceled(ct);
            releaseGroup.TrySetCanceled(ct);
            await fixture.Tabs.ReleaseAllAsync();
        }
    }

    private static async Task<bool> UntilAsync(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (!done() && DateTime.UtcNow < deadline)
        {
            Frames.Pump();
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        return done();
    }

    private sealed class Fixture : IDisposable
    {
        public IBotService Bots { get; } = AppHost.Get<IBotService>();
        public IBotGroupStore Store { get; } = AppHost.Get<IBotGroupStore>();
        public ITabContentRegistry Tabs { get; } = AppHost.Get<ITabContentRegistry>();
        public FakeAcpSessionFactory Factory { get; } = AppHost.Get<FakeAcpSessionFactory>();
        public RemoteRuntime Remote { get; } = new();
        public BotGroupService Groups { get; }
        public BotDefinition Local { get; }
        public BotGroupDefinition Group { get; }

        public Fixture(string? workingDirectory = null, CollabCoordinator? collab = null)
        {
            AppHost.Get<ISettingsStore>().Update(settings => settings.Agents.DefaultSurface = AgentSurface.Gui);
            // A native ACP harness reaches FakeAcpSession without downloading a managed CLI adapter.
            Local = Bots.CreateBot(new NewBotRequest("Local", "opencode", "#5b5bd6", null, null));
            Groups = new BotGroupService(Store, Bots, () => Tabs, Remote, collab);
            var remote = new BotGroupMemberReference { HostId = "synthetic-peer", BotId = "remote-bot", BotName = "Remote" };
            Group = Groups.CreateGroup(new CreateBotGroupRequest("Synthetic dispatch", [Local.Id, remote.MemberId],
                new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All }, WorkingDirectory: workingDirectory, Members: [remote]));
        }

        public BotGroupTurn? LocalTurn() => Store.ReadRoom(Group.Id).Messages.SelectMany(message => message.Turns).LastOrDefault(turn => turn.BotId == Local.Id);
        public string Diagnostic()
        {
            var turn = LocalTurn();
            var model = (Tabs.Find(turn?.ChatId ?? "") as AgentGuiTabView)?.DataContext as AgentGuiTabViewModel;
            return $"turn={turn?.Status} error={turn?.Error}; sessions={Factory.Created.Count}; vm={model?.State} started={model?.HasStarted} error={model?.ErrorBanner} detail={model?.StatusDetail}";
        }
        public void Dispose() => Groups.Dispose();
    }

    private sealed class RemoteRuntime : IBotGroupRemoteRuntime
    {
        public List<BotGroupRemoteCallbacks> Callbacks { get; } = [];
        public Task<bool> DeliverAsync(BotGroupRemoteTurn turn, BotGroupRemoteCallbacks callbacks, CancellationToken cancellationToken = default)
        {
            Callbacks.Add(callbacks);
            return Task.FromResult(true);
        }
        public Task StopAsync(string hostId, string botId, string chatId, string roomKey, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void OpenInspector(string hostId, string botId, string chatId) { }
    }
}

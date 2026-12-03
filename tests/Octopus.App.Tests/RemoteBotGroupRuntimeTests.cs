using System.Collections.Concurrent;
using Avalonia.Headless.XUnit;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Bots.Remote;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteBotGroupRuntimeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("octopus-remote-group-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private RemoteBotGroupRuntime Runtime(Peer peer, TimeSpan? timeout = null) =>
        new((_, _) => Task.FromResult<IRemoteBotGroupPeer>(peer), _folder, timeout ?? TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));

    private static BotGroupRemoteTurn Turn(string operation = "op-1", string host = "host-1", string chat = "logical-chat") =>
        new(host, "bot", chat, "group", null, operation, "the group prompt", "Group", "Bot");

    [AvaloniaFact]
    public async Task Real_group_all_reply_routes_a_fast_members_mention_after_the_slow_members_initial_reply()
    {
        var alpha = new Peer();
        var beta = new Peer();
        using var runtime = new RemoteBotGroupRuntime((host, _) => Task.FromResult<IRemoteBotGroupPeer>(host == "alpha" ? alpha : beta),
            _folder, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));
        var store = new InMemoryBotGroupStore();
        using var groups = new BotGroupService(store, AppHost.Get<IBotService>(), () => null, runtime);
        var a = new BotGroupMemberReference { HostId = "alpha", BotId = "bot", BotName = "Alpha" };
        var b = new BotGroupMemberReference { HostId = "beta", BotId = "bot", BotName = "Beta" };
        var group = groups.CreateGroup(new CreateBotGroupRequest("Synthetic all and mentions", [a.MemberId, b.MemberId],
            new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All }, Members: [a, b]));
        var initial = await groups.SendMessageAsync(group.Id, group.Revision, "Synthetic request for both members",
            cancellationToken: TestContext.Current.CancellationToken);
        await UntilAsync(() => alpha.Prompts.Count == 1 && beta.Prompts.Count == 1);
        alpha.Finish("@Beta check the synthetic result", prompt: alpha.Prompts.Last().Text);
        await UntilAsync(() => store.ReadRoom(group.Id).Messages.Count == 2);
        var handoff = Assert.Single(store.ReadRoom(group.Id).Messages, message => message.IsMentionHandoff);
        Assert.NotEqual(BotGroupTurnStatus.Failed, Assert.Single(handoff.Turns).Status);
        Assert.Single(beta.Prompts);
        beta.Finish("Initial Beta response", prompt: beta.Prompts.Last().Text);
        await UntilAsync(() => beta.Prompts.Count == 2);
        beta.Finish("Beta handoff response", 2, "user-2", "assistant-2", prompt: beta.Prompts.Last().Text);
        await UntilAsync(() => store.ReadRoom(group.Id).Messages.SelectMany(message => message.Turns).All(turn => turn.Status == BotGroupTurnStatus.Completed));
        Assert.Equal(2, initial.Turns.Count);
        Assert.Equal("Beta handoff response", Assert.Single(handoff.Turns).Reply);
        Assert.Single(alpha.Prompts);
        Assert.Equal(2, beta.Prompts.Count);
    }

    [Fact]
    public async Task Dedicated_chat_is_persisted_and_old_or_duplicate_updates_cannot_settle_a_new_turn()
    {
        var peer = new Peer();
        peer.Snapshot.Entries.Add(new AcpEntryMessage { Id = "previous", Kind = AcpEntryKinds.Assistant, Text = "old answer" });
        using var runtime = Runtime(peer);
        var observed = new Observer();
        Assert.True(await runtime.DeliverAsync(Turn(), observed.Callbacks, TestContext.Current.CancellationToken));
        Assert.Equal("actual-chat", runtime.ResolveChatId("host-1", "bot", "logical-chat"));
        Assert.Equal(1, peer.Creates);
        Assert.Equal("actual-chat", Assert.Single(peer.Prompts).Chat);
        Assert.True(await runtime.DeliverAsync(Turn(), new Observer().Callbacks, TestContext.Current.CancellationToken));
        Assert.Single(peer.Prompts);
        peer.Emit(new AcpUpdateMessage { ItemId = "actual-chat", Sequence = 1, State = AcpStates.Ready });
        Assert.False(observed.Finished.Task.IsCompleted);
        peer.Finish("answer", 2);
        var result = await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal("answer", result.Text);
        Assert.Null(result.Error);
        peer.Emit(new AcpUpdateMessage { ItemId = "actual-chat", Sequence = 2, State = AcpStates.Ready });
        Assert.Equal(1, observed.Settlements);
    }

    [Fact]
    public async Task Restart_reuses_only_the_saved_host_chat_and_never_retries_an_attempted_operation()
    {
        var peer = new Peer();
        using (var first = Runtime(peer))
        {
            var observed = new Observer();
            await first.DeliverAsync(Turn(), observed.Callbacks, TestContext.Current.CancellationToken);
            peer.Finish("first");
            await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
        using var second = Runtime(peer);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.DeliverAsync(Turn(), new Observer().Callbacks, TestContext.Current.CancellationToken));
        var next = new Observer();
        await second.DeliverAsync(Turn("op-2"), next.Callbacks, TestContext.Current.CancellationToken);
        Assert.Equal(1, peer.Creates);
        Assert.Equal(2, peer.Prompts.Count);
        peer.Finish("next", 2, "user-2", "assistant-2");
        Assert.Equal("next", (await next.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
    }

    [Fact]
    public async Task Same_bot_and_chat_ids_on_different_hosts_have_separate_runs_and_inspectors()
    {
        var a = new Peer();
        var b = new Peer();
        using var runtime = new RemoteBotGroupRuntime((host, _) => Task.FromResult<IRemoteBotGroupPeer>(host == "a" ? a : b),
            _folder, TimeSpan.FromSeconds(10));
        var seenA = new Observer();
        var seenB = new Observer();
        await runtime.DeliverAsync(Turn(host: "a"), seenA.Callbacks, TestContext.Current.CancellationToken);
        await runtime.DeliverAsync(Turn(host: "b"), seenB.Callbacks, TestContext.Current.CancellationToken);
        a.Finish("A");
        Assert.Equal("A", (await seenA.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
        Assert.False(seenB.Finished.Task.IsCompleted);
        b.Finish("B");
        Assert.Equal("B", (await seenB.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
        (string Host, string Bot, string Chat)? inspector = null;
        runtime.InspectorRequested += (host, bot, chat) => inspector = (host, bot, chat);
        runtime.OpenInspector("b", "bot", "logical-chat");
        Assert.Equal(("b", "bot", "actual-chat"), inspector);
    }

    [Fact]
    public async Task Stop_during_connect_cancels_admission_and_withdraws_the_waiting_turn_before_any_prompt()
    {
        var connecting = new TaskCompletionSource<IRemoteBotGroupPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new Peer();
        using var runtime = new RemoteBotGroupRuntime((_, ct) => connecting.Task.WaitAsync(ct), _folder, TimeSpan.FromSeconds(10));
        var delivery = runtime.DeliverAsync(Turn(), new Observer().Callbacks, TestContext.Current.CancellationToken);
        var waiting = new Observer();
        Assert.True(await runtime.DeliverAsync(Turn("another"), waiting.Callbacks, TestContext.Current.CancellationToken));
        await runtime.StopAsync("host-1", "bot", "logical-chat", "bot-group:group:main", TestContext.Current.CancellationToken);
        connecting.TrySetResult(peer);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery);
        Assert.True((await waiting.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Cancelled);
        Assert.Empty(peer.Prompts);
    }

    [Fact]
    public async Task All_reply_and_automatic_mention_wait_in_FIFO_order_without_using_the_old_hosts_prompt_queue()
    {
        var peer = new Peer();
        using var runtime = Runtime(peer);
        var allReply = new Observer();
        var mention = new Observer();
        var followup = new Observer();
        await runtime.DeliverAsync(Turn("all"), allReply.Callbacks, TestContext.Current.CancellationToken);
        var mentionTurn = Turn("mention") with { Prompt = "the automatic mention" };
        Assert.True(await runtime.DeliverAsync(mentionTurn, mention.Callbacks, TestContext.Current.CancellationToken));
        Assert.True(await runtime.DeliverAsync(mentionTurn, new Observer().Callbacks, TestContext.Current.CancellationToken));
        await runtime.DeliverAsync(Turn("followup") with { Prompt = "the followup" }, followup.Callbacks, TestContext.Current.CancellationToken);
        Assert.Single(peer.Prompts);
        peer.Finish("all reply");
        Assert.Equal("all reply", (await allReply.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
        await UntilAsync(() => peer.Prompts.Count == 2);
        Assert.Equal("the automatic mention", peer.Prompts.Last().Text);
        peer.Finish("mention reply", 2, "user-2", "assistant-2", prompt: mentionTurn.Prompt);
        Assert.Equal("mention reply", (await mention.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
        await UntilAsync(() => peer.Prompts.Count == 3);
        Assert.Equal("the followup", peer.Prompts.Last().Text);
        peer.Finish("followup reply", 3, "user-3", "assistant-3", prompt: "the followup");
        Assert.Equal("followup reply", (await followup.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
        Assert.Equal(1, peer.Creates);
        Assert.Equal(1, mention.Settlements);
        Assert.Equal(0, peer.Cancels);
    }

    [Fact]
    public async Task Cancelling_only_a_queued_turn_withdraws_it_without_stopping_active_or_later_turns()
    {
        var peer = new Peer();
        using var runtime = Runtime(peer);
        var first = new Observer();
        var cancelled = new Observer();
        var last = new Observer();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await runtime.DeliverAsync(Turn("first"), first.Callbacks, TestContext.Current.CancellationToken);
        await runtime.DeliverAsync(Turn("cancelled"), cancelled.Callbacks, cancel.Token);
        await runtime.DeliverAsync(Turn("last"), last.Callbacks, TestContext.Current.CancellationToken);
        cancel.Cancel();
        Assert.True((await cancelled.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Cancelled);
        Assert.Single(peer.Prompts);
        Assert.Equal(0, peer.Cancels);
        peer.Finish("first");
        await first.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await UntilAsync(() => peer.Prompts.Count == 2);
        peer.Finish("last", 2, "user-2", "assistant-2");
        Assert.Equal("last", (await last.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
        Assert.Equal(2, peer.Prompts.Count);
        Assert.Equal(1, cancelled.Settlements);
    }

    [Fact]
    public async Task Stop_withdraws_all_waiting_turns_but_other_hosts_and_new_messages_keep_running()
    {
        var peer = new Peer();
        var other = new Peer();
        using var runtime = new RemoteBotGroupRuntime((host, _) => Task.FromResult<IRemoteBotGroupPeer>(host == "other" ? other : peer),
            _folder, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));
        var first = new Observer();
        var waiting = new Observer();
        var unrelated = new Observer();
        await runtime.DeliverAsync(Turn("first"), first.Callbacks, TestContext.Current.CancellationToken);
        await runtime.DeliverAsync(Turn("waiting"), waiting.Callbacks, TestContext.Current.CancellationToken);
        await runtime.DeliverAsync(Turn(host: "other"), unrelated.Callbacks, TestContext.Current.CancellationToken);
        await runtime.StopAsync("host-1", "bot", "logical-chat", "bot-group:group:main", TestContext.Current.CancellationToken);
        Assert.True((await first.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Cancelled);
        Assert.True((await waiting.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Cancelled);
        Assert.Single(peer.Prompts);
        Assert.False(unrelated.Finished.Task.IsCompleted);
        Assert.Equal(0, other.Cancels);
        other.Finish("unrelated");
        Assert.Equal("unrelated", (await unrelated.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
        var next = new Observer();
        await runtime.DeliverAsync(Turn("after-stop"), next.Callbacks, TestContext.Current.CancellationToken);
        await UntilAsync(() => peer.Prompts.Count == 2);
        peer.Finish("after stop");
        Assert.Equal("after stop", (await next.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
        Assert.Equal(1, waiting.Settlements);
    }

    [Fact]
    public async Task A_waiting_turn_rechecks_a_paused_bot_and_settles_failure_without_sending()
    {
        var peer = new Peer();
        using var runtime = Runtime(peer);
        var first = new Observer();
        var waiting = new Observer();
        await runtime.DeliverAsync(Turn("first"), first.Callbacks, TestContext.Current.CancellationToken);
        await runtime.DeliverAsync(Turn("waiting"), waiting.Callbacks, TestContext.Current.CancellationToken);
        peer.Bots[0].IsPaused = true;
        peer.Finish("first");
        await first.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var result = await waiting.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Contains("paused", result.Error);
        Assert.Null(result.Text);
        Assert.Single(peer.Prompts);
        Assert.Equal(1, waiting.Settlements);
    }

    [Fact]
    public async Task The_next_owned_turn_waits_for_the_legacy_host_to_be_ready_instead_of_enqueuing_there()
    {
        var peer = new Peer();
        var opens = 0;
        peer.OnOpen = () =>
        {
            if (Interlocked.Increment(ref opens) == 2) peer.Snapshot.State = AcpStates.Working;
        };
        using var runtime = Runtime(peer);
        var first = new Observer();
        var next = new Observer();
        await runtime.DeliverAsync(Turn("first"), first.Callbacks, TestContext.Current.CancellationToken);
        await runtime.DeliverAsync(Turn("next"), next.Callbacks, TestContext.Current.CancellationToken);
        peer.Finish("first");
        await first.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await UntilAsync(() => Volatile.Read(ref opens) == 2);
        Assert.Single(peer.Prompts);
        Assert.False(next.Finished.Task.IsCompleted);
        peer.Snapshot.State = AcpStates.Ready;
        peer.Emit(new AcpUpdateMessage { ItemId = "actual-chat", Sequence = 2, State = AcpStates.Ready });
        await UntilAsync(() => peer.Prompts.Count == 2);
        peer.Finish("next", 3, "user-2", "assistant-2");
        Assert.Equal("next", (await next.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
        Assert.Equal(0, peer.Cancels);
    }

    [Theory]
    [InlineData(AcpStates.Working)]
    [InlineData(AcpStates.Waiting)]
    public async Task Existing_busy_member_session_is_never_queued_or_interrupted(string state)
    {
        var peer = new Peer();
        peer.Snapshot.State = state;
        using var runtime = Runtime(peer);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.DeliverAsync(Turn(), new Observer().Callbacks, TestContext.Current.CancellationToken));
        Assert.Empty(peer.Prompts);
        Assert.Equal(0, peer.Cancels);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task Empty_or_failed_remote_answers_are_not_fabricated_success(string? answer)
    {
        var peer = new Peer();
        using var runtime = Runtime(peer);
        var observed = new Observer();
        await runtime.DeliverAsync(Turn(), observed.Callbacks, TestContext.Current.CancellationToken);
        peer.Finish(answer, error: answer is null ? "agent failed" : null);
        var result = await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Null(result.Text);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Another_user_prompt_cannot_be_misattributed_or_cancelled_as_the_group_turn()
    {
        var peer = new Peer();
        using var runtime = Runtime(peer);
        var observed = new Observer();
        await runtime.DeliverAsync(Turn(), observed.Callbacks, TestContext.Current.CancellationToken);
        peer.Finish("someone else's reply", prompt: "a manual prompt");
        var result = await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Null(result.Text);
        Assert.Contains("Another prompt", result.Error);
        Assert.Equal(0, peer.Cancels);
    }

    [Fact]
    public async Task Out_of_order_updates_refresh_snapshot_without_replaying_prompt()
    {
        var peer = new Peer();
        using var runtime = Runtime(peer);
        var observed = new Observer();
        await runtime.DeliverAsync(Turn(), observed.Callbacks, TestContext.Current.CancellationToken);
        peer.Finish("from snapshot", 3);
        peer.Emit(new AcpUpdateMessage { ItemId = "actual-chat", Sequence = 2, State = AcpStates.Working });
        var result = await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal("from snapshot", result.Text);
        Assert.Single(peer.Prompts);
        Assert.True(peer.Attaches >= 2);
        Assert.Equal(1, observed.Settlements);
    }

    [Fact]
    public async Task Disconnection_settles_once_as_failure_and_does_not_retry_or_claim_cancellation()
    {
        var peer = new Peer();
        using var runtime = Runtime(peer);
        var observed = new Observer();
        await runtime.DeliverAsync(Turn(), observed.Callbacks, TestContext.Current.CancellationToken);
        peer.Disconnect.TrySetResult();
        var result = await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Null(result.Text);
        Assert.False(result.Cancelled);
        Assert.Contains("disconnected", result.Error);
        Assert.Contains("could not be confirmed", result.Error);
        Assert.Single(peer.Prompts);
        Assert.Equal(1, observed.Settlements);
    }

    [Fact]
    public async Task Timeout_sends_cancel_and_reports_failure()
    {
        var peer = new Peer();
        using var runtime = Runtime(peer, TimeSpan.FromMilliseconds(150));
        var observed = new Observer();
        await runtime.DeliverAsync(Turn(), observed.Callbacks, TestContext.Current.CancellationToken);
        var result = await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Contains("timed out", result.Error);
        Assert.Null(result.Text);
        Assert.Equal(1, peer.Cancels);
    }

    [Fact]
    public async Task Permission_requires_explicit_response_and_is_not_cleared_before_host_confirmation()
    {
        var peer = new Peer();
        using var runtime = Runtime(peer);
        var observed = new Observer();
        await runtime.DeliverAsync(Turn(), observed.Callbacks, TestContext.Current.CancellationToken);
        var permission = new AcpEntryMessage
        {
            Id = "permission",
            Kind = AcpEntryKinds.Permission,
            AfterId = "user",
            Permission = new AcpPermissionMessage
            {
                Title = "Run command?",
                Options = [new AcpOptionMessage { Id = "allow", Label = "Allow once", Detail = "allow_once" }],
            },
        };
        peer.Emit(new AcpUpdateMessage
        {
            ItemId = "actual-chat",
            Sequence = 1,
            State = AcpStates.Waiting,
            Upserts = [new AcpEntryMessage { Id = "user", Kind = AcpEntryKinds.User, Text = Turn().Prompt }, permission],
        });
        var approval = await observed.Approval.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Empty(peer.Responses);
        Assert.False(approval.Respond("not-offered"));
        Assert.Empty(peer.Responses);
        Assert.False(approval.Respond("allow"));
        Assert.Equal("allow", Assert.Single(peer.Responses).OptionId);
        Assert.False(observed.Finished.Task.IsCompleted);
        peer.Finish("approved", 2);
        Assert.Equal("approved", (await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
    }

    [Fact]
    public async Task Group_and_thread_scope_cannot_reuse_another_room_mapping()
    {
        var peer = new Peer();
        using var runtime = Runtime(peer);
        var observed = new Observer();
        await runtime.DeliverAsync(Turn(), observed.Callbacks, TestContext.Current.CancellationToken);
        peer.Finish("done");
        await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.DeliverAsync(Turn("new-op") with { ThreadId = "other" }, new Observer().Callbacks, TestContext.Current.CancellationToken));
        Assert.Single(peer.Prompts);
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("deleted")]
    [InlineData("terminal")]
    public async Task Live_member_must_exist_be_unpaused_and_use_a_gui_agent(string unavailable)
    {
        var peer = new Peer();
        if (unavailable == "paused") peer.Bots[0].IsPaused = true;
        if (unavailable == "deleted") peer.Bots.Clear();
        if (unavailable == "terminal") peer.Agents[0].DefaultSurface = ItemSurfaces.Terminal;
        using var runtime = Runtime(peer);
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.DeliverAsync(Turn(), new Observer().Callbacks, TestContext.Current.CancellationToken));
        Assert.Equal(0, peer.Creates);
        Assert.Empty(peer.Prompts);
    }

    [Fact]
    public async Task Pause_while_the_agent_starts_is_checked_again_before_sending()
    {
        var peer = new Peer();
        peer.OnOpen = () => peer.Bots[0].IsPaused = true;
        using var runtime = Runtime(peer);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.DeliverAsync(Turn(), new Observer().Callbacks, TestContext.Current.CancellationToken));
        Assert.Contains("paused", error.Message);
        Assert.Empty(peer.Prompts);
    }

    [Fact]
    public async Task Reconnected_member_replays_only_persisted_worker_results_after_its_group_turn_ends()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new Peer { SupportsDeviceReports = true };
        var observed = new Observer();
        var running = new TaskCompletionSource<CollabGroupDeviceReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var op = new BotGroupRemoteOperation("host-1", "bot", "logical-chat", "group", null, "op-1");
        var store = new RemoteBotGroupSessionStore(_folder);
        peer.Reports = _ => new BotGroupMemberReportsMessage
        {
            Tasks = [new() { TaskId = "child", AgentId = "worker", Status = "running" }],
        };
        using (var first = Runtime(peer))
        {
            await first.DeliverAsync(Turn(), observed.Callbacks with { DeviceReceipt = r => running.TrySetResult(r) }, ct);
            Assert.Empty(peer.Prompts);
            peer.Finish("worker started; ending my turn");
            Assert.Null((await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), ct)).Error);
            Assert.Equal("running", (await running.Task.WaitAsync(TimeSpan.FromSeconds(3), ct)).Status);
        }

        var prompt = Assert.Single(peer.GroupPrompts);
        var reconnected = new Peer { SupportsDeviceReports = true };
        var terminal = new TaskCompletionSource<CollabGroupDeviceReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        reconnected.Reports = request =>
        {
            Assert.Equal(prompt.ReceiptKey, request.ReceiptKey);
            Assert.Equal(("actual-chat", op.OperationId), (request.ChatId, request.OperationId));
            return Interlocked.Increment(ref calls) switch
            {
                1 => throw new IOException("Temporarily disconnected"),
                2 => new BotGroupMemberReportsMessage(),
                _ => new BotGroupMemberReportsMessage
                {
                    Tasks = [new() { TaskId = "child", AgentId = "worker", Status = "completed", Summary = "worker result" }],
                },
            };
        };
        using var restored = Runtime(reconnected);
        var applications = 0;
        restored.ResumeDeviceReports(op, receipt =>
        {
            if (Interlocked.Increment(ref applications) == 1) throw new IOException("The group store is temporarily busy");
            terminal.TrySetResult(receipt);
        });
        var final = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal(new CollabGroupDeviceReceipt(op.ChatId, "bot-group:group:main", op.OperationId, "child", "worker", "completed", "worker result"), final);
        await UntilAsync(() => !store.Read(op.HostId, op.BotId, op.ChatId)!.PendingDeviceReports.ContainsKey(op.OperationId));
        Assert.Equal(4, Volatile.Read(ref calls));
        Assert.Equal(0, reconnected.Creates);
        Assert.Empty(reconnected.Prompts);
        Assert.Empty(reconnected.GroupPrompts);
    }

    [Fact]
    public async Task Reconnecting_before_member_settles_ignores_an_identical_private_prompt_and_does_not_acknowledge_an_empty_report()
    {
        var ct = TestContext.Current.CancellationToken;
        var original = new Peer { SupportsDeviceReports = true };
        var reconnected = new Peer { SupportsDeviceReports = true };
        var current = original;
        using var runtime = new RemoteBotGroupRuntime((_, _) => Task.FromResult<IRemoteBotGroupPeer>(Volatile.Read(ref current)),
            _folder, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(30));
        var observed = new Observer();
        var terminal = new TaskCompletionSource<CollabGroupDeviceReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var op = new BotGroupRemoteOperation("host-1", "bot", "logical-chat", "group", null, "op-1");
        var queries = 0;
        reconnected.Reports = _ =>
        {
            Interlocked.Increment(ref queries);
            return new BotGroupMemberReportsMessage
            {
                Tasks = [new() { TaskId = "child", AgentId = "worker", Status = "completed", Summary = "typed worker report" }],
            };
        };
        var apply = (CollabGroupDeviceReceipt r) => { terminal.TrySetResult(r); };
        await runtime.DeliverAsync(Turn(), observed.Callbacks with { DeviceReceipt = apply }, ct);
        var prompt = Assert.Single(original.GroupPrompts);
        reconnected.Finish("private reply to the same words");
        Volatile.Write(ref current, reconnected);
        original.Disconnect.TrySetResult();
        await UntilAsync(() => Volatile.Read(ref reconnected.Attaches) > 0);
        runtime.ResumeDeviceReports(op, apply);
        var store = new RemoteBotGroupSessionStore(_folder);
        Assert.Contains(op.OperationId, store.Read(op.HostId, op.BotId, op.ChatId)!.PendingDeviceReports.Keys);
        Assert.False(observed.Finished.Task.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref queries));

        var (room, operation) = HostWorkspace.GroupDeviceIdentity("issuer", prompt);
        var tag = new AcpCollabCorrelationMessage { ThreadId = room, TaskId = operation };
        List<AcpEntryMessage> entries =
        [
            new() { Id = "group-user", Kind = AcpEntryKinds.User, Text = prompt.Text, Collab = tag },
            new() { Id = "group-assistant", AfterId = "group-user", Kind = AcpEntryKinds.Assistant, Text = "original member reply", Collab = tag },
            new() { Id = "private-user", AfterId = "group-assistant", Kind = AcpEntryKinds.User, Text = prompt.Text },
            new() { Id = "private-assistant", AfterId = "private-user", Kind = AcpEntryKinds.Assistant, Text = "later private reply" },
        ];
        reconnected.Snapshot = new AcpSnapshotMessage { ItemId = "actual-chat", Sequence = 2, State = AcpStates.Ready, Entries = entries };
        reconnected.Emit(new AcpUpdateMessage { ItemId = "actual-chat", Sequence = 2, State = AcpStates.Ready, Upserts = entries });
        Assert.Equal("original member reply", (await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), ct)).Text);
        Assert.Equal("typed worker report", (await terminal.Task.WaitAsync(TimeSpan.FromSeconds(3), ct)).Summary);
        await UntilAsync(() => !store.Read(op.HostId, op.BotId, op.ChatId)!.PendingDeviceReports.ContainsKey(op.OperationId));
        Assert.Empty(reconnected.Prompts);
        Assert.Empty(reconnected.GroupPrompts);
    }

    [Fact]
    public async Task Legacy_member_uses_the_original_turn_without_a_device_report_reader()
    {
        var peer = new Peer();
        var observed = new Observer();
        using var runtime = Runtime(peer);
        await runtime.DeliverAsync(Turn(), observed.Callbacks with { DeviceReceipt = _ => Assert.Fail("Unexpected device receipt.") }, TestContext.Current.CancellationToken);
        peer.Finish("synchronous report");
        Assert.Equal("synchronous report", (await observed.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Text);
        Assert.Single(peer.Prompts);
        Assert.Empty(peer.GroupPrompts);
        Assert.Empty(new RemoteBotGroupSessionStore(_folder).Read("host-1", "bot", "logical-chat")!.PendingDeviceReports);
    }

    [Fact]
    public void Receipts_are_bound_to_the_authenticated_peer_actual_member_chat_thread_and_secret_operation_key()
    {
        var request = new BotGroupMemberOperationMessage
        {
            BotId = "bot",
            ChatId = "chat",
            GroupId = "group",
            ThreadId = "thread",
            OperationId = "op",
            ReceiptKey = new string('A', 64),
        };
        var expected = HostWorkspace.GroupDeviceIdentity("issuer", request);
        Assert.Equal(expected, HostWorkspace.GroupDeviceIdentity("issuer", request));
        Assert.NotEqual(expected, HostWorkspace.GroupDeviceIdentity("another-issuer", request));
        request.ReceiptKey = new string('B', 64);
        Assert.NotEqual(expected, HostWorkspace.GroupDeviceIdentity("issuer", request));
        request.ReceiptKey = new string('A', 64);
        request.OperationId = "other-op";
        Assert.NotEqual(expected, HostWorkspace.GroupDeviceIdentity("issuer", request));
        request.OperationId = "op";
        request.ThreadId = null;
        Assert.NotEqual(expected, HostWorkspace.GroupDeviceIdentity("issuer", request));
        request.ThreadId = "thread";
        request.ChatId = "another-chat";
        Assert.NotEqual(expected, HostWorkspace.GroupDeviceIdentity("issuer", request));
    }

    private sealed class Observer
    {
        public readonly TaskCompletionSource<(string? Text, bool Cancelled, string? Error)> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<BotGroupRemoteApproval> Approval = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Settlements;
        public BotGroupRemoteCallbacks Callbacks => new(_ => { }, (text, cancelled, error) =>
        {
            Interlocked.Increment(ref Settlements);
            Finished.TrySetResult((text, cancelled, error));
            return Task.CompletedTask;
        }, approval => { if (approval is not null) Approval.TrySetResult(approval); });
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    private sealed class Peer : IRemoteBotGroupPeer
    {
        public bool SupportsExecution => true;
        public bool SupportsDeviceReports { get; init; }
        public ConcurrentQueue<BotGroupMemberPromptMessage> GroupPrompts { get; } = new();
        public Func<BotGroupMemberOperationMessage, BotGroupMemberReportsMessage>? Reports { get; set; }
        public Task PromptGroupAsync(BotGroupMemberPromptMessage request, CancellationToken ct)
        {
            GroupPrompts.Enqueue(request);
            return Task.CompletedTask;
        }
        public Task<BotGroupMemberReportsMessage> ReadDeviceReportsAsync(BotGroupMemberOperationMessage request, CancellationToken ct) =>
            Task.FromResult((Reports ?? throw new NotSupportedException())(request));
        public readonly TaskCompletionSource Disconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => Disconnect.Task;
        public event Action<AcpUpdateMessage>? Updated;
        public readonly ConcurrentQueue<(string Chat, string Text)> Prompts = new();
        public readonly ConcurrentQueue<AcpRespondMessage> Responses = new();
        public int Creates;
        public int Attaches;
        public int Cancels;
        public AcpSnapshotMessage Snapshot = new() { ItemId = "actual-chat", State = AcpStates.Ready };
        public List<BotMessage> Bots { get; } = [new BotMessage { Id = "bot", AgentId = "agent" }];
        public List<AgentMessage> Agents { get; } = [new AgentMessage { Id = "agent", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui }];
        public Action? OnOpen;
        public Task<IReadOnlyList<BotMessage>> ListBotsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BotMessage>>(Bots);
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AgentMessage>>(Agents);

        public Task<BotChatMessage> CreateChatAsync(string botId, string title, CancellationToken ct)
        {
            Interlocked.Increment(ref Creates);
            return Task.FromResult(new BotChatMessage { Id = "actual-chat", Title = title });
        }

        public Task<BotChatMessage> OpenChatAsync(string botId, string chatId, CancellationToken ct)
        {
            OnOpen?.Invoke();
            return Task.FromResult(new BotChatMessage { Id = chatId });
        }

        public Task<AcpSnapshotMessage> AttachAsync(string chatId, CancellationToken ct)
        {
            Interlocked.Increment(ref Attaches);
            return Task.FromResult(Snapshot);
        }

        public Task PromptAsync(string chatId, string text, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Prompts.Enqueue((chatId, text));
            return Task.CompletedTask;
        }

        public Task CancelAsync(string chatId, CancellationToken ct)
        {
            Interlocked.Increment(ref Cancels);
            return Task.CompletedTask;
        }

        public Task RespondAsync(AcpRespondMessage response, CancellationToken ct)
        {
            Responses.Enqueue(response);
            return Task.CompletedTask;
        }

        public void Emit(AcpUpdateMessage update) => Updated?.Invoke(update);

        public void Finish(string? text, long sequence = 1, string user = "user", string assistant = "assistant", string? error = null, string? prompt = null)
        {
            List<AcpEntryMessage> entries =
            [
                new() { Id = user, Kind = AcpEntryKinds.User, Text = prompt ?? Turn().Prompt },
                new() { Id = assistant, Kind = AcpEntryKinds.Assistant, AfterId = user, Text = text, ErrorText = error },
            ];
            if (GroupPrompts.TryPeek(out var request) && entries[0].Text == request.Text)
            {
                var (room, operation) = HostWorkspace.GroupDeviceIdentity("issuer", request);
                foreach (var entry in entries) entry.Collab = new AcpCollabCorrelationMessage { ThreadId = room, TaskId = operation };
            }
            Snapshot = new AcpSnapshotMessage { ItemId = "actual-chat", Sequence = sequence, State = AcpStates.Ready, Entries = entries };
            Emit(new AcpUpdateMessage { ItemId = "actual-chat", Sequence = sequence, State = AcpStates.Ready, Upserts = entries, Removed = ["permission"] });
        }
    }
}

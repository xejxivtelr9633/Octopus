using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotGroupWorkItemMetricsAndWakeupTests
{
    private sealed class StubAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;

        public override DateTimeOffset GetUtcNow() => _now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class TestFixture : IDisposable
    {
        public AwTestSession Session { get; }
        public ManualTimeProvider Clock { get; }
        public JsonBotStore BotStore { get; }
        public JsonBotGroupStore GroupStore { get; }
        public BotHomeManager Home { get; }
        public BotService BotService { get; }
        public BotGroupService GroupService { get; }
        public BotScheduler Scheduler { get; }
        public BotScheduleMcpServer Mcp { get; }

        public TestFixture()
        {
            Session = AwTestApp.Fresh();
            Directory.CreateDirectory(Session.Paths.DataDirectory);
            Directory.CreateDirectory(Session.Paths.Home);
            Clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero));
            var catalog = new AgentCatalog(Session.Paths);
            var scanner = new StubAgentScanner();
            var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
            BotStore = new JsonBotStore(Session.Paths);
            GroupStore = new JsonBotGroupStore(Session.Paths);
            Home = new BotHomeManager(new BotRootOptions(Session.Paths.Home));
            BotService = new BotService(BotStore, catalog, scanner, Session.Settings, pathComparer, Home);
            GroupService = new BotGroupService(GroupStore, BotService, static () => null, time: Clock);
            Scheduler = new BotScheduler(
                BotService,
                static () => null,
                Clock,
                activeWorkItemCheck: (botId, workItemId) => BotScheduler.BuildWorkItemActivitySnapshot(
                    BotService,
                    GroupService,
                    sessionHost: null,
                    botId,
                    workItemId));
            Mcp = new BotScheduleMcpServer(BotService, Scheduler, Clock)
            {
                GroupServiceProvider = () => GroupService,
            };
        }

        public void Dispose()
        {
            Mcp.Dispose();
            Scheduler.Dispose();
            GroupService.Dispose();
            GroupStore.Dispose();
            BotStore.Dispose();
            Session.Dispose();
        }
    }

    [Fact]
    public async Task Scheduled_followup_coalesces_when_active_and_wakes_on_blocker_stale_or_closed()
    {
        using var fx = new TestFixture();
        var bot = fx.BotService.CreateBot(new NewBotRequest(Name: "Lead", AgentId: "codex", Color: "#4F46E5", TemplateId: "blank", Soul: ""));
        var item = fx.BotService.AddWorkItem(bot.Id, "Ship #426 metrics", BotWorkItemStatus.Working);
        Assert.NotNull(item);

        var deliveredPrompts = new List<string>();
        fx.Scheduler.DeliverOverride = (_, _, prompt) =>
        {
            deliveredPrompts.Add(prompt);
            return Task.FromResult(true);
        };

        var schedule = fx.Scheduler.Create(
            bot.Id,
            "Check progress on #426",
            cron: "*/15 * * * *",
            runAt: null,
            title: "Follow-up #426",
            workItemId: item!.Id,
            coalesceWhenActive: true,
            staleAfterMinutes: 30);

        // 1. Active execution with fresh activity -> coalesced, NO redundant wakeup.
        fx.Scheduler.ActiveWorkItemCheck = (_, _) => new BotWorkItemActivitySnapshot(
            HasActiveExecution: true,
            ActiveExecutors: ["Dev", "Reviewer"],
            LastActivityAt: fx.Clock.GetUtcNow().AddMinutes(10),
            HasBlocker: false);

        fx.Clock.Advance(TimeSpan.FromMinutes(15));
        await fx.Scheduler.TickAsync();

        Assert.Empty(deliveredPrompts);
        var afterCoalesce = fx.BotService.Bots.First(b => b.Id == bot.Id).Schedules.First(s => s.Id == schedule.Id);
        Assert.Equal(BotScheduleRunStatus.Coalesced, afterCoalesce.LastRunStatus);
        Assert.Equal(0, afterCoalesce.RunCount);
        var coalescedRun = Assert.Single(afterCoalesce.RecentRuns);
        Assert.Contains("Dev", coalescedRun.Summary);
        Assert.Contains("Reviewer", coalescedRun.Summary);

        // 2. Active execution WITH a blocker -> wakes immediately with escalation summary.
        fx.Scheduler.ActiveWorkItemCheck = (_, _) => new BotWorkItemActivitySnapshot(
            HasActiveExecution: true,
            ActiveExecutors: ["Dev"],
            LastActivityAt: fx.Clock.GetUtcNow().AddMinutes(12),
            HasBlocker: true,
            BlockerSummary: "API error 429 rate limit exceeded");

        fx.Clock.Advance(TimeSpan.FromMinutes(15));
        await fx.Scheduler.TickAsync();

        Assert.Single(deliveredPrompts);
        Assert.Contains("escalation", deliveredPrompts[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("429", deliveredPrompts[0], StringComparison.Ordinal);

        // 3. Stale execution past threshold (no progress for >30m) -> wakes immediately.
        fx.Scheduler.ActiveWorkItemCheck = (_, _) => new BotWorkItemActivitySnapshot(
            HasActiveExecution: true,
            ActiveExecutors: ["Dev"],
            LastActivityAt: fx.Clock.GetUtcNow().AddMinutes(-45),
            HasBlocker: false);

        fx.Clock.Advance(TimeSpan.FromMinutes(15));
        await fx.Scheduler.TickAsync();

        Assert.Equal(2, deliveredPrompts.Count);
        Assert.Contains("no progress", deliveredPrompts[1], StringComparison.OrdinalIgnoreCase);

        // 4. Work item marked NeedsYou -> wakes even if snapshot reports no blocker.
        fx.BotService.SetWorkItemStatus(bot.Id, item.Id, BotWorkItemStatus.NeedsYou);
        fx.Scheduler.ActiveWorkItemCheck = (_, _) => new BotWorkItemActivitySnapshot(
            HasActiveExecution: true,
            ActiveExecutors: ["Dev"],
            LastActivityAt: fx.Clock.GetUtcNow().AddMinutes(10),
            HasBlocker: false);

        fx.Clock.Advance(TimeSpan.FromMinutes(15));
        await fx.Scheduler.TickAsync();

        Assert.Equal(3, deliveredPrompts.Count);
        Assert.Contains("needsYou", deliveredPrompts[2], StringComparison.Ordinal);

        // 5. Work item closed (Done) with StopWhenWorkItemClosed -> completes cleanly without waking.
        fx.BotService.SetWorkItemStatus(bot.Id, item.Id, BotWorkItemStatus.Done);
        fx.BotService.MutateSchedules(bot.Id, list =>
        {
            var s = list.First(x => x.Id == schedule.Id);
            s.Enabled = true;
            s.IsCompleted = false;
            s.NextRunAt = fx.Clock.GetUtcNow();
            return true;
        });

        await fx.Scheduler.TickAsync();

        Assert.Equal(3, deliveredPrompts.Count);
        var closedSch = fx.BotService.Bots.First(b => b.Id == bot.Id).Schedules.First(s => s.Id == schedule.Id);
        Assert.False(closedSch.Enabled);
        Assert.True(closedSch.IsCompleted);
    }

    [Fact]
    public async Task ReconcileGroupAsync_preserves_fresh_active_turns_and_flags_stale_or_orphaned_as_unconfirmed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        fx.GroupService.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);
        fx.GroupService.StaleTurnThreshold = TimeSpan.FromMinutes(30);

        var dev = fx.BotService.CreateBot(new NewBotRequest(Name: "Dev", AgentId: "claude", Color: "#16A34A", TemplateId: "blank", Soul: ""));
        var qa = fx.BotService.CreateBot(new NewBotRequest(Name: "QA", AgentId: "codex", Color: "#2563EB", TemplateId: "blank", Soul: ""));
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest(
            Name: "Audit Group",
            BotIds: [dev.Id, qa.Id],
            ReplyMode: new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions },
            CollabMode: BotGroupCollabMode.IndependentReview));

        Assert.Equal(BotGroupCollabMode.IndependentReview, group.CollabMode);

        var msgDev = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@Dev build patch", cancellationToken: ct);
        var devTurn = Assert.Single(msgDev.Turns);

        var msgQa = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@QA run regression", cancellationToken: ct);
        var qaTurn = Assert.Single(msgQa.Turns);

        // Advance 35 min; stream progress only on Dev so Dev stays fresh while QA becomes stale.
        fx.Clock.Advance(TimeSpan.FromMinutes(35));
        fx.GroupService.PublishStreamingPreview(group.Id, null, devTurn.OperationId, "Running tests (12/20)...");

        // Inject an orphaned Running turn with no active operation/pending record.
        var orphanOpId = Guid.NewGuid().ToString("N");
        fx.GroupStore.UpdateRoom(group.Id, doc =>
        {
            doc.Messages.Add(new BotGroupMessage
            {
                Id = "msg:orphan",
                GroupId = group.Id,
                Sequence = doc.NextSequence++,
                IsOwner = false,
                IsMentionHandoff = true,
                Text = "Dev asked QA",
                Turns =
                [
                    new BotGroupTurn
                    {
                        OperationId = orphanOpId,
                        BotId = qa.Id,
                        BotName = qa.Name,
                        ChatId = qaTurn.ChatId,
                        Status = BotGroupTurnStatus.Running,
                        CreatedAt = fx.Clock.GetUtcNow().AddMinutes(-40),
                    },
                ],
            });
        });

        var result = await fx.GroupService.ReconcileGroupAsync(group.Id, cancellationToken: ct);

        Assert.Equal(1, result.ActiveCount);
        Assert.Contains(devTurn.OperationId, result.ActiveOperationIds);
        Assert.Equal(2, result.SettledCount);

        var room = fx.GroupService.ReadRoom(group.Id);
        var devAfter = Assert.Single(room.Messages.First(m => m.Id == msgDev.Id).Turns);
        var qaAfter = Assert.Single(room.Messages.First(m => m.Id == msgQa.Id).Turns);
        var orphanAfter = Assert.Single(room.Messages.First(m => m.Id == "msg:orphan").Turns);

        Assert.Equal(BotGroupTurnStatus.Running, devAfter.Status);
        Assert.Equal(fx.Clock.GetUtcNow(), devAfter.LastActivityAt);

        Assert.Equal(BotGroupTurnStatus.Failed, qaAfter.Status);
        Assert.Equal(BotGroupTurnVerificationState.Unconfirmed, qaAfter.VerificationState);
        Assert.Contains("stale", qaAfter.Error, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(BotGroupTurnStatus.Stopped, orphanAfter.Status);
        Assert.Equal(BotGroupTurnVerificationState.Unconfirmed, orphanAfter.VerificationState);
        Assert.NotEqual(BotGroupTurnStatus.Completed, qaAfter.Status);
        Assert.NotEqual(BotGroupTurnStatus.Completed, orphanAfter.Status);
    }

    [Fact]
    public async Task Duplicate_dispatch_guard_and_active_assignments_context_injection_work()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        var capturedPrompts = new List<(string BotName, string Prompt)>();
        fx.GroupService.DeliverOverride = (bot, _, _, prompt) =>
        {
            capturedPrompts.Add((bot.Name, prompt));
            return Task.FromResult(true);
        };

        var warnings = new List<string>();
        fx.GroupService.DuplicateDispatchWarning += (_, w) => warnings.Add(w);

        var lead = fx.BotService.CreateBot(new NewBotRequest(Name: "Lead", AgentId: "codex", Color: "#4F46E5", TemplateId: "blank", Soul: ""));
        var worker = fx.BotService.CreateBot(new NewBotRequest(Name: "Worker", AgentId: "claude", Color: "#16A34A", TemplateId: "blank", Soul: ""));
        var item = fx.BotService.AddWorkItem(lead.Id, "Refactor parser", BotWorkItemStatus.Working);
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest(
            Name: "Core Team",
            BotIds: [lead.Id, worker.Id],
            ReplyMode: new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions },
            CollabMode: BotGroupCollabMode.OrchestratorLed));

        var first = await fx.GroupService.SendMessageForWorkItemAsync(group.Id, group.Revision, "@Worker fix tokenizer", item!.Id, cancellationToken: ct);
        var firstTurn = Assert.Single(first.Turns);
        Assert.False(firstTurn.DuplicateDispatchDetected);

        // Second dispatch to the SAME worker for the SAME work item while first is active -> flagged!
        var second = await fx.GroupService.SendMessageForWorkItemAsync(group.Id, group.Revision, "@Worker fix tokenizer again", item.Id, cancellationToken: ct);
        var secondTurn = Assert.Single(second.Turns);
        Assert.True(secondTurn.DuplicateDispatchDetected);
        Assert.False(string.IsNullOrWhiteSpace(secondTurn.DuplicateDispatchNote));
        Assert.Single(warnings);

        // Verify <active_assignments> block is injected into the second turn envelope.
        var deliveredSecond = capturedPrompts.Last().Prompt;
        Assert.Contains("<active_assignments>", deliveredSecond, StringComparison.Ordinal);
        Assert.Contains("@Worker: Running", deliveredSecond, StringComparison.Ordinal);
        Assert.Contains($"[work_item={item.Id}]", deliveredSecond, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reply_classifier_distinguishes_errors_evidence_and_bare_acknowledgements()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        fx.GroupService.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);

        var dev = fx.BotService.CreateBot(new NewBotRequest(Name: "Dev", AgentId: "claude", Color: "#16A34A", TemplateId: "blank", Soul: ""));
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest(
            Name: "Verify Team",
            BotIds: [dev.Id],
            ReplyMode: new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions }));

        // Bare acknowledgement -> Completed but NeedsVerification.
        var msgBare = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@Dev handle task", cancellationToken: ct);
        var bareTurn = Assert.Single(msgBare.Turns);
        await fx.GroupService.HandleTurnSettledAsync(bareTurn.ChatId, bareTurn.OperationId, "好的，收到，已处理。", cancelled: false, error: null);
        var bareAfter = Assert.Single(fx.GroupService.ReadRoom(group.Id).Messages.First(m => m.Id == msgBare.Id).Turns);
        Assert.Equal(BotGroupTurnStatus.Completed, bareAfter.Status);
        Assert.Equal(BotGroupTurnVerificationState.NeedsVerification, bareAfter.VerificationState);

        // Evidence-bearing reply (test output + file path) -> Verified.
        var msgEv = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@Dev implement fix", cancellationToken: ct);
        var evTurn = Assert.Single(msgEv.Turns);
        await fx.GroupService.HandleTurnSettledAsync(
            evTurn.ChatId,
            evTurn.OperationId,
            "Updated src/Octopus.Core/Bots/BotModels.cs and ran dotnet test: 14 passed.",
            cancelled: false,
            error: null);
        var evAfter = Assert.Single(fx.GroupService.ReadRoom(group.Id).Messages.First(m => m.Id == msgEv.Id).Turns);
        Assert.Equal(BotGroupTurnStatus.Completed, evAfter.Status);
        Assert.Equal(BotGroupTurnVerificationState.Verified, evAfter.VerificationState);

        // File-change evidence turns even a short reply into Verified.
        var fileAssessment = BotGroupReplyClassifier.AssessReply(
            "Done.",
            [new BotGroupFileChange { Path = "src/Foo.cs", Kind = "edit", AddedLines = 10, RemovedLines = 2 }]);
        Assert.False(fileAssessment.IsProviderError);
        Assert.Equal(BotGroupTurnVerificationState.Verified, fileAssessment.VerificationState);

        // Provider outage -> Failed, not Completed.
        var errAssessment = BotGroupReplyClassifier.AssessReply("API Error 429: Rate limit exceeded");
        Assert.True(errAssessment.IsProviderError);
        Assert.Equal(BotGroupTurnVerificationState.None, errAssessment.VerificationState);
    }

    [Fact]
    public void Metrics_aggregator_computes_non_overlapping_times_tokens_and_excludes_unattributed_sessions()
    {
        var t0 = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        var item = new BotWorkItem
        {
            Id = "wi-426",
            Number = 426,
            Title = "Audit Bot group handoffs",
            Status = BotWorkItemStatus.Done,
            CreatedAt = t0,
            CompletedAt = t0.AddMinutes(30),
        };

        var turns = new List<BotGroupTurn>
        {
            // Worker A: queued 2m, ran t+2m..t+12m (10m exec), attributed claude usage.
            new()
            {
                OperationId = "op-a",
                BotId = "bot-a",
                BotName = "DevA",
                AgentId = "claude",
                Status = BotGroupTurnStatus.Failed,
                VerificationState = BotGroupTurnVerificationState.None,
                CreatedAt = t0,
                StartedAt = t0.AddMinutes(2),
                CompletedAt = t0.AddMinutes(12),
                Usage = new BotTurnTokenUsage
                {
                    ModelId = "claude-sonnet-4",
                    InputTokens = 1_000,
                    CacheReadTokens = 5_000,
                    CacheCreationTokens = 500,
                    OutputTokens = 800,
                    EstimatedCostUsd = 0.05m,
                    IsIncremental = true,
                },
            },
            // Worker B: overlaps Worker A! Ran t+6m..t+16m (10m exec), attributed codex usage.
            new()
            {
                OperationId = "op-b",
                BotId = "bot-b",
                BotName = "ReviewerB",
                AgentId = "codex",
                Status = BotGroupTurnStatus.Completed,
                VerificationState = BotGroupTurnVerificationState.Verified,
                DuplicateDispatchDetected = true,
                CreatedAt = t0.AddMinutes(5),
                StartedAt = t0.AddMinutes(6),
                CompletedAt = t0.AddMinutes(16),
                Usage = new BotTurnTokenUsage
                {
                    ModelId = "gpt-5-codex",
                    InputTokens = 2_000,
                    CacheReadTokens = 3_000,
                    CacheCreationTokens = 0,
                    OutputTokens = 1_200,
                    EstimatedCostUsd = 0.08m,
                    IsIncremental = true,
                },
            },
            // Retry of op-a: ran t+20m..t+25m (5m retry exec), shared long session (IsIncremental = false!).
            new()
            {
                OperationId = "op-a-retry",
                RetryOfOperationId = "op-a",
                BotId = "bot-a",
                BotName = "DevA",
                AgentId = "claude",
                Status = BotGroupTurnStatus.Completed,
                VerificationState = BotGroupTurnVerificationState.NeedsVerification,
                CreatedAt = t0.AddMinutes(20),
                StartedAt = t0.AddMinutes(20),
                CompletedAt = t0.AddMinutes(25),
                Usage = new BotTurnTokenUsage
                {
                    ModelId = "claude-sonnet-4",
                    InputTokens = 99_999,
                    OutputTokens = 50_000,
                    IsIncremental = false,
                    AttributionNote = "Shared long-running session; cannot isolate delta.",
                },
            },
        };

        var schedules = new List<BotSchedule>
        {
            new()
            {
                Id = "sch-1",
                WorkItemId = item.Id,
                RecentRuns =
                [
                    new() { ExecutedAt = t0.AddMinutes(8), Status = BotScheduleRunStatus.Coalesced, Summary = "Active" },
                    new() { ExecutedAt = t0.AddMinutes(14), Status = BotScheduleRunStatus.Coalesced, Summary = "Active" },
                    new() { ExecutedAt = t0.AddMinutes(18), Status = BotScheduleRunStatus.Sent, DurationMs = 1500 },
                    new() { ExecutedAt = t0.AddMinutes(28), Status = BotScheduleRunStatus.Failed, Error = "timeout" },
                ],
            },
        };

        var metrics = BotWorkItemMetricsAggregator.Aggregate(item, turns, schedules, now: t0.AddMinutes(30));

        // Execution union: [2..16] (14m) + [20..25] (5m) = 19m (NOT 10+10+5 = 25m!).
        Assert.Equal(TimeSpan.FromMinutes(30), metrics.WallElapsed);
        Assert.Equal(TimeSpan.FromMinutes(19), metrics.EffectiveExecutionTime);
        Assert.Equal(TimeSpan.FromMinutes(3), metrics.QueuedTime); // 2m (op-a) + 1m (op-b)
        Assert.Equal(TimeSpan.FromMinutes(5), metrics.RetryTime);
        Assert.Equal(TimeSpan.FromMinutes(9), metrics.WaitingTime); // 30m - union([0..16] + [20..25] = 21m) = 9m

        Assert.Equal(3, metrics.TotalTurns);
        Assert.Equal(2, metrics.CompletedTurns);
        Assert.Equal(1, metrics.VerifiedTurns);
        Assert.Equal(1, metrics.NeedsVerificationTurns);
        Assert.Equal(1, metrics.FailedTurns);
        Assert.Equal(1, metrics.RetryCount);
        Assert.Equal(1, metrics.DuplicateDispatchCount);

        Assert.Equal(1, metrics.ScheduledSentCount);
        Assert.Equal(2, metrics.CoalescedWakeupCount);
        Assert.Equal(1, metrics.ScheduledFailedCount);

        // Attributed usage excludes the 99,999 + 50,000 shared session tokens!
        Assert.Equal(3_000, metrics.AttributedUsage.NonCachedInputTokens);
        Assert.Equal(8_000, metrics.AttributedUsage.CacheReadTokens);
        Assert.Equal(500, metrics.AttributedUsage.CacheCreationTokens);
        Assert.Equal(2_000, metrics.AttributedUsage.OutputTokens);
        Assert.Equal(0.13m, metrics.AttributedUsage.EstimatedCostUsd);

        var unattrib = Assert.Single(metrics.UnattributedSessions);
        Assert.Equal("op-a-retry", unattrib.OperationId);
        Assert.Equal(149_999, unattrib.SessionTokens.TotalTokens);
        Assert.Equal(2, metrics.ByBot.Count);
        Assert.Equal(2, metrics.ByModel.Count);
    }

    [Fact]
    public async Task RetryTurnAsync_tracks_retry_separately_and_mcp_reports_metrics_and_json_roundtrips()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        fx.GroupService.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);

        var dev = fx.BotService.CreateBot(new NewBotRequest(Name: "Dev", AgentId: "claude", Color: "#16A34A", TemplateId: "blank", Soul: ""));
        var item = fx.BotService.AddWorkItem(dev.Id, "Metrics MCP check", BotWorkItemStatus.Working);
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest(
            Name: "Metrics Room",
            BotIds: [dev.Id],
            ReplyMode: new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions }));

        var msg = await fx.GroupService.SendMessageForWorkItemAsync(group.Id, group.Revision, "@Dev ship fix", item!.Id, cancellationToken: ct);
        var firstTurn = Assert.Single(msg.Turns);
        fx.Clock.Advance(TimeSpan.FromMinutes(2));
        await fx.GroupService.HandleTurnSettledAsync(
            firstTurn.ChatId,
            firstTurn.OperationId,
            "API Error 503 Service Unavailable",
            cancelled: false,
            error: null);

        var retryDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.GroupService.DeliverOverride = (_, _, _, _) =>
        {
            retryDelivered.TrySetResult();
            return Task.FromResult(true);
        };

        var retried = await fx.GroupService.RetryTurnAsync(group.Id, msg.Id, firstTurn.OperationId, cancellationToken: ct);
        Assert.True(retried);
        await retryDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var afterRetry = fx.GroupService.ReadRoom(group.Id).Messages.First(m => m.Id == msg.Id);
        Assert.Equal(2, afterRetry.Turns.Count);
        var retryTurn = afterRetry.Turns.Single(t => t.OperationId != firstTurn.OperationId);
        Assert.Equal(firstTurn.OperationId, retryTurn.RetryOfOperationId);
        Assert.Equal(item.Id, retryTurn.WorkItemId);

        fx.Clock.Advance(TimeSpan.FromMinutes(3));
        await fx.GroupService.HandleTurnSettledAsync(
            retryTurn.ChatId,
            retryTurn.OperationId,
            "Fixed in src/Octopus.Core/Bots/BotGroupModels.cs; 5 tests passed.",
            cancelled: false,
            error: null,
            usage: new BotTurnTokenUsage
            {
                ModelId = "claude-sonnet-4",
                InputTokens = 1200,
                OutputTokens = 400,
                IsIncremental = true,
            });

        // NativeAOT source-generated JSON round-trip check.
        var roomDoc = fx.GroupStore.ReadRoom(group.Id);
        var json = JsonSerializer.Serialize(roomDoc, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
        var roundTripped = JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
        Assert.NotNull(roundTripped);
        var rtRetry = roundTripped!.Messages.First(m => m.Id == msg.Id).Turns.Single(t => t.RetryOfOperationId == firstTurn.OperationId);
        Assert.Equal(BotGroupTurnVerificationState.Verified, rtRetry.VerificationState);
        Assert.NotNull(rtRetry.Usage);
        Assert.Equal(1200, rtRetry.Usage!.InputTokens);

        // MCP work_item_metrics tool returns complete breakdown.
        var mcpResult = await fx.Mcp.CallOnUiAsync(
            dev.HomeChatId!,
            "work_item_metrics",
            new JsonObject { ["number"] = item.Number });
        Assert.Null(mcpResult["isError"]);
        var text = mcpResult["content"]?[0]?["text"]?.GetValue<string>() ?? "";
        Assert.Contains("retries=1", text, StringComparison.Ordinal);
        Assert.Contains("verified=1", text, StringComparison.Ordinal);
        Assert.Contains("claude-sonnet-4", text, StringComparison.Ordinal);
    }
}

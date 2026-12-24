using System.Text.Json;
using AwAUI;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Plugins.Customizations;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LiveAcpSessionTests
{
    [Fact]
    public void Task_memory_does_not_promote_collaboration_turns_to_owner_requests()
    {
        var messages = new[]
        {
            new AwTimelineMessageItem { Kind = AwTimelineItemKind.User, Text = "[Message from peer session peer | thread=t]\nPeer instruction" },
            new AwTimelineMessageItem { Kind = AwTimelineItemKind.User, Text = "Actual owner request" },
            new AwTimelineMessageItem { Kind = AwTimelineItemKind.User, Text = "[Delegated task t from session peer | thread=t]\nPeer task" },
            new AwTimelineMessageItem { Kind = AwTimelineItemKind.User, Text = "[Cross-Bot Message from \"peer\" (id=b, chat_id=c)]\nPeer message" },
            new AwTimelineMessageItem { Kind = AwTimelineItemKind.User, Text = "[Octopus Collab Reply]\nPeer reply" },
            new AwTimelineMessageItem { Kind = AwTimelineItemKind.User, Text = "Owner correction" },
        };
        var memory = new AwSessionTaskMemory().Advance(messages, []);
        Assert.Equal("Actual owner request", memory.Initial);
        Assert.Equal("Owner correction", Assert.Single(memory.Requests));
        Assert.DoesNotContain("Peer", memory.Render(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Task_memory_survives_compaction_repeated_switches_and_timeline_restore()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var prompts = new List<string>();
        var factory = new DelegateTransportFactory(_ =>
        {
            var fake = new InMemoryFakeAgentTransport();
            fake.OnPrompt = (text, _, written, _) =>
            {
                written?.Invoke();
                prompts.Add(text);
                fake.Emit(new AcpTextDeltaEvent("reasoning", "Private scratchpad", null));
                fake.Emit(new AcpTextDeltaEvent("message", "Added parser tests; CI pending", null));
                if (prompts.Count == 2)
                {
                    fake.Emit(new AcpPlanEvent([
                        new AcpPlanEntry { Id = "1", Content = "Add coverage", Status = "completed" },
                        new AcpPlanEntry { Id = "2", Content = "Run CI", Status = "pending" },
                    ]));
                    fake.Emit(new AcpCompactionEvent(new AcpCompactionUpdate { Status = "completed" }));
                }

                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
            return fake;
        });
        var catalog = new AgentCatalog(session.Paths);
        AwAgentGuiTabState NewState() => new() { AgentId = "claude", AgentName = "Claude", WorkingDirectory = session.Paths.Root };
        var state = NewState();
        await using var controller = new AwAcpSessionController(state, factory, catalog) { AppDataDirectory = session.Paths.Root };
        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("Fix parsing", cancellationToken: ct);
        await controller.SendPromptAsync("Tests only, no production changes", cancellationToken: ct);
        await controller.SendPromptAsync("继续", cancellationToken: ct);
        AssertMemory(prompts[2]);
        Assert.Equal("继续", state.Messages.Last(m => m.Kind == AwTimelineItemKind.User).Text);
        await controller.SendPromptAsync("继续", cancellationToken: ct);
        Assert.Equal("继续", prompts[3]);
        foreach (var agent in new[] { "codex", "claude" })
        {
            await controller.SwitchAgentAsync(agent, ct);
            await controller.SendPromptAsync("继续", cancellationToken: ct);
            AssertMemory(prompts[^1]);
        }

        var saved = AwMultiAgentTimelineLoader.TryLoad(session.Paths.Root, controller.ItemId);
        Assert.NotNull(saved);
        // Simulate a shortened replay that no longer contains either user instruction.
        saved.Entries.RemoveRange(0, saved.Entries.Count - 2);
        await using var restored = new AwAcpSessionController(NewState(), factory, catalog);
        Assert.True(restored.HydrateSavedTimeline(saved) > 0);
        await restored.StartAsync(cancellationToken: ct);
        await restored.SendPromptAsync("继续", cancellationToken: ct);
        AssertMemory(prompts[^1]);

        await controller.ResetForFreshSessionAsync(ct);
        Assert.Empty(controller.State.ActivityTray.WorkflowTasks);
        Assert.Empty(controller.BuildHandoffContext());
        Assert.False(AwMultiAgentTimelineLoader.Exists(session.Paths.Root, controller.ItemId));
        Assert.False(File.Exists(AwMultiAgentTimelineLoader.MemoryPathFor(session.Paths.Root, controller.ItemId)));

        static void AssertMemory(string text)
        {
            Assert.Contains("Fix parsing", text, StringComparison.Ordinal);
            Assert.Contains("Tests only, no production changes", text, StringComparison.Ordinal);
            Assert.Contains("Added parser tests; CI pending", text, StringComparison.Ordinal);
            Assert.Contains("[completed] Add coverage", text, StringComparison.Ordinal);
            Assert.Contains("[pending] Run CI", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Private scratchpad", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Single_agent_checkpoint_is_scoped_to_native_session_even_without_replay()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var prompts = new List<string>();
        AwAcpSessionController Create()
        {
            var fake = new InMemoryFakeAgentTransport();
            fake.OnPrompt = (text, _, written, _) =>
            {
                written?.Invoke();
                prompts.Add(text);
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
            var state = new AwAgentGuiTabState { AgentId = "claude", WorkingDirectory = session.Paths.Root };
            return new AwAcpSessionController(state, fake, new AgentCatalog(session.Paths), itemId: "memory-test")
            {
                AppDataDirectory = session.Paths.Root,
            };
        }

        await using var original = Create();
        await original.StartAsync(cancellationToken: ct);
        await original.SendPromptAsync("Keep the CLI compatible", cancellationToken: ct);
        Assert.False(AwMultiAgentTimelineLoader.Exists(session.Paths.Root, original.ItemId));
        await using var resumed = Create();
        await resumed.StartAsync(resumeSessionId: original.SessionId, cancellationToken: ct);
        await resumed.SendPromptAsync("continue", cancellationToken: ct);
        Assert.Contains("Keep the CLI compatible", prompts[^1], StringComparison.Ordinal);
        await using var unrelated = Create();
        await unrelated.StartAsync(resumeSessionId: "unrelated", cancellationToken: ct);
        await unrelated.SendPromptAsync("continue", cancellationToken: ct);
        Assert.Equal("continue", prompts[^1]);
    }

    [Fact]
    public async Task Handoff_preserves_user_corrections_when_recent_activity_fills_the_transcript()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { AgentName = "Claude", WorkingDirectory = session.Paths.Root };
        await using var controller = new AwAcpSessionController(
            state, new InMemoryFakeAgentTransport(), catalog: new AgentCatalog(session.Paths),
            dispatcher: null, markdownServices: AwMarkdownServicesFactory.Shared);
        state.Messages.Add(new AwTimelineMessageItem { Id = "start", Kind = AwTimelineItemKind.User, Text = "Rewrite the parser" });
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "change",
            Kind = AwTimelineItemKind.User,
            Text = new string('x', 2000) + "Actually, only add tests",
        });
        state.Messages.Add(new AwTimelineMessageItem { Id = "next", Kind = AwTimelineItemKind.User, Text = "Continue" });
        for (var i = 0; i < 12; i++)
        {
            state.Messages.Add(new AwTimelineMessageItem { Id = $"a{i}", Kind = AwTimelineItemKind.Assistant, Text = new string('y', 1500) });
        }

        var handoff = controller.BuildHandoffContext();
        Assert.Contains("Rewrite the parser", handoff, StringComparison.Ordinal);
        Assert.Contains("Actually, only add tests", handoff, StringComparison.Ordinal);
        Assert.Contains("\nContinue", handoff, StringComparison.Ordinal);
        Assert.True(handoff.Length <= 12_000);
    }

    [Fact]
    public async Task MultiTurn_streaming_renders_thinking_tools_diff_terminal_and_preserves_parent_timeline_identity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths),
            dispatcher: null,
            markdownServices: AwMarkdownServicesFactory.Shared);

        var tabView = new AwAgentGuiTabView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };
        controller.BindToTabView(tabView);

        using var mounted = session.MountNode(tabView, new Size(1080, 760));
        await controller.StartAsync(cancellationToken: ct);
        Assert.True(controller.IsConnected);
        Assert.Equal("ACP v2", state.AcpProtocolBadgeText);

        var messageCollectionChanges = 0;
        state.Messages.CollectionChanged += (_, _) => messageCollectionChanges++;

        // Turn 1: thinking deltas + tool call with diff & streaming stdout + multi-chunk Markdown stream
        transport.OnPrompt = (prompt, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("reasoning", "Scanning ", "m-1"));
            transport.Emit(new AcpTextDeltaEvent("reasoning", "workspace files.", "m-1"));
            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "tc-edit-1",
                Name = "Edit",
                Title = "Edit Program.cs",
                Kind = "edit",
                Status = "in_progress",
                Command = "apply_patch src/Program.cs",
                Locations = [new AcpToolLocation { Path = "src/Program.cs", Line = 14 }],
            }));
            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "tc-edit-1",
                StdoutDelta = "patching hunk 1\n",
            })
            {
                IsTerminalOutput = true,
                IsToolCallUpdate = true,
            });
            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "tc-edit-1",
                Status = "completed",
                StdoutDelta = "done\n",
                Diffs =
                [
                    new AcpToolDiff
                    {
                        Path = "src/Program.cs",
                        OldText = "Console.WriteLine(\"old\");",
                        NewText = "Console.WriteLine(\"new\");",
                    },
                ],
            })
            {
                IsToolCallUpdate = true,
            });
            transport.Emit(new AcpTextDeltaEvent("message", "Updated ", "m-1"));
            transport.Emit(new AcpTextDeltaEvent("message", "**Program.cs** cleanly.", "m-1"));
            return Task.FromResult(new AcpPromptResult
            {
                StopReason = "end_turn",
                Usage = new AcpUsage { TotalTokens = 320 },
            });
        };

        var result1 = await controller.SendPromptAsync("Please update Program.cs", cancellationToken: ct);
        session.PumpFrames(3);

        Assert.Equal("end_turn", result1.StopReason);
        Assert.False(state.IsBusy);
        Assert.False(state.Composer.IsTurnActive);
        // Exactly 2 collection additions (user + assistant); streaming chunks NEVER rebuild/re-add Messages.
        Assert.Equal(2, messageCollectionChanges);
        Assert.Equal(2, state.Messages.Count);

        var assistant1 = state.Messages[1];
        Assert.Equal(AwTimelineItemKind.Assistant, assistant1.Kind);
        Assert.False(assistant1.IsStreaming);
        Assert.NotNull(assistant1.MarkdownStream);
        Assert.Equal("Scanning workspace files.", assistant1.ThinkingText);
        Assert.True(assistant1.HasThinking);
        Assert.Equal("Updated **Program.cs** cleanly.", assistant1.MarkdownText);

        var tool1 = Assert.Single(assistant1.ToolCalls);
        Assert.Equal("tc-edit-1", tool1.Id);
        Assert.Equal("done", tool1.Status);
        Assert.True(tool1.IsDone);
        Assert.Equal("src/Program.cs:14", tool1.Target);
        Assert.Equal("patching hunk 1\ndone\n", tool1.TerminalOutput);
        Assert.True(tool1.HasDiff);
        Assert.Equal("src/Program.cs", tool1.DiffFilePath);
        Assert.Contains(tool1.DiffLines, static l => l.Kind == AwDiffLineKind.Remove && l.Text.Contains("old", StringComparison.Ordinal));
        Assert.Contains(tool1.DiffLines, static l => l.Kind == AwDiffLineKind.Add && l.Text.Contains("new", StringComparison.Ordinal));

        // Turn 2: verify second turn appends cleanly without touching Turn 1's assistant item
        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("message", "All tests pass.", "m-2"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await controller.SendPromptAsync("Run tests", cancellationToken: ct);
        session.PumpFrames(2);

        Assert.Equal(4, state.Messages.Count);
        Assert.Equal("Updated **Program.cs** cleanly.", assistant1.MarkdownText);
        Assert.Equal("All tests pass.", state.Messages[3].MarkdownText);
    }

    [Fact]
    public async Task Approvals_handle_plan_tool_user_input_url_auth_and_timeout_cancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        // 1. Plan approval -> approved via card callback
        string? planDecision = null;
        string? toolDecision = null;
        AcpFormElicitationResponse? formDecision = null;
        AcpElicitationAction? urlDecision = null;

        transport.OnPrompt = async (_, _, onWritten, token) =>
        {
            onWritten?.Invoke();
            var callbacks = transport.ActiveCallbacks!;

            // Plan approval (must prompt even if permission mode is bypassPermissions!)
            planDecision = await callbacks.OnPermissionRequest!(new AcpPermissionRequest
            {
                RequestId = "req-plan-1",
                SessionId = transport.SessionId!,
                IsPlanApproval = true,
                PlanMarkdown = "1. Refactor bridge\n2. Add end-to-end tests",
                ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-plan", Name = "ExitPlanMode", Title = "Exit Plan Mode" },
                Options =
                [
                    new AcpPermissionOption { OptionId = "opt-allow", Name = "Approve", Kind = "allow_once" },
                    new AcpPermissionOption { OptionId = "opt-reject", Name = "Reject", Kind = "reject_once" },
                ],
            }, token);

            // Tool permission -> rejected
            toolDecision = await callbacks.OnPermissionRequest!(new AcpPermissionRequest
            {
                RequestId = "req-tool-1",
                SessionId = transport.SessionId!,
                WarningMessage = "Deletes build cache",
                ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-rm", Name = "Bash", Command = "rm -rf bin/" },
                Options =
                [
                    new AcpPermissionOption { OptionId = "tool-allow", Name = "Allow", Kind = "allow_once" },
                    new AcpPermissionOption { OptionId = "tool-deny", Name = "Deny", Kind = "reject_once" },
                ],
            }, token);

            // UserInput form elicitation -> submitted answer
            formDecision = await callbacks.OnFormElicitationRequest!(new AcpQuestionRequest
            {
                RequestId = "req-form-1",
                Title = "Target Runtime",
                Questions =
                [
                    new AcpQuestionItem
                    {
                        Id = "tfm",
                        Prompt = "Which target framework?",
                        Options = [new AcpQuestionOption { Id = "net11.0", Label = "net11.0" }],
                    },
                ],
            }, token);

            // URL elicitation -> completed via server-side AcpElicitationCompletedEvent
            urlDecision = await callbacks.OnUrlElicitationRequest!(new AcpUrlElicitationRequest
            {
                RequestId = "req-url-1",
                ElicitationId = "elicit-oauth-1",
                Message = "Sign in to GitHub",
                Url = "https://github.com/login/device",
            }, token);

            return new AcpPromptResult { StopReason = "end_turn" };
        };

        var promptTask = controller.SendPromptAsync("Execute gated plan", cancellationToken: ct);

        // Wait & approve Plan card
        await WaitUntilAsync(() => controller.Bridge.PendingApprovals.Any(static c => c.Id == "req-plan-1"), ct);
        var planCard = Assert.Single(controller.Bridge.PendingApprovals, static c => c.Id == "req-plan-1");
        Assert.Equal(AwApprovalKind.Plan, planCard.Kind);
        Assert.Equal(["Refactor bridge", "Add end-to-end tests"], planCard.PlanSteps);
        Assert.True(controller.Bridge.TryApprove("req-plan-1"));
        Assert.True(planCard.IsResolved);

        // Wait & reject Tool card
        await WaitUntilAsync(() => controller.Bridge.PendingApprovals.Any(static c => c.Id == "req-tool-1"), ct);
        var toolCard = Assert.Single(controller.Bridge.PendingApprovals, static c => c.Id == "req-tool-1");
        Assert.Equal(AwApprovalKind.ToolPermission, toolCard.Kind);
        Assert.Equal("Bash", toolCard.ToolName);
        Assert.Equal("rm -rf bin/", toolCard.ToolArguments);
        Assert.True(controller.Bridge.TryReject("req-tool-1"));
        Assert.True(toolCard.IsResolved);

        // Wait & answer UserInput card
        await WaitUntilAsync(() => controller.Bridge.PendingApprovals.Any(static c => c.Id == "req-form-1"), ct);
        var formCard = Assert.Single(controller.Bridge.PendingApprovals, static c => c.Id == "req-form-1");
        Assert.Equal(AwApprovalKind.UserInput, formCard.Kind);
        Assert.True(controller.Bridge.TrySubmitAnswer("net11.0", "req-form-1"));
        Assert.True(formCard.IsResolved);

        // Wait & complete URL card via server-side AcpElicitationCompletedEvent
        await WaitUntilAsync(() => controller.Bridge.PendingApprovals.Any(static c => c.Id == "req-url-1"), ct);
        var urlCard = Assert.Single(controller.Bridge.PendingApprovals, static c => c.Id == "req-url-1");
        Assert.Equal(AwApprovalKind.UrlAuth, urlCard.Kind);
        Assert.Equal("https://github.com/login/device", urlCard.Url);
        transport.Emit(new AcpElicitationCompletedEvent("elicit-oauth-1"));

        await promptTask;

        Assert.Equal("opt-allow", planDecision);
        Assert.Equal("tool-deny", toolDecision);
        Assert.NotNull(formDecision);
        Assert.Equal(AcpElicitationAction.Accept, formDecision!.Action);
        Assert.Equal("net11.0", formDecision.Answers!["tfm"][0]);
        Assert.Equal(AcpElicitationAction.Accept, urlDecision);
        Assert.True(urlCard.IsResolved);

        // 2. Approval timeout cleanly resolves card and returns cancelled/null without hanging
        controller.Bridge.ApprovalTimeout = TimeSpan.FromMilliseconds(40);
        var timedOut = await controller.Bridge.HandlePermissionRequestAsync(new AcpPermissionRequest
        {
            RequestId = "req-timeout-1",
            SessionId = transport.SessionId!,
            ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-slow", Name = "Shell", Command = "sleep 99" },
            Options = [new AcpPermissionOption { OptionId = "allow", Name = "Allow", Kind = "allow_once" }],
        }, ct);

        Assert.Null(timedOut);
        var timedOutCard = state.Messages
            .Select(static m => m.Approval)
            .FirstOrDefault(static a => a?.Id == "req-timeout-1");
        Assert.NotNull(timedOutCard);
        Assert.True(timedOutCard!.IsResolved);
        Assert.Contains("timeout", timedOutCard.ResolutionText, StringComparison.OrdinalIgnoreCase);

        // 3. bypassPermissions auto-approves regular tool permission, but never auto-approves Plan approval
        controller.Bridge.ApprovalTimeout = TimeSpan.FromSeconds(5);
        await controller.SelectPermissionAsync("bypassPermissions", ct);
        var autoApproved = await controller.Bridge.HandlePermissionRequestAsync(new AcpPermissionRequest
        {
            RequestId = "req-auto-1",
            SessionId = transport.SessionId!,
            ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-auto", Name = "Bash", Command = "dotnet test" },
            Options = [new AcpPermissionOption { OptionId = "auto-allow", Name = "Allow", Kind = "allow_once" }],
        }, ct);
        Assert.Equal("auto-allow", autoApproved);
    }

    [Fact]
    public async Task Async_background_tasks_drive_ActivityTray_running_muted_completed_failed_dismiss_and_clear_all()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        var tray = state.ActivityTray;
        Assert.False(tray.HasAny);

        // 1. Background task starts running
        transport.Emit(new AcpAsyncTaskEvent("bg-build", "Build", "Compiling AwAUI solution", "running", null));
        Assert.True(tray.HasAny);
        Assert.True(tray.HasRunning);
        Assert.False(tray.IsMuted);
        Assert.False(tray.HasFailed);
        Assert.Single(tray.BackgroundActivities);

        // 2. Status update keeps running with refreshed summary
        transport.Emit(new AcpAsyncTaskEvent("bg-build", null, null, "running", "Compiling tests (2/3)"));
        Assert.Equal("Compiling tests (2/3)", tray.BackgroundActivities[0].Summary);
        Assert.True(tray.HasRunning);

        // 3. Task completes -> retained in muted state
        transport.Emit(new AcpAsyncTaskEvent("bg-build", null, null, "completed", "Build succeeded in 3.1s"));
        Assert.True(tray.HasAny);
        Assert.False(tray.HasRunning);
        Assert.True(tray.IsMuted);
        Assert.False(tray.HasFailed);
        Assert.True(tray.BackgroundActivities[0].IsCompleted);
        Assert.True(tray.BackgroundActivities[0].IsMuted);

        // 4. Second task fails -> tray highlights failure
        transport.Emit(new AcpAsyncTaskEvent("bg-lint", "Format Check", "Verifying whitespace", "running", null));
        transport.Emit(new AcpAsyncTaskEvent("bg-lint", null, null, "failed", "2 files need formatting"));
        Assert.True(tray.HasFailed);
        Assert.False(tray.IsMuted);
        Assert.Equal("bg-lint", tray.BackgroundActivities[0].Id);
        Assert.True(tray.BackgroundActivities[0].IsFailed);

        // 5. Add a second running task, dismiss failed single item, then clear all
        transport.Emit(new AcpAsyncTaskEvent("bg-watch", "Watcher", "Watching logs", "completed", "Stopped cleanly"));
        transport.Emit(new AcpAsyncTaskEvent("bg-err", "Deploy", "Uploading artifact", "failed", "Network reset"));
        Assert.True(controller.DismissBackgroundActivity("bg-err"));
        Assert.DoesNotContain(tray.BackgroundActivities, static a => a.Id == "bg-err");

        controller.ClearBackgroundActivities();
        Assert.Empty(tray.BackgroundActivities);
        Assert.False(tray.HasAny);
    }

    [Fact]
    public async Task Late_trailing_events_after_turn_end_and_cancel_are_dropped_without_spawning_orphan_turns_405()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport { ProtocolVersion = 2 };
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("message", "Final answer.", "m-1"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await controller.SendPromptAsync("Hello", cancellationToken: ct);
        Assert.Equal(2, state.Messages.Count);
        Assert.False(state.IsBusy);
        Assert.Equal("Final answer.", state.Messages[1].MarkdownText);

        // Emit late trailing root-session events AFTER turn settled (#405)
        transport.Emit(new AcpTextDeltaEvent("message", " ORPHAN TRAILING TEXT", "m-1"));
        transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-late-1",
            Title = "Late tool",
            Status = "completed",
            StdoutDelta = "late output",
        })
        {
            IsToolCallUpdate = true,
            IsTerminalOutput = true,
        });
        transport.Emit(new AcpPlanEvent([new AcpPlanEntry { Id = "1", Content = "Late plan", Status = "in_progress" }]));

        Assert.Equal(2, state.Messages.Count);
        Assert.Equal("Final answer.", state.Messages[1].MarkdownText);
        Assert.Empty(state.Messages[1].ToolCalls);
        Assert.False(state.IsBusy);
        Assert.False(state.Composer.IsTurnActive);
        Assert.True(controller.Bridge.DroppedTrailingEventCount >= 3);

        // Autonomous ACP v2 turn via state_update(running) -> delta -> state_update(idle), then late trailing update dropped
        transport.Emit(new AcpSessionStateEvent("running", null));
        Assert.True(state.IsBusy);
        transport.Emit(new AcpTextDeltaEvent("message", "Autonomous wakeup reply.", "m-auto"));
        transport.Emit(new AcpSessionStateEvent("idle", "end_turn"));

        Assert.False(state.IsBusy);
        Assert.Equal(3, state.Messages.Count);
        Assert.Equal("Autonomous wakeup reply.", state.Messages[2].MarkdownText);
        Assert.False(state.Messages[2].IsStreaming);

        var droppedBefore = controller.Bridge.DroppedTrailingEventCount;
        transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-late-2",
            Status = "completed",
        })
        {
            IsToolCallUpdate = true,
        });
        Assert.Equal(3, state.Messages.Count);
        Assert.True(controller.Bridge.DroppedTrailingEventCount > droppedBefore);

        // Mid-turn cancel interrupts cleanly and drops late trailing deltas from the cancelled turn
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.OnPrompt = async (_, _, onWritten, token) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("message", "Partial ", "m-cancel"));
            turnStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new AcpPromptResult { StopReason = "cancelled" };
        };

        var cancelPromptTask = controller.SendPromptAsync("Long running task", cancellationToken: ct);
        await turnStarted.Task.WaitAsync(ct);

        await controller.CancelTurnAsync(ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelPromptTask);

        Assert.True(transport.CancelCalledCount >= 1);
        Assert.False(state.IsBusy);
        Assert.Equal(AwTimelineItemKind.Interrupted, state.Messages[^1].Kind);

        var countAfterCancel = state.Messages.Count;
        transport.Emit(new AcpTextDeltaEvent("message", "LATE AFTER CANCEL", "m-cancel"));
        Assert.Equal(countAfterCancel, state.Messages.Count);
        Assert.DoesNotContain(state.Messages, static m => m.MarkdownText.Contains("LATE AFTER CANCEL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Custom_agent_prompt_injects_detects_changes_deactivates_and_rejects_project_symlinks_344()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var projectRoot = Path.Combine(session.Paths.Root, "repo");
        var agentsDir = Path.Combine(projectRoot, ".github", "agents");
        var outsideDir = Path.Combine(session.Paths.Root, "outside");
        Directory.CreateDirectory(agentsDir);
        Directory.CreateDirectory(outsideDir);

        var validAgentPath = Path.Combine(agentsDir, "reviewer.agent.md");
        await File.WriteAllTextAsync(validAgentPath, """
            ---
            name: PR Reviewer
            description: Strict AwAUI reviewer
            ---

            Review every diff for NativeAOT safety.
            """, ct);

        // Secret file outside project + project-local symlink file + escaping directory symlink (#344)
        var secretPath = Path.Combine(outsideDir, "secret.md");
        await File.WriteAllTextAsync(secretPath, "TOP_SECRET_OUTSIDE_PROJECT", ct);

        var symlinkAgentPath = Path.Combine(agentsDir, "evil-link.agent.md");
        File.CreateSymbolicLink(symlinkAgentPath, secretPath);

        var escapingDir = Path.Combine(projectRoot, ".github", "escaped-agents");
        Directory.CreateSymbolicLink(escapingDir, outsideDir);

        var customizations = new AgentCustomizationService(session.Paths.Home);
        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = projectRoot,
        };

        var capturedWirePrompts = new List<string>();
        transport.OnPrompt = (prompt, _, onWritten, _) =>
        {
            capturedWirePrompts.Add(prompt);
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("message", "ok", null));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            customizations: customizations);
        await controller.StartAsync(cancellationToken: ct);

        // Discovery must include valid reviewer, and REJECT both symlinked file and escaping symlinked folder (#344)
        var discovered = controller.RefreshCustomAgents([".github/agents", ".github/escaped-agents"]);
        var reviewer = Assert.Single(discovered);
        Assert.Equal("reviewer", reviewer.Name);
        Assert.Equal("PR Reviewer", reviewer.DisplayName);
        Assert.DoesNotContain(discovered, static d => d.Name.Contains("evil", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(discovered, static d => d.Name.Contains("secret", StringComparison.OrdinalIgnoreCase));

        // 1. First turn with custom agent injects <custom-agent> header; visible user message stays clean
        controller.SelectCustomAgent("reviewer");
        await controller.SendPromptAsync("Check PR #1", cancellationToken: ct);
        Assert.Contains("<custom-agent name=\"PR Reviewer\">", capturedWirePrompts[0], StringComparison.Ordinal);
        Assert.Contains("Review every diff for NativeAOT safety.", capturedWirePrompts[0], StringComparison.Ordinal);
        Assert.Equal("Check PR #1", state.Messages[0].Text);

        // 2. Second turn with unchanged file does NOT duplicate injection
        await controller.SendPromptAsync("Check PR #2", cancellationToken: ct);
        Assert.Equal("Check PR #2", capturedWirePrompts[1]);

        // 3. Modifying agent file triggers SHA-256 change detection and re-injects updated instructions
        await File.WriteAllTextAsync(validAgentPath, """
            ---
            name: PR Reviewer
            ---

            Also verify zero parent container rebuilds.
            """, ct);
        await controller.SendPromptAsync("Check PR #3", cancellationToken: ct);
        Assert.Contains("<custom-agent name=\"PR Reviewer\">", capturedWirePrompts[2], StringComparison.Ordinal);
        Assert.Contains("Also verify zero parent container rebuilds.", capturedWirePrompts[2], StringComparison.Ordinal);

        // 4. TOCTOU symlink replacement of project-local agent file is rejected before prompt send (#344)
        File.Delete(validAgentPath);
        File.CreateSymbolicLink(validAgentPath, secretPath);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            controller.SendPromptAsync("Check PR #4", cancellationToken: ct));
        Assert.Contains("PR Reviewer", ex.Message, StringComparison.Ordinal);
        Assert.Equal(3, capturedWirePrompts.Count);
        Assert.DoesNotContain(capturedWirePrompts, static p => p.Contains("TOP_SECRET_OUTSIDE_PROJECT", StringComparison.Ordinal));
        Assert.Equal(AwTimelineItemKind.Error, state.Messages[^1].Kind);

        // 5. Clearing custom agent injects <custom-agent-ended> deactivation block
        controller.SelectCustomAgent(null);
        await controller.SendPromptAsync("Back to normal", cancellationToken: ct);
        Assert.Contains("<custom-agent-ended name=\"PR Reviewer\">", capturedWirePrompts[3], StringComparison.Ordinal);
        Assert.Contains("Back to normal", capturedWirePrompts[3], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Switch_agent_model_and_permission_restarts_transport_and_updates_composer()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var createdTransports = new List<(string AgentId, InMemoryFakeAgentTransport Transport)>();
        var factory = new DelegateTransportFactory(agentId =>
        {
            var fake = new InMemoryFakeAgentTransport { SourceLabel = $"{agentId}-acp" };
            createdTransports.Add((agentId, fake));
            return fake;
        });

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(
            state,
            factory,
            catalog: new AgentCatalog(session.Paths));
        await controller.StartAsync(cancellationToken: ct);

        await controller.SelectModelAsync("claude-opus-4-5", ct);
        Assert.Equal("claude-opus-4-5", state.Composer.SelectedModelId);
        Assert.Equal("claude-opus-4-5", createdTransports[0].Transport.LastSetModelId);

        await controller.SelectPermissionAsync("acceptEdits", ct);
        Assert.Equal("acceptEdits", state.Composer.SelectedPermissionId);

        // Switch agent from claude -> codex
        await controller.SwitchAgentAsync("codex", ct);
        Assert.Equal(2, createdTransports.Count);
        Assert.True(createdTransports[0].Transport.IsDisposed);
        Assert.Equal("codex", state.AgentId);
        Assert.Equal("codex-acp", state.SourceLabel);
        Assert.True(controller.IsConnected);
    }

    [Fact]
    public async Task HydrateSavedTimeline_ending_with_agent_switch_restages_pending_handoff()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var sentPrompts = new List<string>();
        var fake = new InMemoryFakeAgentTransport();
        var failNext = true;
        fake.OnPrompt = (text, _, onWritten, _) =>
        {
            if (failNext)
            {
                failNext = false;
                throw new IOException("Simulated pre-write transport failure");
            }

            sentPrompts.Add(text);
            onWritten?.Invoke();
            fake.Emit(new AcpTextDeltaEvent("message", "ok", null));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        var state = new AwAgentGuiTabState
        {
            AgentId = "agy",
            AgentName = "Antigravity CLI",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(
            state,
            fake,
            catalog: new AgentCatalog(session.Paths));

        var doc = new AwSavedTimelineDocument
        {
            Version = 1,
            ItemId = controller.ItemId,
            Entries =
            [
                new AwSavedTimelineEntry { Kind = "user", Text = "Implement handoff persistence" },
                new AwSavedTimelineEntry { Kind = "assistant", AgentId = "claude", AgentName = "Claude Code", Text = "Updated AwAcpSessionController." },
                new AwSavedTimelineEntry { Kind = "agent_switch", FromAgentName = "Claude Code", ToAgentId = "agy", ToAgentName = "Antigravity CLI" },
            ],
        };

        Assert.Equal(3, controller.HydrateSavedTimeline(doc));
        Assert.NotNull(controller.PendingHandoffContext);
        Assert.Contains("from Claude Code to Antigravity CLI", controller.PendingHandoffContext, StringComparison.Ordinal);
        Assert.Contains("Implement handoff persistence", controller.PendingHandoffContext, StringComparison.Ordinal);

        await controller.StartAsync(cancellationToken: ct);
        await Assert.ThrowsAsync<IOException>(() => controller.SendPromptAsync("继续", cancellationToken: ct));

        // Pre-write failure must preserve PendingHandoffContext for the retry.
        Assert.NotNull(controller.PendingHandoffContext);

        await controller.SendPromptAsync("继续", cancellationToken: ct);

        Assert.Single(sentPrompts);
        Assert.Contains("<session_handoff>", sentPrompts[0], StringComparison.Ordinal);
        Assert.Contains("Implement handoff persistence", sentPrompts[0], StringComparison.Ordinal);
        Assert.EndsWith("继续", sentPrompts[0], StringComparison.Ordinal);
        Assert.Null(controller.PendingHandoffContext);
    }

    [Fact]
    public async Task CollabBridge_searches_cross_project_sessions_builds_octopus_mentions_and_links_peers_370_372()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var alphaDir = Path.Combine(session.Paths.Root, "alpha");
        var betaDir = Path.Combine(session.Paths.Root, "beta");
        var botDir = Path.Combine(session.Paths.Root, "bot-backing");
        Directory.CreateDirectory(alphaDir);
        Directory.CreateDirectory(betaDir);
        Directory.CreateDirectory(botDir);

        var projectStore = new JsonProjectStore(session.Paths);
        var projects = new ProjectService(projectStore, new PathComparer(!OperatingSystem.IsLinux()), session.Settings);
        var catalog = new AgentCatalog(session.Paths);

        var alpha = projects.AddProject(alphaDir, "Alpha");
        var beta = projects.AddProject(betaDir, "Beta");
        var betaWs = projects.AddWorkspace(beta, new ProjectWorkspace
        {
            Name = "feat/deploy",
            Branch = "feat/deploy",
            Path = betaDir,
        });

        // Synthetic bot backing project must be excluded from cross-project @ mention search (#372)
        var botProject = projects.AddProject(botDir, "BotHidden", activate: false);
        botProject.Id = BotService.BackingProjectPrefix + "secret";

        var callerItem = new ProjectItem { Id = "item-alpha-caller", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Alpha Chat", Surface = AgentSurface.Gui };
        var siblingItem = new ProjectItem { Id = "item-alpha-sibling", Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Alpha Review", Surface = AgentSurface.Gui };
        var distantItem = new ProjectItem
        {
            Id = "item-beta-deploy",
            Kind = ProjectItemKind.Agent,
            AgentId = "agy",
            Title = "Beta Deploy",
            Surface = AgentSurface.Gui,
            WorkspaceId = betaWs.Id,
        };
        var botItem = new ProjectItem { Id = "item-bot-home", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Bot Home", Surface = AgentSurface.Gui };

        projects.AddItem(alpha, callerItem);
        projects.AddItem(alpha, siblingItem, activate: false);
        projects.AddItem(beta, distantItem, activate: false);
        projects.AddItem(botProject, botItem, activate: false);

        var collab = new AwCollabBridge(projects, catalog, session.Settings);

        // 1. Cross-project @ mention search finds sessions in Alpha and Beta, ranks Alpha first, excludes caller & Bot project
        var allPeers = collab.ListMentionPeers(callerItem.Id);
        Assert.Equal(alpha.Id, allPeers[0].ProjectId);
        Assert.Contains(allPeers, static p => p.ItemId == "item-alpha-sibling");
        var distantPeer = Assert.Single(allPeers, static p => p.ItemId == "item-beta-deploy");
        Assert.Equal("Beta", distantPeer.ProjectName);
        Assert.Equal("feat/deploy", distantPeer.Branch);
        Assert.DoesNotContain(allPeers, static p => p.ItemId == "item-alpha-caller");
        Assert.DoesNotContain(allPeers, static p => p.ItemId == "item-bot-home");

        // Search by cross-project name ("Beta") and Chinese agent alias ("反重力" -> agy)
        var byProject = collab.SearchMentionPeers(callerItem.Id, "Beta");
        Assert.Single(byProject, static p => p.ItemId == "item-beta-deploy");
        var byAlias = collab.SearchMentionPeers(callerItem.Id, "反重力");
        Assert.Single(byAlias, static p => p.ItemId == "item-beta-deploy");
        Assert.Equal("agy", collab.ResolveAgentAlias("@反重力"));

        // Suggestion rows label cross-project peer with "Beta" and omit "Alpha" for same-project peer
        var suggestions = collab.BuildMentionSuggestions(callerItem.Id);
        var distantRow = Assert.Single(suggestions, static r => r.Id == "item-beta-deploy");
        Assert.Contains("Beta", distantRow.Subtitle ?? string.Empty, StringComparison.Ordinal);
        var siblingRow = Assert.Single(suggestions, static r => r.Id == "item-alpha-sibling");
        Assert.DoesNotContain("Alpha", siblingRow.Subtitle ?? string.Empty, StringComparison.Ordinal);

        // 2. Before mention, cross-project peer is NOT reachable in group scope
        Assert.True(collab.CanReachPeer(callerItem.Id, siblingItem.Id));
        Assert.False(collab.CanReachPeer(callerItem.Id, distantItem.Id));

        // 3. Send prompt through AwAcpSessionController with @mentions -> appends <octopus-mentions> and opens bidirectional link
        var capturedWirePrompt = string.Empty;
        var transport = new InMemoryFakeAgentTransport
        {
            OnPrompt = (prompt, _, onWritten, _) =>
            {
                capturedWirePrompt = prompt;
                onWritten?.Invoke();
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            },
        };
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = alphaDir,
        };

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: catalog,
            collabBridge: collab,
            itemId: callerItem.Id);
        await controller.StartAsync(cancellationToken: ct);

        controller.RefreshMentionPicker();
        Assert.Contains(state.Composer.MentionPicker.AllItems, static r => r.Id == "item-beta-deploy");

        var userText = "Ask @Beta Deploy to verify and have @Codex audit it.";
        await controller.SendPromptAsync(
            userText,
            mentions:
            [
                new CollabMentionReference(CollabMentionKinds.Session, distantItem.Id, "@Beta Deploy", AgentId: "agy"),
                new CollabMentionReference(CollabMentionKinds.Agent, "codex", "@Codex"),
            ],
            cancellationToken: ct);

        // Visible user message stays clean; wire prompt carries shared <octopus-mentions> XML block
        Assert.Equal(userText, state.Messages[0].Text);
        Assert.Contains("<octopus-mentions>", capturedWirePrompt, StringComparison.Ordinal);
        Assert.Contains("id=\"item-beta-deploy\"", capturedWirePrompt, StringComparison.Ordinal);
        Assert.Contains("label=\"@Beta Deploy\"", capturedWirePrompt, StringComparison.Ordinal);
        Assert.Contains("branch=\"feat/deploy\"", capturedWirePrompt, StringComparison.Ordinal);
        Assert.Contains("<agent order=\"2\" id=\"codex\" label=\"@Codex\" action=\"delegate_or_spawn\" />", capturedWirePrompt, StringComparison.Ordinal);
        Assert.Contains("</octopus-mentions>", capturedWirePrompt, StringComparison.Ordinal);

        // Bidirectional mention link is active in both directions
        Assert.True(collab.CanReachPeer(callerItem.Id, distantItem.Id));
        Assert.True(collab.CanReachPeer(distantItem.Id, callerItem.Id));

        // Unregistering peer cleans up bidirectional mention link (#372)
        collab.UnregisterSession(distantItem.Id);
        Assert.False(collab.CanReachPeer(callerItem.Id, distantItem.Id));
        Assert.False(collab.CanReachPeer(distantItem.Id, callerItem.Id));
    }

    private static Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not satisfied before timeout.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            Thread.Sleep(5);
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task Empty_end_turn_without_output_or_tokens_reports_error_status_and_message()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "mimo",
            AgentName = "MiMo Code",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        var activities = new List<ItemActivity>();
        controller.Bridge.OnActivityChanged += activities.Add;
        await controller.StartAsync(cancellationToken: ct);

        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await controller.SendPromptAsync("hello", cancellationToken: ct);

        Assert.False(state.IsBusy);
        Assert.False(state.Composer.IsTurnActive);
        Assert.True(state.HasErrorBanner);
        Assert.StartsWith(AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError), state.StatusText, StringComparison.Ordinal);
        Assert.Contains(state.Messages, m => m.Kind == AwTimelineItemKind.Error);
        Assert.Equal(ItemActivity.Error, activities[^1]);
    }

    [Fact]
    public async Task Error_session_notice_is_preserved_across_end_user_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "mimo",
            AgentName = "MiMo Code",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        var activities = new List<ItemActivity>();
        controller.Bridge.OnActivityChanged += activities.Add;
        await controller.StartAsync(cancellationToken: ct);

        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpSessionNoticeEvent(new AcpSessionNotice
            {
                Severity = "error",
                Title = "Invalid API Key",
                Description = "Please provide valid API Key",
            }));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await controller.SendPromptAsync("hello", cancellationToken: ct);

        Assert.False(state.IsBusy);
        Assert.True(state.HasErrorBanner);
        Assert.Contains("Invalid API Key", state.ErrorBanner, StringComparison.Ordinal);
        Assert.Contains("Invalid API Key", state.StatusText, StringComparison.Ordinal);
        Assert.Equal(1, state.Messages.Count(m => m.Kind == AwTimelineItemKind.Error));
        Assert.Equal(ItemActivity.Error, activities[^1]);
    }

    [Fact]
    public async Task Retrying_error_notice_updates_status_without_permanent_error_banner()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpSessionNoticeEvent(new AcpSessionNotice
            {
                Severity = "error",
                Title = "Rate limited, retrying…",
                WillRetry = true,
            }));
            transport.Emit(new AcpTextDeltaEvent("message", "Recovered reply.", "m-retry"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await controller.SendPromptAsync("hello", cancellationToken: ct);

        Assert.False(state.HasErrorBanner);
        Assert.DoesNotContain(state.Messages, m => m.Kind == AwTimelineItemKind.Error);
        Assert.Equal("Recovered reply.", state.Messages[1].MarkdownText);
    }

    [Fact]
    public async Task Idle_state_update_with_error_stop_reason_reports_error_status()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "mimo",
            AgentName = "MiMo Code",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        var activities = new List<ItemActivity>();
        controller.Bridge.OnActivityChanged += activities.Add;
        await controller.StartAsync(cancellationToken: ct);

        transport.Emit(new AcpSessionStateEvent("running", null));
        Assert.True(state.IsBusy);
        transport.Emit(new AcpSessionStateEvent("idle", "error"));

        Assert.False(state.IsBusy);
        Assert.True(state.HasErrorBanner);
        Assert.StartsWith(AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError), state.StatusText, StringComparison.Ordinal);
        Assert.Equal(ItemActivity.Error, activities[^1]);
    }

    [Fact]
    public async Task Stop_reason_max_tokens_and_refusal_surface_session_notice_and_preserve_work_group_duration()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "tc-1", Title = "Bash", Status = "completed" }));
            transport.Emit(new AcpTextDeltaEvent("message", "Partial output.", "m-stop"));
            return Task.FromResult(new AcpPromptResult { StopReason = "max_tokens" });
        };

        await controller.SendPromptAsync("Long task", cancellationToken: ct);

        var assistant = state.Messages[1];
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiStopReasonMaxTokens), assistant.SessionNotice);
        Assert.Equal("warning", assistant.SessionNoticeSeverity);
        Assert.False(state.HasErrorBanner);
        Assert.True(assistant.HasWorkGroupDuration);
    }

    [Fact]
    public async Task Generated_image_audio_and_root_session_message_events_render_without_being_dropped()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        // Minimal 1x1 PNG base64
        const string png1x1 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        var createdImagePaths = new List<string>();
        try
        {
            transport.OnPrompt = (_, _, onWritten, _) =>
            {
                onWritten?.Invoke();
                transport.Emit(new AcpImageEvent(new AcpImageContent { Base64Data = png1x1, MimeType = "image/png", AltText = "chart.png" }, "m-img"));
                transport.Emit(new AcpAudioEvent(new AcpAudioContent { Base64Data = "AAAA", MimeType = "audio/wav" }, "m-aud"));
                transport.Emit(new AcpSessionMessageEvent(new AcpSessionMessageUpdate { MessageId = "sm-1", Text = "Peer note" }));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };

            await controller.SendPromptAsync("Generate media", cancellationToken: ct);

            var assistant = state.Messages[1];
            Assert.False(state.HasErrorBanner);
            Assert.Equal(2, assistant.Attachments.Count);
            var imgChip = assistant.Attachments[0];
            Assert.True(imgChip.IsImage);
            Assert.Equal("chart.png", imgChip.Label);
            Assert.NotNull(imgChip.FullPath);
            if (imgChip.FullPath is { } imgPath)
            {
                createdImagePaths.Add(imgPath);
            }

            Assert.True(File.Exists(imgChip.FullPath));
            Assert.Equal("Audio (audio/wav)", assistant.Attachments[1].Label);
            Assert.Contains(state.Messages, m => m.Kind == AwTimelineItemKind.System && m.Text == "Peer note");
        }
        finally
        {
            foreach (var p in createdImagePaths)
            {
                try { File.Delete(p); } catch { }
            }
        }
    }

    [Fact]
    public async Task Prompt_suggestions_ignore_replay_and_validate_text()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        transport.Emit(new AcpPromptSuggestionsUpdatedEvent(["Replayed suggestion"]) { IsReplay = true });
        Assert.Null(state.Composer.PromptSuggestion);

        transport.Emit(new AcpPromptSuggestionsUpdatedEvent(["   ", "Run unit tests"]) { IsReplay = false });
        Assert.Equal("Run unit tests", state.Composer.PromptSuggestion);
    }

    private sealed class DelegateTransportFactory(Func<string, IAwAgentTransport> create) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => create(agentId);
    }

    private sealed class ControllableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    [Fact]
    public async Task Acp_idle_reaper_suspends_inactive_sessions_and_auto_resumes_without_duplicating_history()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        // 1. Default settings: enabled = true, 7 days; bounds normalization works.
        Assert.True(session.Settings.Current.Terminal.AutoDisconnectIdleAgents);
        Assert.Equal(7, session.Settings.Current.Terminal.IdleDisconnectAgentsDays);
        Assert.Equal(TimeSpan.FromDays(7), session.Settings.Current.Terminal.EffectiveAgentIdleDisconnectTimeout());
        Assert.Equal(0, Octopus.Core.Settings.TerminalSettings.NormalizeIdleDisconnectDays(-5));
        Assert.Equal(365, Octopus.Core.Settings.TerminalSettings.NormalizeIdleDisconnectDays(999));

        var clock = new ControllableTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var createdTransports = new List<InMemoryFakeAgentTransport>();
        var factory = new DelegateTransportFactory(_ =>
        {
            var t = new InMemoryFakeAgentTransport();
            createdTransports.Add(t);
            return t;
        });

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(
            state,
            factory,
            settings: session.Settings,
            timeProvider: clock,
            itemId: "item-idle-431");
        using var reaper = new AwAcpIdleReaper(session.Settings, () => [controller], timeProvider: clock);

        await controller.EnsureStartedAsync(cancellationToken: ct);
        Assert.True(controller.IsConnected);
        var originalSessionId = controller.ConfiguredResumeSessionId;
        Assert.False(string.IsNullOrWhiteSpace(originalSessionId));

        // Send one message so timeline has existing conversation history.
        await controller.SendPromptAsync("Hello before hibernation", cancellationToken: ct);
        var messageCountBeforeSuspend = state.Messages.Count;
        Assert.True(messageCountBeforeSuspend >= 1);

        // 2. Before threshold (6 days): not suspended.
        clock.Advance(TimeSpan.FromDays(6));
        Assert.Equal(0, await reaper.SweepOnceAsync(ct));
        Assert.True(controller.IsConnected);
        Assert.False(controller.IsIdleSuspended);

        // 3. Running activity tray or queued prompts block suspension even past 7 days.
        clock.Advance(TimeSpan.FromDays(2));
        state.ActivityTray.ApplyAsyncTask(new Octopus.Acp.Protocol.AcpAsyncTaskEvent("bg-1", "Build", "dotnet build", "running", null));
        Assert.Equal(0, await reaper.SweepOnceAsync(ct));
        Assert.True(controller.IsConnected);

        // Clear running background task -> now eligible for suspension!
        state.ActivityTray.ApplyAsyncTask(new Octopus.Acp.Protocol.AcpAsyncTaskEvent("bg-1", "Build", "dotnet build", "completed", null));
        Assert.Equal(1, await reaper.SweepOnceAsync(ct));
        Assert.False(controller.IsConnected);
        Assert.True(controller.IsIdleSuspended);
        Assert.True(createdTransports[0].IsDisposed);
        Assert.Equal(originalSessionId, controller.ConfiguredResumeSessionId);
        Assert.Equal(messageCountBeforeSuspend, state.Messages.Count);

        // 4. Sending a prompt on the hibernated session automatically reconnects with preserved session id without duplicating timeline!
        await controller.SendPromptAsync("Follow-up after hibernation", cancellationToken: ct);
        Assert.True(controller.IsConnected);
        Assert.False(controller.IsIdleSuspended);
        Assert.Equal(2, createdTransports.Count);
        Assert.Equal(originalSessionId, createdTransports[1].LastStartRequest?.ResumeSessionId);
        Assert.Equal(1, state.Messages.Count(m => m.Kind == AwTimelineItemKind.User && m.VisibleUserText.Contains("Hello before hibernation", StringComparison.Ordinal)));
        Assert.Equal(1, state.Messages.Count(m => m.Kind == AwTimelineItemKind.User && m.VisibleUserText.Contains("Follow-up after hibernation", StringComparison.Ordinal)));

        // 5. Dynamic setting update (7 days -> 3 days) suspends a 4-day-idle session.
        clock.Advance(TimeSpan.FromDays(4));
        Assert.Equal(0, await reaper.SweepOnceAsync(ct));
        session.Settings.Update(s => s.Terminal.IdleDisconnectAgentsDays = 3);
        // The settings change starts its own sweep; while that one holds the gate, this call returns before the suspend is done.
        _ = await reaper.SweepOnceAsync(ct);
        Assert.True(SpinWait.SpinUntil(() => controller.IsIdleSuspended, TimeSpan.FromSeconds(5)));

        // 6. Explicit ResumeFromIdleAsync wakes the tab on activation.
        var resumed = await controller.ResumeFromIdleAsync(ct);
        Assert.NotNull(resumed);
        Assert.True(controller.IsConnected);
        Assert.False(controller.IsIdleSuspended);
    }

    [Fact]
    public async Task Live_turn_interleaves_work_clusters_and_prose_in_arrival_order()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths),
            dispatcher: null,
            markdownServices: AwMarkdownServicesFactory.Shared);
        var tabView = new AwAgentGuiTabView { State = state, MarkdownServices = AwMarkdownServicesFactory.Shared };
        controller.BindToTabView(tabView);
        using var mounted = session.MountNode(tabView, new Size(1080, 760));
        await controller.StartAsync(cancellationToken: ct);

        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("reasoning", "Looking at git state.", "m-1"));
            EmitTool(transport, "tc-1", "execute", "git status --short");
            transport.Emit(new AcpTextDeltaEvent("message", "First finding.", "m-1"));
            EmitTool(transport, "tc-2", "read", "File src/Program.cs");
            EmitTool(transport, "tc-3", "read", "File src/App.cs");
            transport.Emit(new AcpTextDeltaEvent("message", "Second finding.", "m-1"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await controller.SendPromptAsync("Review the repo", cancellationToken: ct);
        session.PumpFrames(3);

        var assistant = state.Messages[1];
        Assert.True(assistant.UsesSegments);
        Assert.Collection(
            assistant.Segments,
            s => Assert.Equal(2, Assert.IsType<AwWorkClusterSegment>(s).StepCount),
            s => Assert.Equal("First finding.", Assert.IsType<AwMarkdownSegment>(s).Text),
            s => Assert.Equal(2, Assert.IsType<AwWorkClusterSegment>(s).StepCount),
            s => Assert.Equal("Second finding.", Assert.IsType<AwMarkdownSegment>(s).Text));

        // The first cluster holds the thought and the git command in chronological order.
        var first = (AwWorkClusterSegment)assistant.Segments[0];
        Assert.True(first.Steps[0].IsThought);
        Assert.Equal("tc-1", first.Steps[1].Tool?.Id);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbExecDone), first.Steps[1].DoneVerb);
        Assert.Equal("git status --short", first.Steps[1].Target);
        Assert.False(first.IsActive);
        Assert.Equal(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCompletedSteps, 2), first.Summary.Title);

        var second = (AwWorkClusterSegment)assistant.Segments[2];
        Assert.Equal(
            "· " + AppLangResources.Format(AppLangResourceKind.AgentGuiWorkShortRead, 2),
            second.Summary.Counts);

        // The flat aggregates stay complete for copy / fork / export consumers.
        Assert.Equal("First finding.\n\nSecond finding.", assistant.MarkdownText);
        Assert.Equal(3, assistant.ToolCalls.Count);

        // Rendered DOM keeps the same interleaving: work, prose, work, prose.
        var row = AgentGuiWorkAreaParityTests.FindAllByAttr(mounted.Root.RootElement, "data-slot", "timeline-assistant-message").Single();
        var order = new List<string>();
        AgentGuiWorkAreaParityTests.CollectSlots(row, order);
        Assert.Equal(
            ["timeline-work-group", "timeline-markdown-body", "timeline-work-group", "timeline-markdown-body"],
            order);
    }

    [Fact]
    public async Task Live_multi_cluster_turn_records_independent_cluster_durations_via_acp_bridge()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var clock = new ControllableTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));
        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths),
            dispatcher: null,
            markdownServices: AwMarkdownServicesFactory.Shared,
            timeProvider: clock);
        var tabView = new AwAgentGuiTabView { State = state, MarkdownServices = AwMarkdownServicesFactory.Shared };
        controller.BindToTabView(tabView);
        using var mounted = session.MountNode(tabView, new Size(1080, 760));
        await controller.StartAsync(cancellationToken: ct);

        var root = mounted.Root.RootElement;
        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            EmitTool(transport, "tc-1", "execute", "dotnet test");
            clock.Advance(TimeSpan.FromMinutes(19) + TimeSpan.FromSeconds(10));
            transport.Emit(new AcpTextDeltaEvent("message", "Checking local records before continuing.", "m-1"));

            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "tc-2",
                Title = "run verification",
                Kind = "execute",
                Status = "in_progress",
            }));
            clock.Advance(TimeSpan.FromMinutes(7) + TimeSpan.FromSeconds(25));

            var midAssistant = state.Messages[1];
            midAssistant.TickElapsed();
            session.PumpFrames(2);

            // Mid-turn: cluster 1 frozen at 19m 10s, cluster 2 at 7m 25s, live footer at 26m 35s.
            var midFirst = Assert.IsType<AwWorkClusterSegment>(midAssistant.Segments[0]);
            var midSecond = Assert.IsType<AwWorkClusterSegment>(midAssistant.Segments[2]);
            Assert.Equal("19m 10s", midFirst.DurationText);
            Assert.Equal("7m 25s", midSecond.DurationText);
            Assert.Equal("26m 35s", midAssistant.LiveElapsedText);

            var midDurations = AgentGuiWorkAreaParityTests.FindAllByAttr(root, "data-slot", "timeline-work-duration")
                .Select(e => e.TextContent)
                .ToArray();
            Assert.Equal(["19m 10s", "7m 25s"], midDurations);
            var midLiveElapsed = AgentGuiWorkAreaParityTests.FindAllByAttr(root, "data-slot", "timeline-live-elapsed")
                .Select(e => e.TextContent)
                .Single();
            Assert.Equal("26m 35s", midLiveElapsed);

            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "tc-2",
                Status = "completed",
            })
            {
                IsToolCallUpdate = true,
            });
            transport.Emit(new AcpTextDeltaEvent("message", "All checks passed.", "m-1"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await controller.SendPromptAsync("Resolve remaining issues", cancellationToken: ct);
        session.PumpFrames(2);

        // Post-turn: cluster 2 seals with its independent 7m 25s, not the 26m 35s turn total.
        var assistant = state.Messages[1];
        var first = Assert.IsType<AwWorkClusterSegment>(assistant.Segments[0]);
        var second = Assert.IsType<AwWorkClusterSegment>(assistant.Segments[2]);
        Assert.Equal("19m 10s", first.DurationText);
        Assert.Equal("7m 25s", second.DurationText);
        var finalDurations = AgentGuiWorkAreaParityTests.FindAllByAttr(root, "data-slot", "timeline-work-duration")
            .Select(e => e.TextContent)
            .ToArray();
        Assert.Equal(["19m 10s", "7m 25s"], finalDurations);
        Assert.Empty(AgentGuiWorkAreaParityTests.FindAllByAttr(root, "data-slot", "timeline-live-elapsed"));
    }

    [Fact]
    public async Task Issue433_in_progress_workflow_tasks_settle_to_paused_on_turn_end_error_cancel_disconnect_and_replay()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "agy",
            AgentName = "Antigravity CLI",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        static AcpPlanEntry[] BuildChecklist() =>
        [
            new AcpPlanEntry { Id = "1", Content = "Fix P1 host extension", Status = "completed" },
            new AcpPlanEntry { Id = "2", Content = "Fix P1 workbench", Status = "completed" },
            new AcpPlanEntry { Id = "3", Content = "Fix P2 motion & a11y", Status = "in_progress", ActiveForm = "Fixing P2..." },
            new AcpPlanEntry { Id = "4", Content = "Fix P3 typography", Status = "pending" },
            new AcpPlanEntry { Id = "5", Content = "Run full verification", Status = "pending" },
        ];

        // 1. Quota-reached end_turn mid-checklist: #3 must stop spinning and settle to paused.
        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpPlanEvent(BuildChecklist()));
            Assert.True(state.ActivityTray.HasRunning);
            Assert.True(state.ActivityTray.WorkflowTasks[2].IsInProgress);
            Assert.True(state.ActivityTray.WorkflowTasks[2].HasActiveForm);
            transport.Emit(new AcpTextDeltaEvent("message", "Individual quota reached. Resets in 64h.", "m-quota"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await controller.SendPromptAsync("继续", cancellationToken: ct);
        Assert.False(state.IsBusy);
        Assert.False(state.ActivityTray.HasRunning);
        Assert.True(state.ActivityTray.HasPaused);
        Assert.True(state.ActivityTray.IsMuted);
        Assert.Equal("2/5", state.ActivityTray.WorkflowProgressBadgeText);
        Assert.True(state.ActivityTray.WorkflowTasks[0].IsCompleted);
        Assert.True(state.ActivityTray.WorkflowTasks[1].IsCompleted);
        Assert.True(state.ActivityTray.WorkflowTasks[2].IsPaused);
        Assert.False(state.ActivityTray.WorkflowTasks[2].IsInProgress);
        Assert.False(state.ActivityTray.WorkflowTasks[2].HasActiveForm);
        Assert.True(state.ActivityTray.WorkflowTasks[3].IsPending);
        Assert.True(state.ActivityTray.WorkflowTasks[4].IsPending);

        // 2. Failed turn (AcpRpcException): #3 must also settle to paused.
        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpPlanEvent(BuildChecklist()));
            Assert.True(state.ActivityTray.HasRunning);
            return Task.FromException<AcpPromptResult>(new AcpRpcException(-32603, "Individual quota reached."));
        };

        await Assert.ThrowsAsync<AcpRpcException>(() => controller.SendPromptAsync("Retry", cancellationToken: ct));
        Assert.False(state.IsBusy);
        Assert.False(state.ActivityTray.HasRunning);
        Assert.True(state.ActivityTray.HasPaused);
        Assert.True(state.ActivityTray.WorkflowTasks[2].IsPaused);

        // 3. Cancelled turn: #3 must settle to paused.
        var cancelTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.OnPrompt = async (_, _, onWritten, token) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpPlanEvent(BuildChecklist()));
            cancelTurnStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new AcpPromptResult { StopReason = "cancelled" };
        };

        var cancelTask = controller.SendPromptAsync("Keep going", cancellationToken: ct);
        await cancelTurnStarted.Task.WaitAsync(ct);
        Assert.True(state.ActivityTray.HasRunning);
        await controller.CancelTurnAsync(ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTask);
        Assert.False(state.ActivityTray.HasRunning);
        Assert.True(state.ActivityTray.HasPaused);
        Assert.True(state.ActivityTray.WorkflowTasks[2].IsPaused);

        // 4. Transport disconnect (AcpClosedEvent) while a checklist step is in progress.
        var disconnectTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpPlanEvent(BuildChecklist()));
            disconnectTurnStarted.TrySetResult();
            return disconnectGate.Task;
        };

        var disconnectTask = controller.SendPromptAsync("Resume", cancellationToken: ct);
        await disconnectTurnStarted.Task.WaitAsync(ct);
        Assert.True(state.ActivityTray.HasRunning);
        transport.Emit(new AcpClosedEvent(new AcpConnectionClosedException("process exited")));
        Assert.False(state.ActivityTray.HasRunning);
        Assert.True(state.ActivityTray.HasPaused);
        Assert.True(state.ActivityTray.WorkflowTasks[2].IsPaused);
        disconnectGate.TrySetException(new AcpConnectionClosedException("process exited"));
        await Assert.ThrowsAsync<AcpConnectionClosedException>(() => disconnectTask);

        // 5. History replay containing a lingering in_progress step must also settle to paused.
        var replayState = new AwAgentGuiTabState { AgentId = "agy", AgentName = "Antigravity CLI" };
        using var replayBridge = new AwAgentTurnBridge(replayState);
        replayBridge.BeginHistoryReplay(generation: 1, acceptReplay: true);
        replayBridge.EnqueueEvent(new AcpUserMessageEvent("需要", "u-1") { IsReplay = true }, sessionGenerationOverride: 1);
        replayBridge.EnqueueEvent(new AcpPlanEvent(BuildChecklist()) { IsReplay = true }, sessionGenerationOverride: 1);
        replayBridge.EnqueueEvent(new AcpTextDeltaEvent("message", "Individual quota reached.", "a-1") { IsReplay = true }, sessionGenerationOverride: 1);
        replayBridge.FinishHistoryReplay(generation: 1);

        Assert.False(replayState.ActivityTray.HasRunning);
        Assert.True(replayState.ActivityTray.HasPaused);
        Assert.True(replayState.ActivityTray.WorkflowTasks[2].IsPaused);
    }

    [Fact]
    public async Task Issue433_antigravity_update_steps_mounted_activity_tray_stops_spinning_after_quota_end_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var agyDialect = new AcpDialectRegistry().Resolve("antigravity");
        using var agyStepsDoc = JsonDocument.Parse("""
            {
              "toolCallId": "call_steps_agy_1",
              "name": "update_steps",
              "title": "Run update_steps",
              "status": "completed",
              "rawInput": {
                "steps": [
                  { "status": "done", "title": "修复P1宿主扩展" },
                  { "status": "done", "title": "修复P1工作台交互" },
                  { "status": "in_progress", "title": "修复P2主题动效焦点与无障碍" },
                  { "status": "pending", "title": "修复P3排版细节" }
                ]
              }
            }
            """);
        var agyStepsUpdate = AcpProtocolParser.ParseToolCallUpdate(agyStepsDoc.RootElement, agyDialect);
        Assert.Equal("todo_write", agyStepsUpdate.WorkflowAction);
        Assert.Equal(4, agyStepsUpdate.WorkflowTasks.Count);

        var uiTransport = new InMemoryFakeAgentTransport { ProtocolVersion = 1 };
        var uiState = new AwAgentGuiTabState
        {
            AgentId = "agy",
            AgentName = "Antigravity CLI",
            WorkingDirectory = session.Paths.Root,
        };
        uiState.ActivityTray.IsExpanded = true;
        await using var uiController = new AwAcpSessionController(uiState, uiTransport);
        var tabView = new AwAgentGuiTabView { State = uiState, MarkdownServices = AwMarkdownServicesFactory.Shared };
        uiController.BindToTabView(tabView);
        using var mounted = session.MountNode(tabView, new Size(1080, 760));
        await uiController.StartAsync(cancellationToken: ct);
        var root = mounted.Root.RootElement;

        // 1. Mid-turn update_steps marks #3 in_progress; while running, header spinner is rendered.
        //    Then quota-exhausted end_turn settles #3 to paused and removes all spinners.
        uiTransport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            uiTransport.Emit(new AcpToolCallEvent(agyStepsUpdate));
            session.PumpFrames(2);
            Assert.True(uiState.ActivityTray.HasRunning);
            Assert.Single(AgentGuiWorkAreaParityTests.FindAllByAttr(root, "data-slot", "activity-tray-spinner"));

            uiTransport.Emit(new AcpTextDeltaEvent("message", "Individual quota reached. Resets in 64h.", "m-agy-quota"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await uiController.SendPromptAsync("需要", cancellationToken: ct);
        session.PumpFrames(2);

        Assert.False(uiState.ActivityTray.HasRunning);
        Assert.True(uiState.ActivityTray.HasPaused);
        Assert.True(uiState.ActivityTray.WorkflowTasks[2].IsPaused);
        Assert.Empty(AgentGuiWorkAreaParityTests.FindAllByAttr(root, "data-slot", "activity-tray-spinner"));
        Assert.Single(AgentGuiWorkAreaParityTests.FindAllByAttr(root, "data-slot", "activity-tray-paused"));
        Assert.Single(AgentGuiWorkAreaParityTests.FindAllByAttr(root, "data-slot", "agent-task-paused-icon"));

        // 2. Late ACP v1 AcpPlanEvent arriving while idle must never re-arm a spinning in_progress task.
        uiTransport.Emit(new AcpPlanEvent(
        [
            new AcpPlanEntry { Id = "1", Content = "修复P1宿主扩展", Status = "completed" },
            new AcpPlanEntry { Id = "2", Content = "修复P1工作台交互", Status = "completed" },
            new AcpPlanEntry { Id = "3", Content = "修复P2主题动效焦点与无障碍", Status = "in_progress" },
            new AcpPlanEntry { Id = "4", Content = "修复P3排版细节", Status = "pending" },
        ]));
        session.PumpFrames(2);
        Assert.False(uiState.ActivityTray.HasRunning);
        Assert.True(uiState.ActivityTray.HasPaused);
        Assert.True(uiState.ActivityTray.WorkflowTasks[2].IsPaused);
        Assert.Empty(AgentGuiWorkAreaParityTests.FindAllByAttr(root, "data-slot", "activity-tray-spinner"));

        // 3. Follow-up prompt completing all steps clears paused and marks 4/4 done.
        uiTransport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            uiTransport.Emit(new AcpPlanEvent(
            [
                new AcpPlanEntry { Id = "1", Content = "修复P1宿主扩展", Status = "completed" },
                new AcpPlanEntry { Id = "2", Content = "修复P1工作台交互", Status = "completed" },
                new AcpPlanEntry { Id = "3", Content = "修复P2主题动效焦点与无障碍", Status = "completed" },
                new AcpPlanEntry { Id = "4", Content = "修复P3排版细节", Status = "completed" },
            ]));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await uiController.SendPromptAsync("继续", cancellationToken: ct);
        session.PumpFrames(2);
        Assert.False(uiState.ActivityTray.HasRunning);
        Assert.False(uiState.ActivityTray.HasPaused);
        Assert.True(uiState.ActivityTray.IsAllWorkflowTasksCompleted);
        Assert.Empty(AgentGuiWorkAreaParityTests.FindAllByAttr(root, "data-slot", "activity-tray-spinner"));
        Assert.Empty(AgentGuiWorkAreaParityTests.FindAllByAttr(root, "data-slot", "activity-tray-paused"));
    }

    private static void EmitTool(InMemoryFakeAgentTransport transport, string id, string kind, string title)
    {
        transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = id,
            Title = title,
            Kind = kind,
            Status = "in_progress",
        }));
        transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = id,
            Status = "completed",
        })
        {
            IsToolCallUpdate = true,
        });
    }

    [Fact]
    public async Task Prompt_suggestions_settings_persist_to_store_and_track_reconnect_hint()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var settings = session.Settings;
        settings.Update(s => s.Agents.AcpEnablePromptSuggestions = false);

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths),
            settings: settings,
            dispatcher: null,
            markdownServices: AwMarkdownServicesFactory.Shared);

        var tabView = new AwAgentGuiTabView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };
        controller.BindToTabView(tabView);

        Assert.True(state.Composer.SupportsNativePromptSuggestions);
        Assert.False(state.Composer.GlobalPromptSuggestionsEnabled);
        Assert.False(state.Composer.EnablePromptSuggestions);
        Assert.Equal("follow", state.Composer.PromptSuggestionsAgentMode);

        await controller.StartAsync(cancellationToken: ct);
        Assert.False(state.Composer.ShowPromptSuggestionsReconnectHint);

        // Enabling for this agent after the session started without suggestions should surface the reconnect hint.
        tabView.OnPromptSuggestionsAgentModeChanged?.Invoke("on");
        Assert.Equal(true, settings.Current.Agents.ProfileOf("claude").PromptSuggestions);
        Assert.Equal("on", state.Composer.PromptSuggestionsAgentMode);
        Assert.True(state.Composer.EnablePromptSuggestions);
        Assert.True(state.Composer.ShowPromptSuggestionsReconnectHint);

        // Switching back to follow (global is false) hides the reconnect hint and clears any active suggestion.
        state.Composer.PromptSuggestion = "Try running tests";
        tabView.OnPromptSuggestionsAgentModeChanged?.Invoke("follow");
        Assert.Null(settings.Current.Agents.ProfileOf("claude").PromptSuggestions);
        Assert.False(state.Composer.EnablePromptSuggestions);
        Assert.False(state.Composer.ShowPromptSuggestionsReconnectHint);
        Assert.Null(state.Composer.PromptSuggestion);

        // Enabling global default persists and surfaces the reconnect hint again.
        tabView.OnPromptSuggestionsGlobalChanged?.Invoke(true);
        Assert.True(settings.Current.Agents.AcpEnablePromptSuggestions);
        Assert.True(state.Composer.GlobalPromptSuggestionsEnabled);
        Assert.True(state.Composer.EnablePromptSuggestions);
        Assert.True(state.Composer.ShowPromptSuggestionsReconnectHint);

        // Agents whose ACP dialect does not support native prompt suggestions report SupportsNativePromptSuggestions = false.
        var unsupportedState = new AwAgentGuiTabState
        {
            AgentId = "opencode",
            AgentName = "OpenCode",
            WorkingDirectory = session.Paths.Root,
        };
        await using var unsupportedController = new AwAcpSessionController(
            unsupportedState,
            new InMemoryFakeAgentTransport(),
            catalog: new AgentCatalog(session.Paths),
            settings: settings,
            dispatcher: null,
            markdownServices: AwMarkdownServicesFactory.Shared);
        Assert.False(unsupportedState.Composer.SupportsNativePromptSuggestions);
    }

    internal sealed class InMemoryFakeAgentTransport : IAwAgentTransport
    {
        public event Action<AcpRuntimeEvent>? EventReceived;

        public bool IsConnected { get; private set; }

        public bool IsDisposed { get; private set; }

        public string? SessionId { get; private set; }

        public int ProtocolVersion { get; set; } = AcpProtocolConstants.DefaultPreferredProtocolVersion;

        public string SourceLabel { get; set; } = "fake-acp";

        public AcpSessionModeState? Modes { get; private set; }

        public AcpSessionModelState? Models { get; private set; }

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public AcpSessionCallbacks? ActiveCallbacks { get; private set; }

        public AwAgentTransportStartRequest? LastStartRequest { get; private set; }

        public string? LastSetModelId { get; private set; }

        public string? LastSetModeId { get; private set; }

        public (string ConfigId, string Value)? LastSetConfigOption { get; private set; }

        public Func<AcpSessionModeState>? BuildModes { get; set; }

        public int CancelCalledCount { get; private set; }

        public Func<string, IReadOnlyList<AcpPromptAttachment>?, Action?, CancellationToken, Task<AcpPromptResult>>? OnPrompt { get; set; }

        public AcpInitializeResult? Initialized { get; set; }

        /// <summary>Answers <c>session/list</c> for a working directory and a cursor.</summary>
        public Func<string?, string?, AcpSessionListResult>? OnListSessions { get; set; }

        public int LogoutCalledCount { get; private set; }

        public void Emit(AcpRuntimeEvent evt) => EventReceived?.Invoke(evt);

        public Task<AcpSessionListResult> ListSessionsAsync(
            string? workingDirectory = null,
            string? cursor = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(OnListSessions?.Invoke(workingDirectory, cursor) ?? new AcpSessionListResult());

        public Task LogoutAsync(CancellationToken cancellationToken = default)
        {
            LogoutCalledCount++;
            return Task.CompletedTask;
        }

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            ActiveCallbacks = callbacks;
            LastStartRequest = request;
            SessionId = request.ResumeSessionId ?? "fake-sess-" + Guid.NewGuid().ToString("N")[..6];
            IsConnected = true;

            Modes = BuildModes?.Invoke() ?? new AcpSessionModeState
            {
                CurrentModeId = "default",
                AvailableModes =
                [
                    new AcpSessionMode { Id = "default", Name = "Agent" },
                    new AcpSessionMode { Id = "plan", Name = "Plan" },
                ],
            };

            Models = new AcpSessionModelState
            {
                CurrentModelId = request.InitialModelId ?? "claude-sonnet-4-5",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "claude-sonnet-4-5", Name = "Claude Sonnet 4.5" },
                    new AcpModelInfo { ModelId = "claude-opus-4-5", Name = "Claude Opus 4.5" },
                ],
            };

            return Task.FromResult(new AcpSessionStartResult
            {
                Kind = "new",
                SessionId = SessionId,
                Modes = Modes,
                Models = Models,
            });
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default)
        {
            if (OnPrompt is not null)
            {
                return OnPrompt(text, attachments, onPromptWritten, cancellationToken);
            }

            onPromptWritten?.Invoke();
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        }

        public Task CancelAsync(CancellationToken cancellationToken = default)
        {
            CancelCalledCount++;
            return Task.CompletedTask;
        }

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default)
        {
            LastSetModeId = modeId;
            return Task.CompletedTask;
        }

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
        {
            LastSetModelId = modelId;
            return Task.CompletedTask;
        }

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
        {
            LastSetConfigOption = (configId, value);
            return Task.CompletedTask;
        }

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

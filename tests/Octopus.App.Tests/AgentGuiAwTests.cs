using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.App.Terminals;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Common;
using Octopus.Core.Projects;
using StreamMark.AwAUI.Rendering;
using StreamMark.Core.Pacing;
using StreamMark.Mermaid;
using StreamMark.RaTeX;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AgentGuiAwTests
{
    [Fact]
    public void MarkdownServicesFactory_registers_highlight_mermaid_and_ratex_and_renders_stream()
    {
        using var session = AwTestApp.Fresh();

        var services = AwMarkdownServicesFactory.Create();
        Assert.NotNull(services.Plugins);
        Assert.Contains(services.Plugins, static p => p is MarkdownHighlightPlugin);
        Assert.Contains(services.Plugins, static p => p is MermaidPlugin);
        Assert.Contains(services.Plugins, static p => p is RaTeXPlugin);
        Assert.True(services.ContextMenu);

        var fadeReveal = AwMarkdownServicesFactory.CreateStreamRevealOptions("fade", "word");
        Assert.Equal(StreamRevealKind.Fade, fadeReveal.Kind);
        Assert.Equal(StreamRevealUnit.Word, fadeReveal.Unit);

        var noneReveal = AwMarkdownServicesFactory.CreateStreamRevealOptions("none", "phrase");
        Assert.Equal(StreamRevealKind.None, noneReveal.Kind);
        Assert.Equal(StreamRevealUnit.Phrase, noneReveal.Unit);

        var stream = AwMarkdownServicesFactory.CreateStream(services, smooth: true);
        stream.Push("# StreamMark Check\n\n```csharp\nvar x = 42;\n```\n\n```mermaid\nflowchart LR\n  A --> B\n```\n\nInline $E=mc^2$\n");
        stream.Complete();

        var markdown = new Markdown
        {
            Stream = stream,
            Services = services,
            StreamReveal = fadeReveal,
        };

        using var mounted = session.MountNode(markdown);
        session.PumpFrames(3);
        Assert.True(mounted.Root.FrameNumber > 0);
        stream.Dispose();
    }

    [Fact]
    public void AgentGuiTabView_renders_empty_state_then_virtualized_streaming_timeline_and_approvals()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
            StatusText = "Ready",
        };
        state.Composer.CapabilityBadges.Add("ACP");
        state.Composer.CapabilityBadges.Add("StreamMark");

        var quickPromptPicked = string.Empty;
        var tabView = new AwAgentGuiTabView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnQuickPromptSelected = prompt => quickPromptPicked = prompt,
        };

        using var mounted = session.MountNode(tabView, new Size(1080, 760));

        // 1. Empty state is shown initially
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "agent-conversation-header"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "agent-conversation-empty"));
        Assert.Null(FindBySlot(mounted.Root.RootElement, "agent-timeline-view"));

        tabView.OnQuickPromptSelected?.Invoke("Explain repository layout");
        Assert.Equal("Explain repository layout", quickPromptPicked);

        // 2. Add user message with @mention, streaming assistant message with thinking + tool diff, approval cards, and >120 items
        var stream = AwMarkdownServicesFactory.CreateStream(smooth: true);
        stream.Push("Streaming **response** with `StreamMark` and $a^2 + b^2 = c^2$.");

        var userMsg = new AwTimelineMessageItem
        {
            Id = "msg-user-1",
            Kind = AwTimelineItemKind.User,
            AuthorName = "Token",
            Text = "Hey @claude please inspect @src/Program.cs",
        };

        var toolStep = new AwToolCallStep
        {
            Id = "tool-1",
            Title = "Edit",
            Target = "src/Program.cs",
            Status = "done",
            IsExpanded = true,
            CommandPreview = "git diff src/Program.cs",
            TerminalOutput = "1 file changed, 2 insertions(+)",
            DiffFilePath = "src/Program.cs",
        };
        toolStep.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Remove, "- old();"));
        toolStep.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Add, "+ next();"));

        var assistantMsg = new AwTimelineMessageItem
        {
            Id = "msg-assistant-1",
            Kind = AwTimelineItemKind.Assistant,
            AuthorName = "Claude",
            AgentId = "claude",
            MarkdownStream = stream,
            MarkdownText = "Streaming **response**",
            IsStreaming = true,
            ThinkingText = "Checking workspace symbols first.",
            IsThinkingExpanded = true,
        };
        assistantMsg.ToolCalls.Add(toolStep);

        var planApproval = new AwTimelineMessageItem
        {
            Id = "msg-approval-plan",
            Kind = AwTimelineItemKind.Approval,
            Approval = new AwApprovalCardState
            {
                Id = "plan-1",
                Kind = AwApprovalKind.Plan,
                Title = "Migration Plan",
                Description = "Apply changes across 3 files",
            },
        };
        planApproval.Approval.PlanSteps.Add("Update models");
        planApproval.Approval.PlanSteps.Add("Run tests");

        // Push 120 older history checkpoints first so virtualization is exercised while the newest
        // user/assistant/approval turns sit at the bottom where auto-follow lands.
        for (var i = 0; i < 120; i++)
        {
            state.Messages.Add(new AwTimelineMessageItem
            {
                Id = $"msg-bulk-{i}",
                Kind = AwTimelineItemKind.System,
                Text = $"Checkpoint #{i}",
            });
        }

        state.Messages.Add(userMsg);
        state.Messages.Add(assistantMsg);
        state.Messages.Add(planApproval);

        session.PumpFrames(8);

        Assert.Null(FindBySlot(mounted.Root.RootElement, "agent-conversation-empty"));
        var timelineEl = FindBySlot(mounted.Root.RootElement, "agent-timeline-view");
        Assert.NotNull(timelineEl);
        Assert.Equal("123", timelineEl!.GetAttribute("data-count"));

        var mentionHighlights = FindAllBySlot(mounted.Root.RootElement, "timeline-mention-highlight");
        Assert.True(mentionHighlights.Count >= 2);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "timeline-thinking-text"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "timeline-tool-diff"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "timeline-markdown-body"));

        stream.Complete();
        stream.Dispose();
    }

    [Fact]
    public void TimelinePathContextHelper_offers_local_file_actions_and_remote_tab_disables_them()
    {
        using var session = AwTestApp.Fresh();

        var srcDir = Path.Combine(session.Paths.Root, "src");
        Directory.CreateDirectory(srcDir);
        var localFile = Path.Combine(srcDir, "demo.cs");
        File.WriteAllText(localFile, "// sample");

        FilePathReference? opened = null;
        FilePathReference? revealed = null;
        FilePathReference? copied = null;

        var localItems = AwTimelinePathContextHelper.BuildContextMenuItems(
            "See src/demo.cs:12 for details",
            session.Paths.Root,
            localPathActionsEnabled: true,
            onCopyPath: r => copied = r,
            onRevealPath: r => revealed = r,
            onOpenPath: r => opened = r);

        Assert.Contains(localItems, static i => i.Id == "copy-path");
        Assert.Contains(localItems, static i => i.Id == "reveal-path");
        Assert.Contains(localItems, static i => i.Id == "open-path");

        localItems.First(static i => i.Id == "copy-path").OnClick?.Invoke();
        localItems.First(static i => i.Id == "reveal-path").OnClick?.Invoke();
        localItems.First(static i => i.Id == "open-path").OnClick?.Invoke();

        Assert.NotNull(copied);
        Assert.NotNull(revealed);
        Assert.NotNull(opened);
        Assert.Equal(12, opened!.Line);
        Assert.Equal(Path.GetFullPath(localFile), opened.Path);

        // Remote tab must disable LocalPathActionsEnabled (PR #379)
        var remoteState = new AwRemoteAgentGuiTabState
        {
            IsCloudHost = true,
            HostName = "hk-free-01",
            LifecycleState = AwRemoteLifecycleState.Hibernated,
        };
        remoteState.Session.WorkingDirectory = session.Paths.Root;
        Assert.False(remoteState.Session.LocalPathActionsEnabled);

        var remoteItems = AwTimelinePathContextHelper.BuildContextMenuItems(
            "See src/demo.cs:12 for details",
            remoteState.Session.WorkingDirectory,
            remoteState.Session.LocalPathActionsEnabled);
        Assert.DoesNotContain(remoteItems, static i => i.Id == "open-path");
        Assert.DoesNotContain(remoteItems, static i => i.Id == "reveal-path");

        var remoteView = new AwRemoteAgentGuiTabView { State = remoteState };
        using var mounted = session.MountNode(remoteView, new Size(960, 680));
        var remoteRoot = FindBySlot(mounted.Root.RootElement, "remote-agent-gui-tab-view");
        Assert.NotNull(remoteRoot);
        Assert.Equal("true", remoteRoot!.GetAttribute("data-cloud"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "remote-lifecycle-strip"));
    }

    [Fact]
    public void ActivityTrayView_supports_running_muted_completed_failed_single_dismiss_and_clear_all()
    {
        using var session = AwTestApp.Fresh();

        var trayState = new AwActivityTrayState { IsExpanded = true };
        var trayView = new AwActivityTrayView { State = trayState };

        using var mounted = session.MountNode(trayView, new Size(800, 480));
        Assert.Null(FindBySlot(mounted.Root.RootElement, "activity-tray"));

        // 1. Running background async task
        trayState.ApplyAsyncTask(new AcpAsyncTaskEvent("bg-1", "Build", "Building workspace", "running", null));
        session.PumpFrames(2);

        var trayEl = FindBySlot(mounted.Root.RootElement, "activity-tray");
        Assert.NotNull(trayEl);
        Assert.Equal("true", trayEl!.GetAttribute("data-running"));
        Assert.Equal("false", trayEl.GetAttribute("data-muted"));
        Assert.Equal("false", trayEl.GetAttribute("data-failed"));

        // 2. Completed task remains visible in muted state (commit 314d7392)
        trayState.ApplyAsyncTask(new AcpAsyncTaskEvent("bg-1", null, null, "completed", "Build succeeded in 4.2s"));
        session.PumpFrames(2);

        trayEl = FindBySlot(mounted.Root.RootElement, "activity-tray");
        Assert.NotNull(trayEl);
        Assert.Equal("false", trayEl!.GetAttribute("data-running"));
        Assert.Equal("true", trayEl.GetAttribute("data-muted"));
        Assert.Equal("false", trayEl.GetAttribute("data-failed"));

        var completedRow = FindBySlot(mounted.Root.RootElement, "activity-bg-row");
        Assert.NotNull(completedRow);
        Assert.Equal("true", completedRow!.GetAttribute("data-muted"));

        // 3. Failed task highlights tray & row
        trayState.UpsertBackgroundActivity(new AwBackgroundActivityItem("bg-2", "Tests", "Unit tests", "failed", "2 tests failed"));
        session.PumpFrames(2);

        trayEl = FindBySlot(mounted.Root.RootElement, "activity-tray");
        Assert.NotNull(trayEl);
        Assert.Equal("true", trayEl!.GetAttribute("data-failed"));
        Assert.Equal("false", trayEl.GetAttribute("data-muted"));

        var rows = FindAllBySlot(mounted.Root.RootElement, "activity-bg-row");
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, static r => r.GetAttribute("data-activity-id") == "bg-2" && r.GetAttribute("data-failed") == "true");

        // 4. Single-item dismiss removes only bg-2, leaving muted bg-1
        Assert.True(trayState.DismissBackgroundActivity("bg-2"));
        session.PumpFrames(2);

        rows = FindAllBySlot(mounted.Root.RootElement, "activity-bg-row");
        Assert.Single(rows);
        Assert.Equal("bg-1", rows[0].GetAttribute("data-activity-id"));
        trayEl = FindBySlot(mounted.Root.RootElement, "activity-tray");
        Assert.Equal("true", trayEl!.GetAttribute("data-muted"));

        // 5. Clear All removes remaining background tasks and hides empty tray
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "activity-tray-clear-all"));
        trayState.ClearBackgroundActivities();
        session.PumpFrames(2);

        Assert.False(trayState.HasAny);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "activity-tray"));
    }

    [Fact]
    public void AgentComposerView_sessions_slash_command_opens_history_without_sending_prompt()
    {
        using var session = AwTestApp.Fresh();
        var composerState = new AwComposerState();
        composerState.MentionPicker.AllItems.Add(new AwMentionRow("cmd-1", "/review", "/review", AwMentionCategory.Commands, Subtitle: "Run code review"));

        AwComposerSendPayload? sentPayload = null;
        var openedHistory = 0;
        var composerView = new AwAgentComposerView
        {
            State = composerState,
            OnSend = payload => sentPayload = payload,
            OnOpenSessionHistory = () => openedHistory++,
        };

        using var mounted = session.MountNode(composerView, new Size(920, 320));

        // Typing /sessions opens the slash picker with the built-in command first.
        composerState.InputText = "/sessions";
        composerState.MentionPicker.OpenSlashCommands("sessions");
        session.PumpFrames(2);
        var rows = composerState.MentionPicker.FilteredRows;
        var row = Assert.Single(rows);
        Assert.True(row.IsBuiltIn);
        Assert.Equal("builtin-sessions", row.Id);
        Assert.Equal("/sessions", row.Title);
        Assert.Equal("builtin:builtin-sessions", composerState.MentionPicker.DisplayRows[0].Key);
        Assert.Equal(0, composerState.MentionPicker.SelectedIndex);

        // Selecting /sessions clears the draft, closes the picker and opens history instead of sending.
        composerView.ApplyMentionSelection(row);
        session.PumpFrames(2);
        Assert.Equal(string.Empty, composerState.InputText);
        Assert.False(composerState.MentionPicker.IsOpen);
        Assert.Equal(1, openedHistory);
        Assert.Null(sentPayload);

        // Direct submission of /sessions (picker closed) also runs the command without sending to the agent.
        composerState.InputText = "/sessions";
        Assert.True(composerView.Submit());
        session.PumpFrames(2);
        Assert.Equal(string.Empty, composerState.InputText);
        Assert.Equal(2, openedHistory);
        Assert.Null(sentPayload);

        // Do not swallow /sessions while editing an existing turn or when no history handler is wired.
        composerState.IsEditingTurn = true;
        composerState.InputText = "/sessions";
        Assert.True(composerView.Submit());
        Assert.Equal(2, openedHistory);
        Assert.NotNull(sentPayload);
        Assert.Equal("/sessions", sentPayload.Text);

        sentPayload = null;
        composerState.IsEditingTurn = false;
        composerView.OnOpenSessionHistory = null;
        composerState.InputText = "/sessions";
        Assert.True(composerView.Submit());
        Assert.Equal(2, openedHistory);
        Assert.NotNull(sentPayload);
        Assert.Equal("/sessions", sentPayload.Text);
    }

    [Fact]
    public void AgentComposerView_handles_mentions_attachments_custom_agents_sliders_voice_and_send()
    {
        using var session = AwTestApp.Fresh();

        var composerState = new AwComposerState();
        composerState.ModeChoices.Add(new AwChoiceItem("default", "Agent", "Standard mode", IsSelected: true));
        composerState.CustomAgentChoices.Add(new AwChoiceItem("reviewer", "PR Reviewer", "Strict code reviewer", IsCustomAgent: true));
        composerState.MentionPicker.AllItems.Add(new AwMentionRow("sess-1", "Backend Session", "@backend", AwMentionCategory.Sessions, AgentId: "claude", IsRunning: true));
        composerState.MentionPicker.AllItems.Add(new AwMentionRow("file-1", "Program.cs", "@src/Program.cs", AwMentionCategory.Files, FileIconKey: "csharp"));
        composerState.MentionPicker.AllItems.Add(new AwMentionRow("cmd-1", "/review", "/review", AwMentionCategory.Commands, Subtitle: "Run code review"));

        AwComposerSendPayload? sentPayload = null;
        var createCustomAgentInvoked = false;
        var voiceState = false;

        var composerView = new AwAgentComposerView
        {
            State = composerState,
            OnSend = payload => sentPayload = payload,
            OnCreateCustomAgent = () => createCustomAgentInvoked = true,
            OnVoiceRecordingChanged = active => voiceState = active,
        };

        using var mounted = session.MountNode(composerView, new Size(920, 560));

        // 1. Mention picker opens and inserts selection
        composerState.InputText = "Check @pro";
        composerState.MentionPicker.OpenMention("pro");
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "mention-picker-view"));
        var fileRow = composerState.MentionPicker.FilteredRows.Single();
        Assert.Equal("file-1", fileRow.Id);

        composerView.ApplyMentionSelection(fileRow);
        session.PumpFrames(2);
        Assert.Equal("Check @src/Program.cs ", composerState.InputText);
        Assert.False(composerState.MentionPicker.IsOpen);

        // 2. Attachments (thumbnail card + chip) render and can be removed
        Directory.CreateDirectory(session.Paths.DataDirectory);
        var shotPath = Path.Combine(session.Paths.DataDirectory, "shot.png");
        File.WriteAllBytes(shotPath, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        composerState.AddAttachment(new AwAttachmentChip("img-1", "shot.png", shotPath, IsImage: true));
        composerState.AddAttachment(new AwAttachmentChip("doc-1", "spec.md", "/tmp/spec.md", IsImage: false));
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "attachment-thumbnail-card"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "composer-attachment-chip"));
        Assert.True(composerState.RemoveAttachment("doc-1"));
        session.PumpFrames(2);
        Assert.Single(composerState.Attachments);

        // 3. Custom agent selection (#344) + permission + effort + voice
        composerState.SelectCustomAgent("reviewer");
        Assert.Equal("reviewer", composerState.SelectedCustomAgentId);
        Assert.Equal("PR Reviewer", composerState.SelectedModeLabel);

        composerState.SelectPermission("bypassPermissions");
        Assert.True(composerState.IsPermissionDanger);

        composerState.SelectedEffortIndex = 3;
        composerState.FastMode = true;
        composerState.ThinkingEnabled = true;

        composerState.ToggleVoiceRecording();
        composerState.VoiceTranscriptPreview = "Listening...";
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "composer-voice-recording"));
        composerState.ToggleVoiceRecording();
        Assert.False(voiceState);

        composerView.OnCreateCustomAgent?.Invoke();
        Assert.True(createCustomAgentInvoked);

        // 4. Send emits complete payload and clears composer
        Assert.True(composerView.Submit());
        session.PumpFrames(2);

        Assert.NotNull(sentPayload);
        Assert.Equal("Check @src/Program.cs ", sentPayload!.Text);
        Assert.Single(sentPayload.Attachments);
        Assert.Equal("reviewer", sentPayload.CustomAgentId);
        Assert.Equal("bypassPermissions", sentPayload.PermissionId);
        Assert.Equal(3, sentPayload.EffortIndex);
        Assert.True(sentPayload.FastMode);
        Assert.True(sentPayload.ThinkingEnabled);
        Assert.Equal(string.Empty, composerState.InputText);
        Assert.Empty(composerState.Attachments);
    }

    [Fact]
    public void Composer_renders_prompt_suggestion_inline_as_placeholder_with_tab_badge()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwComposerState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            PromptSuggestion = "Explain WikiGenerator and MCP flow",
        };
        Assert.True(state.HasPromptSuggestion);
        Assert.Equal("Explain WikiGenerator and MCP flow", state.EffectiveComposerPlaceholder);

        var view = new AwAgentComposerView { State = state };
        using var mounted = session.MountNode(view, new Size(760, 220));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        // No separate dashed banner bar above the textarea; inline Tab badge lives inside the input host.
        Assert.Null(FindBySlot(root, "composer-prompt-suggestion"));
        var inputHost = FindBySlot(root, "composer-input-host");
        Assert.NotNull(inputHost);
        Assert.NotNull(FindBySlot(inputHost!, "composer-prompt-suggestion-tab"));

        // Accepting populates InputText and restores normal placeholder while hiding the Tab badge.
        Assert.True(state.AcceptPromptSuggestion());
        session.PumpFrames(2);
        Assert.Equal("Explain WikiGenerator and MCP flow", state.InputText);
        Assert.False(state.HasPromptSuggestion);
        Assert.Equal(state.ComposerPlaceholder, state.EffectiveComposerPlaceholder);
        Assert.Null(FindBySlot(root, "composer-prompt-suggestion-tab"));
    }

    [Fact]
    public void Composer_settings_popover_formats_agent_label_and_renders_native_and_unsupported_states()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwComposerState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            GlobalPromptSuggestionsEnabled = true,
            SupportsNativePromptSuggestions = true,
            PromptSuggestionsAgentMode = "follow",
        };
        Assert.Contains("Claude Code", state.AgentPromptSuggestionsLabel, StringComparison.Ordinal);
        Assert.DoesNotContain("{0}", state.AgentPromptSuggestionsLabel, StringComparison.Ordinal);
        Assert.Contains("Claude Code", state.PromptSuggestionsUnsupportedHint, StringComparison.Ordinal);
        Assert.DoesNotContain("{0}", state.PromptSuggestionsUnsupportedHint, StringComparison.Ordinal);

        var openSettingsCount = 0;
        var view = new AwAgentComposerView
        {
            State = state,
            OnOpenSettings = () => openSettingsCount++,
        };
        using var mounted = session.MountNode(view, new Size(760, 420));
        session.PumpFrames(2);

        var gearBtn = FindBySlot(mounted.Root.RootElement, "composer-settings-btn");
        Assert.NotNull(gearBtn);
        ClickElement(mounted, gearBtn!);
        session.PumpFrames(3);

        var popover = FindBySlot(mounted.Root.RootElement, "composer-settings-popover");
        Assert.NotNull(popover);
        Assert.NotNull(FindBySlot(popover!, "composer-prompt-suggestion-agent-row"));
        Assert.NotNull(FindBySlot(popover!, "composer-prompt-suggestion-agent-mode"));
        Assert.Null(FindBySlot(popover!, "composer-prompt-suggestion-unsupported-hint"));
        Assert.Null(FindBySlot(popover!, "composer-prompt-suggestion-reconnect-hint"));

        var allText = CollectAllText(popover!);
        Assert.Contains("Claude Code", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("{0}", allText, StringComparison.Ordinal);

        var openSettingsLink = FindBySlot(popover!, "composer-open-full-settings");
        Assert.NotNull(openSettingsLink);
        Assert.Contains("aw-composer-settings-link", openSettingsLink!.Classes);
        Assert.DoesNotContain("aw-mention-row", openSettingsLink.Classes);

        // Verify layout geometry: popover is cleanly sized, segmented control fits within the row,
        // and the footer link icon + text stay tightly grouped on the left rather than stretched apart.
        var popoverBounds = popover!.GetBoundingRect();
        var segBounds = FindBySlot(popover!, "composer-prompt-suggestion-agent-mode")!.GetBoundingRect();
        Assert.InRange(popoverBounds.Width, 270f, 320f);
        Assert.True(segBounds.Width > 0f && segBounds.X + segBounds.Width <= popoverBounds.X + popoverBounds.Width + 1f);
        Assert.Equal(2, openSettingsLink.Children.Count);
        var iconBounds = openSettingsLink.Children[0].GetBoundingRect();
        var textBounds = openSettingsLink.Children[1].GetBoundingRect();
        var linkGap = textBounds.X - (iconBounds.X + iconBounds.Width);
        Assert.InRange(linkGap, 0f, 20f);

        state.ShowPromptSuggestionsReconnectHint = true;
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "composer-prompt-suggestion-reconnect-hint"));

        state.SupportsNativePromptSuggestions = false;
        state.ShowPromptSuggestionsReconnectHint = false;
        session.PumpFrames(2);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "composer-prompt-suggestion-agent-row"));
        var unsupportedHint = FindBySlot(mounted.Root.RootElement, "composer-prompt-suggestion-unsupported-hint");
        Assert.NotNull(unsupportedHint);
        Assert.Contains("Claude Code", CollectAllText(unsupportedHint!), StringComparison.Ordinal);

        ClickElement(mounted, openSettingsLink);
        session.PumpFrames(2);
        Assert.Equal(1, openSettingsCount);
    }

    private static string CollectAllText(Element root)
    {
        var sb = new System.Text.StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, System.Text.StringBuilder builder)
        {
            if (el is TextElement textEl && !string.IsNullOrEmpty(textEl.Content))
            {
                builder.Append(textEl.Content).Append(' ');
            }
            else if (el.Children.Count == 0 && !string.IsNullOrEmpty(el.TextContent))
            {
                builder.Append(el.TextContent).Append(' ');
            }

            foreach (var child in el.Children)
            {
                Walk(child, builder);
            }
        }
    }

    [Fact]
    public void Composer_send_button_queues_during_active_turn_with_draft_and_handles_stopping_state()
    {
        using var session = AwTestApp.Fresh();

        var tabState = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
        };
        AwComposerSendPayload? enqueued = null;
        var stopCount = 0;

        var view = new AwAgentComposerView
        {
            State = tabState.Composer,
            OnEnqueue = p => enqueued = p,
            OnStop = () => stopCount++,
        };
        using var mounted = session.MountNode(view, new Size(760, 220));
        var root = mounted.Root.RootElement;

        // Turn active, empty draft -> shows loading ring & clicking stops.
        tabState.Composer.IsTurnActive = true;
        session.PumpFrames(2);
        var sendBtn = FindBySlot(root, "composer-send-btn");
        Assert.NotNull(sendBtn);
        Assert.Equal("true", sendBtn!.GetAttribute("data-loading"));
        Assert.Contains("can-stop", sendBtn.Classes);
        ClickElement(mounted, sendBtn);
        Assert.Equal(1, stopCount);
        Assert.Null(enqueued);

        // Turn active + IsCancelling -> applies stopping class and ignores stop click.
        tabState.Composer.IsCancelling = true;
        session.PumpFrames(2);
        sendBtn = FindBySlot(root, "composer-send-btn");
        Assert.Contains("stopping", sendBtn!.Classes);
        ClickElement(mounted, sendBtn);
        Assert.Equal(1, stopCount);

        // Turn active + draft with quote -> send button switches off loading and enqueues with RawText.
        tabState.Composer.IsCancelling = false;
        _ = tabState.Composer.AddQuote("assistant", "Quoted line");
        tabState.Composer.InputText = "Follow up";
        session.PumpFrames(2);
        sendBtn = FindBySlot(root, "composer-send-btn");
        Assert.Equal("false", sendBtn!.GetAttribute("data-loading"));
        ClickElement(mounted, sendBtn);
        Assert.Equal(1, stopCount);
        Assert.NotNull(enqueued);
        Assert.Equal("Follow up", enqueued!.RawText);
        Assert.Contains("> [Quoted assistant]", enqueued.Text, StringComparison.Ordinal);
        Assert.Single(enqueued.Quotes!);
    }

    [Fact]
    public void Composer_prompt_suggestion_respects_guards_and_mod_enter_updates_hints()
    {
        var state = new AwComposerState
        {
            AgentName = "Codex CLI",
            PromptSuggestion = "Next step suggestion",
        };
        Assert.True(state.HasPromptSuggestion);

        state.IsTurnActive = true;
        Assert.False(state.HasPromptSuggestion);
        state.IsTurnActive = false;

        state.IsEditingTurn = true;
        Assert.False(state.HasPromptSuggestion);
        state.IsEditingTurn = false;

        state.HasQueuedPrompts = true;
        Assert.False(state.HasPromptSuggestion);
        state.HasQueuedPrompts = false;

        state.MentionPicker.OpenMention(string.Empty);
        state.NotifyMentionPickerStateChanged();
        Assert.False(state.HasPromptSuggestion);
        state.MentionPicker.Close();
        state.NotifyMentionPickerStateChanged();
        Assert.True(state.HasPromptSuggestion);

        state.SendShortcut = Octopus.Core.Settings.ComposerSendShortcuts.ModEnter;
        Assert.Contains("Enter", state.ComposerPlaceholder, StringComparison.Ordinal);
        Assert.NotEqual(
            AppLangResources.Get(AppLangResourceKind.AgentGuiComposerHint),
            state.ComposerHint);
    }

    [Fact]
    public void Queue_tray_hides_resume_when_turn_active_and_script_preview_closes_on_backdrop()
    {
        using var session = AwTestApp.Fresh();

        var queueState = new AwQueuedPromptsState { IsQueuePaused = true };
        queueState.Enqueue(new AwComposerSendPayload("Queued task", [], "default", null, "m", "default", 1, false, false));
        var trayView = new AwAgentQueuedPromptsTrayView { State = queueState, CanResume = false };
        using var mountedTray = session.MountNode(trayView, new Size(760, 220));
        session.PumpFrames(2);
        Assert.Null(FindBySlot(mountedTray.Root.RootElement, "queue-resume-btn"));

        var scriptState = new AwScriptPreviewState();
        scriptState.Open("Bash", "echo very long line", "bash");
        var scriptView = new AwAgentScriptPreviewView { State = scriptState };
        using var mountedScript = session.MountNode(scriptView, new Size(760, 420));
        session.PumpFrames(2);
        var scrim = FindBySlot(mountedScript.Root.RootElement, "agent-script-preview-modal");
        Assert.NotNull(scrim);
        ClickPoint(mountedScript, new Point(8f, 8f));
        session.PumpFrames(2);
        Assert.False(scriptState.IsOpen);
    }

    [Fact]
    public void ActivityTray_renders_subagent_stop_and_expandable_shell_logs()
    {
        using var session = AwTestApp.Fresh();

        var stopped = false;
        var tray = new AwActivityTrayState { IsExpanded = true };
        tray.Subagents.Add(new AwSubagentActivityItem("sub-1", "Explorer", "claude", DateTimeOffset.UtcNow));
        tray.BackgroundShells.Add(new AwBackgroundShellItem(
            "sh-1",
            "npm run dev",
            "Running",
            IsRunning: true,
            Logs: [new AwBackgroundShellLogLine("Ready on :5173", "12:00:01", "success")],
            Port: 5173,
            UnreadCount: 2));

        var view = new AwActivityTrayView
        {
            State = tray,
            OnStopSubagent = _ => stopped = true,
        };
        using var mounted = session.MountNode(view, new Size(760, 320));
        session.PumpFrames(2);

        var stopBtn = FindBySlot(mounted.Root.RootElement, "activity-subagent-stop");
        Assert.NotNull(stopBtn);
        ClickElement(mounted, stopBtn!);
        Assert.True(stopped);

        var shellRow = FindBySlot(mounted.Root.RootElement, "activity-shell-row");
        Assert.NotNull(shellRow);
        ClickElement(mounted, shellRow!);
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "activity-shell-logs"));
    }

    [Fact]
    public void Approval_cards_support_plan_markdown_dynamic_options_and_question_decline()
    {
        using var session = AwTestApp.Fresh();

        var expanded = false;
        var pickedOption = string.Empty;
        var declined = false;

        var planItem = new AwTimelineMessageItem
        {
            Id = "ap-plan",
            Kind = AwTimelineItemKind.Approval,
            Approval = new AwApprovalCardState
            {
                Id = "plan-1",
                Kind = AwApprovalKind.Plan,
                Title = "Refactor Plan",
                PlanMarkdown = "## Steps\n1. Update models\n2. Add tests",
            },
        };
        var planView = new AwAgentTimelineMessageRow { Item = planItem, OnExpandPlan = _ => expanded = true };
        using var mountedPlan = session.MountNode(planView, new Size(760, 360));
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mountedPlan.Root.RootElement, "approval-plan-markdown"));
        var expandBtn = FindBySlot(mountedPlan.Root.RootElement, "approval-plan-expand");
        Assert.NotNull(expandBtn);
        ClickElement(mountedPlan, expandBtn!);
        Assert.True(expanded);

        var permApproval = new AwApprovalCardState
        {
            Id = "perm-1",
            Kind = AwApprovalKind.ToolPermission,
            Title = "Run command",
            WarningMessage = "Modifies git history",
            ForwardedChannelNotice = "Sent from Slack",
            OnSelectActionOption = (c, id) =>
            {
                pickedOption = id;
                c.IsResolved = true;
                c.ResolutionText = "Allow once";
            },
        };
        permApproval.ActionOptions.Add(new AwApprovalActionOption("allow_once", "Allow once", "primary"));
        var permItem = new AwTimelineMessageItem { Id = "ap-perm", Kind = AwTimelineItemKind.Approval, Approval = permApproval };
        using var mountedPerm = session.MountNode(new AwAgentTimelineMessageRow { Item = permItem }, new Size(760, 260));
        session.PumpFrames(2);
        var permCollapse = Assert.IsType<Element>(FindBySlot(mountedPerm.Root.RootElement, "approval-body-collapse"));
        Assert.Equal("true", permCollapse.GetAttribute("data-expanded"));
        Assert.Equal("1", permCollapse.GetAttribute("data-collapse-progress"));
        Assert.NotNull(FindBySlot(mountedPerm.Root.RootElement, "approval-warning-message"));
        Assert.NotNull(FindBySlot(mountedPerm.Root.RootElement, "approval-forwarded-notice"));
        var dynOpt = FindBySlot(mountedPerm.Root.RootElement, "approval-dynamic-option");
        Assert.NotNull(dynOpt);
        ClickElement(mountedPerm, dynOpt!);
        session.PumpFrames(2);
        Assert.Equal("allow_once", pickedOption);
        Assert.True(permApproval.IsResolved);
        // Once resolved, the entire ToolPermission strip collapses away (no leftover header bar).
        permCollapse = Assert.IsType<Element>(FindBySlot(mountedPerm.Root.RootElement, "approval-body-collapse"));
        Assert.Equal("false", permCollapse.GetAttribute("data-expanded"));
        Assert.Equal("0", permCollapse.GetAttribute("data-collapse-progress"));
        Assert.Null(FindBySlot(mountedPerm.Root.RootElement, "timeline-approval-card"));

        var qApproval = new AwApprovalCardState
        {
            Id = "q-1",
            Kind = AwApprovalKind.UserInput,
            Title = "Pick target",
            OnDecline = _ => declined = true,
        };
        var qState = new AwApprovalQuestionState { Id = "q1", Prompt = "Which OS?" };
        qState.Options.Add(new AwChoiceItem("mac", "macOS", "Apple Silicon build"));
        qApproval.Questions.Add(qState);
        var qItem = new AwTimelineMessageItem { Id = "ap-q", Kind = AwTimelineItemKind.Approval, Approval = qApproval };
        using var mountedQ = session.MountNode(new AwAgentTimelineMessageRow { Item = qItem }, new Size(760, 260));
        session.PumpFrames(2);
        var declineBtn = FindBySlot(mountedQ.Root.RootElement, "approval-question-decline");
        Assert.NotNull(declineBtn);
        ClickElement(mountedQ, declineBtn!);
        Assert.True(declined);
    }

    [Fact]
    public void Timeline_search_load_earlier_sidequest_and_remote_worktree_strip_render()
    {
        using var session = AwTestApp.Fresh();

        var tab = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            VisibleTailCount = 2,
            IsSearchBarOpen = true,
            SearchQuery = "match",
        };
        tab.Messages.Add(new AwTimelineMessageItem { Id = "m1", Kind = AwTimelineItemKind.User, Text = "old match" });
        tab.Messages.Add(new AwTimelineMessageItem { Id = "m2", Kind = AwTimelineItemKind.Assistant, MarkdownText = "middle" });
        tab.Messages.Add(new AwTimelineMessageItem { Id = "m3", Kind = AwTimelineItemKind.User, Text = "latest match" });

        var sideQuestText = string.Empty;
        var timelineView = new AwAgentTimelineView
        {
            State = tab,
            PendingSelectionQuote = "quoted snippet",
            OnSideQuest = t => sideQuestText = t,
        };
        using var mountedTl = session.MountNode(timelineView, new Size(760, 420));
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mountedTl.Root.RootElement, "agent-timeline-search-bar"));
        Assert.NotNull(FindBySlot(mountedTl.Root.RootElement, "agent-timeline-load-earlier"));
        var sqBtn = FindBySlot(mountedTl.Root.RootElement, "agent-timeline-sidequest-btn");
        Assert.NotNull(sqBtn);
        ClickElement(mountedTl, sqBtn!);
        Assert.Equal("quoted snippet", sideQuestText);

        var remote = new AwRemoteAgentGuiTabState
        {
            HostName = "BuildBox",
            IsTeamReadOnlyViewer = true,
            HasDeviceWorkspace = true,
            WorkspaceBranch = "feat/parity",
            WorkspaceBaseRef = "main",
            HasTunnelBadge = true,
            WorkspaceSyncStatus = "Synced",
            ErrorBanner = "Network timeout",
        };
        using var mountedRemote = session.MountNode(new AwRemoteAgentGuiTabView { State = remote }, new Size(920, 620));
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mountedRemote.Root.RootElement, "remote-worktree-strip"));
        Assert.NotNull(FindBySlot(mountedRemote.Root.RootElement, "remote-error-banner"));
    }

    [Fact]
    public void EnginePicker_preview_guard_carry_context_and_Header_export_popover_render()
    {
        using var session = AwTestApp.Fresh();

        var epState = new AwEnginePickerState
        {
            IsRefreshing = true,
            ShowPreviewHeader = true,
            PreviewAgentName = "Codex CLI",
            ShowActiveRunGuard = true,
            ShowCarryContext = true,
            ShowProviderLock = true,
            ProviderLockText = "Locked by workspace policy",
        };
        using var mountedEp = session.MountNode(new AwEnginePickerView { State = epState }, new Size(420, 460));
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mountedEp.Root.RootElement, "engine-picker-preview-banner"));
        Assert.NotNull(FindBySlot(mountedEp.Root.RootElement, "engine-picker-active-guard"));
        Assert.NotNull(FindBySlot(mountedEp.Root.RootElement, "engine-picker-carry-context"));
        Assert.NotNull(FindBySlot(mountedEp.Root.RootElement, "engine-picker-provider-lock"));

        var headerState = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude", CanLogout = true };
        var headerView = new AwAgentConversationHeaderView
        {
            State = headerState,
            OnExportConversation = () => { },
            OnClearTimeline = () => { },
            OnLogout = () => { },
        };
        using var mountedHeader = session.MountNode(headerView, new Size(920, 260));
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mountedHeader.Root.RootElement, "agent-header-clear"));
        Assert.NotNull(FindBySlot(mountedHeader.Root.RootElement, "agent-header-logout"));
        Assert.NotNull(FindBySlot(mountedHeader.Root.RootElement, "agent-header-search"));
        var exportBtn = FindBySlot(mountedHeader.Root.RootElement, "agent-header-export");
        Assert.NotNull(exportBtn);
        ClickElement(mountedHeader, exportBtn!);
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mountedHeader.Root.RootElement, "agent-header-export-popover"));
    }

    [Fact]
    public void SteppedPillSlider_and_PermissionSegmentedPanel_update_selection_and_afterburner_state()
    {
        using var session = AwTestApp.Fresh();

        var selectedStep = -1;
        var slider = new AwSteppedPillSlider
        {
            Labels = ["Low", "Medium", "High", "Max"],
            SelectedIndex = 1,
            EnableMaxAfterburner = true,
            SelectedIndexChanged = i => selectedStep = i,
        };

        using var mountedSlider = session.MountNode(slider, new Size(320, 120));
        var track = FindBySlot(mountedSlider.Root.RootElement, "stepped-slider-track");
        Assert.NotNull(track);
        Assert.Equal("false", track!.GetAttribute("data-afterburner"));

        slider.SelectStep(3);
        session.PumpFrames(2);
        Assert.Equal(3, selectedStep);
        Assert.True(slider.IsAtMaxStep);
        track = FindBySlot(mountedSlider.Root.RootElement, "stepped-slider-track");
        Assert.Equal("true", track!.GetAttribute("data-afterburner"));

        var selectedPerm = string.Empty;
        var permPanel = new AwPermissionSegmentedPanel
        {
            Stops =
            [
                new("default", "Default", "Ask before edits"),
                new("bypassPermissions", "Full Access", "Skip prompts", IsDanger: true),
            ],
            SelectedId = "default",
            SelectedIdChanged = id => selectedPerm = id,
        };

        using var mountedPerm = session.MountNode(permPanel, new Size(320, 140));
        permPanel.SelectStop("bypassPermissions");
        session.PumpFrames(2);
        Assert.Equal("bypassPermissions", selectedPerm);
        var panelEl = FindBySlot(mountedPerm.Root.RootElement, "permission-segmented-panel");
        Assert.Equal("bypassPermissions", panelEl!.GetAttribute("data-selected"));
    }

    [Fact]
    public void TerminalTabView_and_AccountLoginTerminalView_mount_terminal_search_bar_and_bracketed_paste()
    {
        using var session = AwTestApp.Fresh();

        var termState = new AwTerminalTabState
        {
            Title = "zsh",
            IsRunning = true,
            IsSandboxed = true,
            SandboxBadgeText = "Docker",
            HasWorkspaceContext = true,
            WorkspaceBranch = "collab/agy-6426",
            WorkspaceShortPath = "~/Octopus",
            TaskKey = "#3287",
            TaskTitle = "Wave 2 W6",
        };
        termState.SandboxPorts.Add(new AwSandboxPortPill(":5173", "http://localhost:5173"));

        var pasted = string.Empty;
        var cleared = false;
        var splitCalled = false;

        var tabView = new AwTerminalTabView
        {
            State = termState,
            OnPasteRequested = text => pasted = text,
            OnClearRequested = () => cleared = true,
            OnSplitRightRequested = () => splitCalled = true,
        };

        using var mountedTerm = session.MountNode(tabView, new Size(920, 540));

        Assert.NotNull(FindBySlot(mountedTerm.Root.RootElement, "terminal-tab-view"));
        Assert.NotNull(FindBySlot(mountedTerm.Root.RootElement, "terminal-sandbox-badge"));
        Assert.NotNull(FindBySlot(mountedTerm.Root.RootElement, "terminal-branch-badge"));
        Assert.Null(FindBySlot(mountedTerm.Root.RootElement, "terminal-search-bar"));

        // Open search bar and update query
        tabView.OpenSearch();
        termState.SearchQuery = "octopus";
        termState.SearchTotal = 3;
        termState.SearchPosition = 1;
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(mountedTerm.Root.RootElement, "terminal-search-bar"));
        Assert.NotNull(FindBySlot(mountedTerm.Root.RootElement, "terminal-search-count"));

        tabView.CloseSearch();
        session.PumpFrames(2);
        Assert.Null(FindBySlot(mountedTerm.Root.RootElement, "terminal-search-bar"));

        tabView.PasteText("echo hi");
        tabView.ClearScreen();
        tabView.OnSplitRightRequested?.Invoke();
        Assert.Equal("echo hi", pasted);
        Assert.True(cleared);
        Assert.True(splitCalled);

        // AccountLoginTerminalView + PickAuthUrl + bracketed paste button
        var pickedUrl = AwAccountLoginTerminalView.PickAuthUrl(
        [
            "http://127.0.0.1:1455/callback",
            "http://localhost:8080/auth",
            "https://auth.example.com/device?code=ABCD",
        ]);
        Assert.Equal("https://auth.example.com/device?code=ABCD", pickedUrl);

        var loginState = new AwAccountLoginTerminalState
        {
            DetectedAuthUrl = pickedUrl,
        };
        var loginPasted = string.Empty;
        var loginView = new AwAccountLoginTerminalView
        {
            State = loginState,
            OnBracketedPaste = text => loginPasted = text,
        };

        using var mountedLogin = session.MountNode(loginView, new Size(760, 480));
        Assert.NotNull(FindBySlot(mountedLogin.Root.RootElement, "account-login-terminal-view"));
        Assert.NotNull(FindBySlot(mountedLogin.Root.RootElement, "account-login-open-link"));
        Assert.NotNull(FindBySlot(mountedLogin.Root.RootElement, "account-login-paste-terminal"));
        Assert.NotNull(FindBySlot(mountedLogin.Root.RootElement, "account-login-copy-link"));

        loginView.PasteToTerminal("ABCD-1234");
        Assert.Equal("ABCD-1234", loginPasted);
    }

    private static Element? FindBySlot(Element root, string slotName)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slotName, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slotName) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllBySlot(Element root, string slotName)
    {
        var results = new List<Element>();
        CollectBySlot(root, slotName, results);
        return results;
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        ClickPoint(handle, new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f)));
    }

    private static void ClickPoint(AwMountedNodeHandle handle, Point point)
    {
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }

    private static void CollectBySlot(Element current, string slotName, List<Element> results)
    {
        if (string.Equals(current.GetAttribute("data-slot"), slotName, StringComparison.Ordinal))
        {
            results.Add(current);
        }

        foreach (var child in current.Children)
        {
            CollectBySlot(child, slotName, results);
        }
    }

    [Fact]
    public void Dock_tab_shows_loading_done_and_attention_activity_from_ItemActivityService()
    {
        using var session = AwTestApp.Fresh();
        var activity = new StubActivityService();
        var project = new Project { Id = "proj-1", Name = "Octopus", Path = "/tmp/octopus" };
        var item = new ProjectItem { Id = "agent-1", Kind = ProjectItemKind.Agent, Title = "Antigravity CLI", AgentId = "antigravity" };
        project.Items.Add(item);

        var registry = new AwTabContentRegistry((_, i) => new AwTabContentHandle(i.Id, i.Kind, new Div()));
        using var dock = new AwProjectDockController(project, registry, activityService: activity);
        dock.OpenItem(item, activate: true);

        var workspaceView = new AwWorkspaceView { ProjectDock = dock, HasProject = true };
        using var mounted = session.MountNode(workspaceView, new Size(920, 480));
        session.PumpFrames(2);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "dock-tab-activity"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "dock-tab-icon"));

        activity.ReportStatus(item.Id, ItemActivity.Working);
        session.PumpFrames(2);
        var workingEl = FindBySlot(mounted.Root.RootElement, "dock-tab-activity");
        Assert.NotNull(workingEl);
        Assert.Equal("running", workingEl!.GetAttribute("data-activity"));

        activity.ReportStatus(item.Id, ItemActivity.Done);
        session.PumpFrames(2);
        var doneEl = FindBySlot(mounted.Root.RootElement, "dock-tab-activity");
        Assert.NotNull(doneEl);
        Assert.Equal("done", doneEl!.GetAttribute("data-activity"));

        activity.ReportStatus(item.Id, ItemActivity.Waiting);
        session.PumpFrames(2);
        var waitingEl = FindBySlot(mounted.Root.RootElement, "dock-tab-activity");
        Assert.NotNull(waitingEl);
        Assert.Equal("attention", waitingEl!.GetAttribute("data-activity"));

        activity.ReportStatus(item.Id, ItemActivity.Idle);
        session.PumpFrames(2);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "dock-tab-activity"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "dock-tab-icon"));
    }

    [Fact]
    public void Usage_popover_anchors_beneath_context_meter_and_queue_tray_renders_visible_rows()
    {
        using var session = AwTestApp.Fresh();

        var tabState = new AwAgentGuiTabState
        {
            AgentId = "antigravity",
            AgentName = "Antigravity CLI",
            StatusText = "运行中…",
            IsBusy = true,
            ContextUsedTokens = 99_000,
            ContextWindowTokens = 1_050_000,
        };
        tabState.ContextUsageLabel = "9%";
        tabState.ContextUsagePercent = 9.0;

        var headerView = new AwAgentConversationHeaderView
        {
            State = tabState,
            OnOpenHistory = () => { },
            OnExportConversation = () => { },
            OnClearTimeline = () => { },
            OnCopyConversation = () => { },
            OnOpenCollab = () => { },
            OnForkSession = () => { },
            OnOpenPlan = () => { },
            OnNewSession = () => { },
            OnDetachSession = () => { },
            OnContinueInTerminal = () => { },
        };

        using var mountedHeader = session.MountNode(headerView, new Size(920, 420));
        session.PumpFrames(2);

        var headerEl = Assert.IsType<Element>(FindBySlot(mountedHeader.Root.RootElement, "agent-conversation-header"));
        var meterEl = Assert.IsType<Element>(FindBySlot(mountedHeader.Root.RootElement, "agent-header-context-meter"));
        ClickElement(mountedHeader, meterEl);
        session.PumpFrames(2);

        var popoverEl = Assert.IsType<Element>(FindBySlot(mountedHeader.Root.RootElement, "agent-usage-details-popover"));
        var headerRect = headerEl.GetBoundingRect();
        var meterRect = meterEl.GetBoundingRect();
        var popoverRect = popoverEl.GetBoundingRect();
        var meterCenterX = meterRect.X + (meterRect.Width * 0.5f);
        var popoverCenterX = popoverRect.X + (popoverRect.Width * 0.5f);
        Assert.True(
            Math.Abs(popoverCenterX - meterCenterX) < 120f,
            $"Expected usage popover center ({popoverCenterX}) near meter center ({meterCenterX}) within header width {headerRect.Width}.");

        // Queued prompts tray renders visible non-collapsed row items (no blank white box).
        var queueState = new AwQueuedPromptsState();
        queueState.Enqueue(new AwComposerSendPayload("Follow-up prompt", [], "default", null, "m", "default", 1, false, false));
        var trayView = new AwAgentQueuedPromptsTrayView { State = queueState };
        using var mountedTray = session.MountNode(trayView, new Size(760, 240));
        session.PumpFrames(2);

        var rowEl = Assert.IsType<Element>(FindBySlot(mountedTray.Root.RootElement, "queue-item-row"));
        var rowRect = rowEl.GetBoundingRect();
        Assert.True(rowRect.Height >= 18f, $"Expected queued prompt row height >= 18px, got {rowRect.Height}.");
    }

    [Fact]
    public void Pasted_image_inserts_localized_hash_placeholder_and_removes_on_chip_delete()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        // Valid 1x1 transparent PNG
        byte[] tinyPng =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
            0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
            0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
            0x42, 0x60, 0x82,
        ];

        var composerState = new AwComposerState
        {
            SupportsImageAttachments = true,
            InputText = "看看",
        };
        var composer = new AwAgentComposerView
        {
            State = composerState,
            ReadClipboardImageAsync = () => Task.FromResult<Bitmap?>(PngCodec.Decode(tinyPng)),
        };

        using var mounted = session.MountNode(composer, new Size(720, 260));
        session.PumpFrames(2);

        var inputHost = Assert.IsType<Element>(FindBySlot(mounted.Root.RootElement, "composer-input-host"));
        ClickElement(mounted, inputHost);
        session.PumpFrames(1);

        var pasteMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        mounted.Window.TypeKey(PhysicalKey.KeyV, pasteMod);
        session.PumpFrames(2);

        Assert.Single(composerState.Attachments);
        var firstChip = composerState.Attachments[0];
        Assert.Equal("图1", firstChip.Label);
        Assert.Contains("#图1", composerState.InputText, StringComparison.Ordinal);

        // Focus must stay on the composer textarea immediately after pasting an image,
        // and typing should continue right after the inserted #图1 token without re-clicking.
        var inputEl = Assert.IsType<InputElement>(mounted.Root.FocusManager.FocusedElement);
        Assert.True(inputEl.IsFocused);
        mounted.Window.TypeText("说明");
        session.PumpFrames(1);
        Assert.Contains("#图1 说明", composerState.InputText, StringComparison.Ordinal);

        // Paste a second image -> #图2
        mounted.Window.TypeKey(PhysicalKey.KeyV, pasteMod);
        session.PumpFrames(2);

        Assert.Equal(2, composerState.Attachments.Count);
        Assert.Equal("图2", composerState.Attachments[1].Label);
        Assert.Contains("#图2", composerState.InputText, StringComparison.Ordinal);
        Assert.Same(inputEl, mounted.Root.FocusManager.FocusedElement);
        Assert.True(inputEl.IsFocused);

        // Removing the first image chip removes #图1 from InputText while preserving #图2
        // and restores focus back to the composer textarea.
        var removeButtons = FindAllBySlot(mounted.Root.RootElement, "attachment-thumb-remove");
        Assert.Equal(2, removeButtons.Count);
        ClickElement(mounted, removeButtons[0]);
        session.PumpFrames(2);

        Assert.Single(composerState.Attachments);
        Assert.DoesNotContain("#图1", composerState.InputText, StringComparison.Ordinal);
        Assert.Contains("#图2", composerState.InputText, StringComparison.Ordinal);
        Assert.Same(inputEl, mounted.Root.FocusManager.FocusedElement);
        Assert.True(inputEl.IsFocused);
    }

    [Fact]
    public void Pasted_image_async_clipboard_preserves_composer_focus_and_does_not_double_paste()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        byte[] tinyPng =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
            0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
            0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
            0x42, 0x60, 0x82,
        ];

        var pendingBitmap = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCount = 0;
        var composerState = new AwComposerState
        {
            SupportsImageAttachments = true,
            InputText = "看看",
        };
        var composer = new AwAgentComposerView
        {
            State = composerState,
            ReadClipboardImageAsync = () =>
            {
                readCount++;
                return pendingBitmap.Task;
            },
        };

        using var mounted = session.MountNode(composer, new Size(720, 260));
        session.PumpFrames(2);

        var inputHost = Assert.IsType<Element>(FindBySlot(mounted.Root.RootElement, "composer-input-host"));
        ClickElement(mounted, inputHost);
        session.PumpFrames(1);
        var inputEl = Assert.IsType<InputElement>(mounted.Root.FocusManager.FocusedElement);

        var pasteMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        mounted.Window.TypeKey(PhysicalKey.KeyV, pasteMod);
        session.PumpFrames(1);

        Assert.Equal(1, readCount);
        pendingBitmap.SetResult(PngCodec.Decode(tinyPng));
        Thread.Sleep(30);
        session.PumpFrames(3);

        Assert.Single(composerState.Attachments);
        Assert.Contains("#图1", composerState.InputText, StringComparison.Ordinal);
        Assert.Same(inputEl, mounted.Root.FocusManager.FocusedElement);
        Assert.True(inputEl.IsFocused);

        mounted.Window.TypeText("后续");
        session.PumpFrames(1);
        Assert.Contains("#图1 后续", composerState.InputText, StringComparison.Ordinal);
    }

    [Fact]
    public void Normal_local_terminal_hides_context_header_bar()
    {
        using var session = AwTestApp.Fresh();
        var localState = new AwTerminalTabState { Title = "终端" };
        Assert.False(localState.HasContextBar);

        var view = new AwTerminalTabView { State = localState };
        using var mounted = session.MountNode(view, new Size(800, 480));
        session.PumpFrames(2);

        Assert.Null(FindBySlot(mounted.Root.RootElement, "terminal-header"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "terminal-body-host"));
    }

    [Fact]
    public async Task AcpSessionController_keeps_connecting_status_until_transport_start_completes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var activity = new StubActivityService();
        var startGate = new TaskCompletionSource<AcpSessionStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transportFactory = new GatedTransportFactory(startGate.Task);

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = "/tmp/demo",
        };
        await using var controller = new AwAcpSessionController(
            state,
            transportFactory,
            itemId: "agent-start-1",
            activityService: activity);

        var startTask = controller.EnsureStartedAsync(cancellationToken: ct);
        await transportFactory.StartedCalling.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.True(state.IsConnecting);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiStatusConnecting), state.StatusText);
        Assert.Equal(ItemActivity.Working, activity.Of("agent-start-1"));

        startGate.SetResult(new AcpSessionStartResult
        {
            SessionId = "sess-1",
            Kind = "new",
        });

        await startTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.False(state.IsConnecting);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady), state.StatusText);
        Assert.Equal(ItemActivity.Idle, activity.Of("agent-start-1"));
    }

    [Fact]
    public void Mention_picker_two_level_root_drilldown_device_grouping_and_global_search_match_reference()
    {
        using var session = AwTestApp.Fresh();

        var picker = new AwMentionPickerState();
        picker.AllItems.Add(new AwMentionRow("s-idle", "Idle Task", "@Idle Task", AwMentionCategory.Sessions, Subtitle: "gui · idle", AgentId: "codex", IsRunning: false));
        picker.AllItems.Add(new AwMentionRow("s-run", "Active Build", "@Active Build", AwMentionCategory.Sessions, Subtitle: "main · running", AgentId: "claude", IsRunning: true));
        picker.AllItems.Add(new AwMentionRow("s-third", "Third Session", "@Third Session", AwMentionCategory.Sessions, Subtitle: "gui · idle", AgentId: "claude", IsRunning: false));
        picker.AllItems.Add(new AwMentionRow("agent:claude", "Claude Code", "@claude", AwMentionCategory.Agents, Subtitle: "ACP", AgentId: "claude"));
        picker.AllItems.Add(new AwMentionRow("agent:codex", "Codex", "@codex", AwMentionCategory.Agents, Subtitle: "ACP", AgentId: "codex"));
        picker.AllItems.Add(new AwMentionRow("dev1:claude", "MacMini/Claude Code", "@dev1:claude", AwMentionCategory.Devices, Subtitle: "MacMini", AgentId: "claude"));
        picker.AllItems.Add(new AwMentionRow("dev1:codex", "MacMini/Codex", "@dev1:codex", AwMentionCategory.Devices, Subtitle: "MacMini", AgentId: "codex"));
        picker.AllItems.Add(new AwMentionRow("dev2:agy", "LinuxBox/Antigravity CLI", "@dev2:agy", AwMentionCategory.Devices, Subtitle: "LinuxBox", AgentId: "agy"));
        picker.AllItems.Add(new AwMentionRow("file:src/App.cs", "App.cs", "@src/App.cs", AwMentionCategory.Files, Subtitle: "src", FileIconKey: "csharp"));
        picker.AllItems.Add(new AwMentionRow("file:src/Program.cs", "Program.cs", "@src/Program.cs", AwMentionCategory.Files, Subtitle: "src", FileIconKey: "csharp"));
        picker.AllItems.Add(new AwMentionRow("file:docs/README.md", "README.md", "@docs/README.md", AwMentionCategory.Files, Subtitle: "docs", FileIconKey: "markdown"));
        picker.AllItems.Add(new AwMentionRow("skill:review", "PR Review", "@review", AwMentionCategory.Plugins, Subtitle: "Code review skill", BadgeText: "Skill"));

        picker.OpenMention(string.Empty);

        // 1. Root mode: Suggested (up to 2 sessions running-first + 2 files, with semantic badges) + 5 Browse categories.
        Assert.True(picker.IsRootMode);
        var rootRows = picker.DisplayRows;
        var suggestedRows = rootRows.Where(static r => r.IsSuggestion).ToList();
        Assert.Equal(4, suggestedRows.Count);
        Assert.Equal("s-run", suggestedRows[0].Source?.Id);
        Assert.True(suggestedRows[0].ShowStatusDot);
        Assert.True(suggestedRows[0].IsStatusRunning);
        Assert.True(suggestedRows[0].HasBadge);
        Assert.Equal("s-idle", suggestedRows[1].Source?.Id);
        Assert.Equal("file:src/App.cs", suggestedRows[2].Source?.Id);
        Assert.True(suggestedRows[2].IsFileSubtitleMono);
        Assert.Equal("file:src/Program.cs", suggestedRows[3].Source?.Id);

        var categoryEntries = rootRows.Where(static r => r.IsCategoryEntry).ToList();
        Assert.Equal(
            [
                AwMentionCategory.Sessions,
                AwMentionCategory.Files,
                AwMentionCategory.Agents,
                AwMentionCategory.Devices,
                AwMentionCategory.Plugins,
            ],
            categoryEntries.Select(static c => c.Category).ToArray());

        // 2. Navigate across selectable rows (skipping section headers) onto Devices and drill in.
        Assert.Equal("s-run", picker.SelectedDisplayRow?.Source?.Id);
        for (var i = 0; i < 7; i++)
        {
            Assert.True(picker.MoveSelection(1));
        }

        Assert.True(picker.SelectedDisplayRow?.IsCategoryEntry);
        Assert.Equal(AwMentionCategory.Devices, picker.SelectedDisplayRow?.Category);
        Assert.True(picker.TryDrillIntoSelected());
        Assert.True(picker.IsInCategory);
        Assert.Equal(AwMentionCategory.Devices, picker.ActiveCategory);

        // 3. Devices Level 2 groups agents under device headers with "@Agent" titles and "New branch" subtitles.
        var deviceRows = picker.DisplayRows;
        var deviceHeaders = deviceRows.Where(static r => r.IsSectionHeader).Select(static r => r.Title).ToList();
        Assert.Equal(["MacMini", "LinuxBox"], deviceHeaders);
        var deviceSuggestions = deviceRows.Where(static r => r.IsSuggestion).ToList();
        Assert.Equal(3, deviceSuggestions.Count);
        Assert.Equal("@Claude Code", deviceSuggestions[0].Title);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.MentionPickerDeviceNewBranchShort), deviceSuggestions[0].Subtitle);
        Assert.False(deviceSuggestions[0].HasBadge);

        // 4. Going back restores Root mode and places selection back on the Devices category entry.
        Assert.True(picker.TryGoBack());
        Assert.True(picker.IsRootMode);
        Assert.True(picker.SelectedDisplayRow?.IsCategoryEntry);
        Assert.Equal(AwMentionCategory.Devices, picker.SelectedDisplayRow?.Category);

        // 5. Typing a query in Root switches to grouped Global Search in priority order without per-row badges.
        picker.OpenMention("a", preserveCategory: true);
        Assert.True(picker.IsSearchMode);
        var searchSections = picker.DisplayRows.Where(static r => r.IsSectionHeader).Select(static r => r.Category).ToList();
        Assert.Equal(
            [
                AwMentionCategory.Sessions,
                AwMentionCategory.Files,
                AwMentionCategory.Agents,
                AwMentionCategory.Devices,
            ],
            searchSections);
        Assert.All(picker.DisplayRows.Where(static r => r.IsSuggestion), static r => Assert.False(r.HasBadge));
    }

    [Fact]
    public void Mention_picker_empty_category_fallback_and_view_rendering()
    {
        using var session = AwTestApp.Fresh();

        var picker = new AwMentionPickerState();
        picker.AllItems.Add(new AwMentionRow("agent:codex", "Codex", "@codex", AwMentionCategory.Agents, Subtitle: "ACP", AgentId: "codex"));
        picker.AllItems.Add(new AwMentionRow("file:src/App.cs", "App.cs", "@src/App.cs", AwMentionCategory.Files, Subtitle: "src/App.cs", FileIconKey: ".cs"));

        var view = new AwMentionPickerView { State = picker };
        using var mounted = session.MountNode(view, new Size(720, 420));

        picker.OpenMention(string.Empty);
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "mention-picker-view"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "mention-picker-header"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "mention-picker-summary"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "mention-picker-section"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "mention-picker-footer"));
        Assert.Null(FindBySlot(mounted.Root.RootElement, "mention-picker-back"));

        // Drill into Files, then type "codex" while preserving category -> empty category state with Search All action.
        picker.EnterCategory(AwMentionCategory.Files);
        picker.OpenMention("codex", preserveCategory: true);
        session.PumpFrames(2);

        Assert.True(picker.IsInCategory);
        Assert.True(picker.ShowEmptyCategoryState);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "mention-picker-back"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "mention-picker-empty"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "mention-picker-search-all"));

        // Selecting highlighted in empty-category state searches all categories and reveals Codex.
        Assert.True(view.SelectHighlighted());
        session.PumpFrames(2);

        Assert.False(picker.IsInCategory);
        Assert.False(picker.ShowEmptyCategoryState);
        var match = Assert.Single(picker.DisplayRows, static r => r.IsSuggestion);
        Assert.Equal("agent:codex", match.Source?.Id);
    }

    [Fact]
    public void Mention_agents_only_include_enabled_and_available_installations()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var projects = new Octopus.App.Services.ProjectService(
            new Octopus.Storage.JsonProjectStore(session.Paths),
            new Octopus.App.Common.PathComparer(!OperatingSystem.IsLinux()),
            session.Settings);

        // Configure: claude installed & enabled, codex installed & disabled, gemini not installed but custom command & enabled.
        session.Settings.Update(s =>
        {
            s.Agents.Profiles["claude"] = new AgentProfile { Enabled = true };
            s.Agents.Profiles["codex"] = new AgentProfile { Enabled = false };
            s.Agents.Profiles["gemini"] = new AgentProfile { Enabled = true, Command = "/custom/bin/gemini" };
        });

        var scanner = new StubAgentScanner(
        [
            new AgentInstallation { AgentId = "claude", Path = "/usr/local/bin/claude" },
            new AgentInstallation { AgentId = "codex", Path = "/usr/local/bin/codex" },
        ]);

        var collab = new AwCollabBridge(
            projects,
            catalog,
            session.Settings,
            agentScanner: scanner,
            resolveDeviceAgents: hostId => hostId == "dev-1"
                ? [new Octopus.App.Collab.CollabAvailableAgentInfo("claude", "Claude Code", true, "gui", ["claude"])]
                : []);

        var available = collab.SearchMentionAgents();
        Assert.Contains(available, static a => a.AgentId == "claude");
        Assert.Contains(available, static a => a.AgentId == "gemini");
        Assert.DoesNotContain(available, static a => a.AgentId == "codex");
        Assert.DoesNotContain(available, static a => a.AgentId == "aider");

        // Remote device mentions only include agents reported by resolveDeviceAgents for that host.
        session.Settings.Update(s => s.Agents.Collab.Devices["dev-1"] = new CollabDeviceOptions { Mentionable = true });
        var rows = collab.BuildMentionSuggestions(callerItemId: string.Empty);
        var deviceRow = Assert.Single(rows, static r => r.Category == AwMentionCategory.Devices);
        Assert.Equal("claude", deviceRow.AgentId);
    }

    private sealed class StubAgentScanner(IReadOnlyList<AgentInstallation> installations) : IAgentScanner
    {
        public AgentScanResult Current { get; } = new()
        {
            ScannedAt = DateTimeOffset.UtcNow,
            Installations = [.. installations],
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

    private sealed class StubActivityService : IItemActivityService
    {
        private readonly Dictionary<string, ItemActivity> _states = new(StringComparer.Ordinal);

        public event EventHandler<string>? Changed;

        public event EventHandler<string>? TurnCancelled
        {
            add { }
            remove { }
        }

        public ItemActivity Of(string itemId) =>
            _states.TryGetValue(itemId, out var a) ? a : ItemActivity.Idle;

        public void ReportTitle(string itemId, string? title) { }

        public void ReportRemote(string itemId, ItemActivity activity) => ReportStatus(itemId, activity);

        public void ReportStatus(string itemId, ItemActivity activity)
        {
            _states[itemId] = activity;
            Changed?.Invoke(this, itemId);
        }

        public void MarkSeen(string itemId)
        {
            if (_states.TryGetValue(itemId, out var current) && current == ItemActivity.Done)
            {
                _states[itemId] = ItemActivity.Idle;
                Changed?.Invoke(this, itemId);
            }
        }

        public void ReportExit(string itemId) => ReportStatus(itemId, ItemActivity.Idle);
    }

    private sealed class GatedTransportFactory(Task<AcpSessionStartResult> startTask) : IAwAgentTransportFactory
    {
        public TaskCompletionSource<bool> StartedCalling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IAwAgentTransport Create(string agentId) => new GatedTransport(startTask, StartedCalling);
    }

    private sealed class GatedTransport(
        Task<AcpSessionStartResult> startTask,
        TaskCompletionSource<bool> startedCalling) : IAwAgentTransport
    {
        public string SourceLabel => "test";

        public int ProtocolVersion => 2;

        public bool IsConnected => startTask.IsCompletedSuccessfully;

        public string? SessionId => startTask.IsCompletedSuccessfully ? startTask.Result.SessionId : null;

        public AcpSessionModeState? Modes => null;

        public AcpSessionModelState? Models => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public event Action<AcpRuntimeEvent>? EventReceived
        {
            add { }
            remove { }
        }

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            startedCalling.TrySetResult(true);
            return startTask;
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

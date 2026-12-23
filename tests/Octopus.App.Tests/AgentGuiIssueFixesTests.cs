using System.Text;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using StreamMark.AwAUI;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AgentGuiIssueFixesTests
{
    [Fact]
    public void EditTurn_and_resend_while_idle_clears_edit_banner_and_state_immediately()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            WorkingDirectory = session.Paths.Root,
        };
        var userMsg = new AwTimelineMessageItem
        {
            Id = "msg-user-1",
            Kind = AwTimelineItemKind.User,
            Text = "Original message to edit",
        };
        var assistantMsg = new AwTimelineMessageItem
        {
            Id = "msg-assistant-1",
            Kind = AwTimelineItemKind.Assistant,
            MarkdownText = "Initial assistant reply.",
        };
        state.Messages.Add(userMsg);
        state.Messages.Add(assistantMsg);

        string? submittedTurnId = null;
        AwComposerSendPayload? submittedPayload = null;
        var enqueueCount = 0;

        // Deliberately do NOT clear editing state inside OnEditTurnSubmitted to mirror async controller dispatch.
        var tabView = new AwAgentGuiTabView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnEditTurnSubmitted = (turnId, payload) =>
            {
                submittedTurnId = turnId;
                submittedPayload = payload;
            },
            OnEnqueuePrompt = _ => enqueueCount++,
        };

        using var mounted = session.MountNode(tabView, new Size(960, 720));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        state.BeginEditUserTurn(userMsg.Id, userMsg.VisibleUserText);
        session.PumpFrames(2);

        Assert.True(state.IsEditingTurn);
        Assert.True(state.Composer.IsEditingTurn);
        Assert.True(userMsg.IsBeingEdited);
        Assert.NotNull(FindBySlot(root, "composer-edit-banner"));
        Assert.NotNull(FindBySlot(root, "composer-edit-preview"));

        state.Composer.InputText = "Edited message text";
        session.PumpFrames(2);

        var sendBtn = FindBySlot(root, "composer-send-btn");
        Assert.NotNull(sendBtn);
        ClickElement(mounted, sendBtn);
        session.PumpFrames(2);

        Assert.Equal(userMsg.Id, submittedTurnId);
        Assert.NotNull(submittedPayload);
        Assert.Equal("Edited message text", submittedPayload.Text);
        Assert.Equal(0, enqueueCount);
        Assert.False(state.IsEditingTurn);
        Assert.Null(state.EditingTurnId);
        Assert.Equal(string.Empty, state.EditingTurnPreview);
        Assert.False(state.Composer.IsEditingTurn);
        Assert.Null(state.Composer.EditingTurnId);
        Assert.Equal(string.Empty, state.Composer.EditingTurnPreview);
        Assert.Equal(string.Empty, state.Composer.InputText);
        Assert.False(userMsg.IsBeingEdited);
        Assert.Null(FindBySlot(root, "composer-edit-banner"));
    }

    [Fact]
    public void EditTurn_and_resend_while_busy_with_queued_prompt_submits_edit_and_clears_banner()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            WorkingDirectory = session.Paths.Root,
            IsBusy = true,
        };
        state.Composer.IsTurnActive = true;

        var userMsg = new AwTimelineMessageItem
        {
            Id = "msg-user-busy-1",
            Kind = AwTimelineItemKind.User,
            Text = "First prompt in busy session",
        };
        var assistantMsg = new AwTimelineMessageItem
        {
            Id = "msg-assistant-busy-1",
            Kind = AwTimelineItemKind.Assistant,
            MarkdownText = "Streaming response...",
            IsStreaming = true,
        };
        state.Messages.Add(userMsg);
        state.Messages.Add(assistantMsg);
        state.EnqueuePrompt(new AwComposerSendPayload(
            Text: "Queued follow-up prompt",
            Attachments: [],
            ModeId: "default",
            CustomAgentId: null,
            ModelId: "gpt-5.4",
            PermissionId: "default",
            EffortIndex: 1,
            FastMode: false,
            ThinkingEnabled: false));

        var submittedEdits = new List<(string TurnId, string Text)>();
        var enqueueCount = 0;

        var tabView = new AwAgentGuiTabView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnEditTurnSubmitted = (turnId, payload) => submittedEdits.Add((turnId, payload.Text)),
            OnEnqueuePrompt = _ => enqueueCount++,
        };

        using var mounted = session.MountNode(tabView, new Size(960, 720));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        // 1. Click Send button while busy + queued prompt + editing -> must submit edit, NOT enqueue, and clear banner.
        state.BeginEditUserTurn(userMsg.Id, userMsg.VisibleUserText);
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(root, "composer-edit-banner"));
        Assert.Null(FindBySlot(root, "composer-queue-btn"));

        state.Composer.InputText = "Updated while streaming";
        session.PumpFrames(2);

        var sendBtn = FindBySlot(root, "composer-send-btn");
        Assert.NotNull(sendBtn);
        ClickElement(mounted, sendBtn);
        session.PumpFrames(2);

        Assert.Single(submittedEdits);
        Assert.Equal((userMsg.Id, "Updated while streaming"), submittedEdits[0]);
        Assert.Equal(0, enqueueCount);
        Assert.False(state.IsEditingTurn);
        Assert.False(state.Composer.IsEditingTurn);
        Assert.Null(FindBySlot(root, "composer-edit-banner"));

        // 2. Press Enter while busy + editing -> must also submit edit, NOT enqueue, and clear banner.
        state.BeginEditUserTurn(userMsg.Id, userMsg.VisibleUserText);
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(root, "composer-edit-banner"));

        state.Composer.InputText = "Updated via Enter while streaming";
        tabView.FocusComposer(mounted.Root);
        session.PumpFrames(2);

        mounted.Window.TypeKey(PhysicalKey.Enter, KeyModifiers.None);
        session.PumpFrames(2);

        Assert.Equal(2, submittedEdits.Count);
        Assert.Equal((userMsg.Id, "Updated via Enter while streaming"), submittedEdits[1]);
        Assert.Equal(0, enqueueCount);
        Assert.False(state.IsEditingTurn);
        Assert.False(state.Composer.IsEditingTurn);
        Assert.Null(FindBySlot(root, "composer-edit-banner"));
    }

    [Fact]
    public void MultiQuestion_UserInput_card_renders_all_questions_and_options_visibly_and_submits()
    {
        using var session = AwTestApp.Fresh();

        IReadOnlyDictionary<string, IReadOnlyList<string>>? submittedAnswers = null;
        var card = new AwApprovalCardState
        {
            Id = "codex-elicit-multi-1",
            Kind = AwApprovalKind.UserInput,
            Title = "Which deployment target? (+1 more)",
            OnSubmitAnswers = (c, answers) =>
            {
                submittedAnswers = answers;
                c.IsResolved = true;
            },
        };

        var q1 = new AwApprovalQuestionState
        {
            Id = "target",
            Prompt = "Which deployment target?",
            MultiSelect = false,
            AllowFreeText = false,
        };
        q1.Options.Add(new AwChoiceItem("prod", "Production", "Deploy to production cluster"));
        q1.Options.Add(new AwChoiceItem("staging", "Staging", "Deploy to staging environment"));
        q1.Options.Add(new AwChoiceItem("None of the above", "None of the above", "Provide a different answer in the note field."));

        var q2 = new AwApprovalQuestionState
        {
            Id = "checks",
            Prompt = "Which verification steps should run?",
            MultiSelect = true,
            AllowFreeText = true,
        };
        q2.Options.Add(new AwChoiceItem("unit", "Unit tests", "Run fast unit test suite"));
        q2.Options.Add(new AwChoiceItem("smoke", "Smoke tests", "Run post-deploy smoke checks"));
        q2.Options.Add(new AwChoiceItem("canary", "Canary rollout", "Roll out to 10% traffic first"));

        card.Questions.Add(q1);
        card.Questions.Add(q2);

        var tabState = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            WorkingDirectory = session.Paths.Root,
        };
        tabState.Messages.Add(new AwTimelineMessageItem
        {
            Id = "msg-user-q",
            Kind = AwTimelineItemKind.User,
            Text = "Prepare deployment plan",
        });
        tabState.Messages.Add(new AwTimelineMessageItem
        {
            Id = "msg-approval-multi-q",
            Kind = AwTimelineItemKind.Approval,
            Approval = card,
        });

        var timelineView = new AwAgentTimelineView
        {
            State = tabState,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(timelineView, new Size(820, 760));
        session.PumpFrames(3);
        var root = mounted.Root.RootElement;

        var collapse = FindBySlot(root, "approval-body-collapse");
        Assert.NotNull(collapse);
        Assert.Equal("true", collapse.GetAttribute("data-expanded"));
        Assert.Equal("1", collapse.GetAttribute("data-collapse-progress"));

        var inputContainer = FindBySlot(root, "approval-user-input");
        Assert.NotNull(inputContainer);
        var inputRect = inputContainer.GetBoundingRect();
        Assert.True(inputRect.Width > 0 && inputRect.Height > 0);

        var questionItems = FindAllBySlot(root, "approval-question-item");
        Assert.Equal(2, questionItems.Count);
        foreach (var qEl in questionItems)
        {
            var rect = qEl.GetBoundingRect();
            Assert.True(rect.Width > 0 && rect.Height > 0);
        }

        var optionChips = FindAllBySlot(root, "approval-choice-chip");
        Assert.Equal(6, optionChips.Count);
        foreach (var chip in optionChips)
        {
            var rect = chip.GetBoundingRect();
            Assert.True(rect.Width > 0 && rect.Height > 0);
        }

        var renderedText = CollectText(inputContainer);
        Assert.Contains("Which deployment target?", renderedText, StringComparison.Ordinal);
        Assert.Contains("Which verification steps should run?", renderedText, StringComparison.Ordinal);
        Assert.Contains("Production", renderedText, StringComparison.Ordinal);
        Assert.Contains("Staging", renderedText, StringComparison.Ordinal);
        Assert.Contains("Unit tests", renderedText, StringComparison.Ordinal);
        Assert.Contains("Canary rollout", renderedText, StringComparison.Ordinal);

        // Select options across both questions and verify selection state updates in DOM.
        var stagingChip = optionChips.First(static c =>
            c.GetAttribute("data-question-id") == "target"
            && c.GetAttribute("data-option-id") == "staging");
        var unitChip = optionChips.First(static c =>
            c.GetAttribute("data-question-id") == "checks"
            && c.GetAttribute("data-option-id") == "unit");
        var smokeChip = optionChips.First(static c =>
            c.GetAttribute("data-question-id") == "checks"
            && c.GetAttribute("data-option-id") == "smoke");

        ClickElement(mounted, stagingChip);
        session.PumpFrames(2);
        ClickElement(mounted, unitChip);
        session.PumpFrames(2);
        ClickElement(mounted, smokeChip);
        session.PumpFrames(2);

        optionChips = FindAllBySlot(root, "approval-choice-chip");
        Assert.Equal("true", optionChips.First(static c => c.GetAttribute("data-option-id") == "staging").GetAttribute("data-selected"));
        Assert.Equal("true", optionChips.First(static c => c.GetAttribute("data-option-id") == "unit").GetAttribute("data-selected"));
        Assert.Equal("true", optionChips.First(static c => c.GetAttribute("data-option-id") == "smoke").GetAttribute("data-selected"));

        var actionsRow = FindBySlot(root, "approval-actions");
        Assert.NotNull(actionsRow);
        var submitButton = actionsRow.Children[0];
        ClickElement(mounted, submitButton);
        session.PumpFrames(2);

        Assert.NotNull(submittedAnswers);
        Assert.Equal(["staging"], submittedAnswers["target"]);
        Assert.Equal(["unit", "smoke"], submittedAnswers["checks"]);
        Assert.True(card.IsResolved);
    }

    [Fact]
    public void MultiQuestion_UserInput_card_rerenders_when_questions_or_options_are_added_after_mount()
    {
        using var session = AwTestApp.Fresh();

        var card = new AwApprovalCardState
        {
            Id = "dynamic-multi-q",
            Kind = AwApprovalKind.UserInput,
            Title = "Configure build (+1 more)",
        };
        var q1 = new AwApprovalQuestionState { Id = "os", Prompt = "Target OS", AllowFreeText = false };
        q1.Options.Add(new AwChoiceItem("win", "Windows"));
        card.Questions.Add(q1);

        var item = new AwTimelineMessageItem
        {
            Id = "msg-dyn-q",
            Kind = AwTimelineItemKind.Approval,
            Approval = card,
        };

        using var mounted = session.MountNode(new AwAgentTimelineMessageRow { Item = item }, new Size(760, 480));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        Assert.Single(FindAllBySlot(root, "approval-question-item"));
        Assert.Single(FindAllBySlot(root, "approval-choice-chip"));

        var q2 = new AwApprovalQuestionState { Id = "arch", Prompt = "Target Architecture", AllowFreeText = false };
        q2.Options.Add(new AwChoiceItem("x64", "x64"));
        q2.Options.Add(new AwChoiceItem("arm64", "ARM64"));
        card.Questions.Add(q2);
        session.PumpFrames(2);

        var questions = FindAllBySlot(root, "approval-question-item");
        var chips = FindAllBySlot(root, "approval-choice-chip");
        Assert.Equal(2, questions.Count);
        Assert.Equal(3, chips.Count);
        foreach (var chip in chips)
        {
            var rect = chip.GetBoundingRect();
            Assert.True(rect.Width > 0 && rect.Height > 0);
        }
    }

    [Fact]
    public void Long_markdown_fenced_code_block_stays_constrained_to_timeline_width()
    {
        using var session = AwTestApp.Fresh();

        var longLine = "const veryLongIdentifierName = \"" + new string('x', 220) + "\";";
        var markdown = "```ts\n" + longLine + "\n```\n";

        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            WorkingDirectory = session.Paths.Root,
        };
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "msg-long-code",
            Kind = AwTimelineItemKind.Assistant,
            MarkdownText = markdown,
        });

        var timelineView = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        const float viewportWidth = 560f;
        using var mounted = session.MountNode(timelineView, new Size(viewportWidth, 420));
        session.PumpFrames(3);

        var body = FindBySlot(mounted.Root.RootElement, "timeline-markdown-body");
        Assert.NotNull(body);
        var bodyRect = body.GetBoundingRect();
        Assert.True(bodyRect.Width > 0 && bodyRect.Width <= viewportWidth + 1f);
        Assert.True(bodyRect.Height > 0);

        var surfaces = FindAllDescendants<DrawingSurfaceElement>(body);
        var surface = surfaces[^1];
        var scrollHost = surface.Parent;
        Assert.NotNull(scrollHost);
        var hostRect = scrollHost.GetBoundingRect();
        var scroll = scrollHost.ScrollController;
        Assert.True(
            scroll.MaxOffset.X > 100,
            $"Expected horizontal scroll range > 100px, got {scroll.MaxOffset.X:F1} (vp={scroll.ViewportSize.Width:F1}, content={scroll.ContentSize.Width:F1}).");

        // 1. Horizontal mouse wheel / trackpad gesture over the fenced code block must scroll horizontally.
        var center = new Point(hostRect.X + (hostRect.Width * 0.5f), hostRect.Y + (hostRect.Height * 0.5f));
        var wheel = RawPointerEvent.CreateWheel(
            center,
            deltaX: -120f,
            deltaY: 0f,
            WheelDeltaMode.Pixel,
            precise: true,
            ScrollPhase.Began,
            ScrollPhase.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        mounted.Window.SendPointer(in wheel);
        session.PumpFrames(3);
        Assert.True(scroll.OffsetX > 0, $"Expected horizontal wheel to scroll OffsetX > 0, got {scroll.OffsetX:F1}");

        // 2. Dragging the horizontal scrollbar thumb at the bottom of the code block must scroll horizontally.
        scroll.JumpTo(0, 0);
        session.PumpFrames(2);
        var thumbY = hostRect.Y + hostRect.Height - 4f;
        var thumbStart = new Point(hostRect.X + 24f, thumbY);
        var thumbEnd = new Point(hostRect.X + 180f, thumbY);
        var hover = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            thumbStart,
            PointerButtons.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(40));
        mounted.Window.SendPointer(in hover);
        session.PumpFrames(2);
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            thumbStart,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(50));
        var move = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            thumbEnd,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(60));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            thumbEnd,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(70));
        mounted.Window.SendPointer(in down);
        mounted.Window.SendPointer(in move);
        mounted.Window.SendPointer(in up);
        session.PumpFrames(3);
        Assert.True(scroll.OffsetX > 100, $"Expected scrollbar drag to scroll OffsetX > 100, got {scroll.OffsetX:F1}");

        // 3. Classic scrollbar mode (Windows/Linux) must also drag horizontally cleanly.
        var renderPipeline = Assert.IsType<RenderPipeline>(mounted.Root.Pipeline);
        renderPipeline.ScrollbarStyle = ScrollbarStyle.Classic;
        scroll.JumpTo(0, 0);
        session.PumpFrames(2);
        var classicHostRect = scrollHost.GetBoundingRect();
        var classicThumbY = classicHostRect.Y + classicHostRect.Height - 5f;
        var classicStart = new Point(classicHostRect.X + 24f, classicThumbY);
        var classicEnd = new Point(classicHostRect.X + 180f, classicThumbY);
        var classicDown = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 2,
            classicStart,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(90));
        var classicMove = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 2,
            classicEnd,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(100));
        var classicUp = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 2,
            classicEnd,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(110));
        mounted.Window.SendPointer(in classicDown);
        mounted.Window.SendPointer(in classicMove);
        mounted.Window.SendPointer(in classicUp);
        session.PumpFrames(3);
        Assert.True(scroll.OffsetX > 100, $"Expected classic scrollbar drag to scroll OffsetX > 100, got {scroll.OffsetX:F1}");
    }

    [Fact]
    public void Streaming_markdown_fenced_code_block_supports_horizontal_scrollbar_in_agent_tab()
    {
        using var session = AwTestApp.Fresh();

        var longLine = "export const piHarnessVeryLongStreamingIdentifier = \"" + new string('a', 240) + "\";";
        using var stream = AwMarkdownServicesFactory.CreateStream(smooth: false);
        stream.Push("```ts\n");
        stream.Push(longLine);
        stream.Push("\n```\n");
        stream.Complete();

        var state = new AwAgentGuiTabState
        {
            AgentId = "pi",
            AgentName = "Pi",
            WorkingDirectory = session.Paths.Root,
        };
        var item = new AwTimelineMessageItem
        {
            Id = "msg-pi-stream-code",
            Kind = AwTimelineItemKind.Assistant,
            IsStreaming = false,
            MarkdownText = "```ts\n" + longLine + "\n```\n",
        };
        item.EnableSegments(startPreparing: false);
        var (segment, _) = item.BeginMarkdown("```ts\n" + longLine + "\n```\n");
        Assert.NotNull(segment);
        segment.Stream = stream;
        item.SealActiveMarkdown();
        state.Messages.Add(item);

        var tabView = new AwAgentGuiTabView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        const float viewportWidth = 600f;
        using var mounted = session.MountNode(tabView, new Size(viewportWidth, 460));
        session.PumpFrames(4);

        var body = FindBySlot(mounted.Root.RootElement, "timeline-markdown-body");
        Assert.NotNull(body);
        var bodyRect = body.GetBoundingRect();
        Assert.True(bodyRect.Width > 0 && bodyRect.Width <= viewportWidth + 1f);

        var surfaces = FindAllDescendants<DrawingSurfaceElement>(body);
        Assert.NotEmpty(surfaces);
        var scrollHost = surfaces[^1].Parent;
        Assert.NotNull(scrollHost);
        var scroll = scrollHost.ScrollController;
        Assert.True(
            scroll.MaxOffset.X > 100,
            $"Expected streaming fenced code block MaxOffset.X > 100, got {scroll.MaxOffset.X:F1}.");

        var hostRect = scrollHost.GetBoundingRect();
        var thumbY = hostRect.Y + hostRect.Height - 4f;
        var thumbStart = new Point(hostRect.X + 24f, thumbY);
        var thumbEnd = new Point(hostRect.X + 180f, thumbY);
        var hover = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            thumbStart,
            PointerButtons.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            thumbStart,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(30));
        var move = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            thumbEnd,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(40));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            thumbEnd,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(50));
        mounted.Window.SendPointer(in hover);
        session.PumpFrames(2);
        mounted.Window.SendPointer(in down);
        mounted.Window.SendPointer(in move);
        mounted.Window.SendPointer(in up);
        session.PumpFrames(3);
        Assert.True(scroll.OffsetX > 100, $"Expected streaming code block scrollbar drag OffsetX > 100, got {scroll.OffsetX:F1}");
    }

    private static List<TElement> FindAllDescendants<TElement>(Element root) where TElement : Element
    {
        var list = new List<TElement>();
        CollectDescendants(root, list);
        return list;
    }

    private static void CollectDescendants<TElement>(Element current, List<TElement> list) where TElement : Element
    {
        if (current is TElement match)
        {
            list.Add(match);
        }

        foreach (var child in current.Children)
        {
            CollectDescendants(child, list);
        }
    }

    [Fact]
    public void Streaming_assistant_markdown_does_not_show_stream_caret()
    {
        using var session = AwTestApp.Fresh();

        using var factoryStream = AwMarkdownServicesFactory.CreateStream();
        Assert.False(factoryStream.ShowCaret);
        Assert.False(factoryStream.State.ShowCaret);

        using var stream = new MarkdownStream { ShowCaret = true };
        stream.Push("Streaming reply without trailing caret.");

        var item = new AwTimelineMessageItem
        {
            Id = "msg-streaming-no-caret",
            Kind = AwTimelineItemKind.Assistant,
            IsStreaming = true,
            MarkdownText = "Streaming reply without trailing caret.",
            MarkdownStream = stream,
        };

        var row = new AwAgentTimelineMessageRow
        {
            Item = item,
            Services = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(row, new Size(720, 320));
        session.PumpFrames(3);

        var body = FindBySlot(mounted.Root.RootElement, "timeline-markdown-body");
        Assert.NotNull(body);

        var markdownView = FindDescendantOwner<MarkdownView>(body);
        Assert.NotNull(markdownView);
        var markdown = Assert.IsType<Markdown>(markdownView.ParentComponent);
        Assert.False(markdown.ShowStreamCaret);
        Assert.False(stream.ShowCaret);
        Assert.False(stream.State.ShowCaret);
    }

    [Fact]
    public void Streaming_markdown_file_link_context_menu_prefers_hovered_link_and_disables_inner_markdown_menu()
    {
        using var session = AwTestApp.Fresh();
        var workspace = Path.Combine(session.Paths.Root, "ws-409");
        Directory.CreateDirectory(workspace);
        var firstFile = Path.Combine(workspace, "readme.md");
        var secondFile = Path.Combine(workspace, "status.html");
        File.WriteAllText(firstFile, "# readme");
        File.WriteAllText(secondFile, "<html></html>");

        var secondFileUri = new Uri(secondFile).AbsoluteUri;
        using var stream = AwMarkdownServicesFactory.CreateStream(AwMarkdownServicesFactory.SharedTimeline, smooth: false);
        var markdownText = $"先看 [readme.md](readme.md)，再 [查看切换状态]({secondFileUri})";
        stream.Push(markdownText);

        var message = new AwTimelineMessageItem
        {
            Id = "msg-409",
            Kind = AwTimelineItemKind.Assistant,
            AuthorName = "Codex",
            MarkdownText = markdownText,
            MarkdownStream = stream,
            IsStreaming = true,
        };

        var row = new AwAgentTimelineMessageRow
        {
            Item = message,
            WorkingDirectory = workspace,
            LocalPathActionsEnabled = true,
        };
        using var mounted = session.MountNode(row, new Size(760, 260));
        session.PumpFrames(3);

        // Timeline rows disable StreamMark's built-in generic ContextMenu so the outer Octopus ContextMenu
        // surfaces file actions ("Reveal in folder" / "Copy path" / "Open file") when right-clicking a link (#409).
        var body = FindBySlot(mounted.Root.RootElement, "timeline-markdown-body");
        Assert.NotNull(body);
        var markdownView = FindDescendantOwner<MarkdownView>(body);
        Assert.NotNull(markdownView);
        var markdown = Assert.IsType<Markdown>(markdownView.ParentComponent);
        Assert.False(markdown.Services?.ContextMenu ?? true);

        // When hovering the second file link during streaming, context menu actions target that exact file,
        // and any active selection takes precedence for the Copy action.
        Octopus.Core.Common.FilePathReference? revealed = null;
        string? copied = null;
        var items = AwTimelinePathContextHelper.BuildContextMenuItems(
            messageText: markdownText,
            workingDirectory: workspace,
            localPathActionsEnabled: true,
            onCopyText: t => copied = t,
            onRevealPath: r => revealed = r,
            hoveredLinkUrl: secondFileUri,
            selectedText: "查看切换状态",
            allowTextScan: false);

        var copyItem = Assert.Single(items, static i => i.Id == "copy-message");
        copyItem.OnClick?.Invoke();
        Assert.Equal("查看切换状态", copied);

        var revealItem = Assert.Single(items, static i => i.Id == "reveal-path");
        revealItem.OnClick?.Invoke();
        Assert.NotNull(revealed);
        Assert.Equal(Path.GetFullPath(secondFile), Path.GetFullPath(revealed.Path));
        Assert.Contains(items, static i => i.Id == "copy-path" && i.Label.Contains("status.html", StringComparison.Ordinal));
        Assert.Contains(items, static i => i.Id == "open-path");
    }

    private static T? FindDescendantOwner<T>(Element root) where T : Component
    {
        for (var component = root.Owner; component is not null; component = component.ParentComponent)
        {
            if (component is T match)
            {
                return match;
            }
        }

        foreach (var child in root.Children)
        {
            if (FindDescendantOwner<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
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

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        AppendText(root, sb);
        return sb.ToString();
    }

    private static void AppendText(Element element, StringBuilder sb)
    {
        if (!string.IsNullOrEmpty(element.TextContent))
        {
            sb.AppendLine(element.TextContent);
        }

        foreach (var child in element.Children)
        {
            AppendText(child, sb);
        }
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var point = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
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
}

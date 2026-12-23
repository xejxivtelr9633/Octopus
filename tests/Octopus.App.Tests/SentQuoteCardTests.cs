using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SentQuoteCardTests
{
    [Fact]
    public void SplitQuotedPrompt_parses_formatted_quoted_blocks_and_plain_markdown_quotes()
    {
        var singleFormatted =
            "> [Quoted assistant]\n"
            + "> 议把 ControlPlane 里 octopus-cloud 租户的 CPU 配额适当调高一些。\n\n"
            + "帮我改高一点";

        var parsed = AwComposerState.SplitQuotedPrompt(singleFormatted);
        Assert.True(parsed.HasQuotes);
        Assert.True(parsed.HasBody);
        var quote = Assert.Single(parsed.Quotes);
        Assert.Equal("assistant", quote.SourceRole);
        Assert.Equal("议把 ControlPlane 里 octopus-cloud 租户的 CPU 配额适当调高一些。", quote.Text);
        Assert.Equal("帮我改高一点", parsed.Body);

        // Multiple quotes including multi-line blank quote separator and user role.
        var multiFormatted =
            "> [Quoted assistant]\n"
            + "> First paragraph\n"
            + ">\n"
            + "> Second paragraph\n\n"
            + "> [Quoted user]\n"
            + "> Prior question\n\n"
            + "Follow-up reply";

        var multi = AwComposerState.SplitQuotedPrompt(multiFormatted);
        Assert.Equal(2, multi.Quotes.Count);
        Assert.Equal("assistant", multi.Quotes[0].SourceRole);
        Assert.Equal("First paragraph\n\nSecond paragraph", multi.Quotes[0].Text);
        Assert.Equal("user", multi.Quotes[1].SourceRole);
        Assert.Equal("Prior question", multi.Quotes[1].Text);
        Assert.Equal("Follow-up reply", multi.Body);

        // Plain Markdown quote blocks (Avalonia / Mobile history format without [Quoted ...] header).
        var plain = "> Quoted from mobile\n> second line\n\nCheck this";
        var parsedPlain = AwComposerState.SplitQuotedPrompt(plain);
        var plainQuote = Assert.Single(parsedPlain.Quotes);
        Assert.Equal("selection", plainQuote.SourceRole);
        Assert.Equal("Quoted from mobile\nsecond line", plainQuote.Text);
        Assert.Equal("Check this", parsedPlain.Body);

        // Quote-only message (empty follow-up body).
        var quoteOnly = "> [Quoted assistant]\n> Only quoted excerpt";
        var parsedQuoteOnly = AwComposerState.SplitQuotedPrompt(quoteOnly);
        Assert.Single(parsedQuoteOnly.Quotes);
        Assert.False(parsedQuoteOnly.HasBody);
        Assert.Equal(string.Empty, parsedQuoteOnly.Body);

        // Non-leading blockquote must stay untouched inside Body.
        var nonLeading = "Please review this:\n\n> blockquote inside body";
        var parsedNonLeading = AwComposerState.SplitQuotedPrompt(nonLeading);
        Assert.False(parsedNonLeading.HasQuotes);
        Assert.Equal(nonLeading, parsedNonLeading.Body);

        // Wrapped message with internal context tags still strips wrappers before parsing quotes.
        var wrappedItem = new AwTimelineMessageItem
        {
            Id = "msg-wrapped",
            Kind = AwTimelineItemKind.User,
            Text = "<octopus-edited-context>\nPrior\n</octopus-edited-context>\n\n"
                + singleFormatted
                + "\n\n<octopus-mentions>\nmeta\n</octopus-mentions>",
        };
        Assert.True(wrappedItem.HasSentQuotes);
        Assert.Single(wrappedItem.EffectiveSentQuotes);
        Assert.Equal("议把 ControlPlane 里 octopus-cloud 租户的 CPU 配额适当调高一些。", wrappedItem.EffectiveSentQuotes[0].Text);
        Assert.Equal("帮我改高一点", wrappedItem.UserBodyText);
    }

    [Fact]
    public void TimelineRow_renders_sent_quote_in_dedicated_card_component_without_raw_quote_prefix_in_body()
    {
        using var session = AwTestApp.Fresh();
        var item = new AwTimelineMessageItem
        {
            Id = "msg-user-quoted",
            Kind = AwTimelineItemKind.User,
            AuthorName = "You",
            Text = "> [Quoted assistant]\n> 议把 ControlPlane 里 octopus-cloud 租户的 CPU 配额适当调高一些。\n\n帮我改高一点",
        };

        var row = new AwAgentTimelineMessageRow { Item = item };
        using var mounted = session.MountNode(row, new Size(760, 260));
        session.PumpFrames(2);

        var root = mounted.Root.RootElement;
        var quotesContainer = FindBySlot(root, "timeline-user-sent-quotes");
        Assert.NotNull(quotesContainer);

        var quoteCards = FindAllBySlot(root, "timeline-sent-quote-card");
        var card = Assert.Single(quoteCards);
        Assert.Equal("assistant", card.GetAttribute("data-source-role"));

        var quoteTextNode = FindBySlot(card, "timeline-sent-quote-text");
        Assert.NotNull(quoteTextNode);
        var renderedQuoteText = CollectText(quoteTextNode!);
        Assert.Equal("议把 ControlPlane 里 octopus-cloud 租户的 CPU 配额适当调高一些。", renderedQuoteText);
        Assert.DoesNotContain("[Quoted", renderedQuoteText, StringComparison.Ordinal);

        var bodyNode = FindBySlot(root, "timeline-user-body");
        Assert.NotNull(bodyNode);
        var renderedBodyText = CollectText(bodyNode!);
        Assert.Equal("帮我改高一点", renderedBodyText);
        Assert.DoesNotContain("[Quoted", renderedBodyText, StringComparison.Ordinal);
        Assert.DoesNotContain("ControlPlane", renderedBodyText, StringComparison.Ordinal);

        var bubble = FindBySlot(root, "timeline-user-message");
        Assert.NotNull(bubble);
        var bubbleRect = bubble!.GetBoundingRect();
        var cardRect = card.GetBoundingRect();
        var bodyRect = bodyNode!.GetBoundingRect();
        var quoteTextRect = quoteTextNode!.GetBoundingRect();
        Assert.True(cardRect.Width > 120f, $"Expected sent quote card width > 120, got {cardRect.Width}");
        Assert.True(cardRect.Height >= 24f, $"Expected sent quote card height >= 24, got {cardRect.Height}");
        Assert.True(quoteTextRect.Width > 100f, $"Expected sent quote text width > 100, got {quoteTextRect.Width}");
        Assert.True(bodyRect.Y >= cardRect.Y + cardRect.Height - 1f, $"Expected user body (Y={bodyRect.Y}) below quote card (Bottom={cardRect.Y + cardRect.Height})");
        Assert.True(bubbleRect.Width >= cardRect.Width, $"Expected bubble width ({bubbleRect.Width}) >= card width ({cardRect.Width})");
        Assert.True(bubbleRect.Width <= 668f, $"Expected bubble width ({bubbleRect.Width}) <= 668");
    }

    [Fact]
    public void TimelineRow_omits_empty_body_for_quote_only_turn_and_toggles_long_sent_quote_expansion()
    {
        using var session = AwTestApp.Fresh();
        var longQuote = "Line 1 of quote\nLine 2 of quote\nLine 3 of quote\nLine 4 hidden when collapsed\nLine 5 tail";
        var item = new AwTimelineMessageItem
        {
            Id = "msg-user-long-quote",
            Kind = AwTimelineItemKind.User,
            AuthorName = "You",
            Text = AwComposerState.FormatQuotedPrompt(
                [new AwQuoteChip("q-long", "assistant", longQuote)],
                string.Empty),
        };

        var row = new AwAgentTimelineMessageRow { Item = item };
        using var mounted = session.MountNode(row, new Size(760, 320));
        session.PumpFrames(2);

        var root = mounted.Root.RootElement;
        Assert.Null(FindBySlot(root, "timeline-user-body"));

        var card = FindBySlot(root, "timeline-sent-quote-card");
        Assert.NotNull(card);
        Assert.Equal("false", card!.GetAttribute("data-expanded"));

        var quoteTextNode = FindBySlot(card, "timeline-sent-quote-text");
        Assert.NotNull(quoteTextNode);
        var collapsedText = CollectText(quoteTextNode!);
        Assert.Contains("Line 1 of quote", collapsedText, StringComparison.Ordinal);
        Assert.DoesNotContain("Line 5 tail", collapsedText, StringComparison.Ordinal);

        var toggle = FindBySlot(card, "timeline-sent-quote-toggle");
        Assert.NotNull(toggle);
        ClickElement(mounted, toggle!);
        session.PumpFrames(2);

        card = FindBySlot(mounted.Root.RootElement, "timeline-sent-quote-card");
        Assert.NotNull(card);
        Assert.Equal("true", card!.GetAttribute("data-expanded"));
        var expandedText = CollectText(FindBySlot(card, "timeline-sent-quote-text")!);
        Assert.Contains("Line 5 tail", expandedText, StringComparison.Ordinal);

        toggle = FindBySlot(card, "timeline-sent-quote-toggle");
        Assert.NotNull(toggle);
        ClickElement(mounted, toggle!);
        session.PumpFrames(2);

        card = FindBySlot(mounted.Root.RootElement, "timeline-sent-quote-card");
        Assert.Equal("false", card!.GetAttribute("data-expanded"));
    }

    [Fact]
    public void Edit_and_reuse_quoted_user_turn_restore_clean_body_and_staged_quotes_in_composer()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.DataDirectory,
        };
        var userItem = new AwTimelineMessageItem
        {
            Id = "msg-user-1",
            Kind = AwTimelineItemKind.User,
            AuthorName = "You",
            Text = "> [Quoted assistant]\n> 议把 ControlPlane 里 octopus-cloud 租户的 CPU 配额适当调高一些。\n\n帮我改高一点",
        };
        state.Messages.Add(userItem);

        // Calling BeginEditUserTurn with VisibleUserText still cleanly separates body and quotes.
        state.BeginEditUserTurn(userItem.Id, userItem.VisibleUserText);
        Assert.True(state.IsEditingTurn);
        Assert.Equal("帮我改高一点", state.Composer.InputText);
        var stagedQuote = Assert.Single(state.Composer.Quotes);
        Assert.Equal("assistant", stagedQuote.SourceRole);
        Assert.Equal("议把 ControlPlane 里 octopus-cloud 租户的 CPU 配额适当调高一些。", stagedQuote.Text);
        state.CancelEditTurn();

        // Reuse via AwAgentGuiTabView also restores clean body and staged quotes.
        var tabView = new AwAgentGuiTabView { State = state };
        using var mounted = session.MountNode(tabView, new Size(920, 620));
        session.PumpFrames(2);

        var reuseBtn = FindByAction(mounted.Root.RootElement, "reuse-user-message");
        Assert.NotNull(reuseBtn);
        ClickElement(mounted, reuseBtn!);
        session.PumpFrames(2);

        Assert.Equal("帮我改高一点", state.Composer.InputText);
        var reusedQuote = Assert.Single(state.Composer.Quotes);
        Assert.Equal("assistant", reusedQuote.SourceRole);
        Assert.Equal("议把 ControlPlane 里 octopus-cloud 租户的 CPU 配额适当调高一些。", reusedQuote.Text);
    }

    [Fact]
    public async Task SendPromptAsync_with_quotes_populates_sent_quotes_and_renders_separate_quote_card()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transport = new StubQuoteTransport();
        var factory = new SingleTransportFactory(transport);
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.DataDirectory,
        };

        await using var controller = new AwAcpSessionController(
            state: state,
            transportFactory: factory,
            dispatcher: session.PlatformServices.Dispatcher,
            itemId: "tab-quote-test");
        await controller.StartAsync(cancellationToken: ct);

        var quote = new AwQuoteChip(
            Id: "quote-live-1",
            SourceRole: "assistant",
            Text: "议把 ControlPlane 里 octopus-cloud 租户的 CPU 配额适当调高一些。",
            MessageId: "msg-assistant-99");
        var composedText = AwComposerState.FormatQuotedPrompt([quote], "帮我改高一点");
        var payload = new AwComposerSendPayload(
            Text: composedText,
            Attachments: [],
            ModeId: string.Empty,
            CustomAgentId: null,
            ModelId: string.Empty,
            PermissionId: string.Empty,
            EffortIndex: 0,
            FastMode: false,
            ThinkingEnabled: false,
            Mentions: null,
            Quotes: [quote],
            RawText: "帮我改高一点");

        // Queued preview also strips raw quote header and preserves QuoteCount.
        var queued = state.QueuedPrompts.Enqueue(payload);
        Assert.Equal("帮我改高一点", queued.PreviewText);
        Assert.Equal(1, queued.QuoteCount);
        state.QueuedPrompts.Clear();

        await controller.SendPromptAsync(payload, cancellationToken: ct);

        // Wire prompt sent to agent keeps the formatted blockquote prefix.
        var sentWire = Assert.Single(transport.SentPrompts);
        Assert.Contains("> [Quoted assistant]", sentWire, StringComparison.Ordinal);
        Assert.Contains("帮我改高一点", sentWire, StringComparison.Ordinal);

        // Timeline user item preserves SentQuotes (with MessageId) and separates UserBodyText.
        var userMsg = Assert.Single(state.Messages, static m => m.Kind == AwTimelineItemKind.User);
        var sentQuote = Assert.Single(userMsg.SentQuotes);
        Assert.Equal("msg-assistant-99", sentQuote.MessageId);
        Assert.Equal("帮我改高一点", userMsg.UserBodyText);

        // Rendering the timeline row displays the quote card separately from the reply body.
        var row = new AwAgentTimelineMessageRow { Item = userMsg };
        using var mounted = session.MountNode(row, new Size(760, 260));
        session.PumpFrames(2);

        var card = FindBySlot(mounted.Root.RootElement, "timeline-sent-quote-card");
        Assert.NotNull(card);
        Assert.Equal("quote-live-1", card!.GetAttribute("data-quote-id"));
        Assert.Equal("议把 ControlPlane 里 octopus-cloud 租户的 CPU 配额适当调高一些。", CollectText(FindBySlot(card, "timeline-sent-quote-text")!));
        Assert.Equal("帮我改高一点", CollectText(FindBySlot(mounted.Root.RootElement, "timeline-user-body")!));
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindBySlot(child, slot);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static Element? FindByAction(Element root, string action)
    {
        if (string.Equals(root.GetAttribute("data-action"), action, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindByAction(child, action);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        var results = new List<Element>();
        CollectBySlot(root, slot, results);
        return results;
    }

    private static void CollectBySlot(Element root, string slot, List<Element> results)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            results.Add(root);
        }

        foreach (var child in root.Children)
        {
            CollectBySlot(child, slot, results);
        }
    }

    private static string CollectText(Element root) =>
        (root.TextContent ?? string.Empty).Trim();

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }

    private sealed class SingleTransportFactory(IAwAgentTransport transport) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => transport;
    }

    private sealed class StubQuoteTransport : IAwAgentTransport
    {
        public List<string> SentPrompts { get; } = [];

        public event Action<AcpRuntimeEvent>? EventReceived
        {
            add { }
            remove { }
        }

        public bool IsConnected { get; private set; }

        public string? SessionId { get; private set; }

        public int ProtocolVersion => 1;

        public string SourceLabel => "Test";

        public AcpSessionModeState? Modes => null;

        public AcpSessionModelState? Models => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            SessionId = "test-quote-session";
            return Task.FromResult(new AcpSessionStartResult { SessionId = SessionId });
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default)
        {
            SentPrompts.Add(text);
            onPromptWritten?.Invoke();
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        }

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}

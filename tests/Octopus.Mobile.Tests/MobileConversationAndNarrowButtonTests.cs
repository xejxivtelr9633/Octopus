using AwAUI;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileConversationAndNarrowButtonTests
{
    [Fact]
    public async Task ConversationPage_SupportsMarkdownMermaidMentionsSlashCommandsVoiceAndSend()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var guiSession = session.Workspace.Hosts[0].Projects[0].Sessions[0];
        phone.Shell.ShowConversation(guiSession);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var page = Assert.IsType<ConversationPage>(phone.Shell.TopPage);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "conversation-composer"));

        // Slash command autocomplete.
        page.Draft = "/pl";
        session.PumpFrames(2);
        Assert.Contains("/plan", page.ActiveAutocompleteSuggestions);
        page.ApplySuggestion("/plan");
        Assert.StartsWith("/plan", page.Draft, StringComparison.Ordinal);

        // @ mention autocomplete.
        page.Draft = "@Cla";
        session.PumpFrames(2);
        Assert.Contains("@Claude", page.ActiveAutocompleteSuggestions);
        page.ApplySuggestion("@Claude");
        Assert.Contains("@Claude", page.Draft, StringComparison.Ordinal);

        // Quote staging + send.
        var initialCount = session.Workspace.GetConversationEntries(guiSession).Count;
        page.StageQuote("  public void Test()\n  ");
        page.Draft = "Please verify this method";
        page.SendDraft();
        session.PumpFrames(2);
        Assert.Equal(initialCount + 2, session.Workspace.GetConversationEntries(guiSession).Count);

        // Hold-to-talk voice bar state machine.
        page.IsVoiceMode = true;
        session.PumpFrames(2);
        MobileHost.Voice.BeginHoldToTalk();
        MobileHost.Voice.UpdatePartialTranscript("Run all mobile headless tests");
        var committed = await MobileHost.Voice.FinishHoldToTalkAsync(ct);
        Assert.Equal("Run all mobile headless tests", committed);
    }

    [Fact]
    public void Issue410_TwoColumnStretchedButtons_NeverTruncateAfterZeroAndNarrowMeasure()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);

        // Put Activity into All-Clear state so the 2-column action buttons card renders.
        session.Workspace.PendingApprovals.Clear();
        foreach (var host in session.Workspace.Hosts)
        {
            foreach (var project in host.Projects)
            {
                foreach (var item in project.Sessions)
                {
                    item.Activity = SessionActivity.Idle;
                }
            }
        }

        using var phone = session.LaunchPhone(size: new Size(390f, 844f));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var allClear = MobileAwTestSession.FindByTestId(phone.Root.RootElement, "activity-all-clear-card");
        Assert.NotNull(allClear);

        // Simulate ultra-narrow initial layout pass (1px) followed by narrow (320px) and phone (390px) resize.
        phone.Window.Resize(new Size(1f, 844f), 1.0);
        session.PumpFrames(2);
        phone.Host.RunFrame();

        phone.Window.Resize(new Size(320f, 844f), 1.0);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        VerifyButtonColNotTruncated(phone.Root.RootElement, "activity-dispatch-btn", minWidth: 100);
        VerifyButtonColNotTruncated(phone.Root.RootElement, "activity-devices-btn", minWidth: 100);

        phone.Window.Resize(new Size(390f, 844f), 1.0);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        VerifyButtonColNotTruncated(phone.Root.RootElement, "activity-dispatch-btn", minWidth: 130);
        VerifyButtonColNotTruncated(phone.Root.RootElement, "activity-devices-btn", minWidth: 130);
    }

    [Fact]
    public void Issue410_ConversationApprovalButtons_NeverTruncateOnNarrowViewport()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(size: new Size(340f, 844f));

        var guiSession = session.Workspace.Hosts[0].Projects[0].Sessions[0];
        phone.Shell.ShowConversation(guiSession);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        // Simulate ultra-narrow (1px) pass then restore to narrow 340px phone width.
        phone.Window.Resize(new Size(1f, 844f), 1.0);
        session.PumpFrames(2);
        phone.Host.RunFrame();

        phone.Window.Resize(new Size(340f, 844f), 1.0);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        VerifyButtonColNotTruncated(phone.Root.RootElement, "conv-deny-appr-1", minWidth: 100);
        VerifyButtonColNotTruncated(phone.Root.RootElement, "conv-allow-appr-1", minWidth: 100);
    }

    [Fact]
    public void ConversationPage_LongContentAndMarkdown_NeverExceedViewportWidthOrTriggerHorizontalScrollbar()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(size: new Size(390f, 844f));

        var guiSession = session.Workspace.Hosts[0].Projects[0].Sessions[0];
        var entries = (List<ConversationEntry>)session.Workspace.GetConversationEntries(guiSession);
        entries.Clear();
        entries.Add(new ConversationEntry(
            Id: "u-wide",
            IsUser: true,
            Markdown: "Check https://example.octoterm.si/very/deeply/nested/path/with/an/extremely/long/unbreakable/query?token=abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ",
            Timestamp: DateTimeOffset.UtcNow));
        entries.Add(new ConversationEntry(
            Id: "a-wide",
            IsUser: false,
            Markdown: string.Join(
                '\n',
                [
                    "Here is a long paragraph with an unbroken URL https://octoterm.si/api/v1/workspaces/1234567890/sessions/abcdefghijklmnopqrstuvwxyz/artifacts/report-2026-12-22.json.",
                    string.Empty,
                    "```bash",
                    "dotnet test tests/Octopus.Mobile.Tests --configuration Release --verbosity detailed --filter FullyQualifiedName~ConversationPage_LongContentAndMarkdown_NeverExceedViewportWidthOrTriggerHorizontalScrollbar",
                    "```",
                    string.Empty,
                    "| ColumnOneHeader | ColumnTwoHeader | ColumnThreeHeader | ColumnFourHeader | ColumnFiveHeader |",
                    "| --- | --- | --- | --- | --- |",
                    "| VeryLongCellValueWithoutSpaces_0123456789 | SecondLongCellValue_ABCDEF | ThirdCellValue | FourthCellValue | FifthCellValue |",
                ]),
            Timestamp: DateTimeOffset.UtcNow,
            Steps:
            [
                new ConversationStep(
                    "Read",
                    "src/Octopus.Mobile/Conversations/VeryLongSubdirectoryName/ConversationPageLayoutOverflowRegressionExample.cs"),
            ],
            Approval: new PendingApproval(
                Id: "appr-wide",
                Host: guiSession.Project.Host,
                Project: guiSession.Project,
                Session: guiSession,
                Title: "Run diagnostic command with a very long unbroken argument list",
                CommandSummary: "curl -sS https://octoterm.si/v1/integrations/cowork/recharge/orders/ORD_20261222_VERY_LONG_ORDER_IDENTIFIER_WITHOUT_SPACES_0123456789",
                RiskLevel: "high")));
        entries.Add(new ConversationEntry(
            Id: "q-wide",
            IsUser: false,
            Markdown: string.Empty,
            Timestamp: DateTimeOffset.UtcNow,
            Question: new ConversationQuestion(
                EntryId: "q-wide",
                Title: "Choose deployment strategy for the mobile conversation viewport constraint fix",
                Fields:
                [
                    new ConversationQuestionField(
                        Id: "strategy",
                        Prompt: "Pick how long option labels and details should behave on a 390px phone screen:",
                        MultiSelect: false,
                        AllowFreeText: false,
                        Choices:
                        [
                            new ConversationQuestionChoice(
                                "wrap",
                                "Wrap text cleanly inside the card",
                                "Prevents long descriptions from stretching the button beyond the 390px mobile viewport width"),
                        ]),
                ])));

        phone.Shell.ShowConversation(guiSession);
        session.PumpFrames(4);
        phone.Host.RunFrame();

        var bodyEl = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-body", StringComparison.Ordinal));
        Assert.NotNull(bodyEl);

        var bodyRect = bodyEl!.BoundingRect;
        var minLeft = bodyRect.Left - 0.5f;
        var maxRight = bodyRect.Right + 0.5f;
        var offenders = new List<string>();
        foreach (var el in MobileAwTestSession.EnumerateElements(bodyEl))
        {
            if (ReferenceEquals(el, bodyEl)) continue;
            var r = el.BoundingRect;
            if (r.Width > 0.5f && (r.Left < minLeft || r.Right > maxRight))
            {
                var cls = el.ClassName ?? string.Empty;
                var slot = el.GetAttribute("data-slot") ?? string.Empty;
                var snippet = (el.TextContent ?? string.Empty).Replace("\n", " ");
                if (snippet.Length > 40) snippet = snippet[..40] + "…";
                offenders.Add($"{el.Tag}.{cls}[slot={slot}] rect=({r.Left:F1},{r.Top:F1},{r.Width:F1}x{r.Height:F1}, right={r.Right:F1}) txt='{snippet}'");
            }
        }

        Assert.True(
            bodyEl.ScrollController.MaxOffset.X <= 0.5f && offenders.Count == 0,
            $"Horizontal overflow detected on {bodyRect.Width:F1}px viewport: MaxOffsetX={bodyEl.ScrollController.MaxOffset.X:F1}; offenders=[{string.Join("; ", offenders)}]");
    }

    private static void VerifyButtonColNotTruncated(AwAUI.UI.Element? root, string testId, double minWidth)
    {
        var col = MobileAwTestSession.FindByTestId(root, testId);
        Assert.NotNull(col);
        var rect = col.GetBoundingClientRect();
        Assert.True(
            rect.Width >= minWidth,
            $"Button column '{testId}' collapsed/truncated to width {rect.Width:0.##} (expected >= {minWidth}).");
        Assert.True(
            rect.Height >= 32,
            $"Button column '{testId}' collapsed to height {rect.Height:0.##}.");

        var buttonEl = MobileAwTestSession.EnumerateElements(col)
            .FirstOrDefault(static e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(buttonEl);
        var btnRect = buttonEl.GetBoundingClientRect();
        Assert.True(
            btnRect.Width >= minWidth,
            $"Inner button in '{testId}' truncated to width {btnRect.Width:0.##} (expected >= {minWidth}).");
    }
}

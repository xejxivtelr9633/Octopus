using System.Collections;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>Guards the work a long conversation costs per frame: what is laid out, and what a change rebuilds.</summary>
public sealed class MobileConversationPerformanceTests
{
    [Fact]
    public void StreamingIntoTheLastEntry_DoesNotRebuildTheOthers()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        var steps = Enumerable.Range(0, 6).Select(static _ => new CountingSteps()).ToArray();
        var (phone, _, entries) = Open(session, steps.Select(static (s, i) => Assistant(i, s)));
        using var _ = phone;
        var before = steps.Select(static s => s.Reads).ToArray();
        Assert.All(before, static reads => Assert.True(reads > 0));

        for (var i = 0; i < 5; i++)
        {
            entries[^1] = entries[^1] with { Markdown = $"streamed {i}" };
            RaiseChanged(session);
            Pump(session, phone);
        }

        Assert.Equal(before[..^1], steps[..^1].Select(static s => s.Reads));
        Assert.True(steps[^1].Reads > before[^1]);
    }

    [Fact]
    public void Typing_RepaintsTheComposer_ButNotTheTimeline()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        var (phone, page, entries) = Open(session, [Message(0)]);
        using var _ = phone;

        // Added without a change notice: it only shows up if something else rebuilds the page.
        entries.Add(Message(1));
        page.Draft = "/pl";
        Pump(session, phone);

        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "conversation-autocomplete"));
        Assert.Equal(1, VisibleEntries(phone));

        RaiseChanged(session);
        Pump(session, phone);
        Assert.Equal(2, VisibleEntries(phone));
    }

    [Fact]
    public void LongConversation_ShowsTheNewestEntries_AndLoadsEarlierOnesOnRequest()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        var (phone, page, entries) = Open(session, Enumerable.Range(0, 50).Select(static i => Message(i)));
        using var _ = phone;

        Assert.Equal(ConversationPage.InitialVisibleEntries, VisibleEntries(phone));
        Assert.Contains("message 49.", Body(phone).TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("message 31.", Body(phone).TextContent, StringComparison.Ordinal);

        // A new entry must not push the one at the top out from under the reader.
        entries.Add(Message(50));
        RaiseChanged(session);
        Pump(session, phone);
        Assert.Contains("message 32.", Body(phone).TextContent, StringComparison.Ordinal);
        Assert.Contains("message 50.", Body(phone).TextContent, StringComparison.Ordinal);

        page.LoadEarlier();
        Pump(session, phone);
        Assert.Contains("message 8.", Body(phone).TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("message 7.", Body(phone).TextContent, StringComparison.Ordinal);

        page.LoadEarlier();
        Pump(session, phone);
        Assert.Equal(51, VisibleEntries(phone));
        Assert.Null(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "conversation-load-earlier"));
    }

    [Fact]
    public void LoadEarlier_KeepsTheEntryBeingReadInPlace()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        var (phone, page, _) = Open(session, Enumerable.Range(0, 50).Select(static i => Message(i)));
        using var __ = phone;
        var before = EntryTop(phone, "message 32.");

        page.LoadEarlier();
        Pump(session, phone);

        Assert.InRange(EntryTop(phone, "message 32."), before - 60, before + 60);
    }

    [Fact]
    public void MultiSelectQuestion_KeepsTheSelection_WhenAnotherEntryChanges()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        var question = new ConversationEntry("q", IsUser: false, string.Empty, DateTimeOffset.UtcNow, Question: new ConversationQuestion(
            "q",
            "Pick",
            [new ConversationQuestionField("f", "Which?", MultiSelect: true, AllowFreeText: false, [new ConversationQuestionChoice("a", "Alpha")])]));
        var (phone, _, entries) = Open(session, [question, Assistant(1)]);
        using var __ = phone;
        var plain = ChoiceButton(phone).ClassName;
        Tap(phone, ChoiceButton(phone));
        Pump(session, phone);
        var selected = ChoiceButton(phone).ClassName;
        Assert.NotEqual(plain, selected);

        entries[1] = entries[1] with { Markdown = "more" };
        RaiseChanged(session);
        Pump(session, phone);

        Assert.Equal(selected, ChoiceButton(phone).ClassName);
    }

    private static (MobileSingleViewHandle Phone, ConversationPage Page, List<ConversationEntry> Entries) Open(
        MobileAwTestSession session,
        IEnumerable<ConversationEntry> content)
    {
        var phone = session.LaunchPhone();
        var guiSession = session.Workspace.Hosts[0].Projects[0].Sessions[0];
        var entries = (List<ConversationEntry>)session.Workspace.GetConversationEntries(guiSession);
        entries.Clear();
        entries.AddRange(content);
        phone.Shell.ShowConversation(guiSession);
        Pump(session, phone);
        return (phone, Assert.IsType<ConversationPage>(phone.Shell.TopPage), entries);
    }

    /// <summary>A plain-text entry: rendered Markdown does not expose its text on the elements.</summary>
    private static ConversationEntry Message(int index) => new($"u-{index}", IsUser: true, $"message {index}.", DateTimeOffset.UtcNow);

    private static ConversationEntry Assistant(int index, IReadOnlyList<ConversationStep>? steps = null) =>
        new($"a-{index}", IsUser: false, $"message {index}.", DateTimeOffset.UtcNow, Steps: steps);

    private static void RaiseChanged(MobileAwTestSession session) => _ = session.Workspace.RefreshAsync();

    private static void Pump(MobileAwTestSession session, MobileSingleViewHandle phone)
    {
        session.PumpFrames(4);
        phone.Host.RunFrame();
    }

    private static Element Body(MobileSingleViewHandle phone) =>
        MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .Last(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-body", StringComparison.Ordinal));

    private static IEnumerable<Element> Entries(MobileSingleViewHandle phone) =>
        MobileAwTestSession.EnumerateElements(Body(phone)).Where(static e => (e.ClassName ?? string.Empty).Contains("mob-user-bubble", StringComparison.Ordinal));

    private static int VisibleEntries(MobileSingleViewHandle phone) => Entries(phone).Count();

    private static double EntryTop(MobileSingleViewHandle phone, string text) =>
        Entries(phone).Single(e => (e.TextContent ?? string.Empty).Contains(text, StringComparison.Ordinal)).GetBoundingClientRect().Top;

    private static Element ChoiceButton(MobileSingleViewHandle phone) =>
        MobileAwTestSession.EnumerateElements(Body(phone)).First(static e =>
            string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
            && (e.TextContent ?? string.Empty).Contains("Alpha", StringComparison.Ordinal));

    private static void Tap(MobileSingleViewHandle phone, Element element, long pointerId = 1)
    {
        var rect = element.BoundingRect;
        var point = new Point(rect.Left + (rect.Width * 0.5f), rect.Top + (rect.Height * 0.5f));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, pointerId, point,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(pointerId * 50)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, pointerId, point,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds((pointerId * 50) + 20)));
    }

    /// <summary>An entry walks its steps each time it is built, which makes the walks a count of builds.</summary>
    private sealed class CountingSteps : IReadOnlyList<ConversationStep>
    {
        private readonly ConversationStep _step = new("Read", "file.cs");

        public int Reads { get; private set; }
        public int Count => 1;
        public ConversationStep this[int index] => _step;

        public IEnumerator<ConversationStep> GetEnumerator()
        {
            Reads++;
            yield return _step;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

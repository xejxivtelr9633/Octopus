using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public sealed class Issue469UserMessageSelectionTests
{
    private const string SingleLineText = "Please review this summary carefully before merging.";
    private const string MultiLineChineseWindowsPathText =
        "上次两个问题已确认正常，请继续整理 D:\\Demo\\report.html 这份文档";
    private const string MentionMessageText =
        "请 @Codex 帮我继续整理 D:\\Demo\\report.html 这份文档";

    [Fact]
    public void UserMessage_single_line_drag_selects_partial_text_and_copies()
    {
        using var session = AwTestApp.Fresh();
        var (tabView, _) = CreateTabView(SingleLineText);
        using var mounted = session.MountNode(tabView, new Size(920, 620));
        session.PumpFrames(5);

        var body = FindBySlot(mounted.Root.RootElement, "timeline-user-body");
        Assert.NotNull(body);
        var textEl = FindFirstByClass(body!, "aw-user-body-text");
        Assert.NotNull(textEl);
        var rect = textEl!.GetBoundingRect();
        Assert.True(rect.Width > 80f && rect.Height > 8f);

        var start = new Point(rect.X + (rect.Width * 0.2f), rect.Y + (rect.Height * 0.5f));
        var end = new Point(rect.X + (rect.Width * 0.65f), rect.Y + (rect.Height * 0.5f));

        DragSelect(mounted, start, end);

        Assert.True(mounted.Root.Selection.HasSelection, "Expected partial drag on single-line user message to create selection");
        var selected = mounted.Root.Selection.SelectedText;
        Assert.False(string.IsNullOrEmpty(selected));
        Assert.NotEqual(SingleLineText, selected);
        Assert.Contains(selected, SingleLineText, StringComparison.Ordinal);

        var highlightRects = new List<Rect>();
        Assert.True(mounted.Root.Selection.TryGetSelectionRects(textEl, highlightRects));
        Assert.NotEmpty(highlightRects);

        AssertCopyMatchesSelection(mounted, selected);
    }

    [Fact]
    public void UserMessage_multiline_chinese_windows_path_drag_selects_partial_text_and_copies()
    {
        using var session = AwTestApp.Fresh();
        var (tabView, _) = CreateTabView(MultiLineChineseWindowsPathText);
        // Narrow viewport forces wrapping across multiple lines with Chinese + Windows file path.
        using var mounted = session.MountNode(tabView, new Size(340, 620));
        session.PumpFrames(5);

        var body = FindBySlot(mounted.Root.RootElement, "timeline-user-body");
        Assert.NotNull(body);
        var textEl = FindFirstByClass(body!, "aw-user-body-text");
        Assert.NotNull(textEl);
        var rect = textEl!.GetBoundingRect();
        Assert.True(rect.Height > 30f, $"Expected wrapped multi-line user message, got height={rect.Height}");

        var start = new Point(rect.X + (rect.Width * 0.25f), rect.Y + 8f);
        var end = new Point(rect.X + (rect.Width * 0.75f), rect.Bottom - 8f);

        DragSelect(mounted, start, end);

        Assert.True(mounted.Root.Selection.HasSelection, "Expected drag across wrapped Chinese + Windows path bubble to create selection");
        var selected = mounted.Root.Selection.SelectedText;
        Assert.False(string.IsNullOrEmpty(selected));
        Assert.NotEqual(MultiLineChineseWindowsPathText, selected);
        var normalized = selected.Replace("\n", string.Empty, StringComparison.Ordinal);
        Assert.Contains("D:\\Demo\\report.html", normalized, StringComparison.Ordinal);

        var highlightRects = new List<Rect>();
        Assert.True(mounted.Root.Selection.TryGetSelectionRects(textEl, highlightRects));
        Assert.True(highlightRects.Count >= 2, $"Expected multi-line selection highlight rects, got {highlightRects.Count}");

        AssertCopyMatchesSelection(mounted, selected);
    }

    [Fact]
    public void UserMessage_with_mention_chip_drag_selects_partial_text_across_mention_and_copies()
    {
        using var session = AwTestApp.Fresh();
        var (tabView, _) = CreateTabView(MentionMessageText);
        using var mounted = session.MountNode(tabView, new Size(920, 620));
        session.PumpFrames(5);

        var body = FindBySlot(mounted.Root.RootElement, "timeline-user-body");
        Assert.NotNull(body);
        var mentionChip = FindBySlot(body!, "timeline-mention-highlight");
        Assert.NotNull(mentionChip);
        var textSegments = FindAllByClass(body!, "aw-user-body-text");
        Assert.True(textSegments.Count >= 2, "Expected surrounding text segments around @mention chip");

        var chipRect = mentionChip!.GetBoundingRect();
        var afterRect = textSegments[^1].GetBoundingRect();
        // Start inside the @mention chip and drag partway into the following text segment.
        var start = new Point(chipRect.X + 4f, chipRect.Y + (chipRect.Height * 0.5f));
        var end = new Point(afterRect.X + (afterRect.Width * 0.55f), afterRect.Y + (afterRect.Height * 0.5f));

        DragSelect(mounted, start, end);

        Assert.True(mounted.Root.Selection.HasSelection, "Expected drag starting on @mention chip into text to create selection");
        var selected = mounted.Root.Selection.SelectedText;
        Assert.False(string.IsNullOrEmpty(selected));
        Assert.Contains("@Codex", selected, StringComparison.Ordinal);
        Assert.DoesNotContain("这份文档", selected, StringComparison.Ordinal);
        Assert.NotEqual(MentionMessageText, selected);

        var chipRects = new List<Rect>();
        CollectSelectionRects(mounted.Root.Selection, mentionChip, chipRects);
        Assert.NotEmpty(chipRects);
        var trailingRects = new List<Rect>();
        CollectSelectionRects(mounted.Root.Selection, textSegments[^1], trailingRects);
        Assert.NotEmpty(trailingRects);

        AssertCopyMatchesSelection(mounted, selected);
    }

    [Fact]
    public void UserMessage_with_mention_chip_drag_from_preceding_text_across_mention_selects_and_copies()
    {
        using var session = AwTestApp.Fresh();
        var (tabView, _) = CreateTabView(MentionMessageText);
        using var mounted = session.MountNode(tabView, new Size(920, 620));
        session.PumpFrames(5);

        var body = FindBySlot(mounted.Root.RootElement, "timeline-user-body");
        Assert.NotNull(body);
        var mentionChip = FindBySlot(body!, "timeline-mention-highlight");
        Assert.NotNull(mentionChip);
        var textSegments = FindAllByClass(body!, "aw-user-body-text");
        Assert.True(textSegments.Count >= 2);

        var beforeRect = textSegments[0].GetBoundingRect();
        var afterRect = textSegments[^1].GetBoundingRect();
        var start = new Point(beforeRect.X + 2f, beforeRect.Y + (beforeRect.Height * 0.5f));
        var end = new Point(afterRect.X + (afterRect.Width * 0.55f), afterRect.Y + (afterRect.Height * 0.5f));

        DragSelect(mounted, start, end);

        Assert.True(mounted.Root.Selection.HasSelection);
        var selected = mounted.Root.Selection.SelectedText;
        Assert.Contains("@Codex", selected, StringComparison.Ordinal);
        Assert.Contains("帮我继续整理", selected, StringComparison.Ordinal);
        Assert.DoesNotContain("这份文档", selected, StringComparison.Ordinal);
        Assert.NotEqual(MentionMessageText, selected);

        AssertCopyMatchesSelection(mounted, selected);
    }

    private static (AwAgentGuiTabView TabView, AwAgentGuiTabState State) CreateTabView(string userText)
    {
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = "/tmp/octopus",
        };
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "msg-user-469",
            Kind = AwTimelineItemKind.User,
            Text = userText,
        });

        var tabView = new AwAgentGuiTabView { State = state };
        return (tabView, state);
    }

    private static void DragSelect(AwMountedNodeHandle mounted, Point start, Point end)
    {
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            start,
            changedButton: PointerButtons.Left,
            buttons: PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var moveMid = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            new Point((start.X + end.X) * 0.5f, (start.Y + end.Y) * 0.5f),
            changedButton: PointerButtons.None,
            buttons: PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        var moveEnd = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            end,
            changedButton: PointerButtons.None,
            buttons: PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(30));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            end,
            changedButton: PointerButtons.Left,
            buttons: PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(40));

        mounted.Window.SendPointer(in down);
        mounted.Window.SendPointer(in moveMid);
        mounted.Window.SendPointer(in moveEnd);
        mounted.Window.SendPointer(in up);
        mounted.Session.PumpFrames(3);
    }

    private static void AssertCopyMatchesSelection(AwMountedNodeHandle mounted, string expected)
    {
        mounted.Window.TypeKey(PhysicalKey.KeyC, Shortcuts.PrimaryModifier);
        mounted.Session.PumpFrames(1);

        var copyTask = mounted.Root.Input.Clipboard!.GetTextAsync();
        Assert.True(copyTask.IsCompleted, "Expected headless clipboard read to complete synchronously");
        Assert.Equal(expected, copyTask.GetAwaiter().GetResult());
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static Element? FindFirstByClass(Element root, string className)
    {
        if (HasClass(root, className))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindFirstByClass(child, className) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllByClass(Element root, string className)
    {
        var results = new List<Element>();
        CollectByClass(root, className, results);
        return results;
    }

    private static void CollectByClass(Element root, string className, List<Element> results)
    {
        if (HasClass(root, className))
        {
            results.Add(root);
        }

        foreach (var child in root.Children)
        {
            CollectByClass(child, className, results);
        }
    }

    private static void CollectSelectionRects(TextSelection selection, Element element, List<Rect> rects)
    {
        selection.TryGetSelectionRects(element, rects);
        foreach (var child in element.Children)
        {
            CollectSelectionRects(selection, child, rects);
        }
    }

    private static bool HasClass(Element el, string className)
    {
        var raw = el.GetAttribute("class");
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        foreach (var part in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(part, className, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

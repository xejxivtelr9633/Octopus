using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ComposerEnhanceAndPermissionTests
{
    [Fact]
    public void EnhancePromptButton_updates_input_shows_undo_and_restores_original_draft()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwComposerState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            InputText = "修下 @src/Foo.cs 的空指针",
        };

        string? receivedDraft = null;
        var composer = new AwAgentComposerView
        {
            State = state,
            OnEnhancePrompt = (draft, _) =>
            {
                receivedDraft = draft;
                return Task.FromResult("请定位并修复 @src/Foo.cs 中的空指针异常，同时补充对应的单元测试。");
            },
        };

        using var mounted = session.MountNode(composer, new Size(760, 420));
        session.PumpFrames(2);

        var enhanceBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-prompt-btn");
        Assert.NotNull(enhanceBtn);
        Assert.Equal("false", enhanceBtn!.GetAttribute("data-disabled"));
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-undo-btn"));

        ClickElement(mounted, enhanceBtn);
        session.PumpFrames(3);

        Assert.Equal("修下 @src/Foo.cs 的空指针", receivedDraft);
        Assert.Equal("请定位并修复 @src/Foo.cs 中的空指针异常，同时补充对应的单元测试。", state.InputText);
        Assert.Equal("修下 @src/Foo.cs 的空指针", state.PromptBeforeEnhance);

        var undoBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-undo-btn");
        Assert.NotNull(undoBtn);

        ClickElement(mounted, undoBtn!);
        session.PumpFrames(2);

        Assert.Equal("修下 @src/Foo.cs 的空指针", state.InputText);
        Assert.Null(state.PromptBeforeEnhance);
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-undo-btn"));
    }

    [Fact]
    public void EnhancePromptButton_clicking_again_while_in_flight_cancels_request_and_keeps_draft()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwComposerState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            InputText = "Original draft text",
        };

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken capturedToken = default;
        var composer = new AwAgentComposerView
        {
            State = state,
            OnEnhancePrompt = (_, ct) =>
            {
                capturedToken = ct;
                return tcs.Task;
            },
        };

        using var mounted = session.MountNode(composer, new Size(760, 420));
        session.PumpFrames(2);

        var enhanceBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-prompt-btn");
        Assert.NotNull(enhanceBtn);

        ClickElement(mounted, enhanceBtn!);
        session.PumpFrames(2);

        Assert.True(state.IsEnhancingPrompt);
        Assert.False(capturedToken.IsCancellationRequested);

        enhanceBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-prompt-btn");
        Assert.NotNull(enhanceBtn);
        Assert.Equal("true", enhanceBtn!.GetAttribute("data-enhancing"));

        ClickElement(mounted, enhanceBtn);
        session.PumpFrames(2);

        Assert.True(capturedToken.IsCancellationRequested);
        Assert.False(state.IsEnhancingPrompt);
        Assert.Equal("Original draft text", state.InputText);
        Assert.Null(state.EnhancePromptError);
    }

    [Fact]
    public void EnhancePromptButton_surfaces_dismissible_error_without_clearing_draft_when_unavailable()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwComposerState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            InputText = "Keep my draft safe",
        };

        var composer = new AwAgentComposerView
        {
            State = state,
            OnEnhancePrompt = (_, _) =>
                Task.FromException<string>(new InlineAiUnavailableException("No provider configured")),
        };

        using var mounted = session.MountNode(composer, new Size(760, 420));
        session.PumpFrames(2);

        var enhanceBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-prompt-btn");
        Assert.NotNull(enhanceBtn);

        ClickElement(mounted, enhanceBtn!);
        session.PumpFrames(3);

        Assert.Equal("Keep my draft safe", state.InputText);
        Assert.False(state.IsEnhancingPrompt);
        Assert.Equal("No provider configured", state.EnhancePromptError);

        var errorBanner = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-error");
        Assert.NotNull(errorBanner);

        var dismissBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-error-dismiss");
        Assert.NotNull(dismissBtn);

        ClickElement(mounted, dismissBtn!);
        session.PumpFrames(2);

        Assert.Null(state.EnhancePromptError);
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-error"));
    }

    [Fact]
    public void EnhancePromptButton_is_dimmed_when_input_is_empty_and_clearing_input_clears_undo_state()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwComposerState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            InputText = "",
        };

        var composer = new AwAgentComposerView { State = state };
        using var mounted = session.MountNode(composer, new Size(760, 420));
        session.PumpFrames(2);

        var enhanceBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-prompt-btn");
        Assert.NotNull(enhanceBtn);
        Assert.Equal("true", enhanceBtn!.GetAttribute("data-disabled"));

        state.ApplyEnhancedPrompt("draft", "enhanced draft");
        session.PumpFrames(2);
        Assert.True(state.CanUndoEnhancePrompt);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-undo-btn"));

        state.InputText = "";
        session.PumpFrames(2);
        Assert.False(state.CanUndoEnhancePrompt);
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "composer-enhance-undo-btn"));
    }

    [Fact]
    public void PermissionQuickButton_opens_segmented_panel_in_one_click_and_updates_state_and_callback()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwComposerState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            ShowPermissionSelector = true,
        };

        var changes = new List<string>();
        var composer = new AwAgentComposerView
        {
            State = state,
            OnPermissionChanged = id => changes.Add(id),
        };

        using var mounted = session.MountNode(composer, new Size(760, 480));
        session.PumpFrames(2);

        var quickBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-permission-quick-btn");
        Assert.NotNull(quickBtn);
        Assert.Equal("default", quickBtn!.GetAttribute("data-permission-id"));
        Assert.Equal("false", quickBtn.GetAttribute("data-danger"));

        ClickElement(mounted, quickBtn);
        session.PumpFrames(2);

        var popover = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-permission-quick-popover");
        Assert.NotNull(popover);

        var acceptEditsStop = FindAllByAttr(popover!, "data-slot", "permission-stop")
            .FirstOrDefault(e => string.Equals(e.GetAttribute("data-stop-id"), "acceptEdits", StringComparison.Ordinal));
        Assert.NotNull(acceptEditsStop);

        ClickElement(mounted, acceptEditsStop!);
        session.PumpFrames(2);

        Assert.Equal("acceptEdits", state.SelectedPermissionId);
        Assert.Equal(["acceptEdits"], changes);
        quickBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-permission-quick-btn");
        Assert.Equal("acceptEdits", quickBtn!.GetAttribute("data-permission-id"));
        Assert.Equal("false", quickBtn.GetAttribute("data-danger"));

        var bypassStop = FindAllByAttr(mounted.Root.RootElement, "data-slot", "permission-stop")
            .FirstOrDefault(e => string.Equals(e.GetAttribute("data-stop-id"), "bypassPermissions", StringComparison.Ordinal));
        Assert.NotNull(bypassStop);

        ClickElement(mounted, bypassStop!);
        session.PumpFrames(2);

        Assert.Equal("bypassPermissions", state.SelectedPermissionId);
        Assert.Equal(["acceptEdits", "bypassPermissions"], changes);
        quickBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-permission-quick-btn");
        Assert.Equal("bypassPermissions", quickBtn!.GetAttribute("data-permission-id"));
        Assert.Equal("true", quickBtn.GetAttribute("data-danger"));
    }

    [Fact]
    public void PermissionQuickButton_is_hidden_when_permission_selector_is_disabled()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwComposerState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            ShowPermissionSelector = false,
        };

        var composer = new AwAgentComposerView { State = state };
        using var mounted = session.MountNode(composer, new Size(760, 420));
        session.PumpFrames(2);

        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "composer-permission-quick-btn"));
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindByAttr(child, attr, value);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllByAttr(Element root, string attr, string value)
    {
        var results = new List<Element>();
        Collect(root, attr, value, results);
        return results;

        static void Collect(Element node, string a, string v, List<Element> list)
        {
            if (string.Equals(node.GetAttribute(a), v, StringComparison.Ordinal))
            {
                list.Add(node);
            }

            foreach (var child in node.Children)
            {
                Collect(child, a, v, list);
            }
        }
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        Assert.True(rect.Width > 0 && rect.Height > 0, $"Expected clickable element to have positive bounds, got {rect.Width}x{rect.Height}.");
        var center = new Point((float)(rect.X + (rect.Width * 0.5)), (float)(rect.Y + (rect.Height * 0.5)));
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
        handle.Session.PumpFrames(2);
    }
}

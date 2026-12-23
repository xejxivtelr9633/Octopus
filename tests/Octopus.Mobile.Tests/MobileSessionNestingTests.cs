using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Projects;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>Delegated sessions sit under the one that started them, and rows say where work came from and runs.</summary>
public sealed class MobileSessionNestingTests
{
    private static readonly DateTimeOffset Start = new(2026, 6, 1, 8, 0, 0, TimeSpan.Zero);

    private static RemoteProject CreateProject()
    {
        var host = new RemoteHost("h1", "MacBook", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "~/code/Octopus", "#5B5BD6");
        host.Projects.Add(project);
        return project;
    }

    private static RemoteSession Add(RemoteProject project, string id, int minutes = 0, string? parent = null, SessionActivity activity = SessionActivity.Idle)
    {
        var session = new RemoteSession(project, id, "Title " + id, SessionKind.Agent, "claude", "Opus", activity)
        {
            CreatedAt = Start.AddMinutes(minutes),
            LastActivityAt = Start.AddMinutes(minutes),
            ParentItemId = parent,
            HostOrderIndex = project.Sessions.Count,
        };
        project.Sessions.Add(session);
        return session;
    }

    private static string[] Order(RemoteProject project, MobileSessionSortOrder order) =>
        [.. MobileSessionOrder.OrderSessions([.. project.Sessions], order).Select(static s => s.Id)];

    private static void Click(MobileMountedNodeHandle mounted, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width / 2), rect.Y + (rect.Height / 2));
        mounted.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, 1, center, PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromSeconds(1)));
        mounted.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, 1, center, PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromSeconds(1.02)));
    }

    [Fact]
    public void Trees_are_ordered_by_their_latest_session_with_pinned_ones_first()
    {
        var project = CreateProject();
        Add(project, "pinned").IsPinned = true;
        Add(project, "older", 10);
        Add(project, "lead", 1);
        Add(project, "child", 2, parent: "lead").LastCompletedAt = Start.AddMinutes(30);
        Add(project, "grandchild", 3, parent: "child");
        Add(project, "middle", 20);

        Assert.Equal(["pinned", "lead", "child", "grandchild", "middle", "older"], Order(project, MobileSessionSortOrder.NewestFirst));
        Assert.Equal(["pinned", "older", "middle", "lead", "grandchild", "child"], Order(project, MobileSessionSortOrder.OldestFirst));
    }

    [Fact]
    public void Parent_loops_and_hosts_without_times_lose_no_session()
    {
        var project = CreateProject();
        Add(project, "a", parent: "b");
        Add(project, "b", parent: "a");
        Add(project, "c", 60);
        foreach (var session in project.Sessions)
        {
            session.HasHostTimes = false;
        }

        Assert.Equal(["a", "b", "c"], Order(project, MobileSessionSortOrder.NewestFirst));
    }

    [Fact]
    public void Origin_names_the_parent_or_the_other_computer_but_never_the_host_itself()
    {
        using var app = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("en-US");
        var project = CreateProject();
        var lead = Add(project, "lead");
        var child = Add(project, "child", parent: "lead");
        var far = Add(project, "far");
        far.OriginDevice = "Studio";
        far.OriginSession = "Refactor";
        var self = Add(project, "self");
        self.OriginDevice = "Old name";
        self.OriginDeviceId = "h1";

        Assert.Null(MobileSessionRows.OriginOf(lead));
        Assert.Equal("Delegated by Title lead", MobileSessionRows.OriginOf(child));
        Assert.Equal("From Studio · Refactor", MobileSessionRows.OriginOf(far));
        Assert.Null(MobileSessionRows.OriginOf(self));
    }

    [Fact]
    public void Host_page_folds_idle_delegates_and_the_toggle_does_not_open_the_session()
    {
        using var app = MobileAwTestApp.Fresh(signedIn: true);
        var project = CreateProject();
        Add(project, "idle-lead", 1);
        Add(project, "idle-child", 2, parent: "idle-lead");
        Add(project, "busy-lead", 3);
        Add(project, "busy-child", 4, parent: "busy-lead", SessionActivity.Working);
        using var mounted = app.MountNode(new HostPage { Host = project.Host, Workspace = app.Workspace, SafeArea = app.Bridge.SafeArea });
        app.PumpFrames(3);
        mounted.Host.RunFrame();

        Element? Find(string id) => MobileAwTestSession.FindByTestId(mounted.Root.RootElement, id);
        Assert.NotNull(Find("host-session-busy-child"));
        Assert.Null(Find("host-session-idle-child"));
        Assert.True(Find("host-session-busy-child")!.ElementChildren[0].GetBoundingRect().X > Find("host-session-busy-lead")!.ElementChildren[0].GetBoundingRect().X);

        var toggle = Find("host-session-toggle-idle-lead")!;
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        Click(mounted, toggle);
        app.PumpFrames(3);
        mounted.Host.RunFrame();
        Assert.NotNull(Find("host-session-idle-child"));
    }

    [Fact]
    public void Project_page_lists_delegates_under_their_parent_with_device_and_origin()
    {
        using var app = MobileAwTestApp.Fresh(signedIn: true);
        var project = CreateProject();
        var lead = Add(project, "lead", 1);
        lead.OriginDevice = "Studio";
        Add(project, "other", 5);
        var child = Add(project, "child", 2, parent: "lead");
        child.ExecutionHostId = "cloud-1";
        child.ExecutionHostName = "HK Cloud";
        child.ExecutionHostIsCloud = true;
        using var mounted = app.MountNode(new ProjectHubPage { Project = project, Workspace = app.Workspace, SafeArea = app.Bridge.SafeArea });
        app.PumpFrames(3);
        mounted.Host.RunFrame();

        float Top(string id) => MobileAwTestSession.FindByTestId(mounted.Root.RootElement, id)!.GetBoundingRect().Y;
        Assert.True(Top("hub-session-other") < Top("hub-session-lead"));
        Assert.True(Top("hub-session-lead") < Top("hub-session-child"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "session-origin-lead"));
        Assert.Null(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "session-origin-child"));
        Assert.Contains("HK Cloud", MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "hub-session-child")!.TextContent, StringComparison.Ordinal);
    }
}

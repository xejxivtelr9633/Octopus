using System.Globalization;
using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Core.Agents;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Common;

/// <summary>Session rows of the project and host pages: delegated sessions sit indented under the one that started them.</summary>
internal static class MobileSessionRows
{
    /// <param name="sessions">The sessions to list; one whose parent is not among them gets a row of its own.</param>
    /// <param name="testIdPrefix">Every row is tagged <c>{prefix}-{session id}</c>.</param>
    /// <param name="describe">The line under the title.</param>
    /// <param name="open">Runs when a row is tapped.</param>
    /// <param name="expanded">Parents the user opened or closed by hand; the others are open while a delegate is busy.</param>
    /// <param name="toggle">Opens or closes a parent. Without it delegated sessions are always listed.</param>
    public static List<Node> Build(
        IReadOnlyList<RemoteSession> sessions,
        string testIdPrefix,
        Func<RemoteSession, string?> describe,
        Action<RemoteSession> open,
        IReadOnlyDictionary<string, bool>? expanded = null,
        Action<RemoteSession, bool>? toggle = null)
    {
        var rows = new List<Node>(sessions.Count);
        foreach (var group in MobileSessionOrder.BuildOrderedGroups(sessions, MobilePreferences.Current.SessionSortOrder))
        {
            var isExpanded = toggle is null
                || (expanded?.TryGetValue(group.Root.Id, out var chosen) == true
                    ? chosen
                    : group.Children.Any(static c => c.Activity != SessionActivity.Idle));
            var childToggle = toggle is null || group.Children.Count == 0
                ? null
                : BuildChildToggle(group.Root, group.Children.Count, isExpanded, toggle, testIdPrefix);
            rows.Add(BuildRow(group.Root, isChild: false, childToggle));
            if (isExpanded)
            {
                rows.AddRange(group.Children.Select(child => BuildRow(child, isChild: true, childToggle: null)));
            }
        }

        return rows;

        Node BuildRow(RemoteSession session, bool isChild, Node? childToggle)
        {
            var activity = ActivityTabView.BuildActivityPill(session.Activity);
            var item = new ListItem
            {
                Title = session.Title,
                Description = describe(session),
                Leading = MobileAssets.BuildAgentBadge(session.AgentId, session.Title, session.Project.Color, 28),
                Trailing = childToggle is null ? activity : new Div { Class = "mob-row", Children = [activity, childToggle] },
                ShowChevron = true,
                OnClick = _ => open(session),
            };
            var details = new List<Node>();
            if (session.IsExecutedRemotely && !string.IsNullOrWhiteSpace(session.ExecutionHostName))
            {
                details.Add(BuildDevicePill(session.ExecutionHostName, session.ExecutionHostIsCloud));
            }

            // A child row is already listed under the session that delegated to it.
            if (!isChild && OriginOf(session) is not null)
            {
                details.Add(BuildOriginLine(session));
            }

            if (details.Count > 0)
            {
                // ListItem puts children beside its own title, so the title and description move in with them.
                var body = new NodeList { new Text(session.Title) { Class = "mob-session-title" } };
                if (describe(session) is { Length: > 0 } description)
                {
                    body.Add(new Text(description) { Class = "mob-session-description" });
                }

                foreach (var detail in details)
                {
                    body.Add(detail);
                }

                item.Title = null;
                item.Description = null;
                item.Children = [new Div { Class = "mob-session-body", Children = body }];
            }

            var row = new Div { Class = isChild ? "mob-session-row child" : "mob-session-row", Children = [item] };
            row.Attributes["data-testid"] = $"{testIdPrefix}-{session.Id}";
            return row;
        }
    }

    /// <summary>Who delegated the session, or null when a person started it on its own host.</summary>
    public static string? OriginOf(RemoteSession session)
    {
        // A host names a parent only among its own sessions, and another computer as the origin device.
        (string Title, bool SameProject, string? Host)? parent =
            session.ParentItemId is { Length: > 0 } parentId
            && session.Project.Sessions.FirstOrDefault(s => string.Equals(s.Id, parentId, StringComparison.Ordinal)) is { } found
                ? (found.Title, true, null)
                : null;
        var origin = CollabOrigin.Describe(
            parent,
            session.OriginDevice,
            session.OriginSession,
            session.OriginDeviceId,
            viewingDeviceId: session.Project.Host.Id,
            viewingDeviceName: session.Project.Host.Name);
        return origin.Kind switch
        {
            CollabOriginKind.SameProjectParent or CollabOriginKind.LocalParentElsewhere =>
                MobileLangResources.Format(MobileLangResourceKind.SessionDelegatedBy, origin.Session ?? ""),
            CollabOriginKind.OtherDevice when origin.Session is { } by =>
                MobileLangResources.Format(MobileLangResourceKind.SessionOriginFromDeviceBy, origin.Device ?? "", by),
            CollabOriginKind.OtherDevice =>
                MobileLangResources.Format(MobileLangResourceKind.SessionOriginFromDevice, origin.Device ?? ""),
            _ => null,
        };
    }

    public static Node BuildOriginLine(RemoteSession session)
    {
        if (OriginOf(session) is not { } origin)
        {
            return new Fragment([]);
        }

        var line = new Text(origin) { Class = "mob-session-origin" };
        line.Attributes["data-testid"] = $"session-origin-{session.Id}";
        return line;
    }

    private static Div BuildDevicePill(string name, bool isCloud) => new()
    {
        Class = "mob-session-device",
        Children =
        [
            new Svg(isCloud ? ArcIcons.Cloud : ArcIcons.Monitor) { Style = "width:10px;height:10px;flex-shrink:0;" },
            new Text(name) { Style = "min-width:0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" },
        ],
    };

    private static Div BuildChildToggle(
        RemoteSession parent,
        int count,
        bool isExpanded,
        Action<RemoteSession, bool> toggle,
        string testIdPrefix)
    {
        var button = new Div
        {
            Class = "mob-session-children",
            OnClick = e =>
            {
                e.StopPropagation();
                toggle(parent, !isExpanded);
            },
            Children =
            [
                new Text(count.ToString(CultureInfo.CurrentCulture)),
                new Svg(isExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight) { Style = "width:12px;height:12px;" },
            ],
        };
        button.Attributes["data-testid"] = $"{testIdPrefix}-toggle-{parent.Id}";
        button.Attributes["role"] = "button";
        button.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
        button.Attributes["aria-label"] = MobileLangResources.Format(MobileLangResourceKind.DevicesSubAgentsCount, count);
        return button;
    }
}

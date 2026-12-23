using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Shell;

namespace Octopus.App.Sidebar;

/// <summary>
/// The subagents in a session's nested list, drawn as the same compact rows as delegated sessions: running and failed ones
/// first, then a single fold row for the ones that finished.
/// </summary>
public sealed class AwSubagentListView : Component
{
    public IReadOnlyList<AwSubagentItem> Subagents { get; set; } = [];

    public bool IsFinishedExpanded { get; set; }

    public Action? OnToggleFinished { get; set; }

    public Action<AwSubagentItem>? OnActivateSubagent { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        if (Subagents.Count == 0)
        {
            return new Fragment([]);
        }

        // A failure stays in view: folding it away with the finished ones would hide it.
        var active = Subagents.Where(static s => s.Status is AwSubagentStatus.Running or AwSubagentStatus.Failed).ToList();
        var finished = Subagents.Where(static s => s.Status is AwSubagentStatus.Done or AwSubagentStatus.Interrupted).ToList();
        var children = new NodeList();

        foreach (var item in active)
        {
            children.Add(AwSidebarStyles.BuildNestedRow(BuildRow(item), key: item.Id));
        }

        if (finished.Count > 0)
        {
            children.Add(AwSidebarStyles.BuildNestedRow(BuildFoldRow(finished.Count), key: "subagents-fold"));
            if (IsFinishedExpanded)
            {
                foreach (var item in finished)
                {
                    children.Add(AwSidebarStyles.BuildNestedRow(BuildRow(item), key: item.Id));
                }
            }
        }

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;gap:1px;",
            Children = children,
        };
        root.Attributes["data-slot"] = "subagent-list";
        return root;
    }

    private Div BuildFoldRow(int finishedCount)
    {
        var foldRow = new Div
        {
            Class = "octopus-session-row octopus-session-row-compact",
            OnClick = _ => OnToggleFinished?.Invoke(),
            Children =
            [
                BuildLine(
                    new Svg(ArcIcons.Check) { Style = "width:12px;height:12px;color:var(--arc-success);" },
                    AppLangResources.Format(AppLangResourceKind.SubagentsFinished, finishedCount),
                    new Div
                    {
                        Class = IsFinishedExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                        Children = [new Svg(ArcIcons.ChevronDown) { Style = "width:10px;height:10px;color:var(--arc-text-muted);" }],
                    }),
            ],
        };
        foldRow.Attributes["data-slot"] = "subagents-fold";
        return foldRow;
    }

    private Div BuildRow(AwSubagentItem item)
    {
        var title = string.IsNullOrWhiteSpace(item.Title) ? item.Type : item.Title;
        var isRunning = item.Status == AwSubagentStatus.Running;
        var tools = item.ToolCalls > 0 ? AppLangResources.Format(AppLangResourceKind.SubagentToolCount, item.ToolCalls) : null;
        var children = new NodeList
        {
            BuildLine(
                new Svg(AwSidebarStyles.BotIcon) { Style = "width:14px;height:14px;color:var(--arc-text-secondary);flex-shrink:0;" },
                title,
                new Text(item.Elapsed) { Style = "font-size:10px;color:var(--arc-text-muted);white-space:nowrap;" },
                BuildStatus(item.Status)),
        };

        // Like a session's second line: only there while it says something the title does not.
        string?[] meta = isRunning ? [item.Type, item.Detail, tools] : [];
        var metaText = JoinDistinct(meta, except: title);
        if (metaText.Length > 0)
        {
            children.Add(new Text(metaText)
            {
                Style = "font-size:10px;color:var(--arc-text-muted);padding-left:22px;min-width:0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
            });
        }

        var row = new Div
        {
            Class = "octopus-session-row octopus-session-row-compact octopus-subagent-row"
                + (metaText.Length > 0 ? " twoline" : string.Empty)
                + (item.Status is AwSubagentStatus.Done or AwSubagentStatus.Interrupted ? " finished" : string.Empty),
            OnClick = e =>
            {
                if (!AwSidebarStyles.IsContextMenuGesture(e))
                {
                    OnActivateSubagent?.Invoke(item);
                }
            },
            Children = children,
        };
        row.Attributes["data-subagent"] = item.Id;
        row.Attributes["title"] = JoinDistinct([title, item.Type, item.Detail, tools], except: null);
        return row;
    }

    private static Div BuildLine(Node icon, string title, params Node[] trailing)
    {
        var line = new NodeList
        {
            new Div { Class = "octopus-session-icon-slot", Children = [icon] },
            new Text(title) { Class = "octopus-session-row-title" },
        };
        foreach (var node in trailing)
        {
            line.Add(node);
        }

        return new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;width:100%;",
            Children = line,
        };
    }

    /// <summary>The same activity marks session rows use.</summary>
    private static Div BuildStatus(AwSubagentStatus status) => status switch
    {
        AwSubagentStatus.Running => AwSidebarStyles.BuildCalmShimmerBar(),
        AwSubagentStatus.Done => new Div { Class = "octopus-status-dot online" },
        AwSubagentStatus.Failed => new Div { Class = "octopus-status-dot danger" },
        _ => new Div { Class = "octopus-status-dot offline" },
    };

    private static string JoinDistinct(IEnumerable<string?> parts, string? except) => string.Join(
        " · ",
        parts.Where(p => !string.IsNullOrWhiteSpace(p) && !string.Equals(p, except, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal));

    protected override bool PropsEqual(Component other) =>
        other is AwSubagentListView o
        && ReferenceEquals(o.Subagents, Subagents)
        && o.IsFinishedExpanded == IsFinishedExpanded;

    protected override void AdoptProps(Component other)
    {
        var o = (AwSubagentListView)other;
        Subagents = o.Subagents;
        IsFinishedExpanded = o.IsFinishedExpanded;
        OnToggleFinished = o.OnToggleFinished;
        OnActivateSubagent = o.OnActivateSubagent;
    }
}

using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Workspace;

/// <summary>
/// Empty project landing view shown inside <see cref="AwWorkspaceView"/> when the active project has no open tabs.
/// 1:1 AwAUI counterpart of <c>EmptyProjectView</c>.
/// </summary>
public sealed class AwEmptyProjectView : Component
{
    public Action? OnNewTerminal { get; set; }

    public Action? OnNewAgent { get; set; }

    /// <summary>Invoked with viewport anchor coordinates (left, bottom) so the caller can open the launcher menu right beside the tile.</summary>
    public Action<double, double>? OnNewAgentAnchored { get; set; }

    public Action? OnOpenFile { get; set; }

    public Action? OnStarOnGitHub { get; set; }

    protected override Node Build()
    {
        var tiles = new NodeList
        {
            BuildTile(ArcIcons.Terminal, AppLangResources.Get(AppLangResourceKind.NewTerminal), OnNewTerminal, "empty-new-terminal"),
            BuildAgentTile(),
        };
        if (OnOpenFile is not null)
        {
            tiles.Add(BuildTile(ArcIcons.FileText, AppLangResources.Get(AppLangResourceKind.OpenFile), OnOpenFile, "empty-open-file"));
        }

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;width:100%;height:100%;padding:24px;gap:12px;",
            Children =
            [
                new AwBrandLogoIcon { Alt = "Octopus", Size = 72 },
                new Text(AppLangResources.Get(AppLangResourceKind.EmptyProjectTitle))
                {
                    Style = "font-size:var(--arc-type-lg);font-weight:600;color:var(--arc-foreground);margin-top:8px;",
                },
                new Text(AppLangResources.Get(AppLangResourceKind.EmptyProjectBody))
                {
                    Style = "font-size:var(--arc-type-sm);color:var(--arc-text-secondary);max-width:380px;",
                },
                new Div
                {
                    Style = "display:flex;flex-direction:row;gap:10px;margin-top:12px;",
                    Children = tiles,
                },
                ..BuildFooterActions(),
            ],
        };
        root.Attributes["data-slot"] = "empty-project-view";
        return root;
    }

    private Node[] BuildFooterActions()
    {
        if (OnStarOnGitHub is null)
        {
            return [];
        }

        return
        [
            new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnStarOnGitHub?.Invoke(),
                Rest = new AttributeDictionary { ["data-action"] = "empty-star-github", ["style"] = "margin-top:8px;" },
                Children =
                [
                    new Div
                    {
                        Style = "display:inline-flex;flex-direction:row;align-items:center;gap:6px;",
                        Children =
                        [
                            new Svg(ArcIcons.Star) { Style = "width:13px;height:13px;" },
                            new Text(AppLangResources.Get(AppLangResourceKind.StarOnGitHub)) { Style = "font-size:12px;" },
                        ],
                    },
                ],
            },
        ];
    }

    private ArcButton BuildAgentTile() =>
        BuildTile(
            AwSidebarStyles.BotIcon,
            AppLangResources.Get(AppLangResourceKind.NewAgent),
            onClick: null,
            "empty-new-agent",
            e =>
            {
                if (OnNewAgentAnchored is not null && e.CurrentTarget is { } el)
                {
                    var rect = el.GetBoundingRect();
                    if (rect.Width > 0 && rect.Height > 0)
                    {
                        OnNewAgentAnchored(rect.Left, rect.Bottom + 6.0);
                        return;
                    }
                }

                OnNewAgent?.Invoke();
            });

    private static ArcButton BuildTile(
        SvgDocument icon,
        string label,
        Action? onClick,
        string slot,
        Action<PointerEvent>? onPointerClick = null) =>
        new()
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Large,
            OnClick = e =>
            {
                if (onPointerClick is not null)
                {
                    onPointerClick(e);
                }
                else
                {
                    onClick?.Invoke();
                }
            },
            Rest = new AttributeDictionary { ["data-action"] = slot },
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;width:120px;height:84px;padding:8px;",
                    Children =
                    [
                        new Svg(icon) { Style = "width:22px;height:22px;" },
                        new Text(label) { Style = "font-size:12px;" },
                    ],
                },
            ],
        };

    protected override bool PropsEqual(Component other) =>
        other is AwEmptyProjectView o
        && (OnOpenFile is not null) == (o.OnOpenFile is not null)
        && (OnStarOnGitHub is not null) == (o.OnStarOnGitHub is not null);

    protected override void AdoptProps(Component other)
    {
        var o = (AwEmptyProjectView)other;
        OnNewTerminal = o.OnNewTerminal;
        OnNewAgent = o.OnNewAgent;
        OnNewAgentAnchored = o.OnNewAgentAnchored;
        OnOpenFile = o.OnOpenFile;
        OnStarOnGitHub = o.OnStarOnGitHub;
    }
}

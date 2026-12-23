using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>The tunnels of the project's SSH host, each with a switch, and the actions on all of them.</summary>
public sealed class AwTunnelsPanelView : Component
{
    public int RenderVersion { get; set; }

    public IReadOnlyList<AwTunnelRow> Tunnels { get; set; } = [];

    /// <summary>The SSH host the tunnels go over.</summary>
    public string? Host { get; set; }

    public Action<AwTunnelRow>? OnToggleTunnel { get; set; }

    public Action<string>? OnOpenPreviewUrl { get; set; }

    public Action<AwTunnelRow>? OnOpenInBrowser { get; set; }

    public Action<AwTunnelRow>? OnCopyAddress { get; set; }

    public Action? OnAddTunnel { get; set; }

    public Action<AwTunnelRow>? OnEditTunnel { get; set; }

    public Action<AwTunnelRow>? OnDeleteTunnel { get; set; }

    public Action? OnStartAllTunnels { get; set; }

    public Action? OnStopAllTunnels { get; set; }

    protected override void OnMount() => AwExplorerStyles.EnsureRegistered();

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        var rows = new NodeList();
        foreach (var row in Tunnels)
        {
            rows.Add(BuildRow(row));
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "tunnels-panel-view" },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0;",
            Children =
            {
                BuildHeader(),
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1 min-h-0",
                    Children = new NodeList
                    {
                        rows.Count == 0
                            ? BuildEmpty()
                            : new Div { Class = "octopus-tunnel-list", Children = rows },
                    },
                },
            },
        };
    }

    private Div BuildHeader()
    {
        var addTip = L(AppLangResourceKind.TunnelsNew);
        return new Div
        {
            Class = "octopus-explorer-header",
            Children =
            {
                new Span
                {
                    Class = "octopus-explorer-project-title",
                    Children = { new Text(string.IsNullOrWhiteSpace(Host) ? L(AppLangResourceKind.ExplorerTabTunnels) : Host) },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 0; flex-shrink: 0;",
                    Children =
                    {
                        new Div
                        {
                            Class = "octopus-explorer-icon-btn",
                            Attributes =
                            {
                                ["data-slot"] = "tunnels-add-btn",
                                ["title"] = addTip,
                                ["aria-label"] = addTip,
                            },
                            OnClick = _ => OnAddTunnel?.Invoke(),
                            Children = [new Icon { Document = ArcIcons.Plus, Size = "14px" }],
                        },
                        BuildMore("tunnels-more", BuildPanelMenu()),
                    },
                },
            },
        };
    }

    internal IReadOnlyList<ArcMenuItem> BuildPanelMenu() =>
    [
        Item("tunnels-new", AppLangResourceKind.TunnelsNew, ArcIcons.Plus, () => OnAddTunnel?.Invoke()),
        ArcMenuItem.Separator("tunnels-sep-all"),
        Item("tunnels-start-all", AppLangResourceKind.TunnelsStartAll, ArcIcons.Play, () => OnStartAllTunnels?.Invoke()),
        Item("tunnels-stop-all", AppLangResourceKind.TunnelsStopAll, ArcIcons.Square, () => OnStopAllTunnels?.Invoke()),
    ];

    internal IReadOnlyList<ArcMenuItem> BuildRowMenu(AwTunnelRow row)
    {
        var items = new List<ArcMenuItem>();
        if (row.LocalPreviewUrl is { } url)
        {
            items.Add(Item("tunnel-preview", AppLangResourceKind.TunnelsPreview, ArcIcons.Globe, () => OnOpenPreviewUrl?.Invoke(url)));
            items.Add(Item("tunnel-open", AppLangResourceKind.TunnelsOpen, ArcIcons.ExternalLink, () => OnOpenInBrowser?.Invoke(row)));
        }

        items.Add(Item("tunnel-copy", AppLangResourceKind.TunnelsCopyAddress, ArcIcons.Copy, () => OnCopyAddress?.Invoke(row)));
        items.Add(ArcMenuItem.Separator("tunnel-sep-log"));
        items.Add(Item("tunnel-log", AppLangResourceKind.TunnelsShowLog, ArcIcons.FileText, () =>
        {
            row.IsLogOpen = !row.IsLogOpen;
            Invalidate();
        }));
        items.Add(Item("tunnel-edit", AppLangResourceKind.TunnelsEdit, ArcIcons.Pencil, () => OnEditTunnel?.Invoke(row)));
        items.Add(ArcMenuItem.Separator("tunnel-sep-delete"));
        items.Add(Item("tunnel-delete", AppLangResourceKind.TunnelsDelete, ArcIcons.Trash2, () => OnDeleteTunnel?.Invoke(row), danger: true));
        return items;
    }

    private Div BuildRow(AwTunnelRow row)
    {
        var dot = "octopus-tunnel-dot" + (row.IsRunning ? " running" : row.IsBusy ? " busy" : row.IsFailed ? " failed" : string.Empty);
        var body = new Div
        {
            Class = "octopus-tunnel-body",
            Children =
            {
                new Span
                {
                    Class = "octopus-explorer-hint octopus-tunnel-route",
                    Attributes = { ["title"] = row.Route },
                    Children = { new Text(row.Route) },
                },
            },
        };
        if (row.Message is { } message)
        {
            var line = new Span
            {
                Class = "octopus-explorer-hint octopus-tunnel-message"
                    + (row.IsFailed ? " problem" : row.IsWarning ? " warning" : string.Empty),
                Attributes = { ["data-slot"] = "tunnel-message" },
                Children = { new Text(message) },
            };
            if (row.Status.Detail is { Length: > 0 } detail)
            {
                // ssh's own words behind the message.
                line.Attributes["title"] = detail;
            }

            body.Children.Add(line);
        }

        if (row.IsLogOpen)
        {
            body.Children.Add(new Div
            {
                Class = "octopus-tunnel-log",
                Attributes = { ["data-slot"] = "tunnel-log" },
                Children = { new Text(row.LogText) },
            });
        }

        return new Div
        {
            Key = row.Spec.Id,
            Class = "octopus-tunnel-row",
            Attributes = { ["data-slot"] = "tunnel-row-card" },
            Children =
            {
                new Div
                {
                    Class = "octopus-tunnel-head",
                    Children =
                    {
                        new Div { Class = dot },
                        new Span
                        {
                            Class = "octopus-tree-name",
                            Style = "font-weight: 500;",
                            Children = { new Text(row.Title) },
                        },
                        new Switch
                        {
                            Checked = row.IsOn,
                            CheckedChanged = _ => OnToggleTunnel?.Invoke(row),
                            Rest = new AttributeDictionary
                            {
                                ["data-action"] = "tunnel-toggle",
                                ["aria-label"] = L(AppLangResourceKind.TunnelsSwitch),
                            },
                        },
                        BuildMore("tunnel-more", BuildRowMenu(row)),
                    },
                },
                body,
            },
        };
    }

    private Div BuildEmpty() => new()
    {
        Class = "octopus-ex-empty-wrap",
        Children =
        {
            new Div
            {
                Class = "octopus-ex-empty-icon",
                Children = { new Icon { Document = AwExplorerIcons.Waypoints, Size = "18px" } },
            },
            new Span
            {
                Class = "octopus-ex-empty-title",
                Children = { new Text(L(AppLangResourceKind.TunnelsEmptyTitle)) },
            },
            new Span
            {
                Class = "octopus-ex-empty-desc",
                Children = { new Text(AppLangResources.Format(AppLangResourceKind.TunnelsEmptyHint, Host ?? string.Empty)) },
            },
            new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = _ => OnAddTunnel?.Invoke(),
                Children = new NodeList { new Text(L(AppLangResourceKind.TunnelsNew)) },
            },
        },
    };

    private static DropdownMenu BuildMore(string slot, IReadOnlyList<ArcMenuItem> items)
    {
        var tip = L(AppLangResourceKind.TunnelsMore);
        return new DropdownMenu
        {
            Trigger = new Div
            {
                Class = "octopus-explorer-icon-btn",
                Attributes =
                {
                    ["data-slot"] = slot,
                    ["title"] = tip,
                    ["aria-label"] = tip,
                },
                Children = [new Icon { Document = ArcIcons.Ellipsis, Size = "14px" }],
            },
            Items = items,
        };
    }

    private static ArcMenuItem Item(string id, AppLangResourceKind label, SvgDocument icon, Action onClick, bool danger = false) =>
        new(Id: id, Label: L(label), Icon: icon, Danger: danger, OnClick: onClick);

    private static string L(AppLangResourceKind key) => AppLangResources.Get(key);

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwTunnelsPanelView)other;
        RenderVersion = o.RenderVersion;
        Tunnels = o.Tunnels;
        Host = o.Host;
        OnToggleTunnel = o.OnToggleTunnel;
        OnOpenPreviewUrl = o.OnOpenPreviewUrl;
        OnOpenInBrowser = o.OnOpenInBrowser;
        OnCopyAddress = o.OnCopyAddress;
        OnAddTunnel = o.OnAddTunnel;
        OnEditTunnel = o.OnEditTunnel;
        OnDeleteTunnel = o.OnDeleteTunnel;
        OnStartAllTunnels = o.OnStartAllTunnels;
        OnStopAllTunnels = o.OnStopAllTunnels;
    }
}

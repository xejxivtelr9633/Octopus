using System.Text.Json.Nodes;
using Avalonia.Threading;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins;

/// <summary>One menu item contributed by an enabled plugin at a known menu location (e.g. <c>sidebar/project/context</c>).</summary>
public sealed record PluginMenuEntry(
    PluginHost Host,
    string Location,
    MenuEntryContribution Menu,
    string CommandId,
    string Title,
    string? Icon,
    string? Group,
    int Order,
    string PluginName)
{
    public string FullId => $"plugin:{Host.Id}:{CommandId}";
}

/// <summary>
/// Registry of menu contributions (<c>contributes.menus</c>) from enabled plugins, resolved with localized command
/// titles and icons.
/// </summary>
public sealed class PluginMenus
{
    public const string SidebarProjectContext = "sidebar/project/context";
    public const string SidebarItemContext = "sidebar/item/context";

    private readonly PluginManager _manager;
    private readonly PluginWorkbench _workbench;
    private List<PluginMenuEntry> _entries = [];

    public PluginMenus(PluginManager manager, PluginWorkbench workbench)
    {
        _manager = manager;
        _workbench = workbench;
        _manager.HostChanged += (_, _) => Rebuild();
        _manager.RegistrationsChanged += (_, _) => Rebuild();
        Rebuild();
    }

    /// <summary>Raised on the UI thread whenever the available plugin menu entries change.</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<PluginMenuEntry> All => _entries;

    public IReadOnlyList<PluginMenuEntry> GetEntries(string location) =>
        _entries.Where(e => string.Equals(e.Location, location, StringComparison.Ordinal)).ToList();

    public void Execute(PluginMenuEntry entry, Project? project = null, ProjectItem? item = null)
    {
        var context = new JsonObject();
        if (project is not null)
        {
            context["projectId"] = project.Id;
            context["projectName"] = project.Name;
            context["projectPath"] = project.Path;
            context["isHidden"] = project.IsHidden;
        }
        if (item is not null)
        {
            context["itemId"] = item.Id;
            context["itemTitle"] = item.DisplayTitle;
            context["itemKind"] = item.Kind.ToString().ToLowerInvariant();
        }
        _workbench.ExecuteCommand(entry.Host, entry.CommandId, new JsonArray(context));
    }

    private void Rebuild()
    {
        var list = new List<PluginMenuEntry>();
        foreach (var host in _manager.Hosts)
        {
            if (host.State is PluginHostState.Failed or PluginHostState.Stopped) continue;
            var commands = host.Manifest.Contributes.Commands.ToDictionary(c => c.Id, StringComparer.Ordinal);
            var views = host.Manifest.Contributes.Views.ToDictionary(v => v.Id, StringComparer.Ordinal);
            var pluginName = PluginWorkbench.NameOf(host);

            foreach (var (location, entries) in host.Manifest.Contributes.Menus)
            {
                foreach (var menu in entries)
                {
                    string title;
                    string? icon = null;
                    if (commands.TryGetValue(menu.Command, out var cmd))
                    {
                        title = cmd.Localized.Pick(PluginText.Language, "title") ?? cmd.Title;
                        icon = cmd.Icon;
                    }
                    else if (views.TryGetValue(menu.Command, out var view))
                    {
                        title = PluginWorkbench.LocalizedTitle(view);
                        icon = view.Icon;
                    }
                    else
                    {
                        title = menu.Command;
                    }
                    list.Add(new PluginMenuEntry(host, location, menu, menu.Command, title, icon, menu.Group, menu.Order, pluginName));
                }
            }
        }

        list.Sort((a, b) =>
        {
            var loc = string.CompareOrdinal(a.Location, b.Location);
            if (loc != 0) return loc;
            var grp = string.CompareOrdinal(a.Group ?? "", b.Group ?? "");
            if (grp != 0) return grp;
            var ord = a.Order.CompareTo(b.Order);
            if (ord != 0) return ord;
            return string.CompareOrdinal(a.CommandId, b.CommandId);
        });

        Dispatcher.UIThread.Post(() =>
        {
            _entries = list;
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }
}

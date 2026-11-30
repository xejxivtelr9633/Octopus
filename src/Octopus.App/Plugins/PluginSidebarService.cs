using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Octopus.App.Plugins.Rendering;
using Octopus.Core.Plugins;
using Octopus.Core.Settings;
using Octopus.Plugins.Runtime;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Plugins;

/// <summary>One sidebar section contributed by an enabled plugin (<c>contributes.sidebarSections</c>).</summary>
public sealed class PluginSidebarSectionItem(PluginHost host, NamedContribution contribution)
{
    public PluginHost Host { get; } = host;
    public NamedContribution Contribution { get; } = contribution;
    public string Id => Contribution.Id;
    public string? Icon => Contribution.Icon;
    public string DisplayTitle => Contribution.Localized.Pick(PluginText.Language, "title") ?? Contribution.Title ?? Contribution.Id;
    public string PluginName => PluginWorkbench.NameOf(Host);
}

/// <summary>One full primary sidebar layout contributed by an enabled plugin (<c>contributes.sidebarLayouts</c>).</summary>
public sealed class PluginSidebarLayoutItem(PluginHost host, SidebarLayoutContribution contribution)
{
    public PluginHost Host { get; } = host;
    public SidebarLayoutContribution Contribution { get; } = contribution;
    public string Id => Contribution.Id;
    public string ModeKey => SidebarLayoutModes.ForPlugin(Contribution.Id);
    public string? Icon => Contribution.Icon;
    public string DisplayTitle => Contribution.Localized.Pick(PluginText.Language, "title") ?? Contribution.Title;
    public string? DisplayDescription => Contribution.Localized.Pick(PluginText.Language, "description") ?? Contribution.Description;
    public string PluginName => PluginWorkbench.NameOf(Host);
}

/// <summary>One workbench layout preset contributed by an enabled plugin (<c>contributes.layoutPresets</c>).</summary>
public sealed class PluginLayoutPresetItem(PluginHost host, LayoutPresetContribution contribution)
{
    public PluginHost Host { get; } = host;
    public LayoutPresetContribution Contribution { get; } = contribution;
    public string Id => Contribution.Id;
    public string DisplayTitle => Contribution.Localized.Pick(PluginText.Language, "title") ?? Contribution.Title;
    public string? DisplayDescription => Contribution.Localized.Pick(PluginText.Language, "description") ?? Contribution.Description;
    public string PluginName => PluginWorkbench.NameOf(Host);
}

/// <summary>
/// Registry of plugin-contributed sidebar sections, custom sidebar layouts, and workbench layout presets.
/// </summary>
public sealed class PluginSidebarService
{
    private readonly PluginManager _manager;
    private List<PluginSidebarSectionItem> _sections = [];
    private List<PluginSidebarLayoutItem> _layouts = [];
    private List<PluginLayoutPresetItem> _presets = [];

    public PluginSidebarService(PluginManager manager)
    {
        _manager = manager;
        _manager.HostChanged += (_, _) => Rebuild();
        _manager.RegistrationsChanged += (_, _) => Rebuild();
        Rebuild();
    }

    public IReadOnlyList<PluginSidebarSectionItem> Sections => _sections;
    public IReadOnlyList<PluginSidebarLayoutItem> Layouts => _layouts;
    public IReadOnlyList<PluginLayoutPresetItem> LayoutPresets => _presets;

    /// <summary>Raised on the UI thread when any sidebar section, sidebar layout, or layout preset changes.</summary>
    public event EventHandler? Changed;

    public PluginSidebarSectionItem? FindSection(string id) =>
        _sections.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));

    public PluginSidebarLayoutItem? FindLayout(string id) =>
        _layouts.FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.Ordinal));

    public PluginLayoutPresetItem? FindLayoutPreset(string id) =>
        _presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    private void Rebuild()
    {
        var activeHosts = _manager.Hosts
            .Where(h => h.State is not (PluginHostState.Failed or PluginHostState.Stopped))
            .ToList();

        var sections = activeHosts
            .SelectMany(h => h.Manifest.Contributes.SidebarSections.Select(s => new PluginSidebarSectionItem(h, s)))
            .OrderBy(i => i.Host.Id, StringComparer.Ordinal)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .ToList();

        var layouts = activeHosts
            .SelectMany(h => h.Manifest.Contributes.SidebarLayouts.Select(l => new PluginSidebarLayoutItem(h, l)))
            .OrderBy(i => i.Host.Id, StringComparer.Ordinal)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .ToList();

        var presets = activeHosts
            .SelectMany(h => h.Manifest.Contributes.LayoutPresets.Select(p => new PluginLayoutPresetItem(h, p)))
            .OrderBy(i => i.Host.Id, StringComparer.Ordinal)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .ToList();

        Dispatcher.UIThread.Post(() =>
        {
            _sections = sections;
            _layouts = layouts;
            _presets = presets;
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }
}

/// <summary>
/// Hosts a declarative plugin UI tree for either a full primary sidebar layout (<c>kind = "sidebarLayout"</c>)
/// or a sidebar section (<c>kind = "sidebarSection"</c>).
/// </summary>
public sealed class PluginSidebarSurfaceHost : UserControl, IPluginSurface, IDisposable
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    private readonly string _providerKind;
    private readonly string _providerId;
    private readonly PluginWorkbench _workbench;
    private readonly PluginSidebarService _sidebar;
    private readonly IPluginProjectContext _projects;
    private readonly Border _host = new();
    private PluginHost? _plugin;
    private UiRenderer? _renderer;
    private Control? _rendered;
    private bool _opening;
    private bool _open;
    private bool _disposed;
    private bool _surfaceVisible;
    private JsonNode? _savedState;

    public PluginSidebarSurfaceHost(
        string providerKind,
        string providerId,
        PluginWorkbench workbench,
        PluginSidebarService sidebar,
        IPluginProjectContext projects)
    {
        _providerKind = providerKind;
        _providerId = providerId;
        _workbench = workbench;
        _sidebar = sidebar;
        _projects = projects;
        Content = _host;
        _workbench.Manager.HostChanged += OnHostChanged;
    }

    public string ProviderKind => _providerKind;
    public string ProviderId => _providerId;
    public string InstanceId => $"{_providerKind}:{_providerId}";

    public void SetSurfaceVisible(bool visible)
    {
        if (_surfaceVisible == visible) return;
        _surfaceVisible = visible;
        if (visible && !_open && !_opening && !_disposed)
        {
            _ = OpenAsync();
        }
        if (_open && _plugin is { } plugin)
        {
            _ = PluginWorkbench.InvokeQuietlyAsync(plugin, "view.visibility", new JsonArray(JsonValue.Create(InstanceId), JsonValue.Create(visible)));
        }
    }

    private PluginHost? ResolveOwnerHost() => _providerKind switch
    {
        "sidebarLayout" => _sidebar.FindLayout(_providerId)?.Host,
        "sidebarSection" => _sidebar.FindSection(_providerId)?.Host,
        _ => null,
    };

    private async Task OpenAsync()
    {
        _opening = true;
        try
        {
            ShowLoading();
            var ownerHost = ResolveOwnerHost();
            if (ownerHost is null)
            {
                ShowUnavailable(PluginText.Get("提供此侧边栏扩展的插件未启用。", "The plugin providing this sidebar extension is not enabled."), _providerId);
                return;
            }
            var plugin = await _workbench.Manager.EnsureActiveAsync(ownerHost.Id);
            if (plugin is null)
            {
                ShowError(PluginText.Get($"插件 {PluginWorkbench.NameOf(ownerHost)} 没有运行。", $"The plugin {PluginWorkbench.NameOf(ownerHost)} is not running."), ownerHost.LastError);
                return;
            }
            if (!plugin.Providers.Contains((_providerKind, _providerId)))
            {
                var apiName = _providerKind == "sidebarLayout" ? "octopus.sidebar.registerLayout" : "octopus.sidebar.registerSection";
                ShowError(
                    PluginText.Get("插件没有注册此侧边栏视图。", "The plugin did not register this sidebar view."),
                    $"{apiName}('{_providerId}', …) was not called in activate().");
                return;
            }

            _plugin = plugin;
            _renderer = new UiRenderer(_workbench.SinkFor(plugin, InstanceId), plugin.Package.Directory);
            _workbench.Attach(plugin.Id, InstanceId, this);
            var currentProject = _projects.Current;
            var context = new JsonObject
            {
                ["instanceId"] = InstanceId,
                ["project"] = currentProject is null ? null : new JsonObject
                {
                    ["id"] = currentProject.Id,
                    ["name"] = currentProject.Name,
                    ["path"] = currentProject.Path,
                    ["deviceKey"] = currentProject.DeviceKey,
                    ["locationKind"] = currentProject.LocationKind,
                    ["sshHost"] = currentProject.SshHost,
                    ["remoteHost"] = currentProject.RemoteHost,
                },
                ["state"] = _savedState?.DeepClone(),
                ["visible"] = _surfaceVisible,
                ["size"] = SizeOf(Bounds.Size),
            };
            var json = await plugin.InvokeAsync("view.open", new JsonArray(JsonValue.Create(_providerKind), JsonValue.Create(_providerId), context), OpenTimeout);
            var result = JsonNode.Parse(json) as JsonObject;
            _open = true;
            Render(result?["tree"]);
            if (!_surfaceVisible)
            {
                _ = PluginWorkbench.InvokeQuietlyAsync(plugin, "view.visibility", new JsonArray(JsonValue.Create(InstanceId), JsonValue.Create(false)));
            }
        }
        catch (PluginInvokeException e) { ShowError(PluginText.Get("侧边栏扩展打开失败。", "The sidebar extension failed to open."), e.Message); }
        catch (TimeoutException e) { ShowError(PluginText.Get("侧边栏扩展打开超时。", "The sidebar extension took too long to open."), e.Message); }
        catch (JsonException e) { ShowError(PluginText.Get("侧边栏扩展返回的内容无法读取。", "The sidebar extension returned invalid UI data."), e.Message); }
        finally { _opening = false; }
    }

    private static JsonObject SizeOf(Size size) => new()
    {
        ["class"] = size.Width switch { 0 => "compact", < 480 => "compact", < 1100 => "regular", _ => "wide" },
        ["width"] = Math.Round(size.Width),
        ["height"] = Math.Round(size.Height),
    };

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        var before = SizeOf(e.PreviousSize)["class"]!.GetValue<string>();
        var after = SizeOf(e.NewSize)["class"]!.GetValue<string>();
        if (_open && _plugin is { } plugin && before != after)
        {
            plugin.Emit("view.resize", SizeOf(e.NewSize), args => args?["instanceId"]?.GetValue<string>() == InstanceId);
        }
    }

    public void Update(JsonNode? tree)
    {
        if (_open && !_disposed) Render(tree);
    }

    public void Error(string message) => _plugin?.Write(PluginLogLevel.Error, $"{InstanceId} render: {message}");

    public void SaveState(JsonNode? state) => _savedState = state?.DeepClone();

    private void Render(JsonNode? tree)
    {
        if (_renderer is null) return;
        var previous = _rendered;
        _rendered = _renderer.Render(tree, previous);
        if (!ReferenceEquals(_host.Child, _rendered)) _host.Child = _rendered;
    }

    private void OnHostChanged(object? sender, PluginHost host)
    {
        if (_plugin is not null && host.Id != _plugin.Id) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            switch (host.State)
            {
                case PluginHostState.Crashed or PluginHostState.Stopped or PluginHostState.Failed or PluginHostState.Inactive when _open && host.Id == _plugin?.Id:
                    _open = false;
                    _workbench.Detach(host.Id, InstanceId, this);
                    if (host.State == PluginHostState.Crashed) ShowLoading();
                    else ShowError(PluginText.Get("插件已停止。", "The plugin stopped."), host.LastError);
                    break;
                case PluginHostState.Running when !_open && !_opening && _surfaceVisible && ResolveOwnerHost()?.Id == host.Id:
                    _ = OpenAsync();
                    break;
            }
        });
    }

    private void ShowLoading()
    {
        UiRenderer.DisposeTree(_rendered);
        _rendered = null;
        _host.Child = new Skeleton { IsLoading = true, Lines = 4, Margin = new Thickness(12) };
    }

    private void ShowUnavailable(string message, string? detail)
    {
        UiRenderer.DisposeTree(_rendered);
        _rendered = null;
        _host.Child = new EmptyState
        {
            Title = PluginText.Get("扩展不可用", "Extension unavailable"),
            Description = detail is null ? message : $"{message}\n{detail}",
            Icon = new LucideIcon { Kind = LucideIconKind.Puzzle, Size = 22 },
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10),
        };
    }

    private void ShowError(string message, string? detail)
    {
        UiRenderer.DisposeTree(_rendered);
        _rendered = null;
        var retry = new TKCode.Arc.Button { Content = PluginText.Get("重试", "Retry"), Variant = ButtonVariant.Secondary, Size = ControlSize.Small };
        retry.Click += async (_, _) =>
        {
            if (ResolveOwnerHost() is { } owner && owner.State is PluginHostState.Stopped or PluginHostState.Failed)
            {
                await _workbench.Manager.ReloadAsync(owner.Id);
            }
            if (!_opening) await OpenAsync();
        };
        var body = new StackPanel { Spacing = 8, Margin = new Thickness(10), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        body.Children.Add(new EmptyState
        {
            Title = message,
            Description = detail ?? "",
            Icon = new LucideIcon { Kind = LucideIconKind.TriangleAlert, Size = 22 },
        });
        body.Children.Add(retry);
        _host.Child = body;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _workbench.Manager.HostChanged -= OnHostChanged;
        if (_open && _plugin is { } plugin)
        {
            _workbench.Detach(plugin.Id, InstanceId, this);
            _ = PluginWorkbench.InvokeQuietlyAsync(plugin, "view.close", new JsonArray(JsonValue.Create(InstanceId)));
        }
        UiRenderer.DisposeTree(_rendered);
        _rendered = null;
    }
}

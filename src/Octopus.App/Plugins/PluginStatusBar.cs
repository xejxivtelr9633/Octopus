using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Composition;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Shell;
using Octopus.Core.Plugins;
using Octopus.Plugins.Runtime;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Icons.Lucide;
using static Octopus.App.Plugins.Rendering.UiProps;

namespace Octopus.App.Plugins;

/// <summary>One live status item rendered in the bottom status bar (<c>contributes.statusBar</c>).</summary>
public sealed partial class PluginStatusBarItem(PluginHost plugin, StatusBarContribution contribution) : ObservableObject
{
    public PluginHost Plugin { get; } = plugin;
    public StatusBarContribution Contribution { get; } = contribution;
    public string Id => Contribution.Id;
    public StatusBarAlignment Alignment => Contribution.Alignment;
    public int Order => Contribution.Order;
    public string DisplayTitle => Contribution.Localized.Pick(PluginText.Language, "title") ?? Contribution.Title;
    public string PluginName => PluginWorkbench.NameOf(Plugin);

    [ObservableProperty] public partial string? Text { get; set; }
    [ObservableProperty] public partial string? Icon { get; set; } = contribution.Icon;
    [ObservableProperty] public partial string? Tooltip { get; set; }
    /// <summary>default, accent, success, warning, danger.</summary>
    [ObservableProperty] public partial string? Level { get; set; }
    [ObservableProperty] public partial bool IsShown { get; set; } = true;

    public event EventHandler? Updated;

    internal void ApplyUpdate(JsonObject state)
    {
        var changed = false;
        if (state.ContainsKey("text")) { var v = PluginStatusBar.Trim(Str(state, "text")); if (Text != v) { Text = v; changed = true; } }
        if (state.ContainsKey("icon")) { var v = Str(state, "icon"); if (Icon != v) { Icon = v; changed = true; } }
        if (state.ContainsKey("tooltip")) { var v = Str(state, "tooltip"); if (Tooltip != v) { Tooltip = v; changed = true; } }
        if (state.ContainsKey("level")) { var v = Str(state, "level"); if (Level != v) { Level = v; changed = true; } }
        if (state.ContainsKey("visible")) { var v = Bool(state, "visible") ?? true; if (IsShown != v) { IsShown = v; changed = true; } }
        if (changed) Updated?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Static manifest entry for a plugin-contributed status bar item (used by the Layout Customizer).</summary>
public sealed record DeclaredStatusBarItem(PluginHost Host, StatusBarContribution Contribution)
{
    public string Id => Contribution.Id;
    public string DisplayTitle => Contribution.Localized.Pick(PluginText.Language, "title") ?? Contribution.Title;
    public string PluginName => PluginWorkbench.NameOf(Host);
}

/// <summary>
/// Registry of all bottom status bar items contributed by plugins (<c>contributes.statusBar</c>).
/// </summary>
public sealed class PluginStatusBar
{
    public const int MaxPerPlugin = 4;
    public const int MaxText = 72;

    private readonly PluginManager _manager;
    private List<DeclaredStatusBarItem> _declared = [];

    public PluginStatusBar(PluginManager manager)
    {
        _manager = manager;
        _manager.HostChanged += (_, _) => RebuildDeclared();
        _manager.RegistrationsChanged += (_, _) => RebuildDeclared();
        RebuildDeclared();
    }

    public ObservableCollection<PluginStatusBarItem> Items { get; } = [];
    public IReadOnlyList<DeclaredStatusBarItem> DeclaredItems => _declared;

    public event EventHandler? Changed;

    public void Create(PluginHost plugin, string id)
    {
        var contribution = plugin.Manifest.Contributes.StatusBar.FirstOrDefault(s => s.Id == id);
        if (contribution is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"Status bar item \"{id}\" is not declared under contributes.statusBar; it is not shown.");
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (Items.Any(i => i.Plugin.Id == plugin.Id && i.Id == id)) return;
            if (Items.Count(i => i.Plugin.Id == plugin.Id) >= MaxPerPlugin) return;
            var item = new PluginStatusBarItem(plugin, contribution);
            var index = 0;
            while (index < Items.Count && CompareOrder(Items[index], item) <= 0) index++;
            Items.Insert(index, item);
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    public void Update(PluginHost plugin, string id, JsonObject state) => Dispatcher.UIThread.Post(() =>
    {
        if (Items.FirstOrDefault(i => i.Plugin.Id == plugin.Id && i.Id == id) is not { } item) return;
        item.ApplyUpdate(state);
    });

    public void Remove(PluginHost plugin, string id) => Dispatcher.UIThread.Post(() =>
    {
        if (Items.FirstOrDefault(i => i.Plugin.Id == plugin.Id && i.Id == id) is { } item)
        {
            Items.Remove(item);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    });

    public void RemoveAll(PluginHost plugin) => Dispatcher.UIThread.Post(() =>
    {
        var removed = false;
        foreach (var item in Items.Where(i => i.Plugin.Id == plugin.Id).ToList())
        {
            Items.Remove(item);
            removed = true;
        }
        if (removed) Changed?.Invoke(this, EventArgs.Empty);
    });

    internal static string? Trim(string? text) => text is { Length: > MaxText } ? text[..(MaxText - 1)] + "…" : text;

    private static int CompareOrder(PluginStatusBarItem a, PluginStatusBarItem b)
    {
        var ord = a.Order.CompareTo(b.Order);
        if (ord != 0) return ord;
        var plug = string.CompareOrdinal(a.Plugin.Id, b.Plugin.Id);
        if (plug != 0) return plug;
        return string.CompareOrdinal(a.Id, b.Id);
    }

    private void RebuildDeclared()
    {
        var list = _manager.Hosts
            .Where(h => h.State is not (PluginHostState.Failed or PluginHostState.Stopped))
            .SelectMany(h => h.Manifest.Contributes.StatusBar.Select(s => new DeclaredStatusBarItem(h, s)))
            .OrderBy(i => i.Contribution.Order)
            .ThenBy(i => i.Host.Id, StringComparer.Ordinal)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .ToList();

        Dispatcher.UIThread.Post(() =>
        {
            _declared = list;
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }
}

/// <summary>Compact horizontal strip rendering plugin status bar items on either side of the bottom status bar.</summary>
public sealed class StatusBarPluginStrip : Panel
{
    public static readonly StyledProperty<StatusBarAlignment> AlignmentProperty =
        AvaloniaProperty.Register<StatusBarPluginStrip, StatusBarAlignment>(nameof(Alignment), StatusBarAlignment.Left);

    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
    private readonly Popover _popover = new() { Placement = PopoverPlacement.Top, Alignment = PopoverAlignment.Start };
    private PluginStatusBar? _statusBar;
    private WorkbenchLayoutService? _layout;

    public StatusBarPluginStrip()
    {
        VerticalAlignment = VerticalAlignment.Center;
        Children.Add(_row);
        Children.Add(_popover);
    }

    public StatusBarAlignment Alignment
    {
        get => GetValue(AlignmentProperty);
        set => SetValue(AlignmentProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AlignmentProperty)
        {
            _popover.Alignment = Alignment == StatusBarAlignment.Right ? PopoverAlignment.End : PopoverAlignment.Start;
            if (_statusBar is not null) Rebuild();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_statusBar is not null || Design.IsDesignMode) return;
        _popover.Alignment = Alignment == StatusBarAlignment.Right ? PopoverAlignment.End : PopoverAlignment.Start;
        _statusBar = AppHost.Get<PluginStatusBar>();
        _layout = AppHost.Get<WorkbenchLayoutService>();
        _statusBar.Items.CollectionChanged += OnCollectionChanged;
        _layout.Changed += OnLayoutChanged;
        Rebuild();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _statusBar?.Items.CollectionChanged -= OnCollectionChanged;
        _statusBar = null;
        _layout?.Changed -= OnLayoutChanged;
        _layout = null;
        ClearButtons();
    }

    private void OnCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => Rebuild();
    private void OnLayoutChanged(object? sender, EventArgs e) => Rebuild();

    private void ClearButtons()
    {
        foreach (var old in _row.Children.OfType<StatusBarButton>()) old.Release();
        _row.Children.Clear();
    }

    private void Rebuild()
    {
        if (_statusBar is null) return;
        ClearButtons();
        var alignment = Alignment;
        foreach (var item in _statusBar.Items)
        {
            if (item.Alignment != alignment) continue;
            if (_layout is not null && !_layout.IsStatusBarItemVisible(item.Id)) continue;
            _row.Children.Add(new StatusBarButton(item, _popover));
        }
    }

    private sealed class StatusBarButton : TKCode.Arc.Button
    {
        private readonly PluginStatusBarItem _item;
        private readonly LucideIcon _icon = new() { Size = 12, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _text = new()
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        private readonly Popover _popover;
        private Control? _rendered;
        private UiRenderer? _renderer;
        private string? _instanceId;
        private readonly List<IDisposable> _bindings = [];
        private ArcDesignTokenKind? _boundColor;

        protected override Type StyleKeyOverride => typeof(TKCode.Arc.Button);

        public StatusBarButton(PluginStatusBarItem item, Popover popover)
        {
            _item = item;
            _popover = popover;
            Variant = ButtonVariant.Ghost;
            Size = ControlSize.Small;
            Height = 20;
            MinHeight = 20;
            Padding = new Thickness(6, 0);
            VerticalAlignment = VerticalAlignment.Center;
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _icon, _text },
            };
            item.Updated += OnItemUpdated;
            Click += async (_, _) => await OnClickAsync();
            Apply();
        }

        private void OnItemUpdated(object? sender, EventArgs e) => Apply();

        public void Release()
        {
            _item.Updated -= OnItemUpdated;
            foreach (var b in _bindings) b.Dispose();
            _bindings.Clear();
            _boundColor = null;
            UiRenderer.DisposeTree(_rendered);
            _rendered = null;
        }

        private void Apply()
        {
            IsVisible = _item.IsShown && (!string.IsNullOrEmpty(_item.Text) || !string.IsNullOrEmpty(_item.Icon));
            _text.Text = _item.Text;
            _text.IsVisible = !string.IsNullOrEmpty(_item.Text);
            var kind = UiIcons.Parse(_item.Icon);
            _icon.IsVisible = kind is not null;
            if (kind is { } k) _icon.Kind = k;

            var color = UiLayout.ColorToken(_item.Level is "accent" or "success" or "warning" or "danger" ? _item.Level : null)
                ?? ArcDesignTokenKind.TextSecondary;
            if (_boundColor != color)
            {
                _boundColor = color;
                foreach (var b in _bindings) b.Dispose();
                _bindings.Clear();
                if (color == ArcDesignTokenKind.TextSecondary)
                {
                    _bindings.Add(_text.Bind(TextBlock.ForegroundProperty, _text.GetResourceObservable("OctopusThemeStatusBarForeground")));
                    _bindings.Add(_icon.Bind(LucideIcon.ForegroundProperty, _icon.GetResourceObservable("OctopusThemeStatusBarForeground")));
                }
                else
                {
                    _bindings.Add(ArcTokens.Bind(_text, TextBlock.ForegroundProperty, color, Avalonia.Data.BindingPriority.LocalValue));
                    _bindings.Add(ArcTokens.Bind(_icon, LucideIcon.ForegroundProperty, color, Avalonia.Data.BindingPriority.LocalValue));
                }
            }

            ToolTip.SetTip(this, _item.Tooltip is { Length: > 0 } tip
                ? $"{tip}\n— {_item.PluginName}"
                : $"{_item.DisplayTitle}\n— {_item.PluginName}");
        }

        private async Task OnClickAsync()
        {
            if (_popover.IsOpen)
            {
                _popover.Close();
                return;
            }
            var plugin = _item.Plugin;
            var json = await PluginWorkbench.InvokeQuietlyAsync(plugin, $"statusBar.click:{_item.Id}", []);
            if (json is null || JsonNode.Parse(json) is not JsonObject result || result["tree"] is not { } tree) return;
            var workbench = AppHost.Get<PluginWorkbench>();
            _instanceId = result["instanceId"]?.GetValue<string>() ?? $"statusBar:{_item.Id}";
            _renderer ??= new UiRenderer(workbench.SinkFor(plugin, _instanceId), plugin.Package.Directory);
            var instanceId = _instanceId;
            var host = new Border { Padding = new Thickness(12) };
            var scroll = new ScrollArea { Content = host, MinWidth = 260, MaxWidth = 380, MaxHeight = 460, FadeLength = 0 };
            var surface = new PopoverSurface(this, host);
            UiRenderer.DisposeTree(_rendered);
            _rendered = null;
            surface.Update(tree.DeepClone());
            workbench.Attach(plugin.Id, instanceId, surface);
            _popover.Content = scroll;
            EventHandler<OverlayClosedEventArgs>? closed = null;
            closed = (_, _) =>
            {
                _popover.Closed -= closed;
                workbench.Detach(plugin.Id, instanceId, surface);
                UiRenderer.DisposeTree(_rendered);
                _rendered = null;
                _popover.Content = null;
                _ = PluginWorkbench.InvokeQuietlyAsync(plugin, "view.close", new JsonArray(JsonValue.Create(instanceId)));
            };
            _popover.Closed += closed;
            _popover.ShowAt(this);
        }

        private sealed class PopoverSurface(StatusBarButton owner, Border host) : IPluginSurface
        {
            public void Update(JsonNode? tree)
            {
                owner._rendered = owner._renderer!.Render(tree, owner._rendered);
                if (!ReferenceEquals(host.Child, owner._rendered)) host.Child = owner._rendered;
            }
        }
    }
}

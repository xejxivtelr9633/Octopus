using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Octopus.App.AgentGui;
using Octopus.App.Services;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Icons.Lucide;
using static Octopus.App.Plugins.Rendering.UiProps;
using ArcTabItem = TKCode.Arc.TabItem;
using ArcTreeView = TKCode.Arc.TreeView;

namespace Octopus.App.Plugins.Rendering;

/// <summary>
/// The component catalog of design/plugins/05-界面能力.md §4, each mapped to an Arc control. Where Arc has nothing
/// (dividers, the generic list) a plain Avalonia control with design tokens stands in; those gaps are listed in
/// design/plugins/10-分期与风险.md §3.
/// </summary>
internal static class UiComponents
{
    private static readonly Dictionary<string, IUiComponent> All = new(StringComparer.Ordinal)
    {
        ["Column"] = new Flex(Orientation.Vertical),
        ["Row"] = new Flex(Orientation.Horizontal),
        ["Form"] = new Flex(Orientation.Vertical),
        ["Field"] = new Flex(Orientation.Vertical),
        ["Grid"] = new GridComponent(),
        ["Stack"] = new StackComponent(),
        ["Scroll"] = new ScrollComponent(),
        ["Card"] = new CardComponent(),
        ["Section"] = new SectionComponent(),
        ["Toolbar"] = new Flex(Orientation.Horizontal, defaultGap: 1),
        ["Tabs"] = new TabsComponent(),
        ["Split"] = new SplitComponent(),
        ["Divider"] = new DividerComponent(),
        ["Spacer"] = new SpacerComponent(),
        ["Text"] = new TextComponent(),
        ["Markdown"] = new MarkdownComponent(),
        ["Code"] = new CodeComponent(),
        ["Icon"] = new IconComponent(),
        ["Badge"] = new BadgeComponent(),
        ["Kbd"] = new KbdComponent(),
        ["Progress"] = new ProgressComponent(),
        ["Spinner"] = new SpinnerComponent(),
        ["Skeleton"] = new SkeletonComponent(),
        ["Alert"] = new AlertComponent(),
        ["EmptyState"] = new EmptyStateComponent(),
        ["Link"] = new LinkComponent(),
        ["Tooltip"] = new TooltipComponent(),
        ["Meter"] = new MeterComponent(),
        ["Ring"] = new RingComponent(),
        ["Countdown"] = new CountdownComponent(),
        ["RelativeTime"] = new RelativeTimeComponent(),
        ["Stat"] = new StatComponent(),
        ["BarChart"] = new BarChartComponent(),
        ["LineChart"] = new LineChartComponent(),
        ["Sparkline"] = new SparklineComponent(),
        ["JsonView"] = new JsonViewComponent(),
        ["Button"] = new ButtonComponent(icon: false),
        ["IconButton"] = new ButtonComponent(icon: true),
        ["Input"] = new TextFieldComponent<Input>(),
        ["Textarea"] = new TextFieldComponent<Textarea>(),
        ["Password"] = new TextFieldComponent<PasswordField>(),
        ["Search"] = new TextFieldComponent<SearchField>(),
        ["NumberField"] = new NumberComponent(),
        ["Select"] = new SelectComponent(),
        ["Combobox"] = new SelectComponent(),
        ["Checkbox"] = new CheckComponent(isSwitch: false),
        ["Switch"] = new CheckComponent(isSwitch: true),
        ["RadioGroup"] = new RadioComponent(),
        ["Segmented"] = new SegmentedComponent(),
        ["Slider"] = new SliderComponent(),
        ["DatePicker"] = new DatePickerComponent(),
        ["TagInput"] = new TagInputComponent(),
        ["PathPicker"] = new PathPickerComponent(),
        ["List"] = new ListComponent(),
        ["Tree"] = new TreeComponent(),
        ["Table"] = new TableComponent(),
        ["Menu"] = new MenuComponent(),
        ["Popover"] = new PopoverComponent(),
    };

    public static IUiComponent? Find(string type) => All.GetValueOrDefault(type);

    public static IReadOnlyCollection<string> Types => All.Keys;
}

// ============================================================================ layout

/// <summary>Column and Row: children in a line, spaced by <c>gap</c>; a child with <c>grow</c> takes the free space.</summary>
internal sealed class Flex(Orientation orientation, double defaultGap = 0) : IUiComponent
{
    public bool HasChildren => true;

    public Control Create(NodeState state, UiRenderer renderer) => new Border { Child = new Grid() };

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var border = (Border)control;
        var p = state.Props;
        border.Padding = UiLayout.Spacing(p["padding"]);
        if (UiLayout.SurfaceToken(Str(p, "background")) is { } surface) UiRenderer.BindToken(state, border, Border.BackgroundProperty, surface);
        else border.Background = null;
        if (UiLayout.BorderToken(Str(p, "border")) is { } line)
        {
            border.BorderThickness = new Thickness(1);
            border.CornerRadius = new CornerRadius(6);
            UiRenderer.BindToken(state, border, Border.BorderBrushProperty, line);
        }
        else
        {
            border.BorderThickness = default;
        }
    }

    public void SetChildren(Control control, NodeState state, IReadOnlyList<Control> children)
    {
        var p = state.Props;
        var gap = UiLayout.Space(Num(p, "gap") ?? defaultGap);
        var wrap = Bool(p, "wrap") == true && orientation == Orientation.Horizontal;
        var border = (Border)control;
        if (wrap)
        {
            var panel = border.Child as WrapPanel ?? new WrapPanel();
            border.Child = panel;
            Replace(panel.Children, children);
            panel.ItemSpacing = gap;
            panel.LineSpacing = gap;
            return;
        }
        var grid = border.Child as Grid ?? new Grid();
        border.Child = grid;
        grid.RowSpacing = orientation == Orientation.Vertical ? gap : 0;
        grid.ColumnSpacing = orientation == Orientation.Horizontal ? gap : 0;
        var lengths = new List<GridLength>(children.Count);
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            var grow = child.Tag is NodeState s ? Num(s.Props, "grow") ?? 0 : 0;
            lengths.Add(grow > 0 ? new GridLength(grow, GridUnitType.Star) : GridLength.Auto);
            if (orientation == Orientation.Vertical)
            {
                Grid.SetRow(child, i);
                Grid.SetColumn(child, 0);
                if (Str(p, "align") is { } align) child.HorizontalAlignment = UiLayout.Horizontal(align);
            }
            else
            {
                Grid.SetColumn(child, i);
                Grid.SetRow(child, 0);
                child.VerticalAlignment = UiLayout.Vertical(Str(p, "align") ?? "center");
            }
        }
        if (orientation == Orientation.Horizontal && Str(p, "justify") is { } justify && children.All(c => c.Tag is not NodeState s || (Num(s.Props, "grow") ?? 0) == 0))
        {
            // "between": a star column between every pair pushes them apart; start/center/end align the whole row.
            if (justify == "between" && children.Count > 1)
            {
                lengths.Clear();
                for (var i = 0; i < children.Count; i++)
                {
                    lengths.Add(GridLength.Auto);
                    if (i < children.Count - 1) lengths.Add(GridLength.Star);
                    Grid.SetColumn(children[i], i * 2);
                }
            }
            else
            {
                grid.HorizontalAlignment = UiLayout.Horizontal(justify);
            }
        }
        SetRows(grid, orientation == Orientation.Vertical ? lengths : []);
        SetColumns(grid, orientation == Orientation.Horizontal ? lengths : []);
        Replace(grid.Children, children);
    }

    /// <summary>Gives the grid these rows; when it has them already nothing is touched, so the grid is not laid out again for nothing.</summary>
    internal static void SetRows(Grid grid, IReadOnlyList<GridLength> heights)
    {
        if (grid.RowDefinitions.Select(r => r.Height).SequenceEqual(heights)) return;
        grid.RowDefinitions.Clear();
        foreach (var height in heights) grid.RowDefinitions.Add(new RowDefinition(height));
    }

    /// <summary>Gives the grid these columns; when it has them already nothing is touched.</summary>
    internal static void SetColumns(Grid grid, IReadOnlyList<GridLength> widths)
    {
        if (grid.ColumnDefinitions.Select(c => c.Width).SequenceEqual(widths)) return;
        grid.ColumnDefinitions.Clear();
        foreach (var width in widths) grid.ColumnDefinitions.Add(new ColumnDefinition(width));
    }

    internal static void Replace(Avalonia.Controls.Controls target, IReadOnlyList<Control> children)
    {
        if (target.Count == children.Count && target.Zip(children).All(pair => ReferenceEquals(pair.First, pair.Second)))
        {
            return;
        }
        target.Clear();
        foreach (var child in children)
        {
            if (child.Parent is Panel old) old.Children.Remove(child);
            else if (child.Parent is Decorator decorator) decorator.Child = null;
            else if (child.Parent is ContentControl content) content.Content = null;
            target.Add(child);
        }
    }
}

internal sealed class GridComponent : IUiComponent
{
    public bool HasChildren => true;
    public Control Create(NodeState state, UiRenderer renderer) => new Grid();
    public void Update(Control control, NodeState state, UiRenderer renderer) { }

    public void SetChildren(Control control, NodeState state, IReadOnlyList<Control> children)
    {
        var grid = (Grid)control;
        var p = state.Props;
        var gap = UiLayout.Space(Num(p, "gap") ?? 2);
        var columns = Num(p, "columns") is { } n ? (int)Math.Clamp(n, 1, 24) : Arr(p, "columns")?.Count ?? 2;
        var rows = (children.Count + columns - 1) / columns;
        Flex.SetColumns(grid, Enumerable.Repeat(GridLength.Star, columns).ToList());
        Flex.SetRows(grid, Enumerable.Repeat(GridLength.Auto, rows).ToList());
        grid.RowSpacing = gap;
        grid.ColumnSpacing = gap;
        for (var i = 0; i < children.Count; i++)
        {
            Grid.SetColumn(children[i], i % columns);
            Grid.SetRow(children[i], i / columns);
        }
        Flex.Replace(grid.Children, children);
    }
}

internal sealed class StackComponent : IUiComponent
{
    public bool HasChildren => true;
    public Control Create(NodeState state, UiRenderer renderer) => new Panel();
    public void Update(Control control, NodeState state, UiRenderer renderer) { }
    public void SetChildren(Control control, NodeState state, IReadOnlyList<Control> children) => Flex.Replace(((Panel)control).Children, children);
}

internal sealed class ScrollComponent : IUiComponent
{
    public bool HasChildren => true;
    public Control Create(NodeState state, UiRenderer renderer) => new ScrollArea();

    public void Update(Control control, NodeState state, UiRenderer renderer) =>
        ((ScrollArea)control).Orientation = Str(state.Props, "direction") switch
        {
            "horizontal" => ScrollAreaOrientation.Horizontal,
            "both" => ScrollAreaOrientation.Both,
            _ => ScrollAreaOrientation.Vertical,
        };

    public void SetChildren(Control control, NodeState state, IReadOnlyList<Control> children)
    {
        var scroll = (ScrollArea)control;
        var child = children.FirstOrDefault();
        if (!ReferenceEquals(scroll.Content, child)) scroll.Content = child;
    }
}

internal sealed class CardComponent : IUiComponent
{
    public bool HasChildren => true;
    public Control Create(NodeState state, UiRenderer renderer) => new Card { Content = new StackPanel { Spacing = 8 } };

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var card = (Card)control;
        card.Title = Str(state.Props, "title");
        card.Description = Str(state.Props, "description");
    }

    public void SetChildren(Control control, NodeState state, IReadOnlyList<Control> children) =>
        Flex.Replace(((StackPanel)((Card)control).Content!).Children, children);
}

/// <summary>A titled group that folds; Arc's Accordion is an items control, so a header button and a panel stand in.</summary>
internal sealed class SectionComponent : IUiComponent
{
    public bool HasChildren => true;

    public Control Create(NodeState state, UiRenderer renderer)
    {
        var header = new TKCode.Arc.Button { Variant = ButtonVariant.Ghost, Size = ControlSize.Small, HorizontalAlignment = HorizontalAlignment.Left };
        var body = new StackPanel { Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        var root = new StackPanel { Children = { header, body } };
        header.Click += (_, _) =>
        {
            body.IsVisible = !body.IsVisible;
            header.Content = (body.IsVisible ? "▾ " : "▸ ") + (Str(state.Props, "title") ?? "");
        };
        state.Extra = body;
        return root;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var body = (StackPanel)state.Extra!;
        if (UiRenderer.TakeValue(state)) body.IsVisible = Bool(state.Props, "expanded") ?? true;
        ((TKCode.Arc.Button)((StackPanel)control).Children[0]).Content = (body.IsVisible ? "▾ " : "▸ ") + (Str(state.Props, "title") ?? "");
    }

    public void SetChildren(Control control, NodeState state, IReadOnlyList<Control> children) => Flex.Replace(((StackPanel)state.Extra!).Children, children);
}

/// <summary>Tabs over one content node: the strip selects, the plugin renders what belongs to the selection.</summary>
internal sealed class TabsComponent : IUiComponent
{
    public bool HasChildren => true;

    public Control Create(NodeState state, UiRenderer renderer)
    {
        var tabs = new Tabs();
        var content = new ContentControl();
        tabs.SelectionChanged += (_, _) =>
        {
            if (tabs.SelectedItem is ArcTabItem { Tag: string id } && !Equals(state.Extra, "updating")) renderer.Fire(state, "onSelect", JsonValue.Create(id));
        };
        return new DockPanel { Children = { tabs.Also(t => DockPanel.SetDock(t, Dock.Top)), content } };
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var tabs = (Tabs)((DockPanel)control).Children[0];
        state.Extra = "updating";
        try
        {
            var items = (Arr(state.Props, "tabs") ?? []).OfType<JsonObject>().Select(t => new ArcTabItem { Header = Str(t, "title"), Tag = Str(t, "id") }).ToList();
            var ids = items.Select(i => (string?)i.Tag).ToList();
            var current = tabs.Items.OfType<ArcTabItem>().Select(i => (string?)i.Tag).ToList();
            if (!ids.SequenceEqual(current))
            {
                tabs.Items.Clear();
                foreach (var item in items) tabs.Items.Add(item);
            }
            var selected = Str(state.Props, "selected");
            if (selected is not null && tabs.Items.OfType<ArcTabItem>().FirstOrDefault(i => (string?)i.Tag == selected) is { } match) tabs.SelectedItem = match;
        }
        finally
        {
            state.Extra = null;
        }
    }

    public void SetChildren(Control control, NodeState state, IReadOnlyList<Control> children)
    {
        var content = (ContentControl)((DockPanel)control).Children[1];
        var child = children.FirstOrDefault();
        if (!ReferenceEquals(content.Content, child)) content.Content = child;
    }
}

/// <summary>Panes side by side with draggable splitters (Arc's ResizablePanels sizes in percent and adds restore tabs, see 09-实现状态 §6).</summary>
internal sealed class SplitComponent : IUiComponent
{
    public bool HasChildren => true;
    public Control Create(NodeState state, UiRenderer renderer) => new Grid();
    public void Update(Control control, NodeState state, UiRenderer renderer) { }

    /// <summary>What the panes were laid out for, and the pane controls in order.</summary>
    private sealed record Layout(bool Vertical, string? Sizes, List<Control> Panes);

    public void SetChildren(Control control, NodeState state, IReadOnlyList<Control> children)
    {
        var grid = (Grid)control;
        var vertical = Str(state.Props, "direction") == "vertical";
        var sizesText = Arr(state.Props, "sizes")?.ToJsonString();
        if (state.Extra is Layout layout && layout.Vertical == vertical && layout.Sizes == sizesText && layout.Panes.Count == children.Count)
        {
            // Same panes, direction and sizes: swap only the panes whose control changed, so the rest stay attached
            // and the sizes the user dragged the splitters to are kept.
            for (var i = 0; i < children.Count; i++)
            {
                if (!ReferenceEquals(layout.Panes[i], children[i])) grid.Children.Remove(layout.Panes[i]);
            }
            for (var i = 0; i < children.Count; i++)
            {
                if (ReferenceEquals(layout.Panes[i], children[i])) continue;
                var pane = children[i];
                if (pane.Parent is Panel old) old.Children.Remove(pane);
                if (vertical) Grid.SetRow(pane, i * 2);
                else Grid.SetColumn(pane, i * 2);
                grid.Children.Add(pane);
                layout.Panes[i] = pane;
            }
            return;
        }
        var sizes = Arr(state.Props, "sizes")?.Select(n => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : 1).ToList() ?? [];
        var all = new List<Control>();
        grid.RowDefinitions.Clear();
        grid.ColumnDefinitions.Clear();
        for (var i = 0; i < children.Count; i++)
        {
            var size = new GridLength(i < sizes.Count && sizes[i] > 0 ? sizes[i] : 1, GridUnitType.Star);
            if (i > 0)
            {
                var splitter = new GridSplitter { ResizeDirection = vertical ? GridResizeDirection.Rows : GridResizeDirection.Columns };
                if (vertical) { grid.RowDefinitions.Add(new RowDefinition(4, GridUnitType.Pixel)); Grid.SetRow(splitter, grid.RowDefinitions.Count - 1); }
                else { grid.ColumnDefinitions.Add(new ColumnDefinition(4, GridUnitType.Pixel)); Grid.SetColumn(splitter, grid.ColumnDefinitions.Count - 1); }
                all.Add(splitter);
            }
            if (vertical) { grid.RowDefinitions.Add(new RowDefinition(size)); Grid.SetRow(children[i], grid.RowDefinitions.Count - 1); }
            else { grid.ColumnDefinitions.Add(new ColumnDefinition(size)); Grid.SetColumn(children[i], grid.ColumnDefinitions.Count - 1); }
            all.Add(children[i]);
        }
        grid.Children.Clear();
        foreach (var c in all)
        {
            if (c.Parent is Panel old) old.Children.Remove(c);
            grid.Children.Add(c);
        }
        state.Extra = new Layout(vertical, sizesText, children.ToList());
    }
}

/// <summary>A 1-pixel line in the border color. Arc has no divider component (09-实现状态 §6).</summary>
internal sealed class DividerComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new Border { Height = 1, Margin = new Thickness(0, 4) };
    public void Update(Control control, NodeState state, UiRenderer renderer) => UiRenderer.BindToken(state, control, Border.BackgroundProperty, ArcDesignTokenKind.BorderSubtle);
}

internal sealed class SpacerComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new Panel();
    public void Update(Control control, NodeState state, UiRenderer renderer) { }
}

// ============================================================================ display

internal sealed class TextComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new SelectableTextBlock();

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var text = (SelectableTextBlock)control;
        var p = state.Props;
        text.Text = Str(p, "value") ?? "";
        text.TextWrapping = Bool(p, "truncate") == true ? TextWrapping.NoWrap : TextWrapping.Wrap;
        text.TextTrimming = Bool(p, "truncate") == true ? TextTrimming.CharacterEllipsis : TextTrimming.None;
        text.IsHitTestVisible = Bool(p, "selectable") != false;
        text.TextAlignment = Str(p, "align") switch { "end" => TextAlignment.Right, "center" => TextAlignment.Center, _ => TextAlignment.Left };
        var variant = Str(p, "variant") ?? "body";
        text.FontWeight = variant is "title" or "heading" ? FontWeight.SemiBold : FontWeight.Normal;
        UiRenderer.BindToken(state, text, TextBlock.FontSizeProperty, variant switch
        {
            "title" => ArcDesignTokenKind.TypeLG,
            "heading" => ArcDesignTokenKind.TypeBase,
            "caption" => ArcDesignTokenKind.TypeXS,
            _ => ArcDesignTokenKind.TypeSM,
        });
        if (variant == "mono") UiRenderer.BindToken(state, text, TextBlock.FontFamilyProperty, ArcDesignTokenKind.MonoFontFamily);
        else text.ClearValue(TextBlock.FontFamilyProperty);
        var color = UiLayout.ColorToken(Str(p, "color")) ?? (variant == "caption" ? ArcDesignTokenKind.TextSecondary : ArcDesignTokenKind.Foreground);
        UiRenderer.BindToken(state, text, TextBlock.ForegroundProperty, color);
    }
}

internal sealed class MarkdownComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new Markdown
    {
        OpensLinks = false,
        Services = MarkdownImageCacheService.TryCurrent?.DefaultServices ?? AgentMarkdownLinks.DefaultServices,
    };
    public void Update(Control control, NodeState state, UiRenderer renderer) => ((Markdown)control).Text = Str(state.Props, "source") ?? "";
}

internal sealed class CodeComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new CodeBlock();

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var code = (CodeBlock)control;
        code.Code = Str(state.Props, "source") ?? "";
        code.Language = Str(state.Props, "language");
        code.ShowLineNumbers = Bool(state.Props, "lineNumbers") ?? false;
    }
}

internal static class UiIcons
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".ico",
    };

    private const int MaxCachedBitmaps = 64;
    private static readonly object BitmapCacheGate = new();
    private static readonly Dictionary<string, (long Ticks, WeakReference<Avalonia.Media.Imaging.Bitmap> Ref)> BitmapCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Path, Avalonia.Media.Imaging.Bitmap Bitmap)> BitmapLru = new();
    private static readonly Dictionary<string, LinkedListNode<(string Path, Avalonia.Media.Imaging.Bitmap Bitmap)>> BitmapLruNodes = new(StringComparer.Ordinal);

    /// <summary><c>lucide:chart-column</c> → <see cref="LucideIconKind.ChartColumn"/>; unknown names give null.</summary>
    public static LucideIconKind? Parse(string? reference)
    {
        if (reference is null || !reference.StartsWith("lucide:", StringComparison.Ordinal)) return null;
        var pascal = string.Concat(reference[7..].Split('-', StringSplitOptions.RemoveEmptyEntries).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
        return Enum.TryParse<LucideIconKind>(pascal, ignoreCase: false, out var kind) ? kind : null;
    }

    /// <summary>Loads a package-relative raster icon (e.g. <c>assets/icon.png</c>) into memory without locking the file.</summary>
    public static Avalonia.Media.Imaging.Bitmap? TryLoadPackageBitmap(string? packageDirectory, string? reference)
    {
        if (string.IsNullOrWhiteSpace(packageDirectory) || string.IsNullOrWhiteSpace(reference)) return null;
        if (reference.StartsWith("lucide:", StringComparison.Ordinal)) return null;
        var relative = reference.Replace('\\', '/').Trim();
        if (relative.Length == 0 || relative.StartsWith('/') || Path.IsPathRooted(relative)) return null;
        var ext = Path.GetExtension(relative);
        if (!ImageExtensions.Contains(ext)) return null;
        try
        {
            var root = Path.GetFullPath(packageDirectory);
            var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            var fullPath = Path.GetFullPath(Path.Combine(root, relative));
            if (!fullPath.StartsWith(rootWithSep, StringComparison.Ordinal)) return null;
            if (!File.Exists(fullPath)) return null;
            var ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
            lock (BitmapCacheGate)
            {
                if (BitmapCache.TryGetValue(fullPath, out var cached)
                    && cached.Ticks == ticks
                    && cached.Ref.TryGetTarget(out var existing))
                {
                    TouchLruLocked(fullPath, existing);
                    return existing;
                }
            }

            var bytes = File.ReadAllBytes(fullPath);
            using var ms = new MemoryStream(bytes);
            var loaded = new Avalonia.Media.Imaging.Bitmap(ms);
            lock (BitmapCacheGate)
            {
                if (BitmapCache.TryGetValue(fullPath, out var cached)
                    && cached.Ticks == ticks
                    && cached.Ref.TryGetTarget(out var existing))
                {
                    loaded.Dispose();
                    TouchLruLocked(fullPath, existing);
                    return existing;
                }
                BitmapCache[fullPath] = (ticks, new WeakReference<Avalonia.Media.Imaging.Bitmap>(loaded));
                TouchLruLocked(fullPath, loaded);
                PruneDeadWeakEntriesLocked();
                return loaded;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static void TouchLruLocked(string fullPath, Avalonia.Media.Imaging.Bitmap bitmap)
    {
        if (BitmapLruNodes.TryGetValue(fullPath, out var node))
        {
            BitmapLru.Remove(node);
            node.Value = (fullPath, bitmap);
            BitmapLru.AddFirst(node);
            return;
        }
        var added = BitmapLru.AddFirst((fullPath, bitmap));
        BitmapLruNodes[fullPath] = added;
        while (BitmapLru.Count > MaxCachedBitmaps && BitmapLru.Last is { } oldest)
        {
            BitmapLru.RemoveLast();
            BitmapLruNodes.Remove(oldest.Value.Path);
        }
    }

    private static void PruneDeadWeakEntriesLocked()
    {
        if (BitmapCache.Count <= MaxCachedBitmaps * 2) return;
        List<string>? dead = null;
        foreach (var (path, entry) in BitmapCache)
        {
            if (!entry.Ref.TryGetTarget(out _))
            {
                dead ??= [];
                dead.Add(path);
            }
        }
        if (dead is null) return;
        foreach (var path in dead)
        {
            BitmapCache.Remove(path);
        }
    }

    public static Control? Create(string? reference, double size = 16, string? packageDirectory = null)
    {
        if (TryLoadPackageBitmap(packageDirectory, reference) is { } bitmap)
        {
            return new Image
            {
                Source = bitmap,
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        return Parse(reference) is { } kind ? new LucideIcon { Kind = kind, Size = size } : null;
    }
}

internal sealed class IconComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new Border();

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var host = (Border)control;
        var reference = Str(state.Props, "icon");
        var size = Str(state.Props, "size") switch { "sm" => 14, "lg" => 22, _ => 16 };
        if (UiIcons.TryLoadPackageBitmap(renderer.PackageDirectory, reference) is { } bitmap)
        {
            host.Child = new Image
            {
                Source = bitmap,
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            };
            return;
        }
        var icon = host.Child as LucideIcon ?? new LucideIcon();
        icon.Kind = UiIcons.Parse(reference) ?? LucideIconKind.CircleHelp;
        icon.Size = size;
        if (UiLayout.ColorToken(Str(state.Props, "color")) is { } color) UiRenderer.BindToken(state, icon, LucideIcon.ForegroundProperty, color);
        host.Child = icon;
    }
}

internal sealed class BadgeComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new Badge { Size = BadgeSize.Small };

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var badge = (Badge)control;
        badge.Content = Str(state.Props, "text") ?? "";
        badge.Tone = Str(state.Props, "color") switch
        {
            "success" => BadgeTone.Success,
            "warning" => BadgeTone.Warning,
            "danger" => BadgeTone.Danger,
            "accent" => BadgeTone.Info,
            _ => BadgeTone.Neutral,
        };
    }
}

internal sealed class KbdComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1), Child = new TextBlock() };

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var border = (Border)control;
        var text = (TextBlock)border.Child!;
        text.Text = state.Props["keys"] switch
        {
            JsonArray keys => string.Join(" ", keys.Select(k => k?.GetValue<string>())),
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => "",
        };
        UiRenderer.BindToken(state, border, Border.BorderBrushProperty, ArcDesignTokenKind.Border);
        UiRenderer.BindToken(state, text, TextBlock.FontFamilyProperty, ArcDesignTokenKind.MonoFontFamily);
        UiRenderer.BindToken(state, text, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
    }
}

internal sealed class ProgressComponent : IUiComponent
{
    public bool OwnsHeight => true;

    public Control Create(NodeState state, UiRenderer renderer) => new Progress { Maximum = 1 };

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var progress = (Progress)control;
        var max = Num(state.Props, "max") ?? 1;
        progress.Maximum = max > 0 ? max : 1;
        progress.Value = Math.Clamp(Num(state.Props, "value") ?? 0, 0, progress.Maximum);
        progress.Label = Str(state.Props, "label");
        progress.IsValueVisible = Str(state.Props, "label") is not null;
        if ((Str(state.Props, "level") ?? Str(state.Props, "tone")) is { } level)
        {
            var token = level switch
            {
                "danger" => ArcDesignTokenKind.Danger,
                "warning" => ArcDesignTokenKind.Warning,
                "success" => ArcDesignTokenKind.Success,
                _ => (ArcDesignTokenKind?)null,
            };
            if (token is { } kind) UiRenderer.BindToken(state, progress, Progress.ForegroundProperty, kind);
        }
        ApplyTrackHeight(progress, state.Props);
    }

    /// <summary>
    /// Arc's <see cref="Progress"/> sizes its bar from <see cref="ProgressTokenKind.TrackHeight"/> (default 7px).
    /// Setting <c>Control.Height</c> clips the track vertically instead of thinning it, so numeric <c>height</c>
    /// overrides the track token while keeping the outer height automatic (leaving any label above the track intact).
    /// </summary>
    internal static void ApplyTrackHeight(Progress progress, JsonObject props)
    {
        var key = ProgressTokens.Key(ProgressTokenKind.TrackHeight);
        if (Num(props, "height") is { } h) progress.Resources[key] = Math.Clamp(h, 3, 4000);
        else progress.Resources.Remove(key);
    }
}

/// <summary>Indeterminate progress. Arc's Progress is determinate only; Avalonia's ProgressBar stands in.</summary>
internal sealed class SpinnerComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new ProgressBar { IsIndeterminate = true, MinWidth = 60, Height = 3 };
    public void Update(Control control, NodeState state, UiRenderer renderer) { }
}

internal sealed class SkeletonComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new Skeleton { IsLoading = true };
    public void Update(Control control, NodeState state, UiRenderer renderer) => ((Skeleton)control).Lines = (int)Math.Clamp(Num(state.Props, "lines") ?? 3, 1, 20);
}

internal sealed class AlertComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new Alert();

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var alert = (Alert)control;
        var p = state.Props;
        alert.Title = Str(p, "title");
        alert.Tone = Str(p, "kind") switch
        {
            "success" => AlertTone.Success,
            "warning" => AlertTone.Warning,
            "danger" => AlertTone.Danger,
            _ => AlertTone.Info,
        };
        alert.Content = Actions.Build(state, renderer, Str(p, "description"), Arr(p, "actions"));
    }
}

internal sealed class EmptyStateComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new EmptyState();

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var empty = (EmptyState)control;
        empty.Title = Str(state.Props, "title");
        empty.Description = Str(state.Props, "description");
        empty.Icon = UiIcons.Create(Str(state.Props, "icon"), 24);
        empty.Action = Actions.Build(state, renderer, null, Arr(state.Props, "actions"));
    }
}

/// <summary>Buttons for <c>actions: [{label, onClick}]</c>, optionally under a description.</summary>
internal static class Actions
{
    public static Control? Build(NodeState state, UiRenderer renderer, string? description, JsonArray? actions)
    {
        if (description is null && (actions is null || actions.Count == 0)) return null;
        var panel = new StackPanel { Spacing = 8 };
        if (description is not null) panel.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap });
        if (actions is { Count: > 0 })
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            for (var i = 0; i < actions.Count; i++)
            {
                if (actions[i] is not JsonObject action) continue;
                var index = i;
                var button = new TKCode.Arc.Button { Content = Str(action, "label"), Size = ControlSize.Small, Variant = index == 0 ? ButtonVariant.Primary : ButtonVariant.Secondary };
                button.Click += (_, _) =>
                {
                    if (UiRenderer.Handler((JsonObject)((JsonArray)state.Props["actions"]!)[index]!, "onClick") is { } id) renderer.Sink.Fire(id, []);
                };
                row.Children.Add(button);
            }
            panel.Children.Add(row);
        }
        return panel;
    }
}

internal sealed class LinkComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var button = new TKCode.Arc.Button { Variant = ButtonVariant.Ghost, Size = ControlSize.Small, Padding = new Thickness(0), Cursor = new Cursor(StandardCursorType.Hand) };
        button.Click += (_, _) => renderer.Fire(state, "onClick");
        return button;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var text = new TextBlock { Text = Str(state.Props, "label") ?? Str(state.Props, "text") ?? "", TextDecorations = TextDecorations.Underline };
        UiRenderer.BindToken(state, text, TextBlock.ForegroundProperty, ArcDesignTokenKind.Accent);
        ((TKCode.Arc.Button)control).Content = text;
    }
}

internal sealed class TooltipComponent : IUiComponent
{
    public bool HasChildren => true;
    public Control Create(NodeState state, UiRenderer renderer) => new ContentControl();
    public void Update(Control control, NodeState state, UiRenderer renderer) => ToolTip.SetTip(control, Str(state.Props, "text") ?? Str(state.Props, "tooltip"));

    public void SetChildren(Control control, NodeState state, IReadOnlyList<Control> children)
    {
        var host = (ContentControl)control;
        if (!ReferenceEquals(host.Content, children.FirstOrDefault())) host.Content = children.FirstOrDefault();
    }
}

/// <summary>A labeled usage bar (value of max) whose color follows the level.</summary>
internal sealed class MeterComponent : IUiComponent
{
    public bool OwnsHeight => true;

    public Control Create(NodeState state, UiRenderer renderer) => new Progress { IsValueVisible = true };

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var meter = (Progress)control;
        var max = Num(state.Props, "max") ?? 100;
        meter.Maximum = max > 0 ? max : 100;
        meter.Value = Math.Clamp(Num(state.Props, "value") ?? 0, 0, meter.Maximum);
        var label = Str(state.Props, "label");
        var detail = Str(state.Props, "detail");
        meter.Label = label is not null && detail is not null
            ? $"{label} · {detail}"
            : label ?? detail;
        meter.IsValueVisible = Bool(state.Props, "showValue") ?? true;
        if ((Str(state.Props, "level") ?? Str(state.Props, "tone")) is { } level)
        {
            var token = level switch
            {
                "danger" => ArcDesignTokenKind.Danger,
                "warning" => ArcDesignTokenKind.Warning,
                "success" => ArcDesignTokenKind.Success,
                "accent" => ArcDesignTokenKind.Accent,
                _ => (ArcDesignTokenKind?)null,
            };
            if (token is { } kind) UiRenderer.BindToken(state, meter, Progress.ForegroundProperty, kind);
        }
        ProgressComponent.ApplyTrackHeight(meter, state.Props);
    }
}

internal sealed class RingComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new Gauge { Minimum = 0, Maximum = 100 }.Also(UiLayout.OwnLineHeight);

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var gauge = (Gauge)control;
        gauge.Minimum = Num(state.Props, "min") ?? 0;
        var max = Num(state.Props, "max") ?? 100;
        gauge.Maximum = max > gauge.Minimum ? max : gauge.Minimum + 100;
        gauge.Value = Math.Clamp(Num(state.Props, "value") ?? 0, gauge.Minimum, gauge.Maximum);
        gauge.Label = Str(state.Props, "label");
        gauge.Detail = Str(state.Props, "detail");
        gauge.Tone = Str(state.Props, "level") switch
        {
            "warning" => GaugeTone.Warning,
            "danger" => GaugeTone.Danger,
            "success" => GaugeTone.Success,
            _ => GaugeTone.Accent,
        };
        var size = Num(state.Props, "size") is { } numericSize
            ? Math.Clamp(numericSize, 24, 240)
            : Str(state.Props, "size") switch { "sm" => 28.0, "lg" => 96.0, _ => 56.0 };
        gauge.Width = size;
        gauge.Height = size;
    }
}

/// <summary>Counts down to a moment; the host ticks it, the plugin never re-renders for it (design 05 §2).</summary>
internal sealed class CountdownComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new Countdown().Also(UiLayout.OwnLineHeight);

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var countdown = (Countdown)control;
        countdown.Target = Num(state.Props, "to") is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms) : null;
        countdown.Label = Str(state.Props, "label") ?? "";
    }
}

/// <summary>"3 minutes ago", refreshed by the host every 30 seconds.</summary>
internal sealed class RelativeTimeComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var text = new TextBlock();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += (_, _) => Refresh(text, state);
        text.AttachedToVisualTree += (_, _) => timer.Start();
        text.DetachedFromVisualTree += (_, _) => timer.Stop();
        return text;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        UiRenderer.BindToken(state, control, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextSecondary);
        Refresh((TextBlock)control, state);
    }

    private static void Refresh(TextBlock text, NodeState state)
    {
        if (Num(state.Props, "at") is not { } ms) { text.Text = ""; return; }
        text.Text = Common.RelativeTime.Format(DateTimeOffset.FromUnixTimeMilliseconds((long)ms), DateTimeOffset.Now);
    }
}

internal sealed class StatComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new StackPanel { Spacing = 3, Children = { new TextBlock(), new TextBlock(), new TextBlock { TextWrapping = TextWrapping.Wrap } } }.Also(UiLayout.OwnLineHeight);

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var panel = (StackPanel)control;
        var (label, value, detail) = ((TextBlock)panel.Children[0], (TextBlock)panel.Children[1], (TextBlock)panel.Children[2]);
        label.Text = Str(state.Props, "label");
        value.Text = Str(state.Props, "value") ?? Num(state.Props, "value")?.ToString(CultureInfo.CurrentCulture);
        value.FontWeight = FontWeight.SemiBold;
        detail.Text = Str(state.Props, "detail");
        detail.IsVisible = detail.Text is not null;
        UiRenderer.BindToken(state, label, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextSecondary);
        UiRenderer.BindToken(state, label, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
        UiRenderer.BindToken(state, value, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXL);
        var valueColor = UiLayout.ColorToken(Str(state.Props, "color")) ?? ArcDesignTokenKind.Foreground;
        UiRenderer.BindToken(state, value, TextBlock.ForegroundProperty, valueColor);
        UiRenderer.BindToken(state, detail, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextMuted);
        UiRenderer.BindToken(state, detail, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
    }
}

internal sealed record ChartRow(string Category, double Value);

internal enum MultiSeriesBarMode
{
    Stacked,
    Grouped,
}

internal sealed record ChartSeriesEntry(string Name, IReadOnlyList<double> Values, Color Color, double Total, IReadOnlyList<Color?>? BarColors = null);

internal sealed record RenderedBarSegment(int CategoryIndex, int SeriesIndex, Rect Rect, Color Color, double Value, bool IsTopCap = true);

internal sealed class BarChartHost : Grid
{
    public BarChart SingleChart { get; }
    public MultiSeriesBarChartView MultiChart { get; }

    public BarChartHost(BarChart singleChart, MultiSeriesBarChartView multiChart)
    {
        SingleChart = singleChart;
        MultiChart = multiChart;
        Children.Add(singleChart);
        Children.Add(multiChart);
        multiChart.IsVisible = false;
    }
}

internal sealed class MultiSeriesBarChartView : StackPanel
{
    private static readonly Color[] Palette =
    [
        Color.Parse("#3B82F6"), // Blue
        Color.Parse("#10B981"), // Emerald
        Color.Parse("#F59E0B"), // Amber
        Color.Parse("#8B5CF6"), // Violet
        Color.Parse("#06B6D4"), // Cyan
        Color.Parse("#EC4899"), // Pink
        Color.Parse("#6366F1"), // Indigo
        Color.Parse("#F97316"), // Orange
    ];

    private readonly TextBlock _headlineText = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _periodText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly WrapPanel _legendPanel = new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 4 };
    private readonly MultiSeriesBarPlot _plot = new();
    private readonly HashSet<int> _hiddenSeries = [];
    private readonly List<ChartSeriesEntry> _series = [];
    private List<string> _categories = [];
    private bool _compact = true;
    private string _unit = "";
    private string _averageLabel = "Daily average";
    private string _valueLabel = "Selected";
    private string _totalLabel = "Total";
    private string _period = "";

    public MultiSeriesBarChartView()
    {
        Spacing = 10;
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { _headlineText, _periodText },
        };
        Grid.SetColumn(_headlineText, 0);
        Grid.SetColumn(_periodText, 1);

        Children.Add(header);
        Children.Add(_legendPanel);
        Children.Add(_plot);

        _plot.HoveredCategoryChanged += OnHoveredCategoryChanged;
    }

    public IReadOnlyList<ChartSeriesEntry> Series => _series;
    public IReadOnlyList<string> Categories => _categories;
    public IReadOnlySet<int> HiddenSeries => _hiddenSeries;
    public MultiSeriesBarMode Mode => _plot.Mode;
    public MultiSeriesBarPlot Plot => _plot;
    public WrapPanel LegendPanel => _legendPanel;

    internal static Color PaletteColor(int index) => Palette[index % Palette.Length];

    public void BindTokens(NodeState state)
    {
        UiRenderer.BindToken(state, _headlineText, TextBlock.ForegroundProperty, ArcDesignTokenKind.Foreground);
        UiRenderer.BindToken(state, _headlineText, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeSM);
        UiRenderer.BindToken(state, _periodText, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextMuted);
        UiRenderer.BindToken(state, _periodText, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
        _plot.BindTokens(state);
    }

    public void Apply(
        NodeState state,
        IReadOnlyList<string> categories,
        IReadOnlyList<JsonObject> seriesNodes,
        MultiSeriesBarMode mode,
        double plotHeight,
        bool showAverage,
        bool showLegend,
        bool compact,
        string unit,
        string averageLabel,
        string valueLabel,
        string totalLabel,
        string period,
        double? yMax = null)
    {
        _categories = [.. categories];
        _compact = compact;
        _unit = unit;
        _averageLabel = averageLabel;
        _valueLabel = valueLabel;
        _totalLabel = totalLabel;
        _period = period;

        _series.Clear();
        for (var sIdx = 0; sIdx < seriesNodes.Count; sIdx++)
        {
            var obj = seriesNodes[sIdx];
            var name = UiProps.Str(obj, "name") ?? $"Series {sIdx + 1}";
            var rawVals = UiProps.Arr(obj, "values") ?? [];
            var rawColors = UiProps.Arr(obj, "colors");
            var vals = new double[categories.Count];
            var barColors = rawColors is { Count: > 0 } ? new Color?[categories.Count] : null;
            double total = 0;
            for (var i = 0; i < categories.Count; i++)
            {
                var d = i < rawVals.Count && rawVals[i] is JsonValue n && n.TryGetValue<double>(out var v) && double.IsFinite(v)
                    ? Math.Max(0, v)
                    : 0d;
                vals[i] = d;
                total += d;
                if (barColors is not null && rawColors is not null && i < rawColors.Count && rawColors[i] is JsonValue cv && cv.TryGetValue<string>(out var cs) && !string.IsNullOrWhiteSpace(cs))
                {
                    barColors[i] = TelemetryChartHelpers.ResolveSemanticOrHexColor(this, cs, PaletteColor(sIdx));
                }
            }
            var colorStr = UiProps.Str(obj, "color");
            var color = colorStr is not null
                ? TelemetryChartHelpers.ResolveSemanticOrHexColor(this, colorStr, PaletteColor(sIdx))
                : PaletteColor(sIdx);
            _series.Add(new ChartSeriesEntry(name, vals, color, total, barColors));
        }

        _hiddenSeries.RemoveWhere(idx => idx < 0 || idx >= _series.Count);

        _legendPanel.IsVisible = showLegend && _series.Count > 0;
        RebuildLegend(state);

        _plot.UpdateData(_categories, _series, _hiddenSeries, mode, plotHeight, showAverage, compact, unit, averageLabel, totalLabel, yMax);
        _periodText.Text = _period;
        UpdateHeadline(_plot.HoveredCategoryIndex);
    }

    public void ToggleSeries(int seriesIndex)
    {
        if (seriesIndex < 0 || seriesIndex >= _series.Count) return;
        if (!_hiddenSeries.Remove(seriesIndex) && _hiddenSeries.Count < _series.Count - 1)
        {
            // Keep at least one series visible so the plot never collapses completely.
            _hiddenSeries.Add(seriesIndex);
        }
        UpdateLegendVisuals();
        _plot.UpdateHiddenSeries(_hiddenSeries);
        UpdateHeadline(_plot.HoveredCategoryIndex);
    }

    private void RebuildLegend(NodeState state)
    {
        _legendPanel.Children.Clear();
        double grandTotal = 0;
        foreach (var entry in _series) grandTotal += entry.Total;

        for (var i = 0; i < _series.Count; i++)
        {
            var idx = i;
            var entry = _series[i];
            var swatch = new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(entry.Color),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var nameText = new TextBlock
            {
                Text = entry.Name,
                FontWeight = FontWeight.Medium,
                VerticalAlignment = VerticalAlignment.Center,
            };
            UiRenderer.BindToken(state, nameText, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
            UiRenderer.BindToken(state, nameText, TextBlock.ForegroundProperty, ArcDesignTokenKind.Foreground);

            var shareSuffix = _series.Count > 1 && grandTotal > 0
                ? $" · {Math.Round((entry.Total / grandTotal) * 100)}%"
                : "";
            var valueText = new TextBlock
            {
                Text = $"{FormatValue(entry.Total)}{shareSuffix}",
                VerticalAlignment = VerticalAlignment.Center,
            };
            UiRenderer.BindToken(state, valueText, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
            UiRenderer.BindToken(state, valueText, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextMuted);

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children = { swatch, nameText, valueText },
            };
            var pill = new TKCode.Arc.Button
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                Padding = new Thickness(7, 3),
                Content = row,
                Tag = idx,
            };
            pill.Click += (_, _) => ToggleSeries(idx);
            _legendPanel.Children.Add(pill);
        }
        UpdateLegendVisuals();
    }

    private void UpdateLegendVisuals()
    {
        for (var i = 0; i < _legendPanel.Children.Count; i++)
        {
            if (_legendPanel.Children[i] is Control c)
            {
                c.Opacity = _hiddenSeries.Contains(i) ? 0.35 : 1.0;
            }
        }
    }

    private void OnHoveredCategoryChanged(int categoryIndex) => UpdateHeadline(categoryIndex);

    private void UpdateHeadline(int categoryIndex)
    {
        if (_categories.Count == 0 || _series.Count == 0)
        {
            _headlineText.Text = "";
            return;
        }

        if (categoryIndex >= 0 && categoryIndex < _categories.Count)
        {
            double dayTotal = 0;
            for (var s = 0; s < _series.Count; s++)
            {
                if (_hiddenSeries.Contains(s)) continue;
                dayTotal += _series[s].Values[categoryIndex];
            }
            _headlineText.Text = $"{_valueLabel} ({_categories[categoryIndex]})：{FormatHeadline(dayTotal)}";
            return;
        }

        double total = 0;
        for (var s = 0; s < _series.Count; s++)
        {
            if (_hiddenSeries.Contains(s)) continue;
            total += _series[s].Total;
        }
        var avg = _categories.Count > 0 ? total / _categories.Count : 0;
        _headlineText.Text = $"{_averageLabel}：{FormatHeadline(avg)}";
    }

    private string FormatValue(double value) =>
        BarChartComponent.FormatMetric(value, _unit, _compact, exactUsd: false);

    private string FormatHeadline(double value) =>
        BarChartComponent.FormatMetric(value, _unit, _compact, exactUsd: true);
}

internal sealed class MultiSeriesBarPlot : Control
{
    private const double GutterWidth = 58;
    private const double AxisHeight = 24;
    private const double TopPadding = 10;

    private IReadOnlyList<string> _categories = [];
    private IReadOnlyList<ChartSeriesEntry> _series = [];
    private HashSet<int> _hiddenSeries = [];
    private double _plotHeight = 224;
    private bool _showAverage;
    private bool _compact = true;
    private string _unit = "";
    private string _averageLabel = "Avg";
    private string _totalLabel = "Total";
    private double? _yMax;
    private int _hoveredCategory = -1;
    private readonly List<RenderedBarSegment> _renderedSegments = [];

    public MultiSeriesBarPlot()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public MultiSeriesBarMode Mode { get; private set; } = MultiSeriesBarMode.Stacked;
    public int HoveredCategoryIndex => _hoveredCategory;
    public IReadOnlyList<RenderedBarSegment> RenderedSegments => _renderedSegments;
    public event Action<int>? HoveredCategoryChanged;

    public void BindTokens(NodeState state)
    {
        _ = state;
        InvalidateVisual();
    }

    public void UpdateData(
        IReadOnlyList<string> categories,
        IReadOnlyList<ChartSeriesEntry> series,
        IReadOnlySet<int> hiddenSeries,
        MultiSeriesBarMode mode,
        double plotHeight,
        bool showAverage,
        bool compact,
        string unit,
        string averageLabel,
        string totalLabel,
        double? yMax = null)
    {
        var heightChanged = Math.Abs(_plotHeight - plotHeight) > 0.5;
        _categories = categories;
        _series = series;
        _hiddenSeries = new HashSet<int>(hiddenSeries);
        Mode = mode;
        _plotHeight = plotHeight;
        _showAverage = showAverage;
        _compact = compact;
        _unit = unit;
        _averageLabel = averageLabel;
        _totalLabel = totalLabel;
        _yMax = yMax;
        if (_hoveredCategory >= _categories.Count) _hoveredCategory = -1;
        RebuildSegments(Bounds.Size);
        if (heightChanged) InvalidateMeasure();
        InvalidateVisual();
    }

    public void UpdateHiddenSeries(IReadOnlySet<int> hiddenSeries)
    {
        _hiddenSeries = new HashSet<int>(hiddenSeries);
        RebuildSegments(Bounds.Size);
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? 500 : availableSize.Width;
        return new Size(w, _plotHeight + AxisHeight + TopPadding);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        RebuildSegments(finalSize);
        return base.ArrangeOverride(finalSize);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        var plotW = Math.Max(1, Bounds.Width - GutterWidth);
        if (_categories.Count == 0 || pos.X < 0 || pos.X > plotW || pos.Y < 0 || pos.Y > Bounds.Height - AxisHeight)
        {
            SetHovered(-1);
            return;
        }
        var idx = Math.Clamp((int)(pos.X / (plotW / _categories.Count)), 0, _categories.Count - 1);
        SetHovered(idx);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHovered(-1);
    }

    private void SetHovered(int index)
    {
        if (_hoveredCategory == index) return;
        _hoveredCategory = index;
        HoveredCategoryChanged?.Invoke(index);
        InvalidateVisual();
    }

    private (double MaxVal, double[] Ticks, double Average) ComputeScale()
    {
        double max = 0;
        double sum = 0;
        for (var i = 0; i < _categories.Count; i++)
        {
            double catSum = 0;
            for (var s = 0; s < _series.Count; s++)
            {
                if (_hiddenSeries.Contains(s)) continue;
                var v = _series[s].Values[i];
                catSum += v;
                if (Mode == MultiSeriesBarMode.Grouped && v > max) max = v;
            }
            sum += catSum;
            if (Mode == MultiSeriesBarMode.Stacked && catSum > max) max = catSum;
        }
        var avg = _categories.Count > 0 ? sum / _categories.Count : 0;
        if (_yMax is { } fixedMax && fixedMax > 0)
        {
            var fixedTicks = new double[5];
            for (var i = 0; i <= 4; i++) fixedTicks[i] = fixedMax * i / 4.0;
            return (fixedMax, fixedTicks, avg);
        }
        var (tickMax, ticks) = ComputeNiceTicks(max > 0 ? max : 1, 4);
        return (Math.Max(tickMax, max > 0 ? max : 1), ticks, avg);
    }

    private static (double Max, double[] Values) ComputeNiceTicks(double max, int maxRows)
    {
        if (max <= 0 || !double.IsFinite(max)) return (1, [0, 0.5, 1]);
        var rawStep = max / Math.Max(1, maxRows);
        var exp = Math.Pow(10, Math.Floor(Math.Log10(rawStep)));
        var frac = rawStep / exp;
        var niceFrac = frac <= 1 ? 1 : frac <= 2 ? 2 : frac <= 2.5 ? 2.5 : frac <= 5 ? 5 : 10;
        var step = niceFrac * exp;
        var count = (int)Math.Ceiling(max / step);
        var values = new double[count + 1];
        for (var i = 0; i <= count; i++) values[i] = i * step;
        return (values[^1], values);
    }

    private void RebuildSegments(Size size)
    {
        _renderedSegments.Clear();
        if (_categories.Count == 0 || _series.Count == 0) return;

        var width = size.Width > 1 ? size.Width : 500;
        var height = size.Height > 1 ? size.Height : _plotHeight + AxisHeight + TopPadding;
        var plotW = Math.Max(10, width - GutterWidth);
        var plotH = Math.Max(10, height - AxisHeight - TopPadding);

        var (maxVal, _, _) = ComputeScale();
        var visibleSeries = new List<int>(_series.Count);
        for (var s = 0; s < _series.Count; s++)
        {
            if (!_hiddenSeries.Contains(s)) visibleSeries.Add(s);
        }
        if (visibleSeries.Count == 0) return;

        var slotW = plotW / _categories.Count;
        var barW = Math.Min(48, Math.Max(3, slotW * 0.56));

        for (var c = 0; c < _categories.Count; c++)
        {
            var slotX = c * slotW;
            if (Mode == MultiSeriesBarMode.Stacked)
            {
                var x = slotX + (slotW - barW) / 2.0;
                var bottomY = TopPadding + plotH;
                var nonZeroCount = 0;
                for (var idx = 0; idx < visibleSeries.Count; idx++)
                {
                    if (_series[visibleSeries[idx]].Values[c] > 0) nonZeroCount++;
                }
                var seenNonZero = 0;
                for (var idx = 0; idx < visibleSeries.Count; idx++)
                {
                    var s = visibleSeries[idx];
                    var val = _series[s].Values[c];
                    if (val <= 0) continue;
                    seenNonZero++;
                    var isTop = seenNonZero == nonZeroCount;
                    var segH = Math.Max(1.5, (val / maxVal) * plotH);
                    var topY = bottomY - segH;
                    var drawH = !isTop && segH > 3.5 ? segH - 1.0 : segH;
                    var drawY = !isTop && segH > 3.5 ? topY + 1.0 : topY;
                    var segColor = _series[s].BarColors is { } bc && c < bc.Count && bc[c] is { } overrideColor ? overrideColor : _series[s].Color;
                    _renderedSegments.Add(new RenderedBarSegment(c, s, new Rect(x, drawY, barW, drawH), segColor, val, isTop));
                    bottomY = topY;
                }
            }
            else
            {
                var gap = visibleSeries.Count > 3 ? 2.0 : 3.0;
                var groupW = Math.Min(slotW * 0.78, visibleSeries.Count * 24.0);
                var subW = Math.Max(2.5, (groupW - Math.Max(0, visibleSeries.Count - 1) * gap) / visibleSeries.Count);
                var totalW = subW * visibleSeries.Count + Math.Max(0, visibleSeries.Count - 1) * gap;
                var startX = slotX + (slotW - totalW) / 2.0;
                for (var idx = 0; idx < visibleSeries.Count; idx++)
                {
                    var s = visibleSeries[idx];
                    var val = _series[s].Values[c];
                    if (val <= 0) continue;
                    var segH = Math.Max(1.5, (val / maxVal) * plotH);
                    var x = startX + idx * (subW + gap);
                    var topY = TopPadding + plotH - segH;
                    var segColor = _series[s].BarColors is { } bc && c < bc.Count && bc[c] is { } overrideColor ? overrideColor : _series[s].Color;
                    _renderedSegments.Add(new RenderedBarSegment(c, s, new Rect(x, topY, subW, segH), segColor, val, IsTopCap: true));
                }
            }
        }
    }

    private Color ResolveColor(ArcDesignTokenKind kind, Color fallback)
    {
        if (this.TryFindResource(ArcDesignTokens.Key(kind), ActualThemeVariant, out var value))
        {
            if (value is ISolidColorBrush b) return b.Color;
            if (value is Color c) return c;
        }
        return fallback;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_categories.Count == 0 || _series.Count == 0) return;

        var size = Bounds.Size;
        if (_renderedSegments.Count == 0) RebuildSegments(size);

        var plotW = Math.Max(10, size.Width - GutterWidth);
        var plotH = Math.Max(10, size.Height - AxisHeight - TopPadding);
        var baselineY = TopPadding + plotH;

        var fgColor = ResolveColor(ArcDesignTokenKind.Foreground, Color.Parse("#1F2937"));
        var mutedColor = ResolveColor(ArcDesignTokenKind.TextMuted, Color.Parse("#6B7280"));
        var borderColor = ResolveColor(ArcDesignTokenKind.Border, Color.Parse("#D1D5DB"));
        var borderSubtleColor = ResolveColor(ArcDesignTokenKind.BorderSubtle, Color.FromArgb(48, 128, 128, 128));
        var surfaceRaisedColor = ResolveColor(ArcDesignTokenKind.SurfaceRaised, Color.Parse("#FFFFFF"));
        var accentColor = ResolveColor(ArcDesignTokenKind.Accent, Color.Parse("#3B82F6"));

        var gridBrush = new SolidColorBrush(Color.FromArgb(90, borderSubtleColor.R, borderSubtleColor.G, borderSubtleColor.B));
        var baselineBrush = new SolidColorBrush(Color.FromArgb(140, borderColor.R, borderColor.G, borderColor.B));
        var axisBrush = new SolidColorBrush(mutedColor);
        var fgBrush = new SolidColorBrush(fgColor);
        var gridPen = new Pen(gridBrush, 1, new DashStyle([2, 3], 0));
        var baselinePen = new Pen(baselineBrush, 1);

        var (maxVal, ticks, avg) = ComputeScale();
        var typeface = Typeface.Default;
        var boldTypeface = new Typeface(typeface.FontFamily, FontStyle.Normal, FontWeight.SemiBold);

        // Hover slot highlight band
        var slotW = plotW / _categories.Count;
        if (_hoveredCategory >= 0 && _hoveredCategory < _categories.Count)
        {
            var bandBrush = new SolidColorBrush(Color.FromArgb(14, fgColor.R, fgColor.G, fgColor.B));
            var bandRect = new Rect(_hoveredCategory * slotW + 2, TopPadding, Math.Max(2, slotW - 4), plotH);
            context.DrawRectangle(bandBrush, null, bandRect, 6, 6);
        }

        // Horizontal gridlines & Y-axis ticks
        foreach (var tick in ticks)
        {
            var y = baselineY - (tick / maxVal) * plotH;
            var isZero = tick <= 0;
            context.DrawLine(isZero ? baselinePen : gridPen, new Point(0, y), new Point(plotW, y));
            var tickText = BarChartComponent.FormatTick(tick, _unit);
            var formattedTick = new FormattedText(
                tickText,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                10.5,
                axisBrush);
            context.DrawText(formattedTick, new Point(plotW + 8, Math.Clamp(y - formattedTick.Height / 2, 0, Math.Max(0, baselineY - formattedTick.Height / 2))));
        }

        // Colored bar segments with top-only rounded caps and subtle hover focus
        var hasHover = _hoveredCategory >= 0;
        var activeBrushes = new Dictionary<Color, IBrush>();
        var dimmedBrushes = new Dictionary<Color, IBrush>();
        for (var i = 0; i < _renderedSegments.Count; i++)
        {
            var seg = _renderedSegments[i];
            var dimmed = hasHover && seg.CategoryIndex != _hoveredCategory;
            var cache = dimmed ? dimmedBrushes : activeBrushes;
            if (!cache.TryGetValue(seg.Color, out var brush))
            {
                brush = dimmed
                    ? new SolidColorBrush(Color.FromArgb(92, seg.Color.R, seg.Color.G, seg.Color.B))
                    : new SolidColorBrush(seg.Color);
                cache[seg.Color] = brush;
            }

            if (seg.IsTopCap && seg.Rect.Width >= 5 && seg.Rect.Height >= 4)
            {
                var r = Math.Min(5.0, Math.Min(seg.Rect.Width * 0.35, seg.Rect.Height * 0.5));
                context.DrawGeometry(brush, null, BuildTopRoundedRect(seg.Rect, r));
            }
            else
            {
                context.FillRectangle(brush, seg.Rect);
            }
        }

        // Average reference line & gutter pill
        if (_showAverage && avg > 0 && avg <= maxVal)
        {
            var avgY = baselineY - (avg / maxVal) * plotH;
            var avgColor = Color.FromArgb(145, accentColor.R, accentColor.G, accentColor.B);
            var dashPen = new Pen(new SolidColorBrush(avgColor), 1.25, new DashStyle([4, 3], 0));
            context.DrawLine(dashPen, new Point(0, avgY), new Point(plotW, avgY));

            var pillFt = new FormattedText(
                BarChartComponent.FormatTick(avg, _unit),
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                boldTypeface,
                9.5,
                new SolidColorBrush(accentColor));
            var pillW = Math.Min(GutterWidth - 6, pillFt.Width + 8);
            var pillH = pillFt.Height + 4;
            var pillRect = new Rect(plotW + 4, Math.Clamp(avgY - pillH / 2, 0, baselineY - pillH), pillW, pillH);
            var pillBg = new SolidColorBrush(Color.FromArgb(24, accentColor.R, accentColor.G, accentColor.B));
            var pillBorder = new Pen(new SolidColorBrush(Color.FromArgb(80, accentColor.R, accentColor.G, accentColor.B)), 1);
            context.DrawRectangle(pillBg, pillBorder, pillRect, 4, 4);
            context.DrawText(pillFt, new Point(pillRect.X + (pillRect.Width - pillFt.Width) / 2, pillRect.Y + 2));
        }

        // Decimated X-axis category labels (always show hovered category cleanly)
        var maxLabels = Math.Max(2, (int)(plotW / 54));
        var step = Math.Max(1, (int)Math.Ceiling((double)_categories.Count / maxLabels));
        for (var c = 0; c < _categories.Count; c++)
        {
            var isHovered = c == _hoveredCategory;
            if (!isHovered && c != 0 && c != _categories.Count - 1 && c % step != 0) continue;
            var ft = new FormattedText(
                _categories[c],
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                isHovered ? boldTypeface : typeface,
                10.5,
                isHovered ? fgBrush : axisBrush);
            var cx = c * slotW + slotW / 2.0 - ft.Width / 2.0;
            cx = Math.Clamp(cx, 0, Math.Max(0, plotW - ft.Width));
            context.DrawText(ft, new Point(cx, baselineY + 6));
        }

        // Instant in-canvas floating tooltip card when hovering a day
        if (_hoveredCategory >= 0 && _hoveredCategory < _categories.Count)
        {
            DrawHoverCard(context, _hoveredCategory, slotW, plotW, plotH, typeface, boldTypeface, fgColor, mutedColor, borderColor, surfaceRaisedColor);
        }
    }

    private void DrawHoverCard(
        DrawingContext context,
        int categoryIndex,
        double slotW,
        double plotW,
        double plotH,
        Typeface regular,
        Typeface bold,
        Color fgColor,
        Color mutedColor,
        Color borderColor,
        Color surfaceColor)
    {
        var entries = new List<(string Name, Color Color, double Value)>(_series.Count);
        double dayTotal = 0;
        for (var s = 0; s < _series.Count; s++)
        {
            if (_hiddenSeries.Contains(s)) continue;
            var v = _series[s].Values[categoryIndex];
            dayTotal += v;
            if (v > 0) entries.Add((_series[s].Name, _series[s].Color, v));
        }
        entries.Sort(static (a, b) => b.Value.CompareTo(a.Value));

        var fgBrush = new SolidColorBrush(fgColor);
        var mutedBrush = new SolidColorBrush(mutedColor);
        var headerLeft = new FormattedText(_categories[categoryIndex], CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold, 11, fgBrush);
        var totalStr = BarChartComponent.FormatMetric(dayTotal, _unit, _compact, exactUsd: true);
        var headerRightText = entries.Count > 1 && !string.IsNullOrWhiteSpace(_totalLabel) ? $"{_totalLabel} {totalStr}" : totalStr;
        var headerRight = new FormattedText(headerRightText, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold, 11, fgBrush);

        var rowFts = new List<(Color Color, FormattedText Name, FormattedText Val)>(entries.Count);
        double maxNameW = 0;
        double maxValW = 0;
        foreach (var (name, color, val) in entries)
        {
            var nameFt = new FormattedText(name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, regular, 10.5, mutedBrush);
            var pct = dayTotal > 0 && entries.Count > 1 ? $" ({Math.Round((val / dayTotal) * 100)}%)" : "";
            var valFt = new FormattedText(
                BarChartComponent.FormatMetric(val, _unit, _compact, exactUsd: true) + pct,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                regular,
                10.5,
                fgBrush);
            if (nameFt.Width > maxNameW) maxNameW = nameFt.Width;
            if (valFt.Width > maxValW) maxValW = valFt.Width;
            rowFts.Add((color, nameFt, valFt));
        }

        const double padX = 10;
        const double padY = 8;
        const double dotSize = 7;
        const double dotGap = 6;
        const double colGap = 14;
        const double rowGap = 4;

        var contentW = Math.Max(headerLeft.Width + 16 + headerRight.Width, dotSize + dotGap + maxNameW + colGap + maxValW);
        var cardW = Math.Min(Math.Max(148, contentW + padX * 2), Math.Max(160, plotW - 12));
        var rowsH = rowFts.Count > 0
            ? 8 + rowFts.Sum(r => Math.Max(r.Name.Height, r.Val.Height)) + Math.Max(0, rowFts.Count - 1) * rowGap
            : 0;
        var cardH = padY * 2 + Math.Max(headerLeft.Height, headerRight.Height) + rowsH;

        var slotCenterX = categoryIndex * slotW + slotW / 2.0;
        var placeRight = slotCenterX + slotW * 0.35 + 10 + cardW <= plotW;
        var cardX = placeRight
            ? slotCenterX + Math.Min(26, slotW * 0.35) + 8
            : slotCenterX - Math.Min(26, slotW * 0.35) - 8 - cardW;
        cardX = Math.Clamp(cardX, 4, Math.Max(4, plotW - cardW - 4));
        var cardY = Math.Clamp(TopPadding + 4, 4, Math.Max(4, TopPadding + plotH - cardH - 4));
        var cardRect = new Rect(cardX, cardY, cardW, cardH);

        // Soft drop shadow + raised surface card
        var shadowBrush = new SolidColorBrush(Color.FromArgb(26, 0, 0, 0));
        context.DrawRectangle(shadowBrush, null, new Rect(cardRect.X, cardRect.Y + 2, cardRect.Width, cardRect.Height), 8, 8);
        var cardBg = new SolidColorBrush(Color.FromArgb(245, surfaceColor.R, surfaceColor.G, surfaceColor.B));
        var cardBorder = new Pen(new SolidColorBrush(Color.FromArgb(160, borderColor.R, borderColor.G, borderColor.B)), 1);
        context.DrawRectangle(cardBg, cardBorder, cardRect, 8, 8);

        var y = cardRect.Y + padY;
        context.DrawText(headerLeft, new Point(cardRect.X + padX, y));
        context.DrawText(headerRight, new Point(cardRect.Right - padX - headerRight.Width, y));
        y += Math.Max(headerLeft.Height, headerRight.Height);

        if (rowFts.Count > 0)
        {
            y += 4;
            var divPen = new Pen(new SolidColorBrush(Color.FromArgb(90, borderColor.R, borderColor.G, borderColor.B)), 1);
            context.DrawLine(divPen, new Point(cardRect.X + padX, y), new Point(cardRect.Right - padX, y));
            y += 4;

            for (var i = 0; i < rowFts.Count; i++)
            {
                var (color, nameFt, valFt) = rowFts[i];
                var rowH = Math.Max(nameFt.Height, valFt.Height);
                var dotY = y + (rowH - dotSize) / 2.0;
                context.DrawRectangle(new SolidColorBrush(color), null, new Rect(cardRect.X + padX, dotY, dotSize, dotSize), 2, 2);
                context.DrawText(nameFt, new Point(cardRect.X + padX + dotSize + dotGap, y));
                context.DrawText(valFt, new Point(cardRect.Right - padX - valFt.Width, y));
                y += rowH + rowGap;
            }
        }
    }

    private static StreamGeometry BuildTopRoundedRect(Rect rect, double radius)
    {
        var r = Math.Min(radius, Math.Min(rect.Width / 2.0, rect.Height));
        var geo = new StreamGeometry();
        using var ctx = geo.Open();
        ctx.BeginFigure(new Point(rect.Left, rect.Bottom), isFilled: true);
        ctx.LineTo(new Point(rect.Left, rect.Top + r));
        ctx.ArcTo(new Point(rect.Left + r, rect.Top), new Size(r, r), 0, false, SweepDirection.Clockwise);
        ctx.LineTo(new Point(rect.Right - r, rect.Top));
        ctx.ArcTo(new Point(rect.Right, rect.Top + r), new Size(r, r), 0, false, SweepDirection.Clockwise);
        ctx.LineTo(new Point(rect.Right, rect.Bottom));
        ctx.EndFigure(isClosed: true);
        return geo;
    }
}

internal sealed class BarChartComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var single = new BarChart
        {
            XSelector = r => ((ChartRow)r).Category,
            YSelector = r => ((ChartRow)r).Value,
            TickFormatter = Compact,
        }.Also(UiLayout.OwnLineHeight);
        var multi = new MultiSeriesBarChartView().Also(UiLayout.OwnLineHeight);
        return new BarChartHost(single, multi).Also(UiLayout.OwnLineHeight);
    }

    private static readonly Func<ChartValueContext, string> CompactValue = context => Compact(context.Value);
    private static readonly Func<ChartValueContext, string> UsdCompactValue = context => FormatMetric(context.Value, "USD", compact: true, exactUsd: true);

    /// <summary>1,010,000 → "1.01M", 1,689,323,400 → "1.69B": at most two decimals, for ticks, headlines and cells.</summary>
    internal static string Compact(double value) => Math.Abs(value) switch
    {
        >= 1e12 => (value / 1e12).ToString("0.##", CultureInfo.CurrentCulture) + "T",
        >= 1e9 => (value / 1e9).ToString("0.##", CultureInfo.CurrentCulture) + "B",
        >= 1e6 => (value / 1e6).ToString("0.##", CultureInfo.CurrentCulture) + "M",
        >= 1e3 => (value / 1e3).ToString("0.##", CultureInfo.CurrentCulture) + "K",
        _ => value.ToString("0.##", CultureInfo.CurrentCulture),
    };

    internal static bool IsUsd(string? unit) => string.Equals(unit, "USD", StringComparison.OrdinalIgnoreCase);

    internal static string FormatTick(double value, string? unit)
    {
        if (IsUsd(unit))
        {
            if (Math.Abs(value) < 1e-9) return "$0";
            return "$" + Compact(value);
        }
        if (TelemetryChartHelpers.IsPercent(unit) || TelemetryChartHelpers.IsByteRate(unit) || TelemetryChartHelpers.IsBytes(unit))
        {
            return TelemetryChartHelpers.FormatTick(value, unit);
        }
        return Compact(value);
    }

    internal static string FormatMetric(double value, string? unit, bool compact, bool exactUsd)
    {
        if (IsUsd(unit))
        {
            if (exactUsd || Math.Abs(value) < 1000)
            {
                return "$" + value.ToString("N2", CultureInfo.InvariantCulture);
            }
            return "$" + Compact(value);
        }
        if (TelemetryChartHelpers.IsPercent(unit) || TelemetryChartHelpers.IsByteRate(unit) || TelemetryChartHelpers.IsBytes(unit))
        {
            return TelemetryChartHelpers.FormatMetric(value, unit, compact, exact: exactUsd);
        }
        var formatted = compact ? Compact(value) : value.ToString("0.##", CultureInfo.CurrentCulture);
        return string.IsNullOrWhiteSpace(unit) ? formatted : $"{formatted} {unit}";
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var host = (BarChartHost)control;
        var categories = (Arr(state.Props, "categories") ?? []).Select(c => c?.GetValue<string>() ?? "").ToList();
        var series = (Arr(state.Props, "series") ?? []).OfType<JsonObject>().ToList();
        var modeStr = Str(state.Props, "mode");
        var stackedProp = Bool(state.Props, "stacked");
        var hasPerBarColors = series.Any(s => Arr(s, "colors") is { Count: > 0 });
        var yMax = Num(state.Props, "yMax");
        var useMulti = series.Count > 1 || modeStr is "stacked" or "grouped" || stackedProp.HasValue || hasPerBarColors;

        if (!useMulti)
        {
            host.MultiChart.IsVisible = false;
            host.SingleChart.IsVisible = true;
            var chart = host.SingleChart;
            var totals = categories.Select((c, i) => new ChartRow(c, series.Sum(s => Arr(s, "values") is { } v && i < v.Count && v[i] is JsonValue n && n.TryGetValue<double>(out var d) ? d : 0))).ToList();
            if (chart.ItemsSource is not List<ChartRow> current || !current.SequenceEqual(totals)) chart.ItemsSource = totals;
            if (Num(state.Props, "plotHeight") is { } h) chart.PlotHeight = Math.Clamp(h, 60, 1200);
            chart.YMaximum = yMax ?? double.NaN;
            chart.Label = Str(state.Props, "label") ?? "";
            chart.ShowAverage = Bool(state.Props, "showAverage") ?? false;
            var singleUnit = Str(state.Props, "unit") ?? "";
            chart.TickFormatter = IsUsd(singleUnit)
                ? static v => FormatTick(v, "USD")
                : TelemetryChartHelpers.IsPercent(singleUnit)
                    ? static v => TelemetryChartHelpers.FormatTick(v, "%")
                    : Compact;
            var formatter = Bool(state.Props, "compact") == true
                ? (IsUsd(singleUnit) ? UsdCompactValue : CompactValue)
                : null;
            if (!ReferenceEquals(chart.ValueFormatter, formatter)) chart.ValueFormatter = formatter!;
            if (Str(state.Props, "averageLabel") is { } averageLabel) chart.AverageLabel = averageLabel;
            chart.Unit = IsUsd(singleUnit) ? "" : singleUnit;
            if (Str(state.Props, "valueLabel") is { } valueLabel) chart.ValueLabel = valueLabel;
            chart.Period = Str(state.Props, "period") ?? "";
            return;
        }

        host.SingleChart.IsVisible = false;
        host.MultiChart.IsVisible = true;
        host.MultiChart.BindTokens(state);

        var mode = modeStr == "grouped" || stackedProp == false
            ? MultiSeriesBarMode.Grouped
            : MultiSeriesBarMode.Stacked;
        var plotHeight = Num(state.Props, "plotHeight") is { } ph ? Math.Clamp(ph, 60, 1200) : 224;
        var showAverage = Bool(state.Props, "showAverage") ?? false;
        var showLegend = Bool(state.Props, "showLegend") ?? series.Count > 1;
        var compact = Bool(state.Props, "compact") ?? true;
        var multiUnit = Str(state.Props, "unit") ?? "";
        var avgLbl = Str(state.Props, "averageLabel") ?? "Daily average";
        var valLbl = Str(state.Props, "valueLabel") ?? "Selected";
        var totalLbl = Str(state.Props, "totalLabel") ?? "Total";
        var period = Str(state.Props, "period") ?? "";

        host.MultiChart.Apply(state, categories, series, mode, plotHeight, showAverage, showLegend, compact, multiUnit, avgLbl, valLbl, totalLbl, period, yMax);
    }
}

internal sealed class LineChartComponent : IUiComponent
{
    private static readonly Func<ChartValueContext, string> CompactValue = context => BarChartComponent.Compact(context.Value);
    private static readonly Func<ChartValueContext, string> UsdCompactValue = context => BarChartComponent.FormatMetric(context.Value, "USD", compact: true, exactUsd: true);

    public Control Create(NodeState state, UiRenderer renderer)
    {
        var arc = new LineChart
        {
            XSelector = c => (string)c,
            TickFormatter = BarChartComponent.Compact,
        }.Also(UiLayout.OwnLineHeight);
        var live = new LiveLineChartView().Also(UiLayout.OwnLineHeight);
        return new LineChartHost(arc, live).Also(UiLayout.OwnLineHeight);
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var host = (LineChartHost)control;
        var categories = (Arr(state.Props, "categories") ?? []).Select(c => c?.GetValue<string>() ?? "").ToList();
        var seriesNodes = (Arr(state.Props, "series") ?? []).OfType<JsonObject>().ToList();
        var area = Bool(state.Props, "area") ?? false;
        var unit = Str(state.Props, "unit") ?? "";
        var yMin = Num(state.Props, "yMin");
        var yMax = Num(state.Props, "yMax");
        var threshold = Num(state.Props, "threshold");
        var mode = Str(state.Props, "mode");
        var useLive = Bool(state.Props, "telemetry") == true
            || string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase)
            || threshold.HasValue
            || yMin.HasValue
            || yMax.HasValue
            || TelemetryChartHelpers.IsPercent(unit)
            || TelemetryChartHelpers.IsByteRate(unit)
            || TelemetryChartHelpers.IsBytes(unit);

        if (useLive)
        {
            host.ArcChart.IsVisible = false;
            host.LiveChart.IsVisible = true;
            host.LiveChart.BindTokens(state);

            var plotHeight = Num(state.Props, "plotHeight") is { } ph ? Math.Clamp(ph, 60, 1200) : 180;
            var smooth = Str(state.Props, "curve") != "linear";
            var showGrid = Bool(state.Props, "showGrid") ?? true;
            var showLegend = Bool(state.Props, "showLegend") ?? seriesNodes.Count > 0;
            var showXAxis = Bool(state.Props, "showXAxis") ?? true;
            var showYAxis = Bool(state.Props, "showYAxis") ?? true;
            var compact = Bool(state.Props, "compact") ?? true;
            var label = Str(state.Props, "label") ?? "";
            var period = Str(state.Props, "period") ?? "";
            var thresholdColor = Str(state.Props, "thresholdColor");
            var thresholdLabel = Str(state.Props, "thresholdLabel");

            host.LiveChart.Apply(
                state,
                categories,
                seriesNodes,
                plotHeight,
                area,
                smooth,
                showGrid,
                showLegend,
                showXAxis,
                showYAxis,
                compact,
                unit,
                label,
                period,
                yMin,
                yMax,
                threshold,
                thresholdColor,
                thresholdLabel);
            return;
        }

        host.LiveChart.IsVisible = false;
        host.ArcChart.IsVisible = true;
        var chart = host.ArcChart;
        var boxedCategories = categories.Cast<object>().ToList();
        if (chart.ItemsSource is not List<object> current || !current.SequenceEqual(boxedCategories))
        {
            chart.ItemsSource = boxedCategories;
        }

        chart.Series.Clear();
        for (var i = 0; i < seriesNodes.Count; i++)
        {
            var s = seriesNodes[i];
            var name = Str(s, "name") ?? $"Series {i + 1}";
            var key = Str(s, "key") ?? name;
            var vals = (Arr(s, "values") ?? [])
                .Select(v => v is JsonValue n && n.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : 0d)
                .ToList();
            var cs = new ChartSeries
            {
                Key = key,
                Name = name,
                Values = vals,
                IsDashed = Bool(s, "dashed") ?? false,
                HasArea = Bool(s, "area") ?? (area && seriesNodes.Count <= 3),
                Color = Str(s, "color") is { } colorStr && Color.TryParse(colorStr, out var c)
                    ? c
                    : MultiSeriesBarChartView.PaletteColor(i),
            };
            chart.Series.Add(cs);
        }

        if (Num(state.Props, "plotHeight") is { } h) chart.PlotHeight = Math.Clamp(h, 60, 1200);
        chart.Label = Str(state.Props, "label") ?? "";
        chart.TickFormatter = BarChartComponent.IsUsd(unit) ? static v => BarChartComponent.FormatTick(v, "USD") : BarChartComponent.Compact;
        chart.Unit = BarChartComponent.IsUsd(unit) ? "" : unit;
        chart.Curve = Str(state.Props, "curve") == "linear" ? ChartCurve.Linear : ChartCurve.Smooth;
        chart.ShowGrid = Bool(state.Props, "showGrid") ?? true;
        if (Bool(state.Props, "showLegend") is { } showLegendArc) chart.ShowLegend = showLegendArc;
        var formatter = Bool(state.Props, "compact") == true
            ? (BarChartComponent.IsUsd(unit) ? UsdCompactValue : CompactValue)
            : null;
        if (!ReferenceEquals(chart.ValueFormatter, formatter)) chart.ValueFormatter = formatter!;
    }
}

internal sealed class SparklineComponent : IUiComponent
{
    public bool OwnsHeight => true;

    public Control Create(NodeState state, UiRenderer renderer) => new TelemetrySparklinePlot().Also(UiLayout.OwnLineHeight);

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var sparkline = (TelemetrySparklinePlot)control;
        var p = state.Props;
        var values = (Arr(p, "values") ?? [])
            .Select(v => v is JsonValue n && n.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : 0d)
            .ToList();
        var secondaryValues = (Arr(p, "secondaryValues") ?? [])
            .Select(v => v is JsonValue n && n.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : 0d)
            .ToList();
        var labels = (Arr(p, "labels") ?? [])
            .Select(v => v?.GetValue<string>() ?? "")
            .ToList();
        var color = Str(p, "color") ?? Str(p, "level");
        var secondaryColor = Str(p, "secondaryColor");
        var min = Num(p, "min");
        var max = Num(p, "max");
        var threshold = Num(p, "threshold");
        var unit = Str(p, "unit") ?? "";
        var showArea = Bool(p, "area") ?? true;
        var smooth = Str(p, "curve") != "linear";
        var interactive = Bool(p, "interactive") ?? true;
        var height = Math.Clamp(Num(p, "height") ?? 38, 16, 180);

        sparkline.Apply(values, secondaryValues, labels, color, secondaryColor, min, max, threshold, unit, showArea, smooth, interactive, height);
    }
}

internal sealed class JsonViewComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new JsonViewer { ExpandDepth = 1 };
    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var viewer = (JsonViewer)control;
        var value = state.Props["value"];
        // Only a real change: a new value rebuilds the tree and folds what the user had opened.
        if (!JsonNode.DeepEquals(viewer.Value, value)) viewer.Value = value?.DeepClone();
    }
}

// ============================================================================ input

internal sealed class ButtonComponent(bool icon) : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var button = new TKCode.Arc.Button();
        button.Click += (_, _) => renderer.Fire(state, "onClick");
        return button;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var button = (TKCode.Arc.Button)control;
        var p = state.Props;
        var glyph = UiIcons.Create(Str(p, "icon"), 16);
        if (icon)
        {
            button.Content = glyph;
            button.Variant = ButtonVariant.Ghost;
            ToolTip.SetTip(button, Str(p, "tooltip"));
        }
        else
        {
            button.Content = glyph is null
                ? Str(p, "label")
                : new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { glyph, new TextBlock { Text = Str(p, "label"), VerticalAlignment = VerticalAlignment.Center } } };
            button.Variant = Str(p, "variant") switch
            {
                "primary" => ButtonVariant.Primary,
                "ghost" => ButtonVariant.Ghost,
                "danger" => ButtonVariant.Danger,
                _ => ButtonVariant.Secondary,
            };
        }
        button.Size = Str(p, "size") switch { "md" => ControlSize.Medium, "lg" => ControlSize.Large, _ => ControlSize.Small };
        button.IsLoading = Bool(p, "loading") ?? false;
    }
}

/// <summary>
/// Input, Textarea, Password, Search. The text belongs to the host: typing never waits for the plugin, which hears
/// about it 100 ms after the last key. A new <c>rev</c> overwrites the text (design 05 §2).
/// </summary>
internal sealed class TextFieldComponent<T> : IUiComponent where T : FieldTextBox, new()
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var field = new T();
        var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        debounce.Tick += (_, _) =>
        {
            debounce.Stop();
            renderer.Fire(state, "onChange", JsonValue.Create(field.Text ?? ""));
        };
        field.TextChanged += (_, _) =>
        {
            if (Equals(state.Extra, "applying")) return;
            debounce.Stop();
            debounce.Start();
        };
        field.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && field is not Textarea)
            {
                debounce.Stop();
                renderer.Fire(state, "onChange", JsonValue.Create(field.Text ?? ""));
                renderer.Fire(state, "onSubmit", JsonValue.Create(field.Text ?? ""));
            }
        };
        return field;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var field = (T)control;
        var p = state.Props;
        field.Label = Str(p, "label");
        field.IsLabelVisible = Str(p, "label") is not null;
        field.Placeholder = Str(p, "placeholder");
        field.Description = Str(p, "description");
        field.ErrorMessage = Str(p, "error");
        field.IsInvalid = Str(p, "error") is not null;
        if (field is Textarea textarea)
        {
            textarea.AcceptsReturn = true;
            if (Num(p, "rows") is { } rows) textarea.FrameMinHeight = rows * 20;
            if (Bool(p, "mono") == true) UiRenderer.BindToken(state, textarea, TextBox.FontFamilyProperty, ArcDesignTokenKind.MonoFontFamily);
        }
        if (UiRenderer.TakeValue(state))
        {
            state.Extra = "applying";
            try { field.Text = Str(p, "value") ?? ""; }
            finally { state.Extra = null; }
        }
        if (Bool(p, "autoFocus") == true && !field.IsFocused) Dispatcher.UIThread.Post(() => field.Focus());
    }
}

internal sealed class NumberComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var field = new NumberField();
        field.ValueChanged += (_, _) =>
        {
            if (!Equals(state.Extra, "applying")) renderer.Fire(state, "onChange", JsonValue.Create((double)field.Value));
        };
        return field;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var field = (NumberField)control;
        var p = state.Props;
        field.Label = Str(p, "label");
        field.IsLabelVisible = Str(p, "label") is not null;
        if (Num(p, "min") is { } min) field.Minimum = (decimal)min;
        if (Num(p, "max") is { } max) field.Maximum = (decimal)max;
        if (Num(p, "step") is { } step) field.Step = (decimal)step;
        if (UiRenderer.TakeValue(state) && Num(p, "value") is { } value)
        {
            state.Extra = "applying";
            try { field.Value = (decimal)value; }
            finally { state.Extra = null; }
        }
    }
}

internal sealed record Choice(string Value, string Label, string? Description);

internal sealed class SelectComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var select = new Select { TextSelector = o => ((Choice)o!).Label, ValueSelector = o => ((Choice)o!).Value };
        select.SelectionChanged += (_, _) =>
        {
            if (!Equals(state.Extra, "applying") && select.SelectedItem is Choice choice) renderer.Fire(state, "onChange", JsonValue.Create(choice.Value));
        };
        return select;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var select = (Select)control;
        var p = state.Props;
        select.Label = Str(p, "label");
        select.Placeholder = Str(p, "placeholder");
        var choices = Choices(p);
        state.Extra = "applying";
        try
        {
            if (select.ItemsSource is not List<Choice> old || !old.SequenceEqual(choices)) select.ItemsSource = choices;
            if (UiRenderer.TakeValue(state)) select.SelectedItem = choices.FirstOrDefault(c => c.Value == Str(p, "value"));
        }
        finally
        {
            state.Extra = null;
        }
    }

    internal static List<Choice> Choices(JsonObject p) =>
        (Arr(p, "options") ?? []).OfType<JsonObject>().Select(o => new Choice(Str(o, "value") ?? "", Str(o, "label") ?? Str(o, "value") ?? "", Str(o, "description"))).ToList();
}

internal sealed class CheckComponent(bool isSwitch) : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        Avalonia.Controls.Primitives.ToggleButton toggle = isSwitch ? new Switch() : new Checkbox();
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (!Equals(state.Extra, "applying")) renderer.Fire(state, "onChange", JsonValue.Create(toggle.IsChecked == true));
        };
        return toggle;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var toggle = (Avalonia.Controls.Primitives.ToggleButton)control;
        toggle.Content = Str(state.Props, "label");
        if (toggle is Checkbox box) box.Description = Str(state.Props, "description");
        if (UiRenderer.TakeValue(state))
        {
            state.Extra = "applying";
            try { toggle.IsChecked = Bool(state.Props, "value") ?? false; }
            finally { state.Extra = null; }
        }
    }
}

internal sealed class RadioComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var group = new RadioGroup();
        group.SelectionChanged += (_, _) =>
        {
            if (!Equals(state.Extra, "applying") && group.SelectedItem is RadioOption option) renderer.Fire(state, "onChange", JsonValue.Create(option.Value as string));
        };
        return group;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var group = (RadioGroup)control;
        group.Header = Str(state.Props, "label");
        state.Extra = "applying";
        try
        {
            var options = SelectComponent.Choices(state.Props).Select(c => new RadioOption { Value = c.Value, Label = c.Label, Description = c.Description }).ToList();
            if (group.Items.Count != options.Count || !group.Items.OfType<RadioOption>().Select(o => o.Value).SequenceEqual(options.Select(o => o.Value)))
            {
                group.Items.Clear();
                foreach (var option in options) group.Items.Add(option);
            }
            if (UiRenderer.TakeValue(state)) group.SelectedItem = group.Items.OfType<RadioOption>().FirstOrDefault(o => (string?)o.Value == Str(state.Props, "value"));
        }
        finally
        {
            state.Extra = null;
        }
    }
}

internal sealed class SegmentedComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var segmented = new SegmentedControl();
        segmented.SelectionChanged += (_, _) =>
        {
            if (!Equals(state.Extra, "applying") && segmented.SelectedItem is SegmentedOption option) renderer.Fire(state, "onChange", JsonValue.Create(option.Value as string));
        };
        return segmented;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var segmented = (SegmentedControl)control;
        state.Extra = "applying";
        try
        {
            var options = SelectComponent.Choices(state.Props);
            if (segmented.Items.Count != options.Count || !segmented.Items.OfType<SegmentedOption>().Select(o => o.Value as string).SequenceEqual(options.Select(o => o.Value)))
            {
                segmented.Items.Clear();
                foreach (var option in options) segmented.Items.Add(new SegmentedOption { Value = option.Value, Label = option.Label });
            }
            if (UiRenderer.TakeValue(state)) segmented.SelectedItem = segmented.Items.OfType<SegmentedOption>().FirstOrDefault(o => (string?)o.Value == Str(state.Props, "value"));
        }
        finally
        {
            state.Extra = null;
        }
    }
}

internal sealed class SliderComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var slider = new TKCode.Arc.Slider();
        slider.ValueCommitted += (_, _) => renderer.Fire(state, "onChange", JsonValue.Create(slider.Value));
        return slider;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var slider = (TKCode.Arc.Slider)control;
        slider.Label = Str(state.Props, "label");
        slider.Minimum = Num(state.Props, "min") ?? 0;
        slider.Maximum = Num(state.Props, "max") ?? 100;
        if (Num(state.Props, "step") is { } step) slider.SmallChange = step;
        if (UiRenderer.TakeValue(state)) slider.Value = Num(state.Props, "value") ?? slider.Minimum;
    }
}

/// <summary>A day, as "YYYY-MM-DD": typed in the field or picked in the calendar popup. Empty text is no day.</summary>
internal sealed class DatePickerComponent : IUiComponent
{
    private const string Format = "yyyy-MM-dd";

    public Control Create(NodeState state, UiRenderer renderer)
    {
        var picker = new TKCode.Arc.DatePicker { DisplayFormat = Format, Culture = System.Globalization.CultureInfo.InvariantCulture };
        picker.SelectedDateChanged += (_, e) =>
        {
            if (Equals(state.Extra, "applying")) return;
            renderer.Fire(state, "onChange", JsonValue.Create(e.NewDate is { } day ? day.ToString(Format, System.Globalization.CultureInfo.InvariantCulture) : ""));
        };
        return picker;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var picker = (TKCode.Arc.DatePicker)control;
        if (UiRenderer.TakeValue(state))
        {
            state.Extra = "applying";
            try
            {
                picker.SelectedDate = DateOnly.TryParseExact(Str(state.Props, "value"), Format, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var day) ? day : null;
            }
            finally { state.Extra = null; }
        }
    }
}

internal sealed class TagInputComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var tags = new TagInput();
        tags.ValueChanged += (_, _) =>
        {
            if (Equals(state.Extra, "applying")) return;
            var array = new JsonArray();
            foreach (var tag in tags.Value ?? []) array.Add((JsonNode)JsonValue.Create(tag));
            renderer.Fire(state, "onChange", array);
        };
        return tags;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var tags = (TagInput)control;
        tags.Label = Str(state.Props, "label");
        tags.IsLabelVisible = Str(state.Props, "label") is not null;
        tags.Placeholder = Str(state.Props, "placeholder");
        if (UiRenderer.TakeValue(state))
        {
            state.Extra = "applying";
            try { tags.Value = (Arr(state.Props, "value") ?? []).Select(v => v?.GetValue<string>() ?? "").ToList(); }
            finally { state.Extra = null; }
        }
    }
}

/// <summary>A path field with a "Choose…" button that opens the system picker; the chosen path becomes the plugin's (design 04 §3.5).</summary>
internal sealed class PathPickerComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var field = new Input { IsReadOnly = true };
        var choose = new TKCode.Arc.Button { Content = "…", Size = ControlSize.Small, Variant = ButtonVariant.Secondary, VerticalAlignment = VerticalAlignment.Bottom };
        choose.Click += async (_, _) =>
        {
            var picked = await renderer.Sink.PickPathAsync(Str(state.Props, "kind") == "folder", Str(state.Props, "label"));
            if (picked is null) return;
            field.Text = picked;
            renderer.Fire(state, "onChange", JsonValue.Create(picked));
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        grid.Children.Add(field);
        Grid.SetColumn(choose, 1);
        grid.Children.Add(choose);
        state.Extra = field;
        return grid;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var field = (Input)state.Extra!;
        field.Label = Str(state.Props, "label");
        field.IsLabelVisible = Str(state.Props, "label") is not null;
        if (UiRenderer.TakeValue(state)) field.Text = Str(state.Props, "value") ?? "";
    }
}

// ============================================================================ data

internal sealed class ListRow(JsonObject item)
{
    public JsonObject Item { get; } = item;
    public string Id => Str(Item, "id") ?? "";
    public string Title => Str(Item, "title") ?? "";
    public string? Subtitle => Str(Item, "subtitle") ?? Str(Item, "description");
    public string? Badge => Item["badge"] is JsonValue v ? v.ToString() : null;
    public override bool Equals(object? obj) => obj is ListRow other && JsonNode.DeepEquals(Item, other.Item);
    public override int GetHashCode() => Id.GetHashCode(StringComparison.Ordinal);
}

/// <summary>A virtualized list with fixed rows (icon, title, subtitle, badge, trailing actions); see design 05 §5.</summary>
internal sealed class ListComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var list = new ListBox
        {
            SelectionMode = SelectionMode.Single,
            ItemTemplate = new FuncDataTemplate<ListRow>((row, _) => Row(row, renderer), supportsRecycling: false),
        };
        list.SelectionChanged += (_, _) =>
        {
            if (!Equals(state.Extra, "applying") && list.SelectedItem is ListRow row) renderer.Fire(state, "onSelect", JsonValue.Create(row.Id));
        };
        list.DoubleTapped += (_, _) => { if (list.SelectedItem is ListRow row) renderer.Fire(state, "onActivate", JsonValue.Create(row.Id)); };
        list.KeyDown += (_, e) => { if (e.Key == Key.Enter && list.SelectedItem is ListRow row) renderer.Fire(state, "onActivate", JsonValue.Create(row.Id)); };
        var empty = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 12),
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
        };
        var host = new Grid { Children = { list, empty } };
        state.Extra = (list, empty);
        return host;
    }

    private static BadgeTone ToneFor(string? color) => color switch
    {
        "success" => BadgeTone.Success,
        "warning" => BadgeTone.Warning,
        "danger" => BadgeTone.Danger,
        "accent" => BadgeTone.Info,
        _ => BadgeTone.Neutral,
    };

    private static Control Row(ListRow row, UiRenderer renderer)
    {
        if (row is null) return new Panel();
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), Margin = new Thickness(2, 3) };
        if (UiIcons.Create(Str(row.Item, "icon")) is { } icon)
        {
            icon.Margin = new Thickness(0, 0, 8, 0);
            icon.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(icon);
        }
        var texts = new StackPanel { Spacing = 1 };
        texts.Children.Add(new TextBlock { Text = row.Title, TextTrimming = TextTrimming.CharacterEllipsis });
        if (row.Subtitle is { } subtitle)
        {
            var sub = new TextBlock { Text = subtitle, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11 };
            ArcTokens.Bind(sub, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextSecondary, Avalonia.Data.BindingPriority.LocalValue);
            texts.Children.Add(sub);
        }
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        if (row.Badge is { } badge)
        {
            var b = new Badge
            {
                Content = badge,
                Size = BadgeSize.Small,
                Tone = ToneFor(Str(row.Item, "color")),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
            };
            Grid.SetColumn(b, 2);
            grid.Children.Add(b);
        }
        if (row.Item["trailing"] is JsonArray trailing && trailing.Count > 0)
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(6, 0, 0, 0) };
            foreach (var action in trailing.OfType<JsonObject>())
            {
                var button = new TKCode.Arc.Button { Content = UiIcons.Create(Str(action, "icon"), 14), Variant = ButtonVariant.Ghost, Size = ControlSize.Small };
                ToolTip.SetTip(button, Str(action, "tooltip"));
                var command = Str(action, "command");
                var handler = UiRenderer.Handler(action, "onClick");
                button.Click += (_, e) =>
                {
                    e.Handled = true;
                    if (handler is not null) renderer.Sink.Fire(handler, []);
                    else if (command is not null) renderer.Sink.ExecuteCommand(command, action["args"] is not JsonArray args ? [] : (JsonArray)args.DeepClone());
                };
                actions.Children.Add(button);
            }
            Grid.SetColumn(actions, 3);
            grid.Children.Add(actions);
        }
        return grid;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var (list, empty) = ((ListBox, TextBlock))state.Extra!;
        var rows = (Arr(state.Props, "items") ?? []).OfType<JsonObject>().Take(5000).Select(i => new ListRow((JsonObject)i.DeepClone())).ToList();
        var emptyText = Str(state.Props, "emptyText");
        empty.Text = emptyText ?? "";
        UiRenderer.BindToken(state, empty, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextMuted);
        UiRenderer.BindToken(state, empty, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
        var showEmpty = rows.Count == 0 && !string.IsNullOrWhiteSpace(emptyText);
        empty.IsVisible = showEmpty;
        list.IsVisible = !showEmpty;

        var prevExtra = state.Extra;
        state.Extra = "applying";
        try
        {
            if (list.ItemsSource is not List<ListRow> old || !old.SequenceEqual(rows))
            {
                var selected = (list.SelectedItem as ListRow)?.Id;
                list.ItemsSource = rows;
                if (selected is not null) list.SelectedItem = rows.FirstOrDefault(r => r.Id == selected);
            }
            if (UiRenderer.TakeValue(state) && Str(state.Props, "selected") is { } id) list.SelectedItem = rows.FirstOrDefault(r => r.Id == id);
        }
        finally
        {
            state.Extra = prevExtra;
        }
    }
}

internal sealed class TreeComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var tree = new ArcTreeView
        {
            HeaderSelector = o => ((ListRow)o).Title,
            ChildrenSelector = o => ((ListRow)o).Item["children"] is JsonArray children ? children.OfType<JsonObject>().Select(c => new ListRow(c)).ToList() : null,
            RowHeight = 26,
        };
        tree.SelectionChanged += (_, _) => { if (tree.SelectedItem is ListRow row) renderer.Fire(state, "onSelect", JsonValue.Create(row.Id)); };
        tree.ItemInvoked += (_, _) => { if (tree.SelectedItem is ListRow row) renderer.Fire(state, "onActivate", JsonValue.Create(row.Id)); };
        return tree;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var tree = (ArcTreeView)control;
        var rows = (Arr(state.Props, "items") ?? []).OfType<JsonObject>().Select(i => new ListRow((JsonObject)i.DeepClone())).ToList();
        if (tree.ItemsSource is not List<ListRow> old || !old.SequenceEqual(rows)) tree.ItemsSource = rows;
    }
}

internal sealed class TableRow(JsonNode? id, JsonArray cells)
{
    public JsonNode? Id { get; } = id;
    public JsonArray Cells { get; } = cells;

    /// <summary>Same id and cells. Not <c>Equals</c>: the table may tell rows apart by reference.</summary>
    public bool SameAs(TableRow other) => JsonNode.DeepEquals(Id, other.Id) && JsonNode.DeepEquals(Cells, other.Cells);
}

internal sealed class TableComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer)
    {
        var table = new Table { IsStriped = true, RowKeySelector = r => ((TableRow)r).Id?.ToJsonString() ?? "" };
        table.SortChanged += (_, _) =>
        {
            if (table.SortKey is { } key) renderer.Fire(state, "onSort", JsonValue.Create(key), JsonValue.Create(table.SortDirection.ToString().ToLowerInvariant()));
        };
        table.SelectionChanged += (_, _) =>
        {
            if (table.SelectedItems is { Count: > 0 } sel && sel[^1] is TableRow row)
            {
                if (UiRenderer.Handler(state.Props, "onSelect") is not null)
                {
                    renderer.Fire(state, "onSelect", row.Id);
                }
                else if (Bool(state.Props, "activateOnClick") == true && UiRenderer.Handler(state.Props, "onActivate") is not null)
                {
                    renderer.Fire(state, "onActivate", row.Id);
                }
            }
        };
        table.DoubleTapped += (_, _) =>
        {
            if (table.SelectedItems is { Count: > 0 } sel && sel[^1] is TableRow row && UiRenderer.Handler(state.Props, "onActivate") is not null)
            {
                renderer.Fire(state, "onActivate", row.Id);
            }
        };
        table.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && table.SelectedItems is { Count: > 0 } sel && sel[^1] is TableRow row && UiRenderer.Handler(state.Props, "onActivate") is not null)
            {
                renderer.Fire(state, "onActivate", row.Id);
            }
        };
        return table;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var table = (Table)control;
        var columns = (Arr(state.Props, "columns") ?? []).OfType<JsonObject>().ToList();
        var signature = string.Join("|", columns.Select(c => $"{Str(c, "id")}:{Str(c, "title")}:{Str(c, "format")}:{c["width"]?.ToJsonString()}"));
        var newColumns = !Equals(state.Extra, signature);

        var hasSelection = UiRenderer.Handler(state.Props, "onSelect") is not null || UiRenderer.Handler(state.Props, "onActivate") is not null;
        table.IsSelectable = hasSelection;
        table.SelectsOnRowClick = hasSelection;
        if (Str(state.Props, "emptyText") is { } emptyText) table.EmptyMessage = emptyText;
        if (Str(state.Props, "caption") is { } caption) table.Caption = caption;

        var minWidthKey = TableTokens.Key(TableTokenKind.MinTableWidth);
        var compactBpKey = TableTokens.Key(TableTokenKind.CompactBreakpoint);
        if (Num(state.Props, "minWidth") is { } minWidth)
        {
            table.Resources[minWidthKey] = Math.Clamp(minWidth, 240, 4000);
            // Let wide analytics tables scroll horizontally instead of collapsing into two-line compact rows prematurely.
            table.Resources[compactBpKey] = 360.0;
        }
        else
        {
            table.Resources.Remove(minWidthKey);
            table.Resources.Remove(compactBpKey);
        }

        var cellPadKey = TableTokens.Key(TableTokenKind.CellInlinePadding);
        if (Num(state.Props, "cellPadding") is { } pad)
        {
            table.Resources[cellPadKey] = Math.Clamp(pad, 4, 24);
        }
        else
        {
            table.Resources.Remove(cellPadKey);
        }

        if (newColumns)
        {
            table.Columns.Clear();
            for (var i = 0; i < columns.Count; i++)
            {
                var index = i;
                // format "compact": 1,689,323,400 shows as 1.69B; "usd": 1234.5 shows as $1,234.50. Sorting still uses the number.
                var format = Str(columns[i], "format");
                var col = new DataTableColumn
                {
                    Header = Str(columns[i], "title") ?? "",
                    Key = Str(columns[i], "id"),
                    IsSortable = Bool(columns[i], "sortable") ?? false,
                    IsNumeric = Str(columns[i], "type") == "number" || Str(columns[i], "align") == "end",
                    ValueSelector = r => ((TableRow)r).Cells.Count > index ? Display(((TableRow)r).Cells[index], format) : "",
                    SortValueSelector = r => ((TableRow)r).Cells.Count > index && ((TableRow)r).Cells[index] is JsonValue v && v.TryGetValue<double>(out var d) ? d : (object?)Display(((TableRow)r).Cells.ElementAtOrDefault(index)),
                };
                if (ParseColumnWidth(columns[i]["width"]) is { } width)
                {
                    col.Width = width;
                }
                table.Columns.Add(col);
            }
            state.Extra = signature;
        }
        var rows = (Arr(state.Props, "rows") ?? []).OfType<JsonObject>().Take(5000)
            .Select(r => new TableRow(r["id"]?.DeepClone(), r["cells"] as JsonArray is { } cells ? (JsonArray)cells.DeepClone() : [])).ToList();
        // Only a real change (or new columns, whose cells are read from the rows again): new rows rebuild every row.
        if (newColumns || table.ItemsSource is not List<TableRow> old || old.Count != rows.Count || !old.Zip(rows).All(pair => pair.First.SameAs(pair.Second))) table.ItemsSource = rows;
    }

    private static GridLength? ParseColumnWidth(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<double>(out var px) && double.IsFinite(px) && px > 0 =>
            new GridLength(Math.Clamp(px, 24, 1200), GridUnitType.Pixel),
        JsonValue v when v.TryGetValue<string>(out var s) => ParseWidthString(s),
        _ => null,
    };

    private static GridLength? ParseWidthString(string? raw)
    {
        var s = raw?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (string.Equals(s, "auto", StringComparison.OrdinalIgnoreCase)) return GridLength.Auto;
        if (s == "*") return GridLength.Star;
        if (s.EndsWith('*') && double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var weight) && double.IsFinite(weight) && weight > 0)
        {
            return new GridLength(weight, GridUnitType.Star);
        }
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var px) && double.IsFinite(px) && px > 0)
        {
            return new GridLength(Math.Clamp(px, 24, 1200), GridUnitType.Pixel);
        }
        return null;
    }

    private static string Display(JsonNode? cell, string? format = null) => cell switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when format == "compact" && v.TryGetValue<double>(out var c) => BarChartComponent.Compact(c),
        // Dollars always in the invariant form ($1,234.50): the amounts are USD whatever the display language.
        JsonValue v when format == "usd" && v.TryGetValue<double>(out var usd) => "$" + usd.ToString("N2", CultureInfo.InvariantCulture),
        JsonValue v when format == "percent" && v.TryGetValue<double>(out var pct) => $"{pct:0.0}%",
        JsonValue v when format == "bytes" && v.TryGetValue<double>(out var bytes) => TelemetryChartHelpers.FormatBytes(bytes),
        // Whole numbers with group separators (2,008,910); fractions as they are.
        JsonValue v when v.TryGetValue<double>(out var d) => d == Math.Floor(d) && Math.Abs(d) < 1e15 ? d.ToString("N0", CultureInfo.CurrentCulture) : d.ToString("G", CultureInfo.CurrentCulture),
        _ => cell.ToJsonString(),
    };
}

/// <summary>A dropdown menu on any node: the first child is the trigger.</summary>
internal sealed class MenuComponent : IUiComponent
{
    public bool HasChildren => true;
    public Control Create(NodeState state, UiRenderer renderer) => new DropdownMenu();

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var menu = (DropdownMenu)control;
        menu.ItemsSource = Entries(Arr(state.Props, "items") ?? [], renderer).ToList();
    }

    private static IEnumerable<MenuEntry> Entries(JsonArray items, UiRenderer renderer)
    {
        foreach (var item in items.OfType<JsonObject>())
        {
            var entry = new MenuEntry
            {
                Header = Str(item, "label"),
                Icon = UiIcons.Create(Str(item, "icon"), 14),
                IsDestructive = Bool(item, "danger") ?? false,
                HasSeparatorBefore = Bool(item, "separatorBefore") ?? false,
            };
            if (item["children"] is JsonArray children) entry.ItemsSource = Entries(children, renderer).ToList();
            var handler = UiRenderer.Handler(item, "onSelect");
            var command = Str(item, "command");
            entry.Click += (_, _) =>
            {
                if (handler is not null) renderer.Sink.Fire(handler, []);
                else if (command is not null) renderer.Sink.ExecuteCommand(command, item["args"] is not JsonArray args ? [] : (JsonArray)args.DeepClone());
            };
            yield return entry;
        }
    }

    public void SetChildren(Control control, NodeState state, IReadOnlyList<Control> children)
    {
        var menu = (DropdownMenu)control;
        if (!ReferenceEquals(menu.Trigger, children.FirstOrDefault())) menu.Trigger = children.FirstOrDefault();
    }
}

/// <summary>A popover: first child is the trigger, second the content; open state belongs to the host after the first render.</summary>
internal sealed class PopoverComponent : IUiComponent
{
    public bool HasChildren => true;

    public Control Create(NodeState state, UiRenderer renderer)
    {
        var popover = new Popover();
        popover.Opened += (_, _) => renderer.Fire(state, "onOpenChange", JsonValue.Create(true));
        popover.Closed += (_, _) => renderer.Fire(state, "onOpenChange", JsonValue.Create(false));
        return popover;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        if (UiRenderer.TakeValue(state) && Bool(state.Props, "open") is { } open) ((Popover)control).IsOpen = open;
    }

    public void SetChildren(Control control, NodeState state, IReadOnlyList<Control> children)
    {
        var popover = (Popover)control;
        var trigger = children.ElementAtOrDefault(0);
        var content = children.ElementAtOrDefault(1);
        if (!ReferenceEquals(popover.Trigger, trigger)) popover.Trigger = trigger;
        if (!ReferenceEquals(popover.Content, content)) popover.Content = content;
    }
}

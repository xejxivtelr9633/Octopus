using System.Globalization;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.QrCode;
using AwAUI;
using AwAUI.Charts;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.Plugins.Themes;
using static Octopus.App.Plugins.AwPluginUiProps;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using ChartsBarChart = AwAUI.Charts.BarChart;
using ChartsLineChart = AwAUI.Charts.LineChart;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Plugins;

/// <summary>
/// Zero-reflection declarative plugin UI renderer turning Octopus plugin JSON trees
/// (<c>{ "t", "k", "p", "c" }</c>) into native <c>AwA.Arc</c> and <c>AwAUI.Charts</c> controls.
/// </summary>
public sealed class AwPluginUiRenderer
{
    public const int MaxNodes = 20_000;

    private readonly IAwPluginUiEventSink _sink;
    private int _renderedNodeCount;

    public AwPluginUiRenderer(IAwPluginUiEventSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
    }

    public int LastRenderedNodeCount => _renderedNodeCount;

    /// <summary>Renders a declarative plugin JSON node tree into an AwAUI <see cref="Node"/>.</summary>
    public Node Render(JsonNode? tree)
    {
        _renderedNodeCount = 0;
        if (tree is not JsonObject obj)
        {
            return Placeholder("The plugin view rendered nothing.");
        }

        return RenderObject(obj);
    }

    private Node RenderObject(JsonObject node)
    {
        if (++_renderedNodeCount > MaxNodes)
        {
            return Placeholder($"More than {MaxNodes} nodes: the rest is not shown.");
        }

        var type = Str(node, "t") ?? string.Empty;
        var key = Str(node, "k");
        var props = node["p"] as JsonObject ?? new JsonObject();
        var childrenArray = node["c"] as JsonArray;

        if (Bool(props, "visible") == false)
        {
            return new Div
            {
                Key = key,
                Style = "display: none;",
            };
        }

        try
        {
            var rendered = RenderByType(type, props, childrenArray);
            if (Str(props, "tooltip") is { Length: > 0 } tip && type != "Tooltip")
            {
                return new Div
                {
                    Key = key,
                    Class = "octopus-plugin-tooltip-host",
                    Attributes = { ["data-plugin-tooltip-for"] = type },
                    Style = BuildTooltipHostStyle(props, type),
                    Children =
                    {
                        new Tooltip
                        {
                            Content = tip,
                            Children = new NodeList { rendered },
                        },
                    },
                };
            }

            if (!string.IsNullOrEmpty(key))
            {
                rendered.Key = key;
            }

            return rendered;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or OverflowException)
        {
            return Placeholder($"{type}: {e.Message}");
        }
    }

    private Node RenderByType(string type, JsonObject p, JsonArray? childrenArray) => type switch
    {
        "Column" or "Form" or "Field" => RenderFlex(p, childrenArray, vertical: true, defaultGap: type == "Form" ? 2 : 1),
        "Row" or "Toolbar" => RenderFlex(p, childrenArray, vertical: false, defaultGap: 1),
        "Grid" => RenderGrid(p, childrenArray),
        "Stack" => RenderStack(p, childrenArray),
        "Scroll" => RenderScroll(p, childrenArray),
        "Card" => RenderCard(p, childrenArray),
        "Section" => RenderSection(p, childrenArray),
        "Tabs" => RenderTabs(p, childrenArray),
        "Split" => RenderSplit(p, childrenArray),
        "Divider" => RenderDivider(p),
        "Spacer" => RenderSpacer(p),
        "Text" => RenderText(p),
        "Markdown" => RenderMarkdown(p),
        "Code" => RenderCode(p),
        "Icon" => RenderIcon(p),
        "Avatar" => RenderAvatar(p),
        "Image" => RenderImage(p),
        "QrCode" => RenderQrCode(p),
        "Badge" => RenderBadge(p),
        "Kbd" => RenderKbd(p),
        "Progress" => RenderProgress(p),
        "Spinner" => RenderSpinner(p),
        "Skeleton" => RenderSkeleton(p),
        "Alert" => RenderAlert(p, childrenArray),
        "EmptyState" => RenderEmptyState(p),
        "Link" => RenderLink(p),
        "Tooltip" => RenderTooltip(p, childrenArray),
        "Meter" => RenderMeter(p),
        "Ring" => RenderRing(p),
        "Countdown" => RenderCountdown(p),
        "RelativeTime" => RenderRelativeTime(p),
        "Stat" => RenderStat(p),
        "BarChart" => RenderBarChart(p),
        "LineChart" => RenderLineChart(p, sparkline: false),
        "Sparkline" => RenderLineChart(p, sparkline: true),
        "JsonView" => RenderJsonView(p),
        "Canvas" => RenderCanvas(p),
        "Button" => RenderButton(p, isIcon: false),
        "IconButton" => RenderButton(p, isIcon: true),
        "Input" => RenderInput(p),
        "Textarea" => RenderTextarea(p),
        "Password" => RenderPassword(p),
        "Search" => RenderSearch(p),
        "NumberField" => RenderNumberField(p),
        "Select" or "Combobox" => RenderSelect(p),
        "Checkbox" => RenderCheckbox(p),
        "Switch" => RenderSwitch(p),
        "RadioGroup" => RenderRadioGroup(p),
        "Segmented" => RenderSegmented(p),
        "Slider" => RenderSlider(p),
        "DatePicker" => RenderDatePicker(p),
        "TagInput" => RenderTagInput(p),
        "PathPicker" => RenderPathPicker(p),
        "List" => RenderList(p, childrenArray),
        "Tree" => RenderTree(p),
        "Table" => RenderTable(p),
        "Menu" => RenderMenu(p, childrenArray),
        "Popover" => RenderPopover(p, childrenArray),
        _ => Placeholder($"This version of Octopus has no \"{type}\" component."),
    };

    private NodeList RenderChildren(JsonArray? childrenArray)
    {
        var list = new NodeList();
        if (childrenArray is null)
        {
            return list;
        }

        foreach (var item in childrenArray)
        {
            if (item is JsonObject child)
            {
                list.Add(RenderObject(child));
            }
        }

        return list;
    }

    private Node RenderFlex(JsonObject p, JsonArray? childrenArray, bool vertical, double defaultGap)
    {
        var gapPx = SpacePx(Num(p, "gap") ?? defaultGap);
        var align = MapAlign(Str(p, "align") ?? (vertical ? "stretch" : "center"));
        var justify = MapJustify(Str(p, "justify"));
        var wrap = Bool(p, "wrap") == true ? "wrap" : "nowrap";
        var dir = vertical ? "column" : "row";
        var style = string.Create(
            CultureInfo.InvariantCulture,
            $"display: flex; flex-direction: {dir}; gap: {gapPx}px; align-items: {align}; justify-content: {justify}; flex-wrap: {wrap};")
            + BuildCommonStyle(p, includeBoxStyle: true);

        return new Div
        {
            Attributes = { ["data-plugin-type"] = vertical ? "Column" : "Row" },
            Style = style,
            Children = RenderChildren(childrenArray),
        };
    }

    private Node RenderGrid(JsonObject p, JsonArray? childrenArray)
    {
        var cols = Num(p, "columns") is { } n
            ? Math.Clamp((int)n, 1, 12)
            : (Arr(p, "columns") is { Count: > 0 } arr ? Math.Clamp(arr.Count, 1, 12) : 2);
        var gapPx = SpacePx(Num(p, "gap") ?? 2);
        var style = string.Create(
            CultureInfo.InvariantCulture,
            $"display: grid; grid-template-columns: repeat({cols}, minmax(0, 1fr)); gap: {gapPx}px;")
            + BuildCommonStyle(p, includeBoxStyle: true);

        return new Div
        {
            Attributes = { ["data-plugin-type"] = "Grid" },
            Style = style,
            Children = RenderChildren(childrenArray),
        };
    }

    private Node RenderStack(JsonObject p, JsonArray? childrenArray) => new Div
    {
        Attributes = { ["data-plugin-type"] = "Stack" },
        Style = "position: relative; display: flex; flex-direction: column;" + BuildCommonStyle(p, includeBoxStyle: true),
        Children = RenderChildren(childrenArray),
    };

    private Node RenderScroll(JsonObject p, JsonArray? childrenArray)
    {
        var maxHeightNum = Num(p, "maxHeight") ?? Num(p, "height");
        var maxH = maxHeightNum is { } h
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(h, 40, 4000):0}px")
            : null;
        return new ScrollArea
        {
            Orientation = ScrollOrientation.Vertical,
            MaxHeight = maxH,
            ShowFadeMask = false,
            Class = "w-full",
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Scroll" },
            Children = RenderChildren(childrenArray),
        };
    }

    private Node RenderCard(JsonObject p, JsonArray? childrenArray)
    {
        var padCss = SpacingCss(p, "padding") ?? string.Create(CultureInfo.InvariantCulture, $"{SpacePx(3)}px");
        var title = Str(p, "title");
        var hasClick = Handler(p, "onClick") is not null || Str(p, "command") is not null;

        var innerChildren = new NodeList();
        if (!string.IsNullOrWhiteSpace(title))
        {
            innerChildren.Add(new Span
            {
                Style = "font-size: var(--arc-type-sm, 13px); font-weight: 600; color: var(--arc-foreground); margin-bottom: 2px;",
                Children = { new Text(title) },
            });
        }

        foreach (var child in RenderChildren(childrenArray))
        {
            innerChildren.Add(child);
        }

        var common = BuildCommonStyle(p, includeBoxStyle: false);
        return new Div
        {
            Attributes = { ["data-plugin-type"] = "Card" },
            Style = string.IsNullOrEmpty(common) ? "width: 100%;" : $"width: 100%;{common}",
            Children =
            {
                new Card
                {
                    Elevated = Bool(p, "elevated") ?? false,
                    Interactive = hasClick,
                    OnClick = hasClick ? _ => FireEvent(p, "onClick") : null,
                    Children = new NodeList
                    {
                        new Div
                        {
                            Style = $"display: flex; flex-direction: column; gap: 8px; padding: {padCss}; width: 100%;",
                            Children = innerChildren,
                        },
                    },
                },
            },
        };
    }

    private Node RenderSection(JsonObject p, JsonArray? childrenArray)
    {
        var title = Str(p, "title") ?? string.Empty;
        var badge = Str(p, "badge");
        var expanded = Bool(p, "expanded");
        var hasToggle = expanded.HasValue || Handler(p, "onToggle") is not null;
        var renderedChildren = RenderChildren(childrenArray);

        if (hasToggle)
        {
            return new AwPluginCollapsibleSection
            {
                Title = title,
                Badge = badge,
                Expanded = expanded ?? true,
                CommonStyle = BuildCommonStyle(p, includeBoxStyle: true),
                ContentChildren = renderedChildren,
                OnToggle = open => FireEvent(p, "onToggle", JsonValue.Create(open)),
            };
        }

        var content = new Div
        {
            Attributes = { ["data-plugin-type"] = "Section" },
            Style = "display: flex; flex-direction: column; gap: 6px;" + BuildCommonStyle(p, includeBoxStyle: true),
        };

        if (title.Length > 0 || !string.IsNullOrWhiteSpace(badge))
        {
            var header = new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
            };
            if (title.Length > 0)
            {
                header.Children.Add(new Span
                {
                    Style = "font-size: var(--arc-type-sm, 12.5px); font-weight: 600; color: var(--arc-foreground);",
                    Children = { new Text(title) },
                });
            }

            if (!string.IsNullOrWhiteSpace(badge))
            {
                header.Children.Add(new Badge
                {
                    Variant = BadgeVariant.Secondary,
                    Children = new NodeList { new Text(badge) },
                });
            }

            content.Children.Add(header);
        }

        foreach (var child in renderedChildren)
        {
            content.Children.Add(child);
        }

        return content;
    }

    private Node RenderTabs(JsonObject p, JsonArray? childrenArray)
    {
        var items = Arr(p, "tabs") ?? Arr(p, "items");
        var requestedActive = Str(p, "selected") ?? Str(p, "value") ?? Str(p, "defaultValue");
        var tabSpecs = new List<(string Id, string Label, string? Icon)>();

        if (items is not null)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is not JsonObject item)
                {
                    continue;
                }

                var id = Str(item, "id") ?? Str(item, "value") ?? i.ToString(CultureInfo.InvariantCulture);
                var label = Str(item, "title") ?? Str(item, "label") ?? id;
                var icon = Str(item, "icon");
                tabSpecs.Add((id, label, icon));
            }
        }

        var active = tabSpecs.Any(t => string.Equals(t.Id, requestedActive, StringComparison.Ordinal))
            ? requestedActive
            : tabSpecs.FirstOrDefault().Id;

        // Render a wrapped tablist directly instead of Arc's single-row TabsList so multi-row tab strips
        // (such as the agent-usage popover with 6+ agents) paint each active pill on its own button rather
        // than stretching a single-row sliding indicator across every wrapped row.
        var list = new Div
        {
            Role = Role.TabList,
            Class = "octopus-plugin-tabs-list",
            Attributes = { ["data-slot"] = "plugin-tabs-list" },
            Children = new NodeList(),
        };
        var contents = new NodeList();

        // Canonical SDK ui.tabs(props, activeContent) passes a single child for the currently selected tab,
        // while legacy multi-panel callers may pass one child per tab entry.
        var singleActiveChild = childrenArray is { Count: 1 } && tabSpecs.Count > 1;

        for (var i = 0; i < tabSpecs.Count; i++)
        {
            var (id, label, icon) = tabSpecs[i];
            var trigger = new TabsTrigger
            {
                Key = $"tab-trigger:{id}",
                Value = id,
                Icon = !string.IsNullOrWhiteSpace(icon) ? AwPluginIconCatalog.Resolve(icon) : null,
                Class = "octopus-plugin-tabs-trigger",
                Children = new NodeList { new Text(label) },
            };
            list.Children.Add(trigger);

            var tabContent = new TabsContent { Value = id, Children = new NodeList() };
            if (singleActiveChild)
            {
                if (string.Equals(id, active, StringComparison.Ordinal) && childrenArray![0] is JsonObject activeChildObj)
                {
                    tabContent.Children.Add(RenderObject(activeChildObj));
                }
            }
            else if (childrenArray is not null && i < childrenArray.Count && childrenArray[i] is JsonObject childObj)
            {
                tabContent.Children.Add(RenderObject(childObj));
            }

            contents.Add(tabContent);
        }

        var tabChildren = new NodeList { list };
        foreach (var content in contents)
        {
            tabChildren.Add(content);
        }

        var eventName = Handler(p, "onSelect") is not null ? "onSelect" : "onChange";
        var tabs = new Tabs
        {
            Value = active,
            ValueChanged = v => FireEvent(p, eventName, JsonValue.Create(v)),
            Class = "w-full octopus-plugin-tabs",
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Tabs" },
            Children = tabChildren,
        };

        var common = BuildCommonStyle(p, includeBoxStyle: false);
        return string.IsNullOrEmpty(common)
            ? tabs
            : new Div
            {
                Style = $"display: flex; flex-direction: column; width: 100%;{common}",
                Children = { tabs },
            };
    }

    private Node RenderSplit(JsonObject p, JsonArray? childrenArray)
    {
        var vertical = string.Equals(Str(p, "direction"), "vertical", StringComparison.OrdinalIgnoreCase);
        return new Div
        {
            Attributes = { ["data-plugin-type"] = "Split" },
            Style = $"display: flex; flex-direction: {(vertical ? "column" : "row")}; gap: 8px; width: 100%;" + BuildCommonStyle(p, includeBoxStyle: true),
            Children = RenderChildren(childrenArray),
        };
    }

    private static Node RenderDivider(JsonObject p)
    {
        var vertical = string.Equals(Str(p, "orientation"), "vertical", StringComparison.OrdinalIgnoreCase);
        return new Div
        {
            Attributes = { ["data-plugin-type"] = "Divider" },
            Style = vertical
                ? "width: 1px; align-self: stretch; background-color: var(--arc-border-subtle); flex-shrink: 0;"
                : "height: 1px; width: 100%; background-color: var(--arc-border-subtle); flex-shrink: 0;",
        };
    }

    private static Node RenderSpacer(JsonObject p)
    {
        var size = Num(p, "size");
        return new Div
        {
            Attributes = { ["data-plugin-type"] = "Spacer" },
            Style = size is { } s
                ? string.Create(CultureInfo.InvariantCulture, $"width: {SpacePx(s)}px; height: {SpacePx(s)}px; flex-shrink: 0;")
                : "flex: 1;",
        };
    }

    private static Node RenderText(JsonObject p)
    {
        var text = Str(p, "value") ?? Str(p, "text") ?? string.Empty;
        var variant = Str(p, "variant");

        var defaultSize = variant switch
        {
            "title" => "17px",
            "heading" => "var(--arc-type-sm, 13px)",
            "caption" => "var(--arc-type-xs, 11.5px)",
            "mono" => "var(--arc-type-xs, 11.5px)",
            _ => "var(--arc-type-sm, 12.5px)",
        };
        var size = Str(p, "size") switch
        {
            "xs" => "var(--arc-type-xs, 11.5px)",
            "sm" => "var(--arc-type-sm, 12.5px)",
            "lg" => "var(--arc-type-lg, 15px)",
            "xl" => "20px",
            _ => defaultSize,
        };

        var defaultWeight = variant switch
        {
            "title" => "600",
            "heading" => "600",
            _ => "400",
        };
        var weight = Str(p, "weight") switch
        {
            "bold" => "700",
            "semibold" => "600",
            "medium" => "500",
            _ => defaultWeight,
        };

        var explicitColor = Str(p, "color") ?? Str(p, "tone");
        var color = explicitColor is not null
            ? MapColorCss(explicitColor)
            : (string.Equals(variant, "caption", StringComparison.Ordinal) ? "var(--arc-text-secondary)" : "var(--arc-foreground)");
        var font = (Bool(p, "mono") == true || string.Equals(variant, "mono", StringComparison.Ordinal))
            ? "font-family: var(--arc-font-mono);"
            : string.Empty;
        var truncate = Bool(p, "truncate") == true
            ? "overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0;"
            : string.Empty;
        var align = Str(p, "align") switch
        {
            "center" => "text-align: center;",
            "end" or "right" => "text-align: right;",
            "start" or "left" => "text-align: left;",
            _ => string.Empty,
        };

        var common = BuildCommonStyle(p, includeBoxStyle: false);
        var needsBlock = !string.IsNullOrEmpty(align)
            || !string.IsNullOrEmpty(truncate)
            || Num(p, "width") is not null
            || Num(p, "grow") is not null;
        var display = needsBlock ? "display: block;" : string.Empty;
        var flexShrink = Num(p, "width") is not null && Num(p, "grow") is null ? "flex-shrink: 0;" : string.Empty;

        return new Span
        {
            Attributes = { ["data-plugin-type"] = "Text" },
            Style = $"{display} font-size: {size}; font-weight: {weight}; color: {color}; {font} {truncate} {align} {flexShrink}{common}",
            Children = { new Text(text) },
        };
    }

    private static Node RenderMarkdown(JsonObject p) => new Markdown
    {
        Text = Str(p, "source") ?? Str(p, "text") ?? Str(p, "markdown") ?? string.Empty,
        Class = "w-full",
    };

    private static Node RenderCode(JsonObject p) => new CodeBlock
    {
        Code = Str(p, "source") ?? Str(p, "code") ?? Str(p, "text") ?? string.Empty,
        Language = Str(p, "language") ?? "plaintext",
        ShowLineNumbers = Bool(p, "lineNumbers") ?? false,
        ShowCopyButton = Bool(p, "copyable") ?? true,
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Code" },
    };

    private static Node RenderIcon(JsonObject p)
    {
        var size = Math.Clamp((int)(Num(p, "size") ?? 16), 8, 96);
        return new Icon
        {
            Document = AwPluginIconCatalog.Resolve(Str(p, "icon") ?? Str(p, "name")),
            Size = string.Create(CultureInfo.InvariantCulture, $"{size}px"),
        };
    }

    private static Node RenderAvatar(JsonObject p) => new Avatar
    {
        Name = Str(p, "name"),
        Initials = Str(p, "initials"),
        Src = Str(p, "src"),
        Size = MapSize(Str(p, "size")),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Avatar" },
    };

    private static Node RenderImage(JsonObject p)
    {
        var src = Str(p, "src");
        if (string.IsNullOrWhiteSpace(src))
        {
            return Placeholder("Image missing src.");
        }

        var source = File.Exists(src) ? ImageSource.FromFile(src) : ImageSource.FromUri(src);
        return new Image
        {
            Source = source,
            Alt = Str(p, "alt") ?? string.Empty,
            Width = Num(p, "width") is { } w ? (float)Math.Clamp(w, 1, 4000) : null,
            Height = Num(p, "height") is { } h ? (float)Math.Clamp(h, 1, 4000) : null,
        };
    }

    private static Node RenderQrCode(JsonObject p) => new QrCode
    {
        Value = Str(p, "value") ?? string.Empty,
        Size = (float)Math.Clamp(Num(p, "size") ?? 140, 48, 512),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "QrCode" },
    };

    private static Node RenderBadge(JsonObject p) => new Badge
    {
        Variant = (Str(p, "color") ?? Str(p, "tone")) switch
        {
            "accent" or "info" => BadgeVariant.Accent,
            "success" => BadgeVariant.Success,
            "warning" => BadgeVariant.Warning,
            "danger" or "error" => BadgeVariant.Danger,
            "outline" => BadgeVariant.Outline,
            "secondary" => BadgeVariant.Secondary,
            _ => BadgeVariant.Default,
        },
        ShowDot = Bool(p, "dot") ?? false,
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Badge" },
        Children = new NodeList { new Text(Str(p, "text") ?? Str(p, "label") ?? string.Empty) },
    };

    private static Node RenderKbd(JsonObject p) => new Kbd
    {
        Text = Str(p, "text") ?? Str(p, "keys") ?? string.Empty,
        Size = MapSize(Str(p, "size")),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Kbd" },
    };

    private static Node RenderProgress(JsonObject p)
    {
        var rawValue = Num(p, "value") ?? 0;
        var explicitMax = Num(p, "max");
        double value;
        double max;
        if (explicitMax is { } m && m > 0)
        {
            value = rawValue;
            max = m;
        }
        else if (rawValue is >= 0 and <= 1.0)
        {
            // Canonical Octopus plugin SDK passes 0..1 fractions when max is omitted.
            value = rawValue * 100.0;
            max = 100.0;
        }
        else
        {
            value = rawValue;
            max = 100.0;
        }

        var label = Str(p, "label");
        var progress = new Progress
        {
            Value = value,
            Max = max,
            Indeterminate = Bool(p, "indeterminate") ?? false,
            Label = label,
            ShowLabel = !string.IsNullOrWhiteSpace(label),
            Size = Num(p, "height") is <= 5 ? ControlSize.Small : ControlSize.Medium,
            Tone = (Str(p, "level") ?? Str(p, "tone")) switch
            {
                "success" => ProgressTone.Success,
                "warning" => ProgressTone.Warning,
                "danger" or "error" => ProgressTone.Danger,
                _ => ProgressTone.Accent,
            },
            Class = "w-full",
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Progress" },
        };

        var common = BuildCommonStyle(p, includeBoxStyle: false, skipHeight: true);
        var containerStyle = Num(p, "grow") is not null
            ? $"display: flex; flex-direction: column; justify-content: center;{common}"
            : $"display: flex; flex-direction: column; justify-content: center; width: 100%;{common}";

        return new Div
        {
            Style = containerStyle,
            Children = { progress },
        };
    }

    private static Node RenderSpinner(JsonObject p) => new ProgressRing
    {
        Indeterminate = true,
        Size = (float)Math.Clamp(Num(p, "size") ?? 16, 12, 96),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Spinner" },
    };

    private static Node RenderSkeleton(JsonObject p) => new Skeleton
    {
        Lines = Math.Clamp((int)(Num(p, "lines") ?? 1), 1, 12),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Skeleton" },
    };

    private Node RenderAlert(JsonObject p, JsonArray? childrenArray) => new Alert
    {
        Tone = (Str(p, "kind") ?? Str(p, "tone")) switch
        {
            "info" => AlertTone.Info,
            "success" => AlertTone.Success,
            "warning" => AlertTone.Warning,
            "danger" or "error" => AlertTone.Danger,
            _ => AlertTone.Neutral,
        },
        Title = Str(p, "title"),
        Description = Str(p, "description") ?? Str(p, "text"),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Alert" },
        Children = RenderChildren(childrenArray),
    };

    private Node RenderEmptyState(JsonObject p)
    {
        var actionLabel = Str(p, "actionLabel");
        return new EmptyState
        {
            Icon = AwPluginIconCatalog.Resolve(Str(p, "icon")),
            Title = Str(p, "title"),
            Description = Str(p, "description"),
            ActionLabel = actionLabel,
            OnAction = actionLabel is not null ? () => FireEvent(p, "onAction") : null,
        };
    }

    private Node RenderLink(JsonObject p) => new ArcButton
    {
        Variant = ButtonVariant.Text,
        Size = ControlSize.Small,
        OnClick = _ => FireEvent(p, "onClick", JsonValue.Create(Str(p, "href") ?? string.Empty)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Link" },
        Children = new NodeList { new Text(Str(p, "label") ?? Str(p, "text") ?? Str(p, "href") ?? string.Empty) },
    };

    private Node RenderTooltip(JsonObject p, JsonArray? childrenArray) => new Tooltip
    {
        Content = Str(p, "content") ?? Str(p, "text") ?? string.Empty,
        Children = RenderChildren(childrenArray),
    };

    private static Node RenderMeter(JsonObject p) => new UsageMeter
    {
        Label = Str(p, "label") ?? string.Empty,
        Used = Num(p, "value") ?? Num(p, "used") ?? 0,
        Total = Math.Max(0.0001, Num(p, "max") ?? Num(p, "total") ?? 100),
        Unit = Str(p, "unit"),
    };

    private static Node RenderRing(JsonObject p)
    {
        var label = Str(p, "label");
        var detail = Str(p, "detail");
        Node? centerContent = null;
        if (!string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(detail))
        {
            centerContent = new Div
            {
                Style = "display: flex; flex-direction: column; align-items: center; justify-content: center; line-height: 1.1;",
                Children =
                {
                    new Span
                    {
                        Style = "font-size: var(--arc-type-xs, 11.5px); font-weight: 600; color: var(--arc-foreground);",
                        Children = { new Text(label) },
                    },
                    new Span
                    {
                        Style = "font-size: 9.5px; color: var(--arc-text-muted);",
                        Children = { new Text(detail) },
                    },
                },
            };
        }

        return new ProgressRing
        {
            Value = Num(p, "value") ?? 0,
            Max = Num(p, "max") ?? 100,
            Size = (float)Math.Clamp(Num(p, "size") ?? 48, 16, 240),
            Label = centerContent is null ? label : null,
            CenterContent = centerContent,
            ShowValue = centerContent is null && (Bool(p, "showValue") ?? true),
            Tone = (Str(p, "level") ?? Str(p, "tone")) switch
            {
                "success" => ProgressRingTone.Success,
                "warning" => ProgressRingTone.Warning,
                "danger" or "error" => ProgressRingTone.Danger,
                "neutral" or "default" => ProgressRingTone.Neutral,
                _ => ProgressRingTone.Accent,
            },
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Ring" },
        };
    }

    private static Node RenderRelativeTime(JsonObject p)
    {
        var text = Num(p, "at") is { } atMs
            ? FormatRelativeTime(atMs)
            : (Str(p, "label") ?? Str(p, "timestamp") ?? Str(p, "target") ?? string.Empty);

        return new Span
        {
            Attributes = { ["data-plugin-type"] = "RelativeTime" },
            Style = "font-size: var(--arc-type-xs, 11.5px); color: var(--arc-text-muted); white-space: nowrap; flex-shrink: 0;",
            Children = { new Text(text) },
        };
    }

    private static Node RenderCountdown(JsonObject p)
    {
        var text = (Num(p, "until") ?? Num(p, "at")) is { } targetMs
            ? FormatCountdown(targetMs)
            : (Str(p, "label") ?? Str(p, "target") ?? string.Empty);

        return new Span
        {
            Attributes = { ["data-plugin-type"] = "Countdown" },
            Style = "font-family: var(--arc-font-mono); font-size: var(--arc-type-xs, 11.5px); color: var(--arc-text-secondary); white-space: nowrap; flex-shrink: 0;",
            Children = { new Text(text) },
        };
    }

    private static Node RenderStat(JsonObject p)
    {
        var value = Str(p, "value") ?? (Num(p, "value")?.ToString("0.##", CultureInfo.InvariantCulture) ?? "0");
        var color = Str(p, "color");
        var deltaPositive = Bool(p, "deltaPositive");
        if (!deltaPositive.HasValue)
        {
            deltaPositive = color switch
            {
                "success" => true,
                "danger" or "warning" => false,
                _ => null,
            };
        }

        return new MetricCard
        {
            Label = Str(p, "label") ?? string.Empty,
            Value = value,
            Delta = Str(p, "delta"),
            DeltaPositive = deltaPositive,
            Subtext = Str(p, "detail") ?? Str(p, "subtext") ?? Str(p, "hint"),
            Icon = Str(p, "icon") is { Length: > 0 } icon ? AwPluginIconCatalog.Resolve(icon) : null,
        };
    }

    private static Node RenderBarChart(JsonObject p)
    {
        var categories = new List<string>();
        var seriesList = new List<ChartSeries>();

        if (Arr(p, "categories") is { Count: > 0 } rawCategories)
        {
            foreach (var c in rawCategories)
            {
                categories.Add(c?.ToString() ?? string.Empty);
            }
        }

        if (Arr(p, "series") is { Count: > 0 } rawSeries)
        {
            for (var s = 0; s < rawSeries.Count; s++)
            {
                if (rawSeries[s] is not JsonObject sObj)
                {
                    continue;
                }

                var rawValues = Arr(sObj, "values") ?? Arr(sObj, "points") ?? Arr(sObj, "data");
                var pts = ReadChartPoints(rawValues, categories.Count == 0 && s == 0 ? categories : null);
                seriesList.Add(new ChartSeries
                {
                    Name = Str(sObj, "name") ?? $"Series {s + 1}",
                    Color = TryParseChartColor(Str(sObj, "color")),
                    Points = pts,
                });
            }
        }
        else if ((Arr(p, "data") ?? Arr(p, "bars")) is { Count: > 0 } data)
        {
            var points = new List<ChartPoint>();
            for (var i = 0; i < data.Count; i++)
            {
                if (data[i] is JsonObject entry)
                {
                    var label = Str(entry, "label") ?? Str(entry, "x") ?? i.ToString(CultureInfo.InvariantCulture);
                    var value = Num(entry, "value") ?? Num(entry, "y") ?? 0;
                    categories.Add(label);
                    points.Add(new ChartPoint(i, value, label));
                }
            }

            seriesList.Add(new ChartSeries
            {
                Name = Str(p, "seriesName") ?? Str(p, "label") ?? Str(p, "title") ?? "Value",
                Points = points,
            });
        }
        else if (Arr(p, "values") is { Count: > 0 } singleValues)
        {
            var pts = ReadChartPoints(singleValues, categories.Count == 0 ? categories : null);
            seriesList.Add(new ChartSeries
            {
                Name = Str(p, "label") ?? Str(p, "title") ?? "Value",
                Points = pts,
            });
        }

        var mode = string.Equals(Str(p, "mode"), "grouped", StringComparison.OrdinalIgnoreCase)
            ? AwAUI.Charts.BarChartMode.Grouped
            : AwAUI.Charts.BarChartMode.Stacked;
        var explicitWidth = Num(p, "width");
        var height = (float)Math.Clamp(Num(p, "plotHeight") ?? Num(p, "height") ?? 200, 60, 800);

        return new Div
        {
            Attributes = { ["data-plugin-type"] = "BarChart" },
            Style = explicitWidth is null ? "width: 100%;" : string.Empty,
            Children =
            {
                new ChartsBarChart
                {
                    Title = Str(p, "title"),
                    Categories = categories,
                    Series = seriesList,
                    Mode = mode,
                    Width = explicitWidth is { } w ? (float)Math.Clamp(w, 120, 1600) : 520f,
                    Height = height,
                    Responsive = explicitWidth is null,
                    ShowGridLines = Bool(p, "showGrid") ?? true,
                    ShowAxes = Bool(p, "showAxes") ?? true,
                    ShowLegend = Bool(p, "showLegend") ?? seriesList.Count > 1,
                    ShowTooltip = Bool(p, "interactive") ?? true,
                },
            },
        };
    }

    private static Node RenderLineChart(JsonObject p, bool sparkline)
    {
        var seriesList = new List<ChartSeries>();
        var xLabels = new List<string>();

        if ((Arr(p, "categories") ?? Arr(p, "labels")) is { Count: > 0 } rawLabels)
        {
            foreach (var lbl in rawLabels)
            {
                xLabels.Add(lbl?.ToString() ?? string.Empty);
            }
        }

        var defaultArea = Bool(p, "area") ?? sparkline;
        var topColor = TryParseChartColor(Str(p, "color") ?? Str(p, "level"));

        if (Arr(p, "series") is { Count: > 0 } rawSeries)
        {
            for (var s = 0; s < rawSeries.Count; s++)
            {
                if (rawSeries[s] is not JsonObject sObj)
                {
                    continue;
                }

                var rawPts = Arr(sObj, "values") ?? Arr(sObj, "points") ?? Arr(sObj, "data");
                var pts = ReadChartPoints(rawPts, xLabels.Count == 0 && s == 0 ? xLabels : null);
                seriesList.Add(new ChartSeries
                {
                    Name = Str(sObj, "name") ?? $"Series {s + 1}",
                    Color = TryParseChartColor(Str(sObj, "color")) ?? topColor,
                    Points = pts,
                    ShowArea = Bool(sObj, "area") ?? defaultArea,
                });
            }
        }
        else
        {
            var pts = ReadChartPoints(Arr(p, "values") ?? Arr(p, "points") ?? Arr(p, "data"), xLabels.Count == 0 ? xLabels : null);
            seriesList.Add(new ChartSeries
            {
                Name = Str(p, "label") ?? Str(p, "title") ?? "Series",
                Color = topColor,
                Points = pts,
                ShowArea = defaultArea,
            });
        }

        var explicitWidth = Num(p, "width");
        var height = (float)Math.Clamp(Num(p, "plotHeight") ?? Num(p, "height") ?? (sparkline ? 36 : 200), 20, 800);

        return new Div
        {
            Attributes = { ["data-plugin-type"] = sparkline ? "Sparkline" : "LineChart" },
            Style = explicitWidth is null ? "width: 100%;" : string.Empty,
            Children =
            {
                new ChartsLineChart
                {
                    Title = sparkline ? null : Str(p, "title"),
                    Series = seriesList,
                    XLabels = xLabels.Count > 0 ? xLabels : null,
                    Smooth = Bool(p, "smooth") ?? true,
                    ShowAxes = !sparkline && (Bool(p, "showAxes") ?? true),
                    ShowGridLines = !sparkline && (Bool(p, "showGrid") ?? true),
                    ShowLegend = !sparkline && (Bool(p, "showLegend") ?? seriesList.Count > 1),
                    ShowTooltip = Bool(p, "interactive") ?? !sparkline,
                    Width = explicitWidth is { } w ? (float)Math.Clamp(w, 60, 1600) : (sparkline ? 180f : 520f),
                    Height = height,
                    Responsive = explicitWidth is null,
                },
            },
        };
    }

    private static Node RenderJsonView(JsonObject p)
    {
        var json = p["value"]?.ToJsonString() ?? Str(p, "text") ?? "{}";
        return new CodeBlock
        {
            Code = json,
            Language = "json",
            ShowCopyButton = true,
            Rest = new AttributeDictionary { ["data-plugin-type"] = "JsonView" },
        };
    }

    private Node RenderCanvas(JsonObject p) =>
        AwPluginCanvasRenderer.CreateSurface(p, (evt, payload) => FireEvent(p, evt, payload));

    private Node RenderButton(JsonObject p, bool isIcon)
    {
        var variant = Str(p, "variant") switch
        {
            "primary" => ButtonVariant.Primary,
            "secondary" => ButtonVariant.Secondary,
            "danger" => ButtonVariant.Danger,
            "ghost" => ButtonVariant.Ghost,
            "text" => ButtonVariant.Text,
            _ => isIcon ? ButtonVariant.Ghost : ButtonVariant.Secondary,
        };

        var children = new NodeList();
        if (Str(p, "icon") is { Length: > 0 } iconName)
        {
            children.Add(new Icon { Document = AwPluginIconCatalog.Resolve(iconName), Size = "14px" });
        }

        if (!isIcon && (Str(p, "label") ?? Str(p, "text")) is { Length: > 0 } label)
        {
            children.Add(new Span
            {
                Style = children.Count > 0 ? "margin-left: 4px;" : string.Empty,
                Children = { new Text(label) },
            });
        }

        return new ArcButton
        {
            Variant = variant,
            Size = MapSize(Str(p, "size") ?? (isIcon ? "sm" : null)),
            Disabled = Bool(p, "disabled") ?? false,
            IsLoading = Bool(p, "loading") ?? false,
            Class = isIcon ? "octopus-plugin-icon-btn" : null,
            OnClick = _ => FireEvent(p, "onClick"),
            Rest = new AttributeDictionary { ["data-plugin-type"] = isIcon ? "IconButton" : "Button" },
            Children = children,
        };
    }

    private Node RenderInput(JsonObject p)
    {
        var currentValue = Str(p, "value") ?? string.Empty;
        return new ArcInput
        {
            Value = currentValue,
            Placeholder = Str(p, "placeholder"),
            Size = MapSize(Str(p, "size")),
            Disabled = Bool(p, "disabled") ?? false,
            ReadOnly = Bool(p, "readOnly") ?? false,
            ValueChanged = v =>
            {
                currentValue = v;
                FireEvent(p, "onChange", JsonValue.Create(v));
            },
            OnSubmit = _ => FireEvent(p, "onSubmit", JsonValue.Create(currentValue)),
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Input" },
        };
    }

    private Node RenderTextarea(JsonObject p) => new Textarea
    {
        Value = Str(p, "value") ?? string.Empty,
        Placeholder = Str(p, "placeholder"),
        Rows = Math.Clamp((int)(Num(p, "rows") ?? 3), 1, 24),
        Disabled = Bool(p, "disabled") ?? false,
        ReadOnly = Bool(p, "readOnly") ?? false,
        ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Textarea" },
    };

    private Node RenderPassword(JsonObject p) => new PasswordField
    {
        Value = Str(p, "value") ?? string.Empty,
        Placeholder = Str(p, "placeholder"),
        Size = MapSize(Str(p, "size")),
        Disabled = Bool(p, "disabled") ?? false,
        ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Password" },
    };

    private Node RenderSearch(JsonObject p) => new SearchField
    {
        Value = Str(p, "value") ?? string.Empty,
        Placeholder = Str(p, "placeholder"),
        Size = MapSize(Str(p, "size")),
        Disabled = Bool(p, "disabled") ?? false,
        ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        OnSubmit = v => FireEvent(p, "onSubmit", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Search" },
    };

    private Node RenderNumberField(JsonObject p) => new NumberField
    {
        Value = Num(p, "value"),
        Min = Num(p, "min"),
        Max = Num(p, "max"),
        Step = Num(p, "step") ?? 1,
        Size = MapSize(Str(p, "size")),
        Disabled = Bool(p, "disabled") ?? false,
        ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "NumberField" },
    };

    private Node RenderSelect(JsonObject p)
    {
        var options = new List<SelectOption>();
        if (Arr(p, "options") is { } rawOptions)
        {
            foreach (var item in rawOptions)
            {
                if (item is JsonObject opt)
                {
                    var val = Str(opt, "value") ?? string.Empty;
                    var lbl = Str(opt, "label") ?? val;
                    options.Add(new SelectOption(val, lbl, Str(opt, "description")));
                }
            }
        }

        return new Select
        {
            Options = options,
            Value = Str(p, "value"),
            Placeholder = Str(p, "placeholder"),
            Size = MapSize(Str(p, "size")),
            Disabled = Bool(p, "disabled") ?? false,
            ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Select" },
        };
    }

    private Node RenderCheckbox(JsonObject p) => new Checkbox
    {
        Checked = Bool(p, "checked") ?? Bool(p, "value") ?? false,
        Label = Str(p, "label"),
        Disabled = Bool(p, "disabled") ?? false,
        CheckedChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Checkbox" },
    };

    private Node RenderSwitch(JsonObject p) => new Switch
    {
        Checked = Bool(p, "checked") ?? Bool(p, "value") ?? false,
        Label = Str(p, "label"),
        Disabled = Bool(p, "disabled") ?? false,
        CheckedChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Switch" },
    };

    private Node RenderRadioGroup(JsonObject p)
    {
        var groupChildren = new NodeList();
        if (Arr(p, "options") is { } rawOptions)
        {
            foreach (var item in rawOptions)
            {
                if (item is JsonObject opt)
                {
                    var val = Str(opt, "value") ?? string.Empty;
                    groupChildren.Add(new RadioGroupItem
                    {
                        Value = val,
                        Label = Str(opt, "label") ?? val,
                        Description = Str(opt, "description"),
                    });
                }
            }
        }

        return new RadioGroup
        {
            Value = Str(p, "value"),
            Disabled = Bool(p, "disabled") ?? false,
            ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
            Rest = new AttributeDictionary { ["data-plugin-type"] = "RadioGroup" },
            Children = groupChildren,
        };
    }

    private Node RenderSegmented(JsonObject p)
    {
        var options = new List<SegmentedOption>();
        if (Arr(p, "options") is { } rawOptions)
        {
            foreach (var item in rawOptions)
            {
                if (item is JsonObject opt)
                {
                    var val = Str(opt, "value") ?? string.Empty;
                    options.Add(new SegmentedOption(val, Str(opt, "label") ?? val));
                }
            }
        }

        return new SegmentedControl
        {
            Options = options,
            Value = Str(p, "value"),
            Size = MapSize(Str(p, "size") ?? "sm"),
            Disabled = Bool(p, "disabled") ?? false,
            ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Segmented" },
        };
    }

    private Node RenderSlider(JsonObject p) => new Slider
    {
        Value = Num(p, "value") ?? 0,
        Min = Num(p, "min") ?? 0,
        Max = Num(p, "max") ?? 100,
        Step = Num(p, "step") ?? 1,
        ShowValue = Bool(p, "showValue") ?? false,
        Disabled = Bool(p, "disabled") ?? false,
        ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Slider" },
    };

    private Node RenderDatePicker(JsonObject p)
    {
        DateOnly? selected = DateOnly.TryParse(Str(p, "value"), CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
        return new DatePicker
        {
            SelectedDate = selected,
            Placeholder = Str(p, "placeholder") ?? string.Empty,
            Size = MapSize(Str(p, "size")),
            Disabled = Bool(p, "disabled") ?? false,
            SelectedDateChanged = d => FireEvent(p, "onChange", JsonValue.Create(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))),
        };
    }

    private Node RenderTagInput(JsonObject p)
    {
        var tags = new List<string>();
        if (Arr(p, "tags") is { } raw)
        {
            foreach (var item in raw)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var s))
                {
                    tags.Add(s);
                }
            }
        }

        return new TagInput
        {
            Tags = tags,
            Placeholder = Str(p, "placeholder"),
            Disabled = Bool(p, "disabled") ?? false,
            TagsChanged = next =>
            {
                var nextArray = new JsonArray();
                foreach (var t in next)
                {
                    nextArray.Add((JsonNode?)JsonValue.Create(t));
                }

                FireEvent(p, "onChange", nextArray);
            },
        };
    }

    private Node RenderPathPicker(JsonObject p)
    {
        var isFolder = Bool(p, "folder") ?? false;
        var title = Str(p, "title") ?? "Select path";
        return new Div
        {
            Attributes = { ["data-plugin-type"] = "PathPicker" },
            Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
            Children =
            {
                new ArcInput
                {
                    Size = ControlSize.Small,
                    Value = Str(p, "value") ?? string.Empty,
                    Placeholder = Str(p, "placeholder"),
                    ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
                    Class = "flex-1",
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    OnClick = e =>
                    {
                        _ = PickPathAndFireAsync(p, isFolder, title);
                    },
                    Children = new NodeList { new Icon { Document = ArcIcons.FolderOpen, Size = "13px" } },
                },
            },
        };
    }

    private Node RenderList(JsonObject p, JsonArray? childrenArray)
    {
        var container = new Div
        {
            Attributes = { ["data-plugin-type"] = "List" },
            Style = "display: flex; flex-direction: column; gap: 4px;" + BuildCommonStyle(p, includeBoxStyle: true),
        };

        if (childrenArray is { Count: > 0 })
        {
            foreach (var child in RenderChildren(childrenArray))
            {
                container.Children.Add(child);
            }
        }
        else if (Arr(p, "items") is { } items)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is JsonObject item)
                {
                    var id = Str(item, "id") ?? i.ToString(CultureInfo.InvariantCulture);
                    var label = Str(item, "label") ?? Str(item, "title") ?? id;
                    container.Children.Add(new Div
                    {
                        Key = id,
                        Class = "octopus-row",
                        Style = "padding: 4px 8px;",
                        OnClick = _ => FireEvent(p, "onSelect", JsonValue.Create(id)),
                        Children = { new Text(label) },
                    });
                }
            }
        }

        return container;
    }

    private Node RenderTree(JsonObject p)
    {
        var container = new Div
        {
            Attributes = { ["data-plugin-type"] = "Tree" },
            Style = "display: flex; flex-direction: column; gap: 2px;" + BuildCommonStyle(p, includeBoxStyle: true),
        };

        if (Arr(p, "nodes") is { } nodes)
        {
            AppendTreeNodes(container, nodes, depth: 0, p);
        }

        return container;
    }

    private void AppendTreeNodes(Div container, JsonArray nodes, int depth, JsonObject treeProps)
    {
        foreach (var item in nodes)
        {
            if (item is not JsonObject node)
            {
                continue;
            }

            var id = Str(node, "id") ?? string.Empty;
            var label = Str(node, "label") ?? id;
            container.Children.Add(new Div
            {
                Key = id,
                Class = "octopus-row",
                Style = string.Create(CultureInfo.InvariantCulture, $"padding: 3px 6px 3px {depth * 14 + 6}px;"),
                OnClick = _ => FireEvent(treeProps, "onSelect", JsonValue.Create(id)),
                Children = { new Text(label) },
            });

            if (Arr(node, "children") is { Count: > 0 } sub)
            {
                AppendTreeNodes(container, sub, depth + 1, treeProps);
            }
        }
    }

    private Node RenderTable(JsonObject p)
    {
        var columns = new List<AwPluginTableColumn>();
        if (Arr(p, "columns") is { } cols)
        {
            foreach (var c in cols)
            {
                if (c is JsonObject co)
                {
                    var key = Str(co, "key") ?? Str(co, "id") ?? string.Empty;
                    var title = Str(co, "title") ?? Str(co, "label") ?? key;
                    var type = Str(co, "type");
                    var format = Str(co, "format");
                    var align = Str(co, "align") ?? (string.Equals(type, "number", StringComparison.OrdinalIgnoreCase) ? "end" : "start");
                    var sortable = Bool(co, "sortable") ?? false;
                    var widthPx = Num(co, "width");
                    columns.Add(new AwPluginTableColumn(key, title, align, format, sortable, widthPx));
                }
            }
        }

        var rows = new List<AwPluginTableRow>();
        if (Arr(p, "rows") is { } rawRows)
        {
            for (var i = 0; i < rawRows.Count; i++)
            {
                if (rawRows[i] is not JsonObject rowObj)
                {
                    continue;
                }

                var rowId = Str(rowObj, "id") ?? $"row-{i}";
                var cells = new List<AwPluginTableCell>(columns.Count);
                var rawCells = Arr(rowObj, "cells");

                for (var c = 0; c < columns.Count; c++)
                {
                    var rawValue = rawCells is not null
                        ? (c < rawCells.Count ? rawCells[c] : null)
                        : rowObj[columns[c].Key];
                    var num = TryExtractNumber(rawValue);
                    var display = FormatTableCell(rawValue, num, columns[c].Format);
                    cells.Add(new AwPluginTableCell(display, num));
                }

                rows.Add(new AwPluginTableRow(rowId, cells));
            }
        }

        var hasActivate = Handler(p, "onActivate") is not null;
        var hasSelect = Handler(p, "onSelect") is not null;
        Action<string>? onRowClick = null;
        if (hasActivate)
        {
            onRowClick = id => FireEvent(p, "onActivate", JsonValue.Create(id));
        }
        else if (hasSelect)
        {
            onRowClick = id => FireEvent(p, "onSelect", JsonValue.Create(id));
        }

        return new AwPluginTableComponent
        {
            Columns = columns,
            Rows = rows,
            CellPaddingPx = (int)Math.Clamp(Num(p, "cellPadding") ?? 7, 3, 20),
            MinWidthPx = Num(p, "minWidth"),
            InteractiveRows = onRowClick is not null || (Bool(p, "activateOnClick") ?? false),
            OnRowActivated = onRowClick,
        };
    }

    private Node RenderMenu(JsonObject p, JsonArray? childrenArray)
    {
        var menuItems = new List<ArcMenuItem>();
        if (Arr(p, "items") is { } rawItems)
        {
            for (var i = 0; i < rawItems.Count; i++)
            {
                if (rawItems[i] is not JsonObject item)
                {
                    continue;
                }

                var id = Str(item, "id") ?? i.ToString(CultureInfo.InvariantCulture);
                var label = Str(item, "label") ?? id;
                var cmd = Str(item, "command");
                var handler = Handler(item, "onSelect") ?? Handler(item, "onClick");
                menuItems.Add(new ArcMenuItem(
                    Id: id,
                    Label: label,
                    Icon: Str(item, "icon") is { Length: > 0 } icon ? AwPluginIconCatalog.Resolve(icon) : null,
                    Danger: Bool(item, "danger") ?? false,
                    OnClick: () =>
                    {
                        if (handler is not null)
                        {
                            _sink.Fire(handler, new JsonArray());
                        }
                        else if (cmd is not null)
                        {
                            _sink.ExecuteCommand(cmd, new JsonArray());
                        }
                        else
                        {
                            FireEvent(p, "onSelect", JsonValue.Create(id));
                        }
                    }));
            }
        }

        var trigger = childrenArray is { Count: > 0 } && childrenArray[0] is JsonObject triggerObj
            ? RenderObject(triggerObj)
            : new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                Children = new NodeList { new Text(Str(p, "label") ?? "Menu") },
            };

        return new DropdownMenu
        {
            Trigger = trigger,
            Items = menuItems,
        };
    }

    private Node RenderPopover(JsonObject p, JsonArray? childrenArray)
    {
        Node trigger;
        var contentChildren = new NodeList();
        if (childrenArray is { Count: >= 2 } && childrenArray[0] is JsonObject triggerObj)
        {
            trigger = RenderObject(triggerObj);
            for (var i = 1; i < childrenArray.Count; i++)
            {
                if (childrenArray[i] is JsonObject childObj)
                {
                    contentChildren.Add(RenderObject(childObj));
                }
            }
        }
        else
        {
            trigger = new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                Children = new NodeList { new Text(Str(p, "label") ?? "Open") },
            };
            contentChildren = RenderChildren(childrenArray);
        }

        return new Popover
        {
            Children = new NodeList
            {
                new PopoverTrigger { Children = new NodeList { trigger } },
                new PopoverContent { Children = contentChildren },
            },
        };
    }

    private void FireEvent(JsonObject props, string eventName, params JsonNode?[] args)
    {
        var array = new JsonArray();
        foreach (var arg in args)
        {
            array.Add(arg?.DeepClone());
        }

        if (Handler(props, eventName) is { } handlerId)
        {
            _sink.Fire(handlerId, array);
            return;
        }

        if (eventName == "onClick" && Str(props, "command") is { } commandId)
        {
            var cmdArgs = new JsonArray();
            if (Arr(props, "args") is { } given)
            {
                foreach (var item in given)
                {
                    cmdArgs.Add(item?.DeepClone());
                }
            }

            _sink.ExecuteCommand(commandId, cmdArgs);
        }
    }

    private async System.Threading.Tasks.Task PickPathAndFireAsync(JsonObject p, bool isFolder, string title)
    {
        var picked = await _sink.PickPathAsync(isFolder, title).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            FireEvent(p, "onChange", JsonValue.Create(picked));
        }
    }

    private static List<ChartPoint> ReadChartPoints(JsonArray? rawPoints, List<string>? xLabels)
    {
        var pts = new List<ChartPoint>();
        if (rawPoints is null)
        {
            return pts;
        }

        for (var i = 0; i < rawPoints.Count; i++)
        {
            if (rawPoints[i] is JsonValue numVal && numVal.TryGetValue<double>(out var yNum) && double.IsFinite(yNum))
            {
                pts.Add(new ChartPoint(i, yNum));
                xLabels?.Add(i.ToString(CultureInfo.InvariantCulture));
            }
            else if (rawPoints[i] is JsonObject ptObj)
            {
                var x = Num(ptObj, "x") ?? i;
                var y = Num(ptObj, "y") ?? Num(ptObj, "value") ?? 0;
                var label = Str(ptObj, "label") ?? Str(ptObj, "x") ?? i.ToString(CultureInfo.InvariantCulture);
                pts.Add(new ChartPoint(x, y, label));
                xLabels?.Add(label);
            }
        }

        return pts;
    }

    private static Color? TryParseChartColor(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        var trimmed = spec.Trim();
        if (ThemeColor.TryParse(trimmed, out var tc))
        {
            return Color.FromRgb(tc.R, tc.G, tc.B);
        }

        return trimmed.ToLowerInvariant() switch
        {
            "accent" or "info" => Color.FromRgb(0x3B, 0x82, 0xF6),
            "success" => Color.FromRgb(0x10, 0xB9, 0x81),
            "warning" => Color.FromRgb(0xF5, 0x9E, 0x0B),
            "danger" or "error" => Color.FromRgb(0xEF, 0x44, 0x44),
            "muted" or "secondary" => Color.FromRgb(0x94, 0xA3, 0xB8),
            _ => null,
        };
    }

    private static double? TryExtractNumber(JsonNode? node)
    {
        if (node is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue<double>(out var d) && double.IsFinite(d))
        {
            return d;
        }

        if (v.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (v.TryGetValue<int>(out var i))
        {
            return i;
        }

        return null;
    }

    private static string FormatTableCell(JsonNode? raw, double? number, string? format)
    {
        if (raw is null)
        {
            return string.Empty;
        }

        if (number is { } n && !string.IsNullOrWhiteSpace(format))
        {
            return format.ToLowerInvariant() switch
            {
                "usd" => string.Create(CultureInfo.InvariantCulture, $"${n:N2}"),
                "compact" => FormatCompactNumber(n),
                "percent" => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(n):0}%"),
                _ => n.ToString("0.##", CultureInfo.InvariantCulture),
            };
        }

        return raw is JsonValue v && v.TryGetValue<string>(out var s) ? s : raw.ToString();
    }

    private static string FormatCompactNumber(double value)
    {
        var abs = Math.Abs(value);
        if (abs >= 1_000_000_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value / 1_000_000_000.0:0.##}B");
        }

        if (abs >= 1_000_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value / 1_000_000.0:0.##}M");
        }

        if (abs >= 10_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value / 1_000.0:0.#}k");
        }

        if (abs >= 1_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value / 1_000.0:0.##}k");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(value):0}");
    }

    private static string FormatRelativeTime(double epochMs)
    {
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var diffSeconds = Math.Max(0, (long)Math.Round((nowMs - epochMs) / 1000.0));
        if (diffSeconds < 45)
        {
            return isZh ? "刚刚" : "just now";
        }

        var minutes = diffSeconds / 60;
        if (minutes < 60)
        {
            return isZh
                ? string.Create(CultureInfo.InvariantCulture, $"{minutes} 分钟前")
                : string.Create(CultureInfo.InvariantCulture, $"{minutes}m ago");
        }

        var hours = minutes / 60;
        if (hours < 24)
        {
            return isZh
                ? string.Create(CultureInfo.InvariantCulture, $"{hours} 小时前")
                : string.Create(CultureInfo.InvariantCulture, $"{hours}h ago");
        }

        var days = hours / 24;
        return isZh
            ? string.Create(CultureInfo.InvariantCulture, $"{days} 天前")
            : string.Create(CultureInfo.InvariantCulture, $"{days}d ago");
    }

    private static string FormatCountdown(double targetMs)
    {
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var remainingMinutes = Math.Max(0, (long)Math.Round((targetMs - nowMs) / 60_000.0));
        if (remainingMinutes == 0)
        {
            return isZh ? "已到期" : "0m";
        }

        if (remainingMinutes < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{remainingMinutes}m");
        }

        var hours = remainingMinutes / 60;
        var mins = remainingMinutes % 60;
        if (hours < 24)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{hours}h{mins:00}");
        }

        var days = hours / 24;
        var remHours = hours % 24;
        return string.Create(CultureInfo.InvariantCulture, $"{days}d {remHours}h");
    }

    private static Node Placeholder(string message) => new Div
    {
        Attributes = { ["data-slot"] = "plugin-ui-placeholder" },
        Style = "padding: 6px 8px; border: 1px solid var(--arc-danger); border-radius: 4px; color: var(--arc-danger); font-size: var(--arc-type-xs);",
        Children = { new Text(message) },
    };

    private static ControlSize MapSize(string? size) => size switch
    {
        "xs" or "sm" or "small" => ControlSize.Small,
        "lg" or "large" => ControlSize.Large,
        _ => ControlSize.Medium,
    };

    private static string MapAlign(string? align) => align switch
    {
        "start" => "flex-start",
        "center" => "center",
        "end" => "flex-end",
        _ => "stretch",
    };

    private static string MapJustify(string? justify) => justify switch
    {
        "center" => "center",
        "end" => "flex-end",
        "between" => "space-between",
        "around" => "space-around",
        _ => "flex-start",
    };

    private static string MapColorCss(string? color) => color switch
    {
        "secondary" => "var(--arc-text-secondary)",
        "muted" => "var(--arc-text-muted)",
        "accent" => "var(--arc-accent)",
        "success" => "var(--arc-success)",
        "warning" => "var(--arc-warning)",
        "danger" or "error" => "var(--arc-danger)",
        _ => !string.IsNullOrWhiteSpace(color) && color[0] == '#' ? color : "var(--arc-foreground)",
    };

    private static string? MapSurfaceColorCss(string? spec) => spec switch
    {
        "surface" => "var(--arc-surface)",
        "surfaceMuted" => "var(--arc-surface-muted)",
        "surfaceRaised" => "var(--arc-surface-raised, var(--arc-surface))",
        _ => !string.IsNullOrWhiteSpace(spec) && spec[0] == '#' ? spec : null,
    };

    private static string? MapBorderColorCss(string? spec) => spec switch
    {
        "subtle" => "var(--arc-border-subtle)",
        "default" => "var(--arc-border)",
        "strong" => "var(--arc-border-strong, var(--arc-border))",
        _ => !string.IsNullOrWhiteSpace(spec) && spec[0] == '#' ? spec : null,
    };

    private static string BuildCommonStyle(JsonObject p, bool includeBoxStyle, bool skipHeight = false)
    {
        var style = string.Empty;
        if (Num(p, "width") is { } w)
        {
            style += string.Create(CultureInfo.InvariantCulture, $" width: {Math.Clamp(w, 0, 4000):0}px; max-width: 100%;");
        }
        else if (string.Equals(Str(p, "width"), "fill", StringComparison.Ordinal))
        {
            style += " width: 100%;";
        }

        if (Num(p, "minWidth") is { } minW)
        {
            style += string.Create(CultureInfo.InvariantCulture, $" min-width: {Math.Clamp(minW, 0, 4000):0}px;");
        }

        if (Num(p, "maxWidth") is { } maxW)
        {
            style += string.Create(CultureInfo.InvariantCulture, $" max-width: {Math.Clamp(maxW, 0, 4000):0}px;");
        }

        if (!skipHeight)
        {
            if (Num(p, "height") is { } h)
            {
                style += string.Create(CultureInfo.InvariantCulture, $" height: {Math.Clamp(h, 0, 4000):0}px;");
            }
            else if (string.Equals(Str(p, "height"), "fill", StringComparison.Ordinal))
            {
                style += " height: 100%;";
            }
        }

        if (Num(p, "grow") is { } grow && grow > 0)
        {
            style += string.Create(CultureInfo.InvariantCulture, $" flex-grow: {grow:0.##}; flex-shrink: 1; min-width: 0;");
        }

        if (Num(p, "shrink") is { } shrink)
        {
            style += string.Create(CultureInfo.InvariantCulture, $" flex-shrink: {Math.Max(0, shrink):0.##};");
        }

        if (SpacingCss(p, "margin") is { } marginCss)
        {
            style += $" margin: {marginCss};";
        }

        if (includeBoxStyle)
        {
            if (SpacingCss(p, "padding") is { } paddingCss)
            {
                style += $" padding: {paddingCss};";
            }

            if (MapSurfaceColorCss(Str(p, "background")) is { } bg)
            {
                style += $" background-color: {bg};";
            }

            if (MapBorderColorCss(Str(p, "border")) is { } borderColor)
            {
                style += $" border: 1px solid {borderColor};";
            }

            if (Num(p, "radius") is { } radius)
            {
                style += string.Create(CultureInfo.InvariantCulture, $" border-radius: {Math.Clamp(radius, 0, 64):0}px;");
            }
        }

        return style;
    }

    private static string BuildTooltipHostStyle(JsonObject p, string type)
    {
        var style = string.Empty;
        if (Num(p, "grow") is { } grow && grow > 0)
        {
            style += string.Create(CultureInfo.InvariantCulture, $"flex-grow: {grow:0.##}; flex-shrink: 1; min-width: 0;");
        }
        else if (Num(p, "shrink") is { } shrink)
        {
            style += string.Create(CultureInfo.InvariantCulture, $"flex-shrink: {Math.Max(0, shrink):0.##};");
        }
        else if (Num(p, "width") is not null || type is "Button" or "IconButton" or "Icon" or "Badge" or "Kbd" or "Avatar" or "Spinner" or "Ring")
        {
            style += "flex-shrink: 0;";
        }

        if (Num(p, "width") is { } w)
        {
            style += string.Create(CultureInfo.InvariantCulture, $" width: {Math.Clamp(w, 0, 4000):0}px; max-width: 100%;");
        }
        else if (string.Equals(Str(p, "width"), "fill", StringComparison.Ordinal))
        {
            style += " width: 100%;";
        }

        if (Num(p, "minWidth") is { } minW)
        {
            style += string.Create(CultureInfo.InvariantCulture, $" min-width: {Math.Clamp(minW, 0, 4000):0}px;");
        }

        if (Num(p, "maxWidth") is { } maxW)
        {
            style += string.Create(CultureInfo.InvariantCulture, $" max-width: {Math.Clamp(maxW, 0, 4000):0}px;");
        }

        if (string.Equals(Str(p, "height"), "fill", StringComparison.Ordinal))
        {
            style += " height: 100%;";
        }

        return style;
    }

    private sealed record AwPluginTableColumn(
        string Key,
        string Title,
        string Align,
        string? Format,
        bool Sortable,
        double? WidthPx);

    private sealed record AwPluginTableCell(string Display, double? NumericValue);

    private sealed record AwPluginTableRow(string Id, IReadOnlyList<AwPluginTableCell> Cells);

    private sealed class AwPluginCollapsibleSection : Component
    {
        private bool _expanded = true;
        private bool _initialized;

        public string Title { get; set; } = string.Empty;

        public string? Badge { get; set; }

        public bool Expanded { get; set; } = true;

        public string CommonStyle { get; set; } = string.Empty;

        public NodeList ContentChildren { get; set; } = [];

        public Action<bool>? OnToggle { get; set; }

        protected override Node Build()
        {
            if (!_initialized)
            {
                _expanded = Expanded;
                _initialized = true;
            }

            var header = new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; padding: 4px 2px; cursor: pointer; user-select: none;",
                OnClick = _ =>
                {
                    _expanded = !_expanded;
                    OnToggle?.Invoke(_expanded);
                    Invalidate();
                },
                Children =
                {
                    new Icon
                    {
                        Document = _expanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight,
                        Size = "13px",
                    },
                    new Span
                    {
                        Style = "font-size: var(--arc-type-sm, 12.5px); font-weight: 600; color: var(--arc-foreground); flex: 1; min-width: 0;",
                        Children = { new Text(Title) },
                    },
                },
            };

            if (!string.IsNullOrWhiteSpace(Badge))
            {
                header.Children.Add(new Badge
                {
                    Variant = BadgeVariant.Secondary,
                    Children = new NodeList { new Text(Badge) },
                });
            }

            var root = new Div
            {
                Attributes = { ["data-plugin-type"] = "Section" },
                Style = "display: flex; flex-direction: column; gap: 6px;" + CommonStyle,
                Children = { header },
            };

            if (_expanded && ContentChildren.Count > 0)
            {
                root.Children.Add(new Div
                {
                    Style = "display: flex; flex-direction: column; gap: 6px; padding-left: 4px;",
                    Children = ContentChildren,
                });
            }

            return root;
        }

        protected override bool PropsEqual(Component other) => false;

        protected override void AdoptProps(Component other)
        {
            var o = (AwPluginCollapsibleSection)other;
            Title = o.Title;
            Badge = o.Badge;
            if (Expanded != o.Expanded)
            {
                Expanded = o.Expanded;
                _expanded = o.Expanded;
            }

            CommonStyle = o.CommonStyle;
            ContentChildren = o.ContentChildren;
            OnToggle = o.OnToggle;
        }
    }

    private sealed class AwPluginTableComponent : Component
    {
        private int _sortColumnIndex = -1;
        private bool _sortDescending = true;

        public IReadOnlyList<AwPluginTableColumn> Columns { get; set; } = [];

        public IReadOnlyList<AwPluginTableRow> Rows { get; set; } = [];

        public int CellPaddingPx { get; set; } = 7;

        public double? MinWidthPx { get; set; }

        public bool InteractiveRows { get; set; }

        public Action<string>? OnRowActivated { get; set; }

        protected override Node Build()
        {
            var sortedRows = GetOrderedRows();
            var pad = CellPaddingPx;
            var minWStyle = MinWidthPx is { } mw
                ? string.Create(CultureInfo.InvariantCulture, $"min-width: {Math.Clamp(mw, 120, 4000):0}px;")
                : string.Empty;

            var table = new Div
            {
                Attributes = { ["data-plugin-type"] = "Table" },
                Style = $"display: flex; flex-direction: column; width: 100%; {minWStyle} border: 1px solid var(--arc-border-subtle); border-radius: var(--arc-radius-control, 6px); overflow: hidden;",
            };

            if (Columns.Count > 0)
            {
                var headerRow = new Div
                {
                    Style = string.Create(
                        CultureInfo.InvariantCulture,
                        $"display: flex; flex-direction: row; align-items: center; gap: 8px; padding: {pad}px 10px; background-color: var(--arc-surface-muted); font-weight: 600; font-size: var(--arc-type-xs, 11.5px); color: var(--arc-text-secondary);"),
                };

                for (var i = 0; i < Columns.Count; i++)
                {
                    var colIndex = i;
                    var col = Columns[i];
                    var colStyle = BuildColumnStyle(col) + (col.Sortable ? " cursor: pointer; user-select: none;" : string.Empty);
                    var titleText = col.Title;
                    if (_sortColumnIndex == colIndex)
                    {
                        titleText += _sortDescending ? " ↓" : " ↑";
                    }

                    var headerCell = new Span
                    {
                        Style = colStyle,
                        Children = { new Text(titleText) },
                    };

                    if (col.Sortable)
                    {
                        headerCell.OnClick = _ =>
                        {
                            if (_sortColumnIndex == colIndex)
                            {
                                _sortDescending = !_sortDescending;
                            }
                            else
                            {
                                _sortColumnIndex = colIndex;
                                _sortDescending = true;
                            }

                            Invalidate();
                        };
                    }

                    headerRow.Children.Add(headerCell);
                }

                table.Children.Add(headerRow);
            }

            for (var r = 0; r < sortedRows.Count; r++)
            {
                var row = sortedRows[r];
                var capturedId = row.Id;
                var rowDiv = new Div
                {
                    Key = capturedId,
                    Class = InteractiveRows ? "octopus-row" : string.Empty,
                    Style = string.Create(
                        CultureInfo.InvariantCulture,
                        $"display: flex; flex-direction: row; align-items: center; gap: 8px; padding: {pad}px 10px; border-top: 1px solid var(--arc-border-subtle); font-size: var(--arc-type-xs, 12px); {(InteractiveRows ? "cursor: pointer;" : string.Empty)}"),
                };

                if (OnRowActivated is { } onActivate)
                {
                    rowDiv.OnClick = _ => onActivate(capturedId);
                }

                for (var c = 0; c < Columns.Count; c++)
                {
                    var cellText = c < row.Cells.Count ? row.Cells[c].Display : string.Empty;
                    rowDiv.Children.Add(new Span
                    {
                        Style = BuildColumnStyle(Columns[c]),
                        Children = { new Text(cellText) },
                    });
                }

                table.Children.Add(rowDiv);
            }

            if (MinWidthPx is not null)
            {
                return new Div
                {
                    Style = "width: 100%; overflow-x: auto;",
                    Children = { table },
                };
            }

            return table;
        }

        protected override bool PropsEqual(Component other) => false;

        protected override void AdoptProps(Component other)
        {
            var o = (AwPluginTableComponent)other;
            Columns = o.Columns;
            Rows = o.Rows;
            CellPaddingPx = o.CellPaddingPx;
            MinWidthPx = o.MinWidthPx;
            InteractiveRows = o.InteractiveRows;
            OnRowActivated = o.OnRowActivated;
            if (_sortColumnIndex >= Columns.Count)
            {
                _sortColumnIndex = -1;
            }
        }

        private IReadOnlyList<AwPluginTableRow> GetOrderedRows()
        {
            if (_sortColumnIndex < 0 || _sortColumnIndex >= Columns.Count || Rows.Count <= 1)
            {
                return Rows;
            }

            var idx = _sortColumnIndex;
            var ordered = new List<AwPluginTableRow>(Rows);
            ordered.Sort((a, b) =>
            {
                var cellA = idx < a.Cells.Count ? a.Cells[idx] : new AwPluginTableCell(string.Empty, null);
                var cellB = idx < b.Cells.Count ? b.Cells[idx] : new AwPluginTableCell(string.Empty, null);
                int cmp;
                if (cellA.NumericValue is { } na && cellB.NumericValue is { } nb)
                {
                    cmp = na.CompareTo(nb);
                }
                else
                {
                    cmp = string.Compare(cellA.Display, cellB.Display, StringComparison.OrdinalIgnoreCase);
                }

                return _sortDescending ? -cmp : cmp;
            });
            return ordered;
        }

        private static string BuildColumnStyle(AwPluginTableColumn col)
        {
            var widthStyle = col.WidthPx is { } w
                ? string.Create(CultureInfo.InvariantCulture, $"width: {Math.Clamp(w, 24, 600):0}px; flex-shrink: 0;")
                : "flex: 1 1 0%; min-width: 80px;";
            var alignStyle = col.Align switch
            {
                "end" or "right" => "text-align: right;",
                "center" => "text-align: center;",
                _ => "text-align: left;",
            };
            return $"{widthStyle} {alignStyle} overflow: hidden; text-overflow: ellipsis; white-space: nowrap;";
        }
    }
}
